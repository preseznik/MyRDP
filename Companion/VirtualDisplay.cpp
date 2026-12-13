#include <windows.h>
#include <setupapi.h>
#include <newdev.h>
#include <cfgmgr32.h>
#include <devguid.h>
#include <algorithm>
#include <memory>
#include <vector>

// The driver is machine-wide. Register/remove just our device, never another
// application's adapter, and leave the signed package in the Windows store.
static constexpr wchar_t Instance[] = L"ROOT\\MYRDPVDD\\0000";
static constexpr wchar_t Hardware[] = L"Root\\MttVDD\0"; // MULTI_SZ
enum DriverState { Missing, Owned, Existing, QueryFailed };

struct Devices {
    HDEVINFO set;
    ~Devices() { if (set != INVALID_HANDLE_VALUE) SetupDiDestroyDeviceInfoList(set); }
};

static DriverState Identify(DEVINST node) {
    wchar_t id[MAX_DEVICE_ID_LEN]{};
    if (CM_Get_Device_IDW(node, id, MAX_DEVICE_ID_LEN, 0) != CR_SUCCESS) return Missing;
    wchar_t ids[512]{};
    ULONG bytes = sizeof(ids);
    if (CM_Get_DevNode_Registry_PropertyW(node, CM_DRP_HARDWAREID, nullptr, ids, &bytes, 0) != CR_SUCCESS ||
        (_wcsicmp(ids, Hardware) && _wcsicmp(ids, L"MttVDD"))) return Missing;
    return !_wcsicmp(id, Instance) ? Owned : Existing;
}

extern "C" __declspec(dllexport) int VirtualDriverState() {
    Devices devices{SetupDiGetClassDevsW(&GUID_DEVCLASS_DISPLAY, nullptr, nullptr, DIGCF_PRESENT)};
    if (devices.set == INVALID_HANDLE_VALUE) return QueryFailed;
    DriverState state = Missing;
    SP_DEVINFO_DATA info{};
    info.cbSize = sizeof(info);
    for (DWORD i = 0; SetupDiEnumDeviceInfo(devices.set, i, &info); ++i) {
        auto match = Identify(info.DevInst);
        if (match == Owned) return Owned;
        if (match == Existing) state = Existing;
    }
    return GetLastError() == ERROR_NO_MORE_ITEMS ? state : QueryFailed;
}

// Invoked only by the separately confirmed administrator setup process.
extern "C" __declspec(dllexport) DWORD ConfigureVirtualDriver(const wchar_t* inf) {
    Devices devices{SetupDiCreateDeviceInfoList(&GUID_DEVCLASS_DISPLAY, nullptr)};
    if (devices.set == INVALID_HANDLE_VALUE) return GetLastError();
    SP_DEVINFO_DATA info{};
    info.cbSize = sizeof(info);
    BOOL reboot = FALSE;
    if (!inf) {
        if (!SetupDiOpenDeviceInfoW(devices.set, Instance, nullptr, 0, &info)) return GetLastError();
        if (Identify(info.DevInst) != Owned) return ERROR_INVALID_DATA;
        if (!DiUninstallDevice(nullptr, devices.set, &info, 0, &reboot)) return GetLastError();
    } else {
        if (VirtualDriverState() != Missing) return ERROR_ALREADY_EXISTS;
        if (!SetupCopyOEMInfW(inf, nullptr, SPOST_PATH, 0, nullptr, 0, nullptr, nullptr)) return GetLastError();
        if (!SetupDiCreateDeviceInfoW(devices.set, Instance, &GUID_DEVCLASS_DISPLAY,
                L"MyRDP Virtual Display", nullptr, 0, &info) ||
            !SetupDiSetDeviceRegistryPropertyW(devices.set, &info, SPDRP_HARDWAREID,
                reinterpret_cast<const BYTE*>(Hardware), sizeof(Hardware)) ||
            !SetupDiCallClassInstaller(DIF_REGISTERDEVICE, devices.set, &info)) return GetLastError();
        if (!DiInstallDevice(nullptr, devices.set, &info, nullptr, 0, &reboot)) {
            DWORD error = GetLastError();
            DiUninstallDevice(nullptr, devices.set, &info, 0, &reboot);
            return error;
        }
    }
    return reboot ? ERROR_SUCCESS_REBOOT_REQUIRED : ERROR_SUCCESS;
}

