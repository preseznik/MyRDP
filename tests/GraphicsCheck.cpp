// Read-only session probe. No window, swap chain, mode change or access to another process.
#include <windows.h>
#include <wtsapi32.h>
#include <d3d9.h>
#include <d3d11.h>
#include <dxgi1_2.h>
#include <wrl/client.h>
#include <cstdio>

using Microsoft::WRL::ComPtr;

static const char* Protocol()
{
    LPWSTR buffer = nullptr;
    DWORD size = 0;
    if (!WTSQuerySessionInformationW(WTS_CURRENT_SERVER_HANDLE, WTS_CURRENT_SESSION,
                                    WTSClientProtocolType, &buffer, &size))
        return "Unknown";
    const auto value = size >= sizeof(USHORT) ? *reinterpret_cast<USHORT*>(buffer) : -1;
    WTSFreeMemory(buffer);
    return value == 0 ? "Console" : value == 2 ? "RDP" : "Other";
}

static void Device11(D3D_DRIVER_TYPE driver, const char* name)
{
    ComPtr<ID3D11Device> device;
    D3D_FEATURE_LEVEL level{};
    const HRESULT hr = D3D11CreateDevice(nullptr, driver, nullptr, 0, nullptr, 0,
                                        D3D11_SDK_VERSION, &device, &level, nullptr);
    std::printf(",\"%s\":{\"Result\":\"0x%08lX\"", name, static_cast<unsigned long>(hr));
    if (SUCCEEDED(hr))
        std::printf(",\"FeatureLevel\":\"%u.%u\"", unsigned(level) >> 12, (unsigned(level) >> 8) & 15);
    std::printf("}");
}

static void DisplayModes()
{
    // Test the legacy call separately. Device creation alone doesn't imply mode enumeration works.
    ComPtr<IDXGIFactory1> factory;
    HRESULT hr = CreateDXGIFactory1(IID_PPV_ARGS(&factory));
    ComPtr<IDXGIAdapter1> adapter;
    if (SUCCEEDED(hr)) hr = factory->EnumAdapters1(0, &adapter);
    ComPtr<IDXGIOutput> output;
    if (SUCCEEDED(hr)) hr = adapter->EnumOutputs(0, &output);
    std::printf(",\"DefaultOutput\":\"0x%08lX\"", static_cast<unsigned long>(hr));
    if (FAILED(hr)) return;

    constexpr auto format = DXGI_FORMAT_R8G8B8A8_UNORM;
    UINT count = 0;
    hr = output->GetDisplayModeList(format, 0, &count, nullptr);
    std::printf(",\"LegacyModes\":{\"Result\":\"0x%08lX\",\"Count\":%u}",
                static_cast<unsigned long>(hr), count);
    ComPtr<IDXGIOutput1> newer;
    hr = output.As(&newer);
    count = 0;
    if (SUCCEEDED(hr)) hr = newer->GetDisplayModeList1(format, 0, &count, nullptr);
    std::printf(",\"Modes1\":{\"Result\":\"0x%08lX\",\"Count\":%u}",
                static_cast<unsigned long>(hr), count);
}

int main()
{
    std::printf("{\"Protocol\":\"%s\",\"RemoteMetric\":%s,\"ProcessBits\":%zu", Protocol(),
                GetSystemMetrics(SM_REMOTESESSION) ? "true" : "false", sizeof(void*) * 8);
    ComPtr<IDirect3D9> d3d9;
    d3d9.Attach(Direct3DCreate9(D3D_SDK_VERSION));
    if (d3d9)
    {
        D3DCAPS9 caps{};
        const HRESULT hr = d3d9->GetDeviceCaps(D3DADAPTER_DEFAULT, D3DDEVTYPE_HAL, &caps);
        std::printf(",\"D3D9Caps\":{\"Result\":\"0x%08lX\",\"Modes\":%u}",
                    static_cast<unsigned long>(hr),
                    d3d9->GetAdapterModeCount(D3DADAPTER_DEFAULT, D3DFMT_X8R8G8B8));
    }
    else std::printf(",\"D3D9Caps\":null");
    Device11(D3D_DRIVER_TYPE_HARDWARE, "D3D11Hardware");
    Device11(D3D_DRIVER_TYPE_WARP, "D3D11Software");
    DisplayModes();
    std::puts("}");
}
