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
#include <shellapi.h>
#include <tlhelp32.h>
#include <errno.h>
#include <string.h>
#include <sddl.h>
#pragma comment(lib, "advapi32.lib")
#include <stdio.h>
#include <stdlib.h>
#include <string>
#include "RBTray.h"
#include "TrayPolicy.h"
#include "resource.h"

#define MAXTRAYITEMS 256

struct ManagedTrayItem {
    HWND hwnd;
    DWORD pid;
    WINDOWPLACEMENT placement;
    BOOL hasPlacement;
    BOOL wasMaximized;
    BOOL suppressedDuplicateIcon;   // app already had its own tray icon: shadow entry only, no NIM_ADD
    BOOL pendingHide;
    ULONGLONG hiddenTick;
    WCHAR cachedTitle[256];
};

static SRWLOCK g_itemsLock = SRWLOCK_INIT;

static UINT WM_TASKBAR_CREATED;
static HINSTANCE _hInstance;
static HMODULE _hLib;
static HWND _hwndHook;
static ManagedTrayItem _items[MAXTRAYITEMS];
static HWND _hwndForMenu;
static WCHAR _hostClass[64];
static HANDLE _hShm;
static HANDLE g_controller;
static LONG *_pFlags;
static BOOL (__cdecl *g_registerHook)(HMODULE) = NULL;
static void (__cdecl *g_unregisterHook)();
static bool g_hookPaused = false;
static WCHAR g_pipeName[128];
static DWORD g_session;
static constexpr UINT WM_CHANGE_PAUSE = WM_APP + 11;
static constexpr UINT_PTR RECONCILE_TIMER = 1;
static bool g_closing = false;

static bool IsProcessElevated() {
    HANDLE token = NULL;
    bool high = false;
    if (OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &token)) {
        DWORD needed = 0;
        GetTokenInformation(token, TokenIntegrityLevel, NULL, 0, &needed);
        if (needed > 0) {
            BYTE *buffer = (BYTE *)LocalAlloc(LPTR, needed);
            if (buffer != NULL) {
                if (GetTokenInformation(token, TokenIntegrityLevel, buffer, needed, &needed)) {
                    TOKEN_MANDATORY_LABEL *label = (TOKEN_MANDATORY_LABEL *)buffer;
                    if (label->Label.Sid != NULL) {
                        PDWORD sub = GetSidSubAuthority(label->Label.Sid, *GetSidSubAuthorityCount(label->Label.Sid) - 1);
                        if (sub != NULL && *sub >= SECURITY_MANDATORY_HIGH_RID) high = true;
                    }
                }
                LocalFree(buffer);
            }
        }
        CloseHandle(token);
    }
    return high;
}

static bool BuildSameUserCrossIlSecurity(SECURITY_ATTRIBUTES &sa, PSECURITY_DESCRIPTOR &pSD, bool isPipe) {
    pSD = NULL;
    ZeroMemory(&sa, sizeof(sa));
    HANDLE hTok = NULL;
    WCHAR sidStr[128] = {};
    if (OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &hTok)) {
        alignas(TOKEN_USER) BYTE buf[256] = {};
        DWORD len = 0;
        if (GetTokenInformation(hTok, TokenUser, buf, sizeof(buf), &len)) {
            LPWSTR tmp = NULL;
            if (ConvertSidToStringSidW(((TOKEN_USER *)buf)->User.Sid, &tmp) && tmp) {
                wcscpy_s(sidStr, tmp);
                LocalFree(tmp);
            }
        }
        CloseHandle(hTok);
    }
    if (!sidStr[0]) return false;
    WCHAR sddl[384] = {};
    // Client read/write and attribute access, excluding FILE_CREATE_PIPE_INSTANCE.
    // S:(ML;;NW;;;ME) allows Medium-IL AppGroup.exe to communicate with Elevated High-IL TrayHost.
    swprintf_s(sddl, isPipe
        ? L"D:(A;;0x0012019B;;;%ls)S:(ML;;NW;;;ME)"
        : L"D:(A;;GA;;;%ls)S:(ML;;NW;;;ME)", sidStr);
    if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, SDDL_REVISION_1, &pSD, NULL))
        return false;
    sa.nLength = sizeof(sa);
    sa.lpSecurityDescriptor = pSD;
    sa.bInheritHandle = FALSE;
    return true;
}

static void CreateSharedFlags() {
    DWORD session = 0;
    if (!ProcessIdToSessionId(GetCurrentProcessId(), &session)) return;
    WCHAR name[128];
    swprintf_s(name, L"%ls%lu", HOOK_SHM_PREFIX, session);
    SECURITY_ATTRIBUTES sa = {};
    PSECURITY_DESCRIPTOR pSD = NULL;
    bool hasSa = BuildSameUserCrossIlSecurity(sa, pSD, false);
    if (!hasSa) return;
    _hShm = CreateFileMappingW(INVALID_HANDLE_VALUE, &sa, PAGE_READWRITE, 0, 256, name);
    if (pSD) LocalFree(pSD);
    if (_hShm == NULL) return;
    _pFlags = (LONG *)MapViewOfFile(_hShm, FILE_MAP_ALL_ACCESS, 0, 0, 256);
    // New mappings are zeroed. Only AppGroup publishes the enabled state.
}

static bool IsEnabled() {
    return !g_closing && _pFlags && (InterlockedCompareExchange(_pFlags, 0, 0) & HOOK_FLAG_ENABLED) &&
        (!g_controller || WaitForSingleObject(g_controller, 0) == WAIT_TIMEOUT);
}

static bool HasRecoveryMenu() {
    // Match the unique class only. The title was corrupted by an ANSI DefWindowProc
    // in older builds and must never be able to disable smart dedup.
    HWND owner = FindWindowW(L"WinUI3AppGroupTrayWndClass", NULL);
    if (!owner) return false;
    NOTIFYICONIDENTIFIER id = {};
    id.cbSize = sizeof(id);
    id.hWnd = owner;
    id.uID = 1;
    RECT rc = {};
    return SUCCEEDED(Shell_NotifyIconGetRect(&id, &rc));
}

// Only the host window thread writes items. LIST reads copies under the shared lock.
static int FindInTray(HWND hwnd) {
    if (hwnd == NULL) return -1;
    for (int i = 0; i < MAXTRAYITEMS; i++) {
        if (_items[i].hwnd == hwnd) return i;
    }
    return -1;
}

static int FindFreeSlot() {
    for (int i = 0; i < MAXTRAYITEMS; i++) {
        if (_items[i].hwnd == NULL) return i;
    }
    return -1;
}

