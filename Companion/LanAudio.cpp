#include <windows.h>
#include <mmdeviceapi.h>
#include <audioclient.h>
#include <wrl/client.h>
#include <memory>

using Microsoft::WRL::ComPtr;

namespace {
struct Sound {
    CO_MTA_USAGE_COOKIE apartment = nullptr;
    ComPtr<IAudioClient> client;
    ComPtr<IAudioCaptureClient> capture;
    ComPtr<IAudioRenderClient> render;
    UINT32 capacity = 0;
    ~Sound() {
        if (client) client->Stop();
        capture.Reset(); render.Reset(); client.Reset();
        if (apartment) CoDecrementMTAUsage(apartment);
    }
};
}

// Both endpoints use shared-mode, 48 kHz stereo PCM. Open only render devices,
// including for loopback. A microphone is never a fallback for system sound.
#define API extern "C" __declspec(dllexport)
API Sound* OpenSound(int record) {
    std::unique_ptr<Sound> s(new(std::nothrow) Sound);
    ComPtr<IMMDeviceEnumerator> devices;
    ComPtr<IMMDevice> device;
    WAVEFORMATEX format{ WAVE_FORMAT_PCM, 2, 48000, 192000, 4, 16, 0 };
    DWORD flags = AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
    if (record) flags |= AUDCLNT_STREAMFLAGS_LOOPBACK;
    if (!s || FAILED(CoIncrementMTAUsage(&s->apartment)) ||
        FAILED(CoCreateInstance(__uuidof(MMDeviceEnumerator), nullptr, CLSCTX_INPROC_SERVER,
        IID_PPV_ARGS(&devices))) || FAILED(devices->GetDefaultAudioEndpoint(eRender, eConsole, &device)) ||
        FAILED(device->Activate(__uuidof(IAudioClient), CLSCTX_INPROC_SERVER, nullptr, &s->client)) ||
        FAILED(s->client->Initialize(AUDCLNT_SHAREMODE_SHARED, flags, 800000, 0, &format, nullptr)) ||
        FAILED(s->client->GetBufferSize(&s->capacity))) return nullptr;
    if (record) {
        if (FAILED(s->client->GetService(IID_PPV_ARGS(&s->capture)))) return nullptr;
    } else if (FAILED(s->client->GetService(IID_PPV_ARGS(&s->render)))) return nullptr;
    if (FAILED(s->client->Start())) return nullptr;
    return s.release();
}

API int ReadSound(Sound* s, BYTE* target, UINT capacity) {
    if (!s || !s->capture || !target || capacity == 0 || capacity > 15360) return -1;
    UINT used = 0;
    for (int i = 0; i < 32; ++i) {
        BYTE* data;
        UINT32 frames;
        DWORD flags;
        HRESULT hr = s->capture->GetBuffer(&data, &frames, &flags, nullptr, nullptr);
        if (hr == AUDCLNT_S_BUFFER_EMPTY) break;
        if (FAILED(hr)) return -1;
        UINT bytes = frames * 4;
        if (bytes <= capacity) {
            // Discard stale audio after an encoder stall instead of accumulating delay.
            if (used + bytes > capacity) used = 0;
            if (flags & AUDCLNT_BUFFERFLAGS_SILENT) memset(target + used, 0, bytes);
            else memcpy(target + used, data, bytes);
            used += bytes;
        }
        if (FAILED(s->capture->ReleaseBuffer(frames))) return -1;
    }
    return int(used);
}

API int PlaySoundBlock(Sound* s, const BYTE* data, UINT bytes) {
    if (!s || !s->render || !data || !bytes || bytes % 4 || bytes > 15360) return -1;
    UINT32 queued;
    if (FAILED(s->client->GetCurrentPadding(&queued))) return -1;
    if (queued + bytes/4 > s->capacity) return 0;
    // Prime the queue on start or underrun to absorb one late video packet.
    UINT32 lead = !queued && bytes/4 + 960 <= s->capacity ? 960 : 0;
    UINT32 frames = bytes/4 + lead;
    BYTE* output;
    if (FAILED(s->render->GetBuffer(frames, &output))) return -1;
    memset(output, 0, lead*4);
    memcpy(output + lead*4, data, bytes);
    return FAILED(s->render->ReleaseBuffer(frames, 0)) ? -1 : 1;
}

API void CloseSound(Sound* sound) { delete sound; }
