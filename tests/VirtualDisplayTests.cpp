// No display or driver changes. Exercise the actual layout planner with
// synthetic CCD records and replace the call that would change the desktop.
#include <windows.h>
#include <cassert>
#include <cstdio>

static int validations, applications;
static bool reject;
static LONG SetLayout(UINT32 paths, DISPLAYCONFIG_PATH_INFO*, UINT32 modes, DISPLAYCONFIG_MODE_INFO*, UINT32 flags) {
    assert(paths && modes && (flags & SDC_USE_SUPPLIED_DISPLAY_CONFIG) && !(flags & SDC_SAVE_TO_DATABASE));
    if (flags & SDC_VALIDATE) {
        ++validations;
        return reject ? ERROR_BAD_CONFIGURATION : ERROR_SUCCESS;
    }
    assert(flags & SDC_APPLY);
    ++applications;
    return ERROR_SUCCESS;
}
#define SetDisplayConfig SetLayout
#include "../Companion/VirtualDisplay.cpp"

static Path Screen(UINT32 id, bool active = true) {
    Path p{};
    p.sourceInfo.id = p.targetInfo.id = id;
    p.sourceInfo.modeInfoIdx = active ? id : DISPLAYCONFIG_PATH_MODE_IDX_INVALID;
    p.targetInfo.targetAvailable = TRUE;
    p.flags = active ? DISPLAYCONFIG_PATH_ACTIVE : 0;
    return p;
}

static Mode Resolution(UINT32 id, LONG x, LONG y) {
    Mode m{};
    m.id = id;
    m.infoType = DISPLAYCONFIG_MODE_INFO_TYPE_SOURCE;
    m.sourceMode = {1920, 1080, DISPLAYCONFIG_PIXELFORMAT_32BPP, {x,y}};
    return m;
}

int main() {
    Layout headless;
    assert(!headless.Promote(0) && headless.Apply() == ERROR_INVALID_DATA);
    headless.paths.push_back(Screen(0, false));
    assert(headless.Promote(0) && headless.paths.front().flags == DISPLAYCONFIG_PATH_ACTIVE);
    auto* primary = headless.Source(headless.paths.front());
    assert(primary && primary->width == 1920 && primary->height == 1080 && primary->position.x == 0);
    puts("PASS Inactive virtual target with no other active displays");
    const Layout before{{Screen(0), Screen(1)}, {Resolution(0, 0, 0), Resolution(1, -1920, -180)}};
    auto next = before;
    assert(next.Promote(1) && next.paths.front().sourceInfo.id == 1 && next.paths.size() == 2);
    assert(next.modes[1].sourceMode.position.x == 0 && next.modes[1].sourceMode.position.y == 0);
    assert(next.modes[0].sourceMode.position.x == 1920 && next.modes[0].sourceMode.position.y == 180);
    assert(!SameLayout(before, next) && SameLayout(next, next));
    puts("PASS Virtual primary preserves the physical monitor and relative offsets");
    auto changed = next;
    changed.modes[0].sourceMode.width = 3840;
    assert(!SameLayout(next, changed));
    changed = next;
    ++changed.paths.front().targetInfo.id;
    assert(!SameLayout(next, changed));
    changed.paths.pop_back();
    assert(!SameLayout(next, changed));
    puts("PASS Skip stale restores after resolution, target or monitor changes");
    next = before;
    next.paths.push_back(Screen(2, false));
    assert(next.Promote(2) && next.paths.size() == 3 && next.modes.size() == 3);
    assert(next.modes[2].sourceMode.position.x == 0 && next.modes[1].sourceMode.position.x == 1920);
    assert(next.modes[0].sourceMode.position.x == 3840 && next.modes[2].sourceMode.position.y == 0);
    puts("PASS Attach a dormant virtual screen to the left of two other screens");
    reject = true;
    assert(next.Apply() == ERROR_BAD_CONFIGURATION && validations == 1 && !applications);
    reject = false;
    assert(!next.Apply() && validations == 2 && applications == 1);
    puts("PASS Validate before applying, never persist the temporary layout");
}