static HICON GetWindowIcon(HWND hwnd) {
    DWORD_PTR res = 0;
    if (SendMessageTimeoutW(hwnd, WM_GETICON, ICON_SMALL, 0, SMTO_ABORTIFHUNG, 100, &res) && res != 0) return (HICON)res;
    if (SendMessageTimeoutW(hwnd, WM_GETICON, ICON_BIG, 0, SMTO_ABORTIFHUNG, 100, &res) && res != 0) return (HICON)res;
    HICON icon;
    if ((icon = (HICON)GetClassLongPtr(hwnd, GCLP_HICONSM)) != NULL) return icon;
    if ((icon = (HICON)GetClassLongPtr(hwnd, GCLP_HICON)) != NULL) return icon;
    return LoadIcon(NULL, IDI_WINLOGO);
}

static bool AddToTray(int i) {
    NOTIFYICONDATAW nid;
    ZeroMemory(&nid, sizeof(nid));
    nid.cbSize = sizeof(nid);
    nid.hWnd = _hwndHook;
    nid.uID = (UINT)i;
    nid.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
    nid.uCallbackMessage = WM_TRAYCMD;
    nid.hIcon = GetWindowIcon(_items[i].hwnd);
    GetWindowTextW(_items[i].hwnd, nid.szTip, (int)(sizeof(nid.szTip) / sizeof(nid.szTip[0])));
    nid.uVersion = NOTIFYICON_VERSION;
    if (!Shell_NotifyIconW(NIM_ADD, &nid)) return false;
    if (!Shell_NotifyIconW(NIM_SETVERSION, &nid)) {
        Shell_NotifyIconW(NIM_DELETE, &nid);
        return false;
    }
    return true;
}

static bool RemoveFromTray(int i) {
    NOTIFYICONDATAW nid;
    ZeroMemory(&nid, sizeof(nid));
    nid.cbSize = sizeof(nid);
    nid.hWnd = _hwndHook;
    nid.uID = (UINT)i;
    return Shell_NotifyIconW(NIM_DELETE, &nid) != FALSE;
}

static bool IsShellClass(HWND hwnd) {
    WCHAR cls[64] = {};
    if (GetClassNameW(hwnd, cls, 63) == 0) return false;
    return wcscmp(cls, L"Shell_TrayWnd") == 0 ||
           wcscmp(cls, L"Shell_SecondaryTrayWnd") == 0 ||
           wcscmp(cls, L"Progman") == 0 ||
           wcscmp(cls, L"WorkerW") == 0;
}

static void GetProcessImageName(DWORD pid, WCHAR *out, DWORD outCount) {
    out[0] = 0;
    HANDLE h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid);
    if (h == NULL) return;
    DWORD size = outCount;
    QueryFullProcessImageNameW(h, 0, out, &size);
    CloseHandle(h);
}

static bool ContainsNoCase(const WCHAR *text, const WCHAR *needle) {
    if (text == NULL || needle == NULL || *needle == 0) return false;
    const size_t n = wcslen(needle);
    for (const WCHAR *p = text; *p; ++p) {
        if (_wcsnicmp(p, needle, n) == 0) return true;
    }
    return false;
}

static bool PidInList(const DWORD *pids, int count, DWORD pid) {
    for (int i = 0; i < count; ++i) if (pids[i] == pid) return true;
    return false;
}

static void GetDirectoryPart(const WCHAR *path, WCHAR *out, size_t outCount) {
    if (outCount == 0) return;
    wcsncpy_s(out, outCount, path ? path : L"", _TRUNCATE);
    WCHAR *slash = wcsrchr(out, L'\\');
    if (slash) *slash = 0;
}

static bool IsBroadRootDir(const WCHAR *dir) {
    if (dir == NULL || dir[0] == 0) return true;
    size_t len = wcslen(dir);
    while (len > 3 && dir[len - 1] == L'\\') --len;
    if (len <= 3) return true; // drive root
    const WCHAR *vars[] = { L"SystemRoot", L"ProgramFiles", L"ProgramFiles(x86)", L"ProgramData", L"LOCALAPPDATA" };
    for (size_t i = 0; i < sizeof(vars) / sizeof(vars[0]); ++i) {
        WCHAR env[MAX_PATH] = {};
        DWORD n = GetEnvironmentVariableW(vars[i], env, MAX_PATH);
        if (n > 0 && n < MAX_PATH) {
            size_t elen = wcslen(env);
            while (elen > 3 && env[elen - 1] == L'\\') env[--elen] = 0;
            if (elen == len && _wcsnicmp(dir, env, len) == 0) return true;
        }
    }
    return false;
}

// Steam's window lives in steamwebhelper.exe while its tray icon belongs to steam.exe.
// Treat processes as one app only when their images share an install subtree and a
// related executable stem; this avoids borrowing an unrelated launcher's tray icon.
static bool IsSameAppTree(const WCHAR *pathA, const WCHAR *pathB) {
    WCHAR a[MAX_PATH] = {}, b[MAX_PATH] = {};
    GetDirectoryPart(pathA, a, _countof(a));
    GetDirectoryPart(pathB, b, _countof(b));
    if (!a[0] || !b[0]) return false;
    if (_wcsicmp(a, b) == 0) return true;
    const size_t la = wcslen(a), lb = wcslen(b);
    const WCHAR *shorter = la < lb ? a : b;
    const WCHAR *longer = la < lb ? b : a;
    const size_t n = la < lb ? la : lb;
    if (IsBroadRootDir(shorter)) return false;
    return _wcsnicmp(shorter, longer, n) == 0 && longer[n] == L'\\';
}

static void GetExecutableStem(const WCHAR *path, WCHAR *out, size_t outCount) {
    if (outCount == 0) return;
    out[0] = 0;
    const WCHAR *base = wcsrchr(path ? path : L"", L'\\');
    base = base ? base + 1 : (path ? path : L"");
    const WCHAR *dot = wcsrchr(base, L'.');
    size_t n = dot ? (size_t)(dot - base) : wcslen(base);
    if (n >= outCount) n = outCount - 1;
    for (size_t i = 0; i < n; ++i) {
        WCHAR ch = base[i];
        if (ch >= L'A' && ch <= L'Z') ch = (WCHAR)(ch - L'A' + L'a');
        out[i] = ch;
    }
    out[n] = 0;
}

static bool RelatedExecutableStems(const WCHAR *pathA, const WCHAR *pathB) {
    WCHAR a[128] = {}, b[128] = {};
    GetExecutableStem(pathA, a, _countof(a));
    GetExecutableStem(pathB, b, _countof(b));
    if (!a[0] || !b[0]) return false;
    if (wcscmp(a, b) == 0) return true;
    const size_t la = wcslen(a), lb = wcslen(b);
    const WCHAR *shorter = la < lb ? a : b;
    const WCHAR *longer = la < lb ? b : a;
    const size_t n = la < lb ? la : lb;
    return n >= 4 && _wcsnicmp(shorter, longer, n) == 0;
}

