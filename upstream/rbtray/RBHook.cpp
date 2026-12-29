// ****************************************************************************
//
// RBTray
// Copyright (C) 1998-2010  Nikolay Redko, J.D. Purcell
// Copyright (C) 2015 Benbuck Nason
// AppGroup fusion modifications (C) 2026 AppGroup-Fusion Contributors
//
// This program is free software; you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation; either version 2 of the License, or
// (at your option) any later version.
//
// This program is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
// GNU General Public License for more details.
//
// You should have received a copy of the GNU General Public License
// along with this program; if not, write to the Free Software
// Foundation, Inc., 59 Temple Place, Suite 330, Boston, MA  02111-1307  USA
//
// ****************************************************************************

#include <windows.h>
#include <stdio.h>
#include "RBTray.h"
#include "TrayPolicy.h"

static HHOOK _hMouse = NULL;
static HMODULE _hSelf = NULL;
static __declspec(thread) HWND _hLastHit = NULL;
static __declspec(thread) UINT _lastHitCode = HTNOWHERE;
static HANDLE _hShm = NULL;
static const volatile LONG *_pFlags = NULL;
static const unsigned char *_pShared = NULL;
static SRWLOCK _mapLock = SRWLOCK_INIT;
static DWORD _lastShmAttempt = 0;

#ifdef _WIN64
#define HOST_CLASS_MED APPGROUP_TRAY_CLASS_MED64
#define HOST_CLASS_HI  APPGROUP_TRAY_CLASS_HI64
#else
#define HOST_CLASS_MED APPGROUP_TRAY_CLASS_MED32
#define HOST_CLASS_HI  APPGROUP_TRAY_CLASS_HI32
#endif

static void MapFlagsLocked() {
    if (_pFlags != NULL) return;
    DWORD now = GetTickCount();
    if (now - _lastShmAttempt < 1500) return;
    _lastShmAttempt = now;

    DWORD session = 0;
    ProcessIdToSessionId(GetCurrentProcessId(), &session);
    WCHAR name[128];
    swprintf_s(name, L"%ls%lu", HOOK_SHM_PREFIX, session);
    HANDLE h = OpenFileMappingW(FILE_MAP_READ, FALSE, name);
    if (h != NULL) {
        const void *view = MapViewOfFile(h, FILE_MAP_READ, 0, 0, 256);
        if (view != NULL) {
            _hShm = h;
            _pShared = (const unsigned char *)view;
            _pFlags = (const volatile LONG *)view;
        } else {
            CloseHandle(h);
        }
    }
}

static DWORD ReadFlags() {
    AcquireSRWLockExclusive(&_mapLock);
    MapFlagsLocked();
    // InterlockedCompareExchange writes to its operand, even with equal arguments.
    // Never perform a read-modify-write against this FILE_MAP_READ view.
    const DWORD flags = _pFlags ? (DWORD)*_pFlags : 0;
    ReleaseSRWLockExclusive(&_mapLock);
    return flags;
}

static bool IsShellWindow(HWND hwnd) {
    WCHAR cls[64] = {};
    if (GetClassNameW(hwnd, cls, 63) == 0) return false;
    return wcscmp(cls, L"Shell_TrayWnd") == 0 ||
           wcscmp(cls, L"Shell_SecondaryTrayWnd") == 0 ||
           wcscmp(cls, L"Progman") == 0 ||
           wcscmp(cls, L"WorkerW") == 0;
}

static bool IsTargetElevated(HWND hwnd) {
    DWORD pid = 0;
    GetWindowThreadProcessId(hwnd, &pid);
    if (pid == 0) return false;
    HANDLE process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid);
    if (process == NULL) return false;
    HANDLE token = NULL;
    bool high = false;
    if (OpenProcessToken(process, TOKEN_QUERY, &token)) {
        DWORD needed = 0;
        GetTokenInformation(token, TokenIntegrityLevel, NULL, 0, &needed);
        if (needed > 0) {
            BYTE *buffer = (BYTE *)LocalAlloc(LPTR, needed);
            if (buffer != NULL) {
                if (GetTokenInformation(token, TokenIntegrityLevel, buffer, needed, &needed)) {
                    TOKEN_MANDATORY_LABEL *label = (TOKEN_MANDATORY_LABEL *)buffer;
                    PSID sid = label->Label.Sid;
                    if (sid != NULL && *GetSidSubAuthorityCount(sid) > 0) {
                        PDWORD sub = GetSidSubAuthority(sid, *GetSidSubAuthorityCount(sid) - 1);
                        if (sub != NULL && *sub >= SECURITY_MANDATORY_HIGH_RID) high = true;
                    }
                }
                LocalFree(buffer);
            }
        }
        CloseHandle(token);
    }
    CloseHandle(process);
    return high;
}

