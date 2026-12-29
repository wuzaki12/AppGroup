// GPL-2.0-or-later. Exercises the production policy without loading a Windows DLL.
#include "../../upstream/rbtray/TrayPolicy.h"
#include <assert.h>
#include <stdio.h>
#include <string.h>

int main() {
    unsigned char data[96] = {};
    auto put32 = [&](size_t offset, int32_t value) { memcpy(data + offset, &value, 4); };
    auto put64 = [&](size_t offset, uint64_t value) { memcpy(data + offset, &value, 8); };
    // Mirror the managed writer offsets, including a negative monitor origin.
    put32(0, 0x1ff); put32(4, 2); put64(8, 1234); put64(16, 9000);
    put32(24, 2); put32(28, 4);
    put32(32, -50); put32(36, -12); put32(40, -10); put32(44, 16);
    put32(48, -10); put32(52, -12); put32(56, 20); put32(60, 16);
    tray::CaptionCache snap = {};
    memcpy(&snap, data, sizeof(data));
    assert(tray::ValidHit(snap, 4, 1234, 9000, -50, -12));
    assert(tray::ValidHit(snap, 4, 1234, 12000, 19, 15));
    assert(!tray::ValidHit(snap, 4, 1234, 12001, 19, 15));
    assert(!tray::ValidHit(snap, 4, 1234, 8999, 19, 15));
    assert(!tray::ValidHit(snap, 4, 2345, 9001, 19, 15));
    assert(!tray::ValidHit(snap, 4, 1234, 9001, 20, 15));
    assert(!tray::ValidHit(snap, 4, 1234, 9001, 19, 16));
    assert(!tray::ValidHit(snap, 6, 1234, 9001, 19, 15));
    snap.sequence = 5;
    assert(!tray::ValidHit(snap, 5, 1234, 9001, 19, 15));
    snap.sequence = 0;
    assert(!tray::ValidHit(snap, 0, 1234, 9001, 19, 15));
    snap.sequence = 4;
    snap.version = 1;
    assert(!tray::ValidHit(snap, 4, 1234, 9001, 19, 15));
    snap.version = 2;
    for (int count = -1; count <= 5; ++count) {
        snap.count = count;
        assert(tray::ValidHit(snap, 4, 1234, 9001, 19, 15) == (count >= 2 && count <= 4));
    }
    puts("PASS 96-byte caption data, offsets, signed bounds, version, clock, sequence, count, HWND");
    for (unsigned int mask = 0; mask < 8; ++mask)
        assert(tray::AllowShadow(mask & 1, mask & 2, mask & 4) == (mask == 7));
    puts("PASS shadow policy 8 combinations");
    assert(tray::SameTarget(42, 42, 0));
    assert(tray::SameTarget(42, 42, 42));
    assert(!tray::SameTarget(42, 42, 57));
    assert(!tray::SameTarget(42, 57, 42));
    assert(!tray::SameTarget(0, 0, 0));
    puts("PASS recovery identity 5 combinations");
}