static DWORD FindParentPidInSnapshot(HANDLE snapshot, DWORD pid) {
    PROCESSENTRY32W pe = {};
    pe.dwSize = sizeof(pe);
    if (Process32FirstW(snapshot, &pe)) {
        do {
            if (pe.th32ProcessID == pid) return pe.th32ParentProcessID;
        } while (Process32NextW(snapshot, &pe));
    }
    return 0;
}

static int BuildRelatedPids(DWORD rootPid, DWORD out[8]) {
    out[0] = rootPid;
    int count = 1;
    WCHAR rootPath[MAX_PATH] = {};
    GetProcessImageName(rootPid, rootPath, MAX_PATH);
    if (!rootPath[0]) return count;
    HANDLE snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
    if (snapshot == INVALID_HANDLE_VALUE) return count;

    DWORD current = rootPid;
    for (int depth = 0; depth < 3; ++depth) {
        DWORD parent = FindParentPidInSnapshot(snapshot, current);
        if (!parent || parent == 4 || PidInList(out, count, parent)) break;
        WCHAR parentPath[MAX_PATH] = {};
        GetProcessImageName(parent, parentPath, MAX_PATH);
        if (!parentPath[0] || !IsSameAppTree(rootPath, parentPath) ||
            !RelatedExecutableStems(rootPath, parentPath)) break;
        if (count < 8) out[count++] = parent;
        current = parent;
    }

    PROCESSENTRY32W pe = {};
    pe.dwSize = sizeof(pe);
    if (Process32FirstW(snapshot, &pe)) {
        do {
            if (count >= 8) break;
            if (PidInList(out, count, pe.th32ProcessID) || !PidInList(out, count, pe.th32ParentProcessID)) continue;
            WCHAR childPath[MAX_PATH] = {};
            GetProcessImageName(pe.th32ProcessID, childPath, MAX_PATH);
            if (childPath[0] && IsSameAppTree(rootPath, childPath) &&
                RelatedExecutableStems(rootPath, childPath)) out[count++] = pe.th32ProcessID;
        } while (Process32NextW(snapshot, &pe));
    }
    CloseHandle(snapshot);
    return count;
}

static bool ProbeNotifyIcon(HWND owner, UINT uid) {
    NOTIFYICONIDENTIFIER niid = {};
    niid.cbSize = sizeof(niid);
    niid.hWnd = owner;
    niid.uID = uid;
    RECT rc = {};
    HRESULT hr = Shell_NotifyIconGetRect(&niid, &rc);
    return SUCCEEDED(hr);   // S_OK = visible, S_FALSE = hidden overflow area
}

struct ScanWindow {
    HWND hwnd;
    DWORD pid;
    int bucket; // 0 = tray-like class, 1 = normal executable, 2 = helper executable
};

struct TrayScanCtx {
    DWORD pids[8];
    int pidCount;
    ScanWindow windows[160];
    int windowCount;
    ULONGLONG deadline;
};

static bool LooksLikeHelperStem(const WCHAR *stem) {
    static const WCHAR *const helpers[] = { L"helper", L"renderer", L"gpu", L"crash", L"service",
                                            L"webview", L"utility", L"broker", L"daemon" };
    for (size_t i = 0; i < sizeof(helpers) / sizeof(helpers[0]); ++i) {
        if (ContainsNoCase(stem, helpers[i])) return true;
    }
    return false;
}

static void AddScanWindow(HWND hwnd, TrayScanCtx *ctx) {
    if (hwnd == NULL || ctx->windowCount >= (int)(sizeof(ctx->windows) / sizeof(ctx->windows[0]))) return;
    if (IsShellClass(hwnd)) return;
    DWORD pid = 0;
    GetWindowThreadProcessId(hwnd, &pid);
    if (!PidInList(ctx->pids, ctx->pidCount, pid)) return;
    for (int i = 0; i < ctx->windowCount; ++i) if (ctx->windows[i].hwnd == hwnd) return;
    WCHAR cls[128] = {};
    GetClassNameW(hwnd, cls, _countof(cls));
    bool hint = ContainsNoCase(cls, L"tray") || ContainsNoCase(cls, L"notifyicon") ||
                ContainsNoCase(cls, L"systray") || ContainsNoCase(cls, L"iconmessage");
    int bucket = 1;
    if (hint) {
        bucket = 0;
    } else {
        WCHAR path[MAX_PATH] = {}, stem[128] = {};
        GetProcessImageName(pid, path, MAX_PATH);
        GetExecutableStem(path, stem, _countof(stem));
        if (LooksLikeHelperStem(stem)) bucket = 2;
    }
    ctx->windows[ctx->windowCount].hwnd = hwnd;
    ctx->windows[ctx->windowCount].pid = pid;
    ctx->windows[ctx->windowCount].bucket = bucket;
    ++ctx->windowCount;
}

static BOOL CALLBACK EnumWindowsForTrayScan(HWND hwnd, LPARAM lParam) {
    AddScanWindow(hwnd, (TrayScanCtx *)lParam);
    return TRUE;
}

static bool ProbeUidRange(TrayScanCtx *ctx, int maxBucket, UINT first, UINT last) {
    for (int bucket = 0; bucket <= maxBucket; ++bucket) {
        for (int i = 0; i < ctx->windowCount; ++i) {
            if (ctx->windows[i].bucket != bucket) continue;
            for (UINT uid = first; uid <= last; ++uid) {
                if (GetTickCount64() >= ctx->deadline) return false;
                if (ProbeNotifyIcon(ctx->windows[i].hwnd, uid)) return true;
            }
        }
    }
    return false;
}

