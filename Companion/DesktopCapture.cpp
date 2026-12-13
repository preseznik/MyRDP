#include <windows.h>
#include <d3d11.h>
#include <dxgi1_2.h>
#include <wrl/client.h>
#include <memory>

using Microsoft::WRL::ComPtr;

// Keep in sync with CaptureStage. Only the stage and HRESULT cross the ABI.
enum Stage { Factory = 1, FindOutput, Device, DuplicateOutput, Staging, Acquire, Map };

// Private FindOutput results, shared with OutputProblem in CaptureSample.cs.
constexpr HRESULT NoActiveTarget = MAKE_HRESULT(SEVERITY_ERROR, FACILITY_ITF, 0x401);
constexpr HRESULT SizeMismatch = MAKE_HRESULT(SEVERITY_ERROR, FACILITY_ITF, 0x402);
constexpr HRESULT Rotated = MAKE_HRESULT(SEVERITY_ERROR, FACILITY_ITF, 0x403);
constexpr HRESULT ActiveWithoutDxgi = MAKE_HRESULT(SEVERITY_ERROR, FACILITY_ITF, 0x404);

// Windows can keep reporting a primary monitor size after HDMI disconnects.
// Only diagnose a missing target if the active path query actually succeeded.
static HRESULT CheckPrimaryTarget() {
    constexpr UINT flags = QDC_ONLY_ACTIVE_PATHS;
    for (int attempt = 0; attempt < 2; ++attempt) {
        UINT32 paths = 0, modes = 0;
        if (GetDisplayConfigBufferSizes(flags, &paths, &modes) != ERROR_SUCCESS) break;
        if (!paths) return NoActiveTarget;
        auto path = std::unique_ptr<DISPLAYCONFIG_PATH_INFO[]>(new (std::nothrow) DISPLAYCONFIG_PATH_INFO[paths]);
        auto mode = std::unique_ptr<DISPLAYCONFIG_MODE_INFO[]>(new (std::nothrow) DISPLAYCONFIG_MODE_INFO[modes]);
        if (!path || !mode) break;
        LONG result = QueryDisplayConfig(flags, &paths, path.get(), &modes, mode.get(), nullptr);
        if (result == ERROR_INSUFFICIENT_BUFFER) continue; // topology changed during the query
        if (result != ERROR_SUCCESS) break;
        bool unknown = false;
        for (UINT32 i = 0; i < paths; ++i) {
            if (!path[i].targetInfo.targetAvailable) continue;
            UINT32 idx = path[i].sourceInfo.modeInfoIdx;
            if (idx >= modes || mode[idx].infoType != DISPLAYCONFIG_MODE_INFO_TYPE_SOURCE) {
                unknown = true;
                continue;
            }
            const auto& origin = mode[idx].sourceMode.position;
            if (!origin.x && !origin.y) return ActiveWithoutDxgi;
        }
        return unknown ? DXGI_ERROR_NOT_FOUND : NoActiveTarget;
    }
    return DXGI_ERROR_NOT_FOUND;
}

struct Capture {
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> context;
    ComPtr<IDXGIOutputDuplication> source;
    ComPtr<ID3D11Texture2D> staging;
    UINT width = 0, height = 0;
    bool first = true;
    bool masked = false;
};