static HWND FindHostFor(HWND target) {
    if (IsTargetElevated(target)) return FindWindowW(HOST_CLASS_HI, HOST_CLASS_HI);
    return FindWindowW(HOST_CLASS_MED, HOST_CLASS_MED);
}

static bool IsWindowSafeFast(HWND hwnd) {
    if (hwnd == NULL || !IsWindow(hwnd)) return false;
    LONG_PTR style = GetWindowLongPtrW(hwnd, GWL_STYLE);
    if (style & WS_CHILD) hwnd = GetAncestor(hwnd, GA_ROOT);
    if (hwnd == NULL) return false;
    LONG_PTR ex = GetWindowLongPtrW(hwnd, GWL_EXSTYLE);
    if (ex & WS_EX_MDICHILD) return false;
    if ((ex & WS_EX_TOOLWINDOW) && !(ex & WS_EX_APPWINDOW)) return false;
    HWND owner = GetWindow(hwnd, GW_OWNER);
    if (owner != NULL && IsWindowVisible(owner) && !IsWindowEnabled(owner)) return false;
    return true;
}

static bool IsUiaCaptionHit(HWND root, const POINT &pt) {
    if (root != GetForegroundWindow()) return false;
    AcquireSRWLockShared(&_mapLock);
    const volatile tray::CaptionCache *src = (const volatile tray::CaptionCache *)_pShared;
    tray::CaptionCache snap = {};
    uint32_t after = 0;
    if (src) {
        snap.sequence = src->sequence;
        MemoryBarrier();
        snap.version = src->version;
        snap.hwnd = src->hwnd;
        snap.stampTick = src->stampTick;
        snap.count = src->count;
        for (int i = 0; i < 4; ++i) {
            snap.rects[i] = { src->rects[i].left, src->rects[i].top,
                              src->rects[i].right, src->rects[i].bottom };
        }
        MemoryBarrier();
        after = src->sequence;
    }
    ReleaseSRWLockShared(&_mapLock);
    return tray::ValidHit(snap, after, (uint64_t)(ULONG_PTR)root, GetTickCount64(), pt.x, pt.y);
}

static bool IsTopBandHit(HWND hwnd, const POINT &pt, int bandDip, int rightWidthDip, HWND *rootOut) {
    HWND root = GetAncestor(hwnd, GA_ROOT);
    if (root == NULL || IsShellWindow(root) || !IsWindowSafeFast(root)) return false;
    RECT rc = {};
    if (!GetWindowRect(root, &rc)) return false;
    UINT dpi = GetDpiForWindow(root);
    if (dpi < 96) dpi = 96;
    int band = MulDiv(bandDip, (int)dpi, 96);
    if (pt.y < rc.top || pt.y >= rc.top + band || pt.x < rc.left || pt.x >= rc.right) return false;
    if (rightWidthDip > 0) {
        int width = MulDiv(rightWidthDip, (int)dpi, 96);
        if (pt.x < rc.right - width) return false;
    }
    *rootOut = root;
    return true;
}