// Registry data survives tray removal. Only a live shell result is evidence of an icon.
// The probe covers the app's related processes (for example Steam's steamwebhelper window
// and steam.exe tray icon), prioritizes tray-like classes, and avoids a short fixed 50 ms
// cut-off that missed multi-window applications.
static bool HasActiveNativeTrayIcon(HWND rootHwnd) {
    DWORD pid = 0;
    GetWindowThreadProcessId(rootHwnd, &pid);
    if (pid == 0) return false;
    TrayScanCtx ctx = {};
    ctx.pidCount = BuildRelatedPids(pid, ctx.pids);
    ctx.deadline = GetTickCount64() + 160;
    EnumWindows(EnumWindowsForTrayScan, (LPARAM)&ctx);
    HWND msg = NULL;
    while (GetTickCount64() < ctx.deadline && (msg = FindWindowExW(HWND_MESSAGE, msg, NULL, NULL)) != NULL) {
        AddScanWindow(msg, &ctx);
    }
    if (ctx.windowCount == 0) return false;

    // Narrow common IDs first: every real-app sample on Windows uses 0..8 or 1000..1009.
    if (ProbeUidRange(&ctx, 2, 0, 15) ||
        ProbeUidRange(&ctx, 2, 100, 109) ||
        ProbeUidRange(&ctx, 2, 1000, 1009)) return true;
    for (int i = 0; i < ctx.windowCount; ++i) {
        if (GetTickCount64() >= ctx.deadline) break;
        if (ProbeNotifyIcon(ctx.windows[i].hwnd, (UINT)((UINT_PTR)ctx.windows[i].hwnd & 0xFFFF))) return true;
    }
    // Wider IDs: skip helper processes, then widen only tray-like/normal owner windows.
    if (ProbeUidRange(&ctx, 1, 16, 64) ||
        ProbeUidRange(&ctx, 1, 110, 140) ||
        ProbeUidRange(&ctx, 1, 1010, 1024) ||
        ProbeUidRange(&ctx, 1, 256, 260)) return true;
    if (ProbeUidRange(&ctx, 0, 65, 99) ||
        ProbeUidRange(&ctx, 0, 141, 255) ||
        ProbeUidRange(&ctx, 0, 261, 300)) return true;
    return false;
}

static bool IsWindowSafeToMinimize(HWND hwnd) {
    if (hwnd == NULL || !IsWindow(hwnd) || !IsWindowVisible(hwnd)) return false;
    if (IsShellClass(hwnd)) return false;

    LONG_PTR exStyle = GetWindowLongPtrW(hwnd, GWL_EXSTYLE);
    LONG_PTR style = GetWindowLongPtrW(hwnd, GWL_STYLE);
    if (exStyle & WS_EX_MDICHILD) return false;
    if ((exStyle & WS_EX_TOOLWINDOW) && !(exStyle & WS_EX_APPWINDOW)) return false;
    if (style & WS_CHILD) hwnd = GetAncestor(hwnd, GA_ROOT);
    if (hwnd == NULL) return false;
    DWORD pid = 0;
    if (!GetWindowThreadProcessId(hwnd, &pid) || !pid || pid == GetCurrentProcessId()) return false;

    // Never hide a modal dialog that disabled its visible owner: the owner would look frozen.
    HWND owner = GetWindow(hwnd, GW_OWNER);
    if (owner != NULL && IsWindowVisible(owner) && !IsWindowEnabled(owner)) return false;

    return FindInTray(hwnd) == -1;
}

static bool StillOwned(const ManagedTrayItem &item, DWORD requestedPid = 0) {
    DWORD currentPid = 0;
    if (!item.hwnd || !GetWindowThreadProcessId(item.hwnd, &currentPid)) return false;
    return tray::SameTarget(item.pid, currentPid, requestedPid);
}

// One visible host icon per application process. Additional hidden windows of the
// same PID are shadow records and are restored together by that icon.
static bool HasOwnTrayIconForPid(DWORD pid, HWND exceptHwnd) {
    for (int k = 0; k < MAXTRAYITEMS; ++k) {
        if (_items[k].hwnd && _items[k].pid == pid && _items[k].hwnd != exceptHwnd &&
            !_items[k].suppressedDuplicateIcon) return true;
    }
    return false;
}

static void RemoveWindowFromTray(HWND hwnd) {
    int i = FindInTray(hwnd);
    if (i < 0) return;
    BOOL removeIcon = !_items[i].suppressedDuplicateIcon;
    DWORD pid = _items[i].pid;
    AcquireSRWLockExclusive(&g_itemsLock);
    ZeroMemory(&_items[i], sizeof(_items[i]));
    ReleaseSRWLockExclusive(&g_itemsLock);
    if (removeIcon) {
        RemoveFromTray(i);
        // If another window of the same app is still hidden under this icon, hand
        // the single icon over to it instead of leaving it without a tray entry.
        for (int j = 0; j < MAXTRAYITEMS; ++j) {
            if (!_items[j].hwnd || _items[j].pid != pid || !_items[j].suppressedDuplicateIcon) continue;
            if (IsWindowVisible(_items[j].hwnd)) continue;
            if (!HasActiveNativeTrayIcon(_items[j].hwnd) && AddToTray(j)) {
                _items[j].suppressedDuplicateIcon = FALSE;
            }
            break;
        }
    }
}

// Never discard the rescue record merely because a request was posted to another thread.
// The reconciliation timer retires it once visibility (or destruction) is observed.
static bool ShowManagedWindow(int i, DWORD requestedPid = 0) {
    const ManagedTrayItem snap = _items[i];
    if (!snap.hwnd) return false;
    if (!StillOwned(snap)) { RemoveWindowFromTray(snap.hwnd); return false; }
    if (requestedPid && requestedPid != snap.pid) return false;
    HWND hwnd = snap.hwnd;
    if (!snap.pendingHide && IsWindowVisible(hwnd)) { RemoveWindowFromTray(hwnd); return true; }
    const int cmd = snap.wasMaximized ? SW_SHOWMAXIMIZED : SW_SHOWNORMAL;
    BOOL queued = FALSE;
    if (snap.hasPlacement && !snap.pendingHide) {
        WINDOWPLACEMENT wp = snap.placement;
        wp.showCmd = cmd;
        wp.flags |= WPF_ASYNCWINDOWPLACEMENT;
        queued = SetWindowPlacement(hwnd, &wp);
    }
    if (!queued) queued = ShowWindowAsync(hwnd, cmd);
    if (queued) _items[i].pendingHide = FALSE;
    return queued != FALSE;
}

static bool RestoreAll() {
    bool ok = true;
    for (int i = 0; i < MAXTRAYITEMS; i++) {
        if (_items[i].hwnd && !ShowManagedWindow(i) && _items[i].hwnd) ok = false;
    }
    return ok;
}

static bool RestoreWindowFromTray(HWND hwnd, DWORD requestedPid = 0) {
    int i = FindInTray(hwnd);
    return i >= 0 && ShowManagedWindow(i, requestedPid);
}

static bool RestoreAppWindowsFromTray(int i) {
    if (i < 0 || i >= MAXTRAYITEMS || !_items[i].hwnd) return false;
    const DWORD pid = _items[i].pid;
    bool ok = ShowManagedWindow(i);
    for (int k = 0; k < MAXTRAYITEMS; ++k) {
        if (k != i && _items[k].hwnd && _items[k].pid == pid) {
            if (!ShowManagedWindow(k) && _items[k].hwnd) ok = false;
        }
    }
    return ok;
}

