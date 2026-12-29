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

#pragma once

#define NAME L"RBTrayHook"   // legacy upstream class name; fusion builds use AppGroupTrayHook_* below

#define APPGROUP_TRAY_CLASS_MED64  L"AppGroupTrayHook_Med64"
#define APPGROUP_TRAY_CLASS_MED32  L"AppGroupTrayHook_Med32"
#define APPGROUP_TRAY_CLASS_HI64   L"AppGroupTrayHook_Hi64"
#define APPGROUP_TRAY_CLASS_HI32   L"AppGroupTrayHook_Hi32"

#define HOOK_SHM_PREFIX            L"Local\\AppGroupTrayHookFlags2_S"
#define HOOK_FLAG_ENABLED          0x0001
#define HOOK_FLAG_MIN_BTN          0x0002
#define HOOK_FLAG_MAX_BTN          0x0004
#define HOOK_FLAG_CLOSE_BTN        0x0008
#define HOOK_FLAG_SHIFT_CAPTION    0x0010
#define HOOK_FLAG_SMART_DEDUP      0x0020
#define HOOK_FLAG_SHIFT_TOP_CLIENT 0x0040
#define HOOK_FLAG_COMPAT_LIST      0x0080
#define HOOK_FLAG_UIA_CAPTION      0x0100
#define HOOK_FLAG_DEFAULT_ALL      (HOOK_FLAG_ENABLED | HOOK_FLAG_MIN_BTN | HOOK_FLAG_MAX_BTN | HOOK_FLAG_CLOSE_BTN | HOOK_FLAG_SHIFT_CAPTION | HOOK_FLAG_SMART_DEDUP | HOOK_FLAG_SHIFT_TOP_CLIENT | HOOK_FLAG_COMPAT_LIST | HOOK_FLAG_UIA_CAPTION)

#define WM_ADDTRAY    0x0401
#define WM_REMTRAY    0x0402
#define WM_REFRTRAY   0x0403
#define WM_TRAYCMD    0x0404
#define WM_RESTORE_ALL 0x0405
#define IDM_RESTORE   0x1001
#define IDM_CLOSE     0x1002
#define IDM_EXIT      0x1003
#define IDM_ABOUT     0x1004

#ifdef RBHOOK_EXPORTS
#define DLLIMPORT __declspec(dllexport)

extern "C" BOOL DLLIMPORT RegisterHook(HMODULE);
extern "C" void DLLIMPORT UnRegisterHook();
#endif