// Optional per-EXE compatibility list for borderless windows without a usable UIA tree.
// Empty/missing file means disabled. One executable name per line (e.g. Spotify.exe), '#' comments allowed.
static bool IsCompatWhitelisted(HWND root) {
    if (_hSelf == NULL) return false;
    WCHAR path[MAX_PATH] = {};
    DWORD pathLen = GetModuleFileNameW(_hSelf, path, MAX_PATH);
    if (!pathLen || pathLen >= MAX_PATH) return false;
    WCHAR *slash = wcsrchr(path, L'\\');
    if (!slash) return false;
    *slash = 0; // native
    slash = wcsrchr(path, L'\\');
    if (!slash) return false;
    *slash = 0; // app root
    WCHAR cfg[MAX_PATH] = {};
    if (_snwprintf_s(cfg, _TRUNCATE, L"%ls\\config\\tray_compat_exe.txt", path) < 0) return false;
    HANDLE h = CreateFileW(cfg, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                           NULL, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, NULL);
    if (h == INVALID_HANDLE_VALUE) {
        // Non-portable installs keep data in %LOCALAPPDATA%\AppGroup.
        WCHAR localAppData[MAX_PATH] = {};
        DWORD localLen = GetEnvironmentVariableW(L"LOCALAPPDATA", localAppData, MAX_PATH);
        if (localLen && localLen < MAX_PATH) {
            if (_snwprintf_s(cfg, _TRUNCATE, L"%ls\\AppGroup\\tray_compat_exe.txt", localAppData) < 0) return false;
            h = CreateFileW(cfg, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                            NULL, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, NULL);
        }
    }
    if (h == INVALID_HANDLE_VALUE) return false;
    char buf[8192] = {};
    DWORD rd = 0;
    BOOL ok = ReadFile(h, buf, sizeof(buf), &rd, NULL);
    CloseHandle(h);
    if (!ok || rd == 0 || rd >= sizeof(buf)) return false;
    buf[rd] = 0;
    const char *p = buf;
    if (rd >= 3 && (unsigned char)p[0] == 0xEF && (unsigned char)p[1] == 0xBB && (unsigned char)p[2] == 0xBF) p += 3;

    DWORD pid = 0;
    GetWindowThreadProcessId(root, &pid);
    HANDLE proc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid);
    if (proc == NULL) return false;
    WCHAR exe[MAX_PATH] = {};
    DWORD exeLen = MAX_PATH;
    BOOL gotExe = QueryFullProcessImageNameW(proc, 0, exe, &exeLen);
    CloseHandle(proc);
    if (!gotExe) return false;
    WCHAR *base = wcsrchr(exe, L'\\');
    base = base ? base + 1 : exe;
    char exeUtf8[MAX_PATH] = {};
    if (WideCharToMultiByte(CP_UTF8, 0, base, -1, exeUtf8, sizeof(exeUtf8), NULL, NULL) <= 0) return false;

    while (*p) {
        const char *line = p;
        while (*p && *p != '\r' && *p != '\n') ++p;
        const char *end = p;
        if (*p) { ++p; if (p[-1] == '\r' && *p == '\n') ++p; }
        while (line < end && (*line == ' ' || *line == '\t')) ++line;
        while (end > line && (end[-1] == ' ' || end[-1] == '\t')) --end;
        size_t n = (size_t)(end - line);
        if (n == 0 || *line == '#' || *line == ';') continue;
        if (n == strlen(exeUtf8) && _strnicmp(line, exeUtf8, n) == 0) return true;
    }
    return false;
}

static inline bool IsCaptionButtonHit(UINT hit, DWORD flags, BOOL shiftDown) {
    if ((flags & HOOK_FLAG_ENABLED) == 0) return false;
    if ((hit == HTMINBUTTON) && (flags & HOOK_FLAG_MIN_BTN))   return true;
    if ((hit == HTMAXBUTTON) && (flags & HOOK_FLAG_MAX_BTN))   return true;   // maximize and restore
    if ((hit == HTCLOSE)     && (flags & HOOK_FLAG_CLOSE_BTN)) return true;
    if ((hit == HTCAPTION)   && shiftDown && (flags & HOOK_FLAG_SHIFT_CAPTION)) return true;
    return false;
}