static void RefreshWindowInTray(HWND hwnd, bool explorerRestarted = false) {
    int i = FindInTray(hwnd);
    if (i < 0) return;
    if (StillOwned(_items[i]) && _items[i].pendingHide && IsWindowVisible(hwnd)) {
        if (explorerRestarted || GetTickCount64() - _items[i].hiddenTick >= 3000)
            ShowManagedWindow(i); // cancel a stalled hide with an ordered show request
        return;
    }
    _items[i].pendingHide = FALSE;
    if (!StillOwned(_items[i]) || IsWindowVisible(hwnd)) {
        RemoveWindowFromTray(hwnd);
        return;
    }
    WCHAR title[256] = {};
    // Foreign top-level windows use the system caption cache, not synchronous WM_GETTEXT.
    GetWindowTextW(hwnd, title, _countof(title));
    bool changed = wcscmp(_items[i].cachedTitle, title) != 0;
    if (changed) {
        AcquireSRWLockExclusive(&g_itemsLock);
        wcscpy_s(_items[i].cachedTitle, title);
        ReleaseSRWLockExclusive(&g_itemsLock);
    }
    if (_items[i].suppressedDuplicateIcon) {
        // Let the shell and tray owners settle after Explorer restarts before deciding.
        if (explorerRestarted) return;
        if (HasOwnTrayIconForPid(_items[i].pid, _items[i].hwnd)) return;
        if (HasRecoveryMenu()) return;
        // A shadowed window must never be promoted to a second icon while the
        // application's own tray icon, or another host icon for it, still exists.
        if (HasActiveNativeTrayIcon(_items[i].hwnd)) return;
        if (AddToTray(i)) _items[i].suppressedDuplicateIcon = FALSE;
        else ShowManagedWindow(i);
        return;
    }
    if (explorerRestarted) {
        if (!AddToTray(i)) ShowManagedWindow(i);
        return;
    }
    if (!changed) return;
    NOTIFYICONDATAW nid = {};
    nid.cbSize = sizeof(nid);
    nid.hWnd = _hwndHook;
    nid.uID = (UINT)i;
    nid.uFlags = NIF_TIP;
    wcsncpy_s(nid.szTip, title, _TRUNCATE);
    if (!Shell_NotifyIconW(NIM_MODIFY, &nid) && !AddToTray(i)) ShowManagedWindow(i);
}

static void ReconcileTray(bool restarted) {
    for (int i = 0; i < MAXTRAYITEMS; ++i) {
        if (_items[i].hwnd) RefreshWindowInTray(_items[i].hwnd, restarted);
    }
}

static void MinimizeWindowToTray(HWND hwnd) {
    if (!IsEnabled() || g_hookPaused || hwnd == NULL) return;
    if (GetWindowLongPtrW(hwnd, GWL_STYLE) & WS_CHILD) hwnd = GetAncestor(hwnd, GA_ROOT);
    if (!IsWindowSafeToMinimize(hwnd)) return;

    WINDOWPLACEMENT wp = {};
    wp.length = sizeof(wp);
    BOOL hasPlacement = GetWindowPlacement(hwnd, &wp);
    BOOL wasMaximized = IsZoomed(hwnd);
    DWORD pid = 0;
    GetWindowThreadProcessId(hwnd, &pid);
    bool canDedup = (InterlockedCompareExchange(_pFlags, 0, 0) & HOOK_FLAG_SMART_DEDUP) != 0;
    bool sameAppShadow = canDedup && HasOwnTrayIconForPid(pid, hwnd);
    bool recovery = canDedup && !sameAppShadow && HasRecoveryMenu();
    BOOL duplicate = sameAppShadow ||
        tray::AllowShadow(canDedup, recovery, recovery && HasActiveNativeTrayIcon(hwnd));
    WCHAR safeTitle[256] = {};
    GetWindowTextW(hwnd, safeTitle, _countof(safeTitle));
    DWORD currentPid = 0;
    GetWindowThreadProcessId(hwnd, &currentPid);
    if (!tray::SameTarget(pid, currentPid, 0) || !IsEnabled() || !IsWindowSafeToMinimize(hwnd)) return;

    AcquireSRWLockExclusive(&g_itemsLock);
    int i = FindFreeSlot();
    if (i == -1) { ReleaseSRWLockExclusive(&g_itemsLock); return; }
    _items[i].hwnd = hwnd;
    _items[i].pid = pid;
    _items[i].placement = wp;
    _items[i].hasPlacement = hasPlacement;
    _items[i].wasMaximized = wasMaximized;
    _items[i].suppressedDuplicateIcon = duplicate;
    _items[i].pendingHide = TRUE;
    _items[i].hiddenTick = GetTickCount64();
    wcscpy_s(_items[i].cachedTitle, safeTitle);
    ReleaseSRWLockExclusive(&g_itemsLock);

    // Establish a rescue route before hiding. Failure must leave the window visible.
    if (!duplicate && !AddToTray(i)) {
        RemoveWindowFromTray(hwnd);
        return;
    }
    if (!IsEnabled() || !StillOwned(_items[i]) || !ShowWindowAsync(hwnd, SW_HIDE)) {
        RemoveWindowFromTray(hwnd);
    }
}

static void CloseWindowFromTray(HWND hwnd) {
    int i = FindInTray(hwnd);
    if (i >= 0 && StillOwned(_items[i])) PostMessage(hwnd, WM_CLOSE, 0, 0);
}

static void ExecuteMenu() {
    HMENU hMenu = CreatePopupMenu();
    if (!hMenu) return;
    AppendMenuW(hMenu, MF_STRING, IDM_RESTORE, L"Restore Window");
    AppendMenuW(hMenu, MF_STRING, IDM_CLOSE, L"Close Window");
    AppendMenuW(hMenu, MF_SEPARATOR, 0, NULL);
    AppendMenuW(hMenu, MF_STRING, IDM_ABOUT, L"About AppGroup Tray");
    AppendMenuW(hMenu, MF_STRING, IDM_EXIT, L"Exit AppGroup Tray");

    POINT point;
    GetCursorPos(&point);
    SetForegroundWindow(_hwndHook);
    TrackPopupMenu(hMenu, TPM_LEFTBUTTON | TPM_RIGHTBUTTON | TPM_RIGHTALIGN | TPM_BOTTOMALIGN,
                   point.x, point.y, 0, _hwndHook, NULL);
    PostMessage(_hwndHook, WM_USER, 0, 0);
    DestroyMenu(hMenu);
}