// Resolve real PnP IDs, not monitor names, EDID text or a guessed DISPLAY number.
static bool Matches(const wchar_t* path, int expected, bool monitor) {
    Devices devices{SetupDiCreateDeviceInfoList(nullptr, nullptr)};
    SP_DEVICE_INTERFACE_DATA iface{};
    iface.cbSize = sizeof(iface);
    if (devices.set == INVALID_HANDLE_VALUE ||
        !SetupDiOpenDeviceInterfaceW(devices.set, path, 0, &iface)) return false;
    SP_DEVINFO_DATA info{};
    info.cbSize = sizeof(info);
    DWORD required;
    SetupDiGetDeviceInterfaceDetailW(devices.set, &iface, nullptr, 0, &required, &info);
    if (GetLastError() != ERROR_INSUFFICIENT_BUFFER) return false;
    DEVINST node = info.DevInst;
    if (monitor && CM_Get_Parent(&node, info.DevInst, 0) != CR_SUCCESS) return false;
    return Identify(node) == expected;
}

using Path = DISPLAYCONFIG_PATH_INFO;
using Mode = DISPLAYCONFIG_MODE_INFO;
static bool IsVirtual(const Path& path, int expected) {
    DISPLAYCONFIG_ADAPTER_NAME adapter{};
    adapter.header = { DISPLAYCONFIG_DEVICE_INFO_GET_ADAPTER_NAME, sizeof(adapter), path.targetInfo.adapterId, 0 };
    if (DisplayConfigGetDeviceInfo(&adapter.header) == ERROR_SUCCESS &&
        Matches(adapter.adapterDevicePath, expected, false)) return true;
    DISPLAYCONFIG_TARGET_DEVICE_NAME target{};
    target.header = { DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME, sizeof(target), path.targetInfo.adapterId, path.targetInfo.id };
    return DisplayConfigGetDeviceInfo(&target.header) == ERROR_SUCCESS &&
        Matches(target.monitorDevicePath, expected, true);
}

struct Layout {
    std::vector<Path> paths;
    std::vector<Mode> modes;

    bool Read(UINT flags = QDC_ONLY_ACTIVE_PATHS) {
        for (int attempt = 0; attempt < 3; ++attempt) {
            UINT32 p = 0, m = 0;
            if (GetDisplayConfigBufferSizes(flags, &p, &m)) return false;
            paths.resize(p);
            if (!p) return true;
            if (!m) m = 1;
            modes.resize(m);
            LONG result = QueryDisplayConfig(flags, &p, paths.data(), &m, modes.data(), nullptr);
            if (result == ERROR_INSUFFICIENT_BUFFER) continue;
            if (result) return false;
            paths.resize(p);
            modes.resize(m);
            // During a hot-unplug the saved active path may still describe a
            // disconnected TV. Never ask Windows to reactivate that target.
            paths.erase(std::remove_if(paths.begin(), paths.end(),
                [](const Path& path) { return !path.targetInfo.targetAvailable; }), paths.end());
            return true;
        }
        return false;
    }

    const DISPLAYCONFIG_SOURCE_MODE* Source(const Path& path) const {
        auto i = path.sourceInfo.modeInfoIdx;
        if (i >= modes.size() || modes[i].infoType != DISPLAYCONFIG_MODE_INFO_TYPE_SOURCE) return nullptr;
        return &modes[i].sourceMode;
    }

    // Make the virtual desktop primary by translating all sources together.
    // Keep physical displays active. An inactive virtual screen is added at
    // the left edge, using a driver-supported 1080p mode.
    bool Promote(size_t index) {
        if (index >= paths.size()) return false;
        POINTL origin{};
        if (auto* mode = Source(paths[index])) origin = mode->position;
        else {
            auto& path = paths[index];
            if (path.flags & DISPLAYCONFIG_PATH_ACTIVE) return false;
            for (auto& m : modes)
                if (m.infoType == DISPLAYCONFIG_MODE_INFO_TYPE_SOURCE && m.sourceMode.position.x < origin.x)
                    origin = m.sourceMode.position;
            origin.x -= 1920;
            Mode added{};
            added.infoType = DISPLAYCONFIG_MODE_INFO_TYPE_SOURCE;
            added.adapterId = path.sourceInfo.adapterId;
            added.id = path.sourceInfo.id;
            added.sourceMode = {1920, 1080, DISPLAYCONFIG_PIXELFORMAT_32BPP, origin};
            path.sourceInfo.modeInfoIdx = static_cast<UINT32>(modes.size());
            modes.push_back(added);
            path.flags = DISPLAYCONFIG_PATH_ACTIVE;
            path.targetInfo.modeInfoIdx = DISPLAYCONFIG_PATH_MODE_IDX_INVALID;
            path.targetInfo.rotation = DISPLAYCONFIG_ROTATION_IDENTITY;
            path.targetInfo.scaling = DISPLAYCONFIG_SCALING_PREFERRED;
            path.targetInfo.refreshRate = {0, 0};
            path.targetInfo.scanLineOrdering = DISPLAYCONFIG_SCANLINE_ORDERING_UNSPECIFIED;
        }
        for (auto& m : modes) {
            if (m.infoType != DISPLAYCONFIG_MODE_INFO_TYPE_SOURCE) continue;
            m.sourceMode.position.x -= origin.x;
            m.sourceMode.position.y -= origin.y;
        }
        std::swap(paths[0], paths[index]);
        return true;
    }