LRESULT CALLBACK MouseProc(int nCode, WPARAM wParam, LPARAM lParam) {
    if (nCode == HC_ACTION && (wParam == WM_RBUTTONDOWN || wParam == WM_RBUTTONUP ||
                              wParam == WM_NCRBUTTONDOWN || wParam == WM_NCRBUTTONUP)) {
        if (wParam == WM_RBUTTONDOWN || wParam == WM_NCRBUTTONDOWN) {
            _hLastHit = NULL;
            _lastHitCode = HTNOWHERE;
        }
        if ((GetKeyState(VK_CONTROL) & 0x8000) || (GetKeyState(VK_MENU) & 0x8000)) {
            _hLastHit = NULL;
            return CallNextHookEx(_hMouse, nCode, wParam, lParam);
        }
        MOUSEHOOKSTRUCT *info = (MOUSEHOOKSTRUCT *)lParam;
        if ((wParam == WM_NCRBUTTONDOWN) || (wParam == WM_NCRBUTTONUP)) {
            if (info->wHitTestCode != HTCLIENT && !IsShellWindow(info->hwnd)) {
                DWORD flags = ReadFlags();
                BOOL shiftDown = (GetKeyState(VK_SHIFT) & 0x8000) ? TRUE : FALSE;
                if (IsCaptionButtonHit(info->wHitTestCode, flags, shiftDown) && IsWindowSafeFast(info->hwnd)) {
                    if (wParam == WM_NCRBUTTONDOWN) {
                        HWND host = FindHostFor(info->hwnd);
                        if (host == NULL) return CallNextHookEx(_hMouse, nCode, wParam, lParam);
                        _hLastHit = info->hwnd;
                        _lastHitCode = info->wHitTestCode;
                        return 1;
                    } else if (wParam == WM_NCRBUTTONUP) {
                        bool matched = (info->hwnd == _hLastHit && info->wHitTestCode == _lastHitCode);
                        _hLastHit = NULL;
                        _lastHitCode = HTNOWHERE;
                        if (matched) {
                            HWND host = FindHostFor(info->hwnd);
                            if (host && PostMessageW(host, WM_ADDTRAY, (WPARAM)info->wHitTestCode, (LPARAM)info->hwnd)) return 1;
                        }
                    }
                } else {
                    _hLastHit = NULL;
                    _lastHitCode = HTNOWHERE;
                }
            } else {
                _hLastHit = NULL;
                _lastHitCode = HTNOWHERE;
            }
        } else if ((wParam == WM_RBUTTONDOWN) || (wParam == WM_RBUTTONUP)) {
            if (wParam == WM_RBUTTONDOWN) {
                DWORD flags = ReadFlags();
                if (flags & HOOK_FLAG_ENABLED) {
                    HWND root = NULL;
                    BOOL shiftDown = (GetKeyState(VK_SHIFT) & 0x8000) ? TRUE : FALSE;
                    bool hit = false;
                    if (shiftDown && (flags & HOOK_FLAG_SHIFT_TOP_CLIENT)) {
                        // U-04-R2 A+: Shift+right click in the top 40 DIP band, even when the app reports HTCLIENT.
                        hit = IsTopBandHit(info->hwnd, info->pt, 40, 0, &root);
                    } else if (!shiftDown && (flags & HOOK_FLAG_UIA_CAPTION)
                               && IsTopBandHit(info->hwnd, info->pt, 60, 180, &root)
                               && IsUiaCaptionHit(root, info->pt)) {
                        // U-04-R2 Opt-1: out-of-process UIA-verified caption button rectangles only.
                        hit = true;
                    } else if (!shiftDown && (flags & HOOK_FLAG_COMPAT_LIST)) {
                        // U-04-R2 Opt-2: explicit per-EXE whitelist only, top-right 138x34 DIP hot zone.
                        hit = IsTopBandHit(info->hwnd, info->pt, 34, 138, &root) && IsCompatWhitelisted(root);
                    }
                    if (hit) {
                        HWND host = FindHostFor(root);
                        if (host != NULL) {
                            _hLastHit = root;
                            _lastHitCode = HTCLIENT;
                            return 1;
                        }
                    }
                }
            } else if (_hLastHit != NULL) {
                HWND root = GetAncestor(info->hwnd, GA_ROOT);
                bool matched = (root == _hLastHit && _lastHitCode == HTCLIENT);
                HWND target = _hLastHit;
                _hLastHit = NULL;
                _lastHitCode = HTNOWHERE;
                DWORD current = ReadFlags();
                if (matched && (current & HOOK_FLAG_ENABLED) &&
                    (current & (HOOK_FLAG_SHIFT_TOP_CLIENT | HOOK_FLAG_UIA_CAPTION | HOOK_FLAG_COMPAT_LIST))) {
                    HWND host = FindHostFor(target);
                    if (host && PostMessageW(host, WM_ADDTRAY, (WPARAM)HTCLIENT, (LPARAM)target)) return 1;
                }
            }
            _hLastHit = NULL;
            _lastHitCode = HTNOWHERE;
        }
    }
    return CallNextHookEx(_hMouse, nCode, wParam, lParam);
}

// The host reconciles just its owned windows. No global post-message hook is needed.
BOOL DLLIMPORT RegisterHook(HMODULE hLib) {
    _hMouse = SetWindowsHookExW(WH_MOUSE, (HOOKPROC)MouseProc, hLib, 0);
    if (_hMouse == NULL) {
        UnRegisterHook();
        return FALSE;
    }
    return TRUE;
}

void DLLIMPORT UnRegisterHook() {
    if (_hMouse) { UnhookWindowsHookEx(_hMouse); _hMouse = NULL; }
    AcquireSRWLockExclusive(&_mapLock);
    _pShared = NULL;
    if (_pFlags) { UnmapViewOfFile((LPCVOID)_pFlags); _pFlags = NULL; }
    if (_hShm) { CloseHandle(_hShm); _hShm = NULL; }
    ReleaseSRWLockExclusive(&_mapLock);
}

BOOL APIENTRY DllMain(HMODULE hModule, DWORD reason, LPVOID lpReserved) {
    if (reason == DLL_PROCESS_ATTACH) {
        _hSelf = hModule;
    }
    else if (reason == DLL_PROCESS_DETACH && lpReserved == NULL) {
        if (_pFlags) { UnmapViewOfFile((LPCVOID)_pFlags); _pFlags = NULL; }
        if (_hShm) { CloseHandle(_hShm); _hShm = NULL; }
    }
    return TRUE;
}