BOOL CALLBACK AboutDlgProc(HWND hWnd, UINT Msg, WPARAM wParam, LPARAM lParam) {
    switch (Msg) {
        case WM_CLOSE:
            PostMessage(hWnd, WM_COMMAND, IDCANCEL, 0);
            break;
        case WM_COMMAND:
            switch (LOWORD(wParam)) {
                case IDOK:
                    EndDialog(hWnd, TRUE);
                    break;
                case IDCANCEL:
                    EndDialog(hWnd, FALSE);
                    break;
            }
            break;
        default:
            return FALSE;
    }
    return TRUE;
}

LRESULT CALLBACK HookWndProc(HWND hwnd, UINT msg, WPARAM wParam, LPARAM lParam) {
    switch (msg) {
        case WM_COMMAND:
            switch (LOWORD(wParam)) {
                case IDM_RESTORE:
                    RestoreAppWindowsFromTray(FindInTray(_hwndForMenu));
                    break;
                case IDM_CLOSE:
                    CloseWindowFromTray(_hwndForMenu);
                    break;
                case IDM_ABOUT:
                    DialogBox(_hInstance, MAKEINTRESOURCE(IDD_ABOUT), _hwndHook, (DLGPROC)AboutDlgProc);
                    break;
                case IDM_EXIT:
                    PostMessage(_hwndHook, WM_CLOSE, 0, 0);
                    break;
            }
            break;
        case WM_ADDTRAY:
            MinimizeWindowToTray((HWND)lParam);
            break;
        case WM_REMTRAY:
            return RestoreWindowFromTray((HWND)lParam, (DWORD)wParam);
        case WM_REFRTRAY:
            RefreshWindowInTray((HWND)lParam);
            break;
        case WM_RESTORE_ALL:
            return RestoreAll();
        case WM_CHANGE_PAUSE:
            if (!_hLib || g_closing) return FALSE;
            if (wParam && !g_hookPaused) {
                g_unregisterHook();
                g_hookPaused = true;
            } else if (!wParam && g_hookPaused && IsEnabled()) {
                g_hookPaused = !g_registerHook(_hLib);
            }
            return g_hookPaused == (wParam != 0);
        case WM_TIMER:
            if (wParam != RECONCILE_TIMER) break;
            ReconcileTray(false);
            if (!IsEnabled()) PostMessageW(hwnd, WM_CLOSE, 0, 0);
            return 0;
        case WM_CLOSE:
            if (!g_closing) {
                g_closing = true;
                if (_hLib && g_unregisterHook && !g_hookPaused) g_unregisterHook();
                g_hookPaused = true;
                UnregisterHotKey(hwnd, 0);
            }
            RestoreAll();
            for (int i = 0; i < MAXTRAYITEMS; ++i) {
                if (_items[i].hwnd) return 0; // retry until visibility is confirmed
            }
            DestroyWindow(hwnd);
            return 0;
        case WM_TRAYCMD: {
            UINT id = (UINT)wParam;
            if (id >= MAXTRAYITEMS || _items[id].hwnd == NULL) break;
            switch ((UINT)lParam) {
                case NIN_SELECT:
                case NIN_KEYSELECT:
                    RestoreAppWindowsFromTray((int)id);
                    break;
                case WM_CONTEXTMENU:
                    _hwndForMenu = _items[id].hwnd;
                    ExecuteMenu();
                    break;
                case WM_MOUSEMOVE:
                    RefreshWindowInTray(_items[id].hwnd);
                    break;
            }
            break;
        }
        case WM_HOTKEY: {
            HWND fgWnd = GetForegroundWindow();
            if (!fgWnd) break;
            LONG style = GetWindowLongW(fgWnd, GWL_STYLE);
            if (!(style & WS_MINIMIZEBOX)) break;
            MinimizeWindowToTray(fgWnd);
            break;
        }
        case WM_DESTROY:
            KillTimer(hwnd, RECONCILE_TIMER);
            RestoreAll();
            if (_hLib) {
                if (g_unregisterHook && !g_hookPaused) g_unregisterHook();
                FreeLibrary(_hLib);
                _hLib = NULL;
            }
            if (_pFlags) { UnmapViewOfFile(_pFlags); _pFlags = NULL; }
            if (_hShm) { CloseHandle(_hShm); _hShm = NULL; }
            if (g_controller) { CloseHandle(g_controller); g_controller = NULL; }
            PostQuitMessage(0);
            break;
        default:
            if (WM_TASKBAR_CREATED && msg == WM_TASKBAR_CREATED) ReconcileTray(true);
            break;
    }
    return DefWindowProc(hwnd, msg, wParam, lParam);
}

static void AppendUtf8(std::string &out, const WCHAR *w) {
    if (w == NULL || *w == 0) return;
    int len = WideCharToMultiByte(CP_UTF8, 0, w, -1, NULL, 0, NULL, NULL);
    if (len <= 1) return;
    size_t old = out.size();
    out.resize(old + (size_t)len);
    WideCharToMultiByte(CP_UTF8, 0, w, -1, &out[old], len, NULL, NULL);
    out.pop_back();
}

static bool DispatchToOwner(UINT msg, WPARAM wp, LPARAM lp) {
    DWORD_PTR result = 0;
    return SendMessageTimeoutW(_hwndHook, msg, wp, lp,
        SMTO_ABORTIFHUNG | SMTO_BLOCK | SMTO_ERRORONEXIT, 250, &result) && result;
}

