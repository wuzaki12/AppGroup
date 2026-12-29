// AppGroup Fusion contributors. GPL-2.0-or-later. No desktop or Win32 dependencies.
#pragma once
#include <stddef.h>
#include <stdint.h>

namespace tray {
struct Bounds {
    int32_t left, top, right, bottom;
};

struct CaptionCache {
    int32_t flags;
    int32_t version;
    uint64_t hwnd;
    uint64_t stampTick;
    int32_t count;
    uint32_t sequence;
    Bounds rects[4];
};
static_assert(sizeof(CaptionCache) == 96 && offsetof(CaptionCache, version) == 4 &&
              offsetof(CaptionCache, hwnd) == 8 && offsetof(CaptionCache, stampTick) == 16 &&
              offsetof(CaptionCache, count) == 24 && offsetof(CaptionCache, sequence) == 28 &&
              offsetof(CaptionCache, rects) == 32, "CaptionCache layout differs from AppGroup");

inline bool ValidHit(const CaptionCache &c, uint32_t after, uint64_t hwnd, uint64_t now,
                     int32_t x, int32_t y) {
    if (c.version != 2 || !c.sequence || (c.sequence & 1) || after != c.sequence) return false;
    if (!hwnd || c.hwnd != hwnd || c.count < 1 || c.count > 4) return false;
    if (!c.stampTick || now < c.stampTick || now - c.stampTick > 3000) return false;
    for (int i = 0; i < c.count; ++i) {
        const Bounds &r = c.rects[i];
        if (x >= r.left && x < r.right && y >= r.top && y < r.bottom) return true;
    }
    return false;
}

// Never use registry history or turn an unrescuable window into a shadow.
inline bool AllowShadow(bool enabled, bool recoveryAvailable, bool activeNativeIcon) {
    return enabled && recoveryAvailable && activeNativeIcon;
}

inline bool SameTarget(uint32_t recordedPid, uint32_t currentPid, uint32_t requestedPid) {
    return recordedPid && currentPid == recordedPid && (!requestedPid || requestedPid == recordedPid);
}
}