// One output, selected by its desktop coordinates, including on hybrid GPUs.
extern "C" __declspec(dllexport) Capture* OpenCapture(int width, int height, int* stage, HRESULT* status) {
    ComPtr<IDXGIFactory1> factory;
    *stage = Factory;
    *status = CreateDXGIFactory1(IID_PPV_ARGS(&factory));
    if (FAILED(*status)) return nullptr;
    *stage = FindOutput;
    HRESULT reason = DXGI_ERROR_NOT_FOUND;
    for (UINT i = 0;; i++) {
        ComPtr<IDXGIAdapter1> adapter;
        *status = factory->EnumAdapters1(i, &adapter);
        if (*status == DXGI_ERROR_NOT_FOUND) {
            *status = reason == DXGI_ERROR_NOT_FOUND ? CheckPrimaryTarget() : reason;
            return nullptr;
        }
        if (FAILED(*status)) return nullptr;
        for (UINT j = 0;; j++) {
            ComPtr<IDXGIOutput> output;
            HRESULT hr = adapter->EnumOutputs(j, &output);
            if (hr == DXGI_ERROR_NOT_FOUND) break;
            if (FAILED(hr)) { reason = hr; break; }
            DXGI_OUTPUT_DESC desc{};
            hr = output->GetDesc(&desc);
            if (FAILED(hr)) { reason = hr; continue; }
            const auto& rect = desc.DesktopCoordinates;
            if (!desc.AttachedToDesktop || rect.left || rect.top) continue;
            if (desc.Rotation != DXGI_MODE_ROTATION_IDENTITY) { reason = Rotated; continue; }
            if (rect.right != width || rect.bottom != height) { reason = SizeMismatch; continue; }
            auto cap = std::make_unique<Capture>();
            ComPtr<IDXGIOutput1> output1;
            *status = output.As(&output1);
            if (FAILED(*status)) return nullptr;
            *stage = Device;
            *status = D3D11CreateDevice(adapter.Get(), D3D_DRIVER_TYPE_UNKNOWN, nullptr, 0, nullptr, 0,
                    D3D11_SDK_VERSION, &cap->device, nullptr, &cap->context);
            if (FAILED(*status)) return nullptr;
            *stage = DuplicateOutput;
            *status = output1->DuplicateOutput(cap->device.Get(), &cap->source);
            if (FAILED(*status)) return nullptr;
            D3D11_TEXTURE2D_DESC texture{};
            texture.Width = cap->width = static_cast<UINT>(width);
            texture.Height = cap->height = static_cast<UINT>(height);
            texture.MipLevels = texture.ArraySize = texture.SampleDesc.Count = 1;
            texture.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
            texture.Usage = D3D11_USAGE_STAGING;
            texture.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
            *stage = Staging;
            *status = cap->device->CreateTexture2D(&texture, nullptr, &cap->staging);
            if (FAILED(*status)) return nullptr;
            return cap.release();
        }
    }
}

extern "C" __declspec(dllexport) void CloseCapture(Capture* cap) { delete cap; }

// 1 means new pixels, 2 means Windows masked content, 0 means unchanged.
extern "C" __declspec(dllexport) int ReadCapture(Capture* cap, BYTE* target, int stride, int height, int* stage) {
    *stage = Acquire;
    if (!cap || !target || stride < static_cast<int>(cap->width * 4) || height != static_cast<int>(cap->height)) return E_INVALIDARG;
    ComPtr<IDXGIResource> frame;
    DXGI_OUTDUPL_FRAME_INFO info{};
    HRESULT hr = cap->source->AcquireNextFrame(16, &info, &frame);
    if (hr == DXGI_ERROR_WAIT_TIMEOUT) return 0;
    if (FAILED(hr)) return hr;
    if (cap->first && !info.LastPresentTime.QuadPart) {
        cap->source->ReleaseFrame();
        return 0; // A pointer update alone does not establish a desktop picture.
    }
    ComPtr<ID3D11Texture2D> pixels;
    hr = frame.As(&pixels);
    if (SUCCEEDED(hr)) {
        D3D11_TEXTURE2D_DESC desc{};
        pixels->GetDesc(&desc);
        if (desc.Width != cap->width || desc.Height != cap->height || desc.Format != DXGI_FORMAT_B8G8R8A8_UNORM)
            hr = DXGI_ERROR_ACCESS_LOST;
    }
    if (SUCCEEDED(hr)) cap->context->CopyResource(cap->staging.Get(), pixels.Get());
    cap->source->ReleaseFrame();
    D3D11_MAPPED_SUBRESOURCE mapped{};
    if (FAILED(hr)) return hr;
    *stage = Map;
    hr = cap->context->Map(cap->staging.Get(), 0, D3D11_MAP_READ, 0, &mapped);
    if (FAILED(hr)) return hr;
    cap->first = false;
    // A pointer-only update still describes the previous desktop image.
    if (info.LastPresentTime.QuadPart) cap->masked = info.ProtectedContentMaskedOut != FALSE;
    for (UINT row = 0; row < cap->height; row++)
        memcpy(target + static_cast<size_t>(row) * stride,
            static_cast<const BYTE*>(mapped.pData) + static_cast<size_t>(row) * mapped.RowPitch, cap->width * 4);
    cap->context->Unmap(cap->staging.Get(), 0);
    return cap->masked ? 2 : 1;
}