    LONG Apply() {
        if (paths.empty()) return ERROR_INVALID_DATA;
        // No SDC_SAVE_TO_DATABASE. Windows' saved layout stays intact.
        constexpr UINT options = SDC_USE_SUPPLIED_DISPLAY_CONFIG | SDC_ALLOW_CHANGES;
        auto set = [&](UINT action) {
            return SetDisplayConfig(static_cast<UINT32>(paths.size()), paths.data(),
                static_cast<UINT32>(modes.size()), modes.data(), options | action);
        };
        LONG result = set(SDC_VALIDATE);
        return result ? result : set(SDC_APPLY);
    }
};

static bool Primary(const Layout& layout, int expected) {
    for (auto& path : layout.paths) {
        auto* mode = layout.Source(path);
        if (mode && !mode->position.x && !mode->position.y && IsVirtual(path, expected)) return true;
    }
    return false;
}

static bool SameId(LUID a, LUID b) { return a.LowPart == b.LowPart && a.HighPart == b.HighPart; }

static bool SameLayout(const Layout& a, const Layout& b) {
    if (a.paths.size() != b.paths.size()) return false;
    for (size_t i = 0; i < a.paths.size(); ++i) {
        auto& p = a.paths[i];
        auto& q = b.paths[i];
        auto* x = a.Source(p);
        auto* y = b.Source(q);
        if (!x || !y || !SameId(p.targetInfo.adapterId, q.targetInfo.adapterId) ||
            p.targetInfo.id != q.targetInfo.id || p.targetInfo.rotation != q.targetInfo.rotation ||
            x->position.x != y->position.x || x->position.y != y->position.y ||
            x->width != y->width || x->height != y->height) return false;
    }
    return true;
}

struct DisplaySwitch { Layout before, applied; };

extern "C" __declspec(dllexport) BOOL VirtualDisplayPrimary(int expected) try {
    Layout current;
    return (expected == Owned || expected == Existing) && current.Read() && Primary(current, expected);
} catch (...) { return FALSE; }

extern "C" __declspec(dllexport) DWORD BeginVirtualDisplay(int expected, DisplaySwitch** handle) try {
    *handle = nullptr;
    if (expected != Owned && expected != Existing) return ERROR_INVALID_PARAMETER;
    auto change = std::make_unique<DisplaySwitch>();
    if (!change->before.Read()) return ERROR_NOT_READY;
    Layout next = change->before;
    size_t index = 0;
    for (; index < next.paths.size(); ++index) {
        if (IsVirtual(next.paths[index], expected)) break;
    }
    if (index < next.paths.size()) {
        auto* source = next.Source(next.paths[index]);
        if (!source) return ERROR_INVALID_DATA;
        if (!source->position.x && !source->position.y) return ERROR_SUCCESS;
    } else {
        Layout all;
        if (!all.Read(QDC_ALL_PATHS)) return ERROR_NOT_READY;
        for (const auto& candidate : all.paths) {
            if (candidate.flags & DISPLAYCONFIG_PATH_ACTIVE) continue;
            bool busy = false;
            for (const auto& active : next.paths)
                if (SameId(active.sourceInfo.adapterId, candidate.sourceInfo.adapterId) &&
                    active.sourceInfo.id == candidate.sourceInfo.id) busy = true;
            if (!busy && IsVirtual(candidate, expected)) {
                next.paths.push_back(candidate);
                break;
            }
        }
    }
    if (!next.Promote(index)) return ERROR_NOT_FOUND;
    LONG error = next.Apply();
    if (error) return error;
    if (!change->applied.Read() || !Primary(change->applied, expected)) {
        change->before.Apply();
        return ERROR_NOT_READY;
    }
    if (!change->before.paths.empty()) *handle = change.release();
    return ERROR_SUCCESS;
} catch (...) { return ERROR_OUTOFMEMORY; }

extern "C" __declspec(dllexport) DWORD EndVirtualDisplay(DisplaySwitch* handle, BOOL restore) try {
    std::unique_ptr<DisplaySwitch> change(handle);
    if (!change || !restore) return ERROR_SUCCESS;
    Layout current;
    // Do not undo a user's manual change or a monitor hotplug.
    if (!current.Read() || !SameLayout(current, change->applied)) return ERROR_RETRY;
    return change->before.Apply();
} catch (...) { return ERROR_OUTOFMEMORY; }