static std::string HandlePipeCommand(const char *raw, bool &exitAfter) {
    exitAfter = false;
    std::string cmd(raw ? raw : "");
    size_t first = cmd.find_first_not_of(" \t\r\n");
    size_t last = cmd.find_last_not_of(" \t\r\n");
    if (first == std::string::npos) return "ERR empty\n";
    cmd = cmd.substr(first, last - first + 1);

    std::string upper = cmd;
    for (auto &ch : upper) if (ch >= 'a' && ch <= 'z') ch = (char)(ch - 'a' + 'A');

    if (upper == "PING") return "OK PONG\n";
    if (upper == "PAUSE_HOOK" || upper == "RESUME_HOOK") {
        bool pause = upper == "PAUSE_HOOK";
        if (!DispatchToOwner(WM_CHANGE_PAUSE, pause, 0)) return "ERR hook\n";
        return pause ? "OK PAUSED\n" : "OK RESUMED\n";
    }
    if (upper == "EXIT") {
        exitAfter = true;
        return "OK EXIT\n";
    }
    if (upper == "LIST") {
        std::string out = "OK\n";
        AcquireSRWLockShared(&g_itemsLock);
        for (int i = 0; i < MAXTRAYITEMS; i++) {
            HWND hwnd = _items[i].hwnd;
            if (hwnd == NULL) continue;
            WCHAR title[256] = {};
            wcscpy_s(title, _items[i].cachedTitle);
            for (WCHAR *p = title; *p; ++p) {
                if (*p < L' ' || *p == L'|') *p = L' ';
            }
            char prefix[64] = {};
            sprintf_s(prefix, "0x%llX|%lu|", (unsigned long long)(UINT_PTR)hwnd, (unsigned long)_items[i].pid);
            out += prefix;
            AppendUtf8(out, title);
            out += "\n";
        }
        ReleaseSRWLockShared(&g_itemsLock);
        return out;
    }
    if (upper == "RESTORE_ALL") {
        // AppGroup already fans out once. Do not synchronously rebroadcast from each server.
        return DispatchToOwner(WM_RESTORE_ALL, 0, 0) ? "OK QUEUED\n" : "ERR restore\n";
    }
    if (upper.rfind("RESTORE ", 0) == 0) {
        const char *arg = cmd.c_str() + 8;
        char *end = NULL;
        errno = 0;
        unsigned long long value = strtoull(arg, &end, 0);
        if (!value || errno || value > UINTPTR_MAX || *arg == '-') return "ERR handle\n";
        DWORD pid = 0;
        if (*end == ' ') {
            pid = strtoul(end + 1, &end, 10);
            if (!pid || errno) return "ERR pid\n";
        }
        if (*end) return "ERR syntax\n";
        return DispatchToOwner(WM_REMTRAY, pid, (LPARAM)(UINT_PTR)value)
            ? "OK QUEUED\n" : "ERR not-found-or-busy\n";
    }
    return "ERR unknown\n";
}

// Complete overlapped I/O before reusing the stack buffer or event. Only the idle
// accept waits indefinitely. An unresponsive client cannot own the instance forever.
static bool CompletePipeIO(HANDLE pipe, OVERLAPPED &op, DWORD timeoutMs, DWORD &bytes) {
    if (GetLastError() != ERROR_IO_PENDING) return false;
    if (WaitForSingleObject(op.hEvent, timeoutMs) != WAIT_OBJECT_0) {
        CancelIoEx(pipe, &op);
        GetOverlappedResult(pipe, &op, &bytes, TRUE);
        return false;
    }
    return GetOverlappedResult(pipe, &op, &bytes, FALSE) != FALSE;
}

static bool ServeClient(HANDLE pipe, HANDLE event) {
    ULONG clientSession = 0;
    if (!GetNamedPipeClientSessionId(pipe, &clientSession) || clientSession != g_session) return false;
    OVERLAPPED op = {};
    op.hEvent = event;
    ResetEvent(event);
    char request[512] = {};
    DWORD read = 0;
    if (!ReadFile(pipe, request, sizeof(request) - 1, &read, &op)
        && !CompletePipeIO(pipe, op, 500, read)) return false;
    if (!read || memchr(request, 0, read)) return false;

    bool exitAfter = false;
    std::string response = HandlePipeCommand(request, exitAfter);
    DWORD written = 0;
    op = {};
    op.hEvent = event;
    ResetEvent(event);
    if (WriteFile(pipe, response.data(), (DWORD)response.size(), &written, &op) ||
        CompletePipeIO(pipe, op, 500, written)) {
        // Do not flush synchronously. Keep the reply available until the client
        // closes its handle or the grace period expires.
        ULONGLONG start = GetTickCount64();
        DWORD available = 0;
        while (GetTickCount64() - start < 500 &&
               PeekNamedPipe(pipe, NULL, 0, NULL, &available, NULL) && !available) Sleep(1);
    }
    return exitAfter;
}

static DWORD WINAPI PipeServerThread(LPVOID param) {
    HANDLE pipe = (HANDLE)param;
    HANDLE event = CreateEventW(NULL, TRUE, FALSE, NULL);
    while (event) {
        OVERLAPPED op = {};
        op.hEvent = event;
        ResetEvent(event);
        DWORD bytes = 0;
        bool connected = ConnectNamedPipe(pipe, &op) || GetLastError() == ERROR_PIPE_CONNECTED ||
                         CompletePipeIO(pipe, op, INFINITE, bytes);
        bool exitAfter = connected && ServeClient(pipe, event);
        DisconnectNamedPipe(pipe);
        if (exitAfter) break;
        if (!connected) Sleep(10);
    }
    if (event) CloseHandle(event);
    CloseHandle(pipe);
    PostMessageW(_hwndHook, WM_CLOSE, 0, 0);
    return 0;
}

static bool StartPipeServer() {
    SECURITY_ATTRIBUTES sa = {};
    PSECURITY_DESCRIPTOR pSD = NULL;
    if (!BuildSameUserCrossIlSecurity(sa, pSD, true)) return false;
    // 256 records of up to 255 UTF-16 units each plus ASCII prefix fit in one message.
    HANDLE pipe = CreateNamedPipeW(g_pipeName, PIPE_ACCESS_DUPLEX | FILE_FLAG_FIRST_PIPE_INSTANCE | FILE_FLAG_OVERLAPPED,
        PIPE_TYPE_MESSAGE | PIPE_READMODE_MESSAGE | PIPE_WAIT | PIPE_REJECT_REMOTE_CLIENTS,
        1, 262144, 512, 0, &sa);
    LocalFree(pSD);
    if (pipe == INVALID_HANDLE_VALUE) return false;
    HANDLE thread = CreateThread(NULL, 0, PipeServerThread, pipe, 0, NULL);
    if (!thread) { CloseHandle(pipe); return false; }
    CloseHandle(thread);
    return true;
}

static void SendRestoreAllFromCommandLine() {
    const WCHAR *classes[] = {
        APPGROUP_TRAY_CLASS_MED64, APPGROUP_TRAY_CLASS_HI64,
        APPGROUP_TRAY_CLASS_MED32, APPGROUP_TRAY_CLASS_HI32
    };
    for (int i = 0; i < 4; i++) {
        HWND h = FindWindowW(classes[i], classes[i]);
        if (h != NULL) {
            DWORD_PTR result = 0;
            SendMessageTimeoutW(h, WM_RESTORE_ALL, 0, 0, SMTO_ABORTIFHUNG, 5000, &result);
            SendMessageTimeoutW(h, WM_CLOSE, 0, 0, SMTO_ABORTIFHUNG, 5000, &result);
        }
    }
}

int WINAPI WinMain(_In_ HINSTANCE hInstance, _In_opt_ HINSTANCE /*hPrevInstance*/, _In_ LPSTR /*szCmdLine*/, _In_ int /*iCmdShow*/) {
    _hInstance = hInstance;

    int argc = 0;
    LPWSTR *argv = CommandLineToArgvW(GetCommandLineW(), &argc);
    if (!argv) return 1;
    bool shouldExit = false;
    bool useHook = true;
    bool restoreAllAndExit = false;
    for (int a = 0; a < argc; ++a) {
        if (!wcscmp(argv[a], L"--exit")) shouldExit = true;
        if (!wcscmp(argv[a], L"--no-hook")) useHook = false;
        if (!wcscmp(argv[a], L"--restore-all-and-exit")) restoreAllAndExit = true;
    }

    LocalFree(argv);
    if (restoreAllAndExit) {
        SendRestoreAllFromCommandLine();
        return 0;
    }

#ifdef _WIN64
    wcscpy_s(_hostClass, IsProcessElevated() ? APPGROUP_TRAY_CLASS_HI64 : APPGROUP_TRAY_CLASS_MED64);
#else
    wcscpy_s(_hostClass, IsProcessElevated() ? APPGROUP_TRAY_CLASS_HI32 : APPGROUP_TRAY_CLASS_MED32);
#endif

    _hwndHook = FindWindowW(_hostClass, _hostClass);
    if (shouldExit) {
        if (_hwndHook) PostMessageW(_hwndHook, WM_CLOSE, 0, 0);
        return 0; // --exit must never start a new instance
    }
    if (_hwndHook) return 0;
    WCHAR mutexName[128] = {};
    swprintf_s(mutexName, L"Local\\%ls_Singleton", _hostClass);
    HANDLE singleton = CreateMutexW(NULL, FALSE, mutexName);
    if (!singleton || GetLastError() == ERROR_ALREADY_EXISTS) return 0;

    CreateSharedFlags();
    if (!_pFlags) return 1;
    // A scheduled elevated helper can precede the main app. Wait without installing hooks.
    if (IsProcessElevated()) {
        for (int tries = 0; tries < 120 && !IsEnabled(); ++tries) Sleep(250);
    }
    if (!IsEnabled()) return 0;
    // Restore on controller exit, including an abrupt process termination. The PID
    // is separate from the 96-byte cache. Holding a process handle prevents PID reuse.
    DWORD ownerPid = (DWORD)InterlockedCompareExchange(_pFlags + 24, 0, 0);
    DWORD ownerSession = 0;
    if (!ownerPid || !ProcessIdToSessionId(ownerPid, &ownerSession) ||
        !ProcessIdToSessionId(GetCurrentProcessId(), &g_session) || ownerSession != g_session) return 1;
    g_controller = OpenProcess(SYNCHRONIZE, FALSE, ownerPid);
    if (!g_controller || !IsEnabled()) return 1;

    if (useHook) {
#ifdef _WIN64
        const WCHAR *hookName = L"RBHook64.dll";
#else
        const WCHAR *hookName = L"RBHook32.dll";
#endif
        WCHAR exePath[MAX_PATH] = {};
        WCHAR hookPath[MAX_PATH] = {};
        DWORD exeLen = GetModuleFileNameW(NULL, exePath, MAX_PATH);
        if (!exeLen || exeLen >= MAX_PATH) return 1;
        WCHAR *slash = wcsrchr(exePath, L'\\');
        if (!slash) return 1;
        *(slash + 1) = 0;
        if (_snwprintf_s(hookPath, _TRUNCATE, L"%ls%ls", exePath, hookName) < 0) return 1;
        _hLib = LoadLibraryW(hookPath);
        if (!_hLib) {
            if (_snwprintf_s(hookPath, _TRUNCATE, L"%lsRBHook.dll", exePath) < 0) return 1;   // local dev output name
            _hLib = LoadLibraryW(hookPath);
        }
        if (!_hLib) return 1;
        g_registerHook = (BOOL (__cdecl *)(HMODULE))GetProcAddress(_hLib, "RegisterHook");
        g_unregisterHook = (void (__cdecl *)())GetProcAddress(_hLib, "UnRegisterHook");
        if (!g_registerHook || !g_unregisterHook || !g_registerHook(_hLib)) return 1;
    }

    WNDCLASSW wc = {};
    wc.lpfnWndProc = HookWndProc;
    wc.hInstance = hInstance;
    wc.lpszClassName = _hostClass;
    if (!RegisterClassW(&wc)) return 1;
    if (!(_hwndHook = CreateWindowW(_hostClass, _hostClass, WS_OVERLAPPED, 0, 0, 0, 0,
                                    (HWND)NULL, (HMENU)NULL, (HINSTANCE)hInstance, (LPVOID)NULL))) return 1;

    ZeroMemory(_items, sizeof(_items));
    WM_TASKBAR_CREATED = RegisterWindowMessageW(L"TaskbarCreated");
    if (IsProcessElevated()) {
        // Cross-integrity recovery is handled by the local user/session-scoped pipe.
        // Only allow Explorer's registered restart notification through UIPI.
        if (WM_TASKBAR_CREATED) ChangeWindowMessageFilterEx(_hwndHook, WM_TASKBAR_CREATED, MSGFLT_ALLOW, NULL);
    }
    BOOL registeredHotKey = RegisterHotKey(_hwndHook, 0, MOD_ALT | MOD_CONTROL, VK_DOWN);

    DWORD session = 0;
    if (!ProcessIdToSessionId(GetCurrentProcessId(), &session)) return 1;
    // Split pipe names by BOTH bitness AND integrity level (fixes MED64 vs HI64 collision).
#ifdef _WIN64
    swprintf_s(g_pipeName, IsProcessElevated()
        ? L"\\\\.\\pipe\\AppGroupTrayIPC_%lu_H64"
        : L"\\\\.\\pipe\\AppGroupTrayIPC_%lu_M64", session);
#else
    swprintf_s(g_pipeName, IsProcessElevated()
        ? L"\\\\.\\pipe\\AppGroupTrayIPC_%lu_H32"
        : L"\\\\.\\pipe\\AppGroupTrayIPC_%lu_M32", session);
#endif
    g_session = session;
    if (!SetTimer(_hwndHook, RECONCILE_TIMER, 1000, NULL) || !StartPipeServer()) {
        DestroyWindow(_hwndHook);
        return 1;
    }

    MSG msg = {};
    while (GetMessage(&msg, nullptr, 0, 0) > 0) {
        TranslateMessage(&msg);
        DispatchMessage(&msg);
    }
    if (registeredHotKey) UnregisterHotKey(_hwndHook, 0);
    CloseHandle(singleton);
    return (int)msg.wParam;
}
