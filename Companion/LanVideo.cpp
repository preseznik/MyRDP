#include <windows.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mftransform.h>
#include <mferror.h>
#include <codecapi.h>
#include <wmcodecdsp.h>
#include <wrl/client.h>
#include <algorithm>
#include <memory>

using Microsoft::WRL::ComPtr;

namespace {
void check(HRESULT hr) { if (FAILED(hr)) throw hr; }
constexpr UINT fps = 60;
constexpr LONGLONG period = 10000000 / fps;
constexpr DWORD maxPacket = 4 * 1024 * 1024;

ComPtr<IMFMediaType> format(GUID subtype, UINT width, UINT height) {
    ComPtr<IMFMediaType> type;
    check(MFCreateMediaType(&type));
    check(type->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video));
    check(type->SetGUID(MF_MT_SUBTYPE, subtype));
    check(MFSetAttributeSize(type.Get(), MF_MT_FRAME_SIZE, width, height));
    check(MFSetAttributeRatio(type.Get(), MF_MT_FRAME_RATE, fps, 1));
    check(MFSetAttributeRatio(type.Get(), MF_MT_PIXEL_ASPECT_RATIO, 1, 1));
    check(type->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive));
    return type;
}

struct Locked {
    IMFMediaBuffer* buffer;
    BYTE* data = nullptr;
    DWORD length = 0;
    explicit Locked(IMFMediaBuffer* b) : buffer(b) { check(buffer->Lock(&data, nullptr, &length)); }
    ~Locked() { buffer->Unlock(); }
};

// Video uses limited-range BT.601. The shared bitmap is top-down BGRX.
void toNV12(const BYTE* rgb, int stride, BYTE* y, int w, int h) {
    BYTE* uv = y + w * h;
    for (int j = 0; j < h; j += 2, rgb += 2 * stride, y += 2 * w) {
        for (int i = 0; i < w; i += 2) {
            const BYTE* p = rgb + 4 * i;
            auto luma = [](const BYTE* q) { return BYTE(16 + ((66*q[2]+129*q[1]+25*q[0]+128)>>8)); };
            y[i] = luma(p);
            y[i+1] = luma(p+4);
            y[w+i] = luma(p+stride);
            y[w+i+1] = luma(p+stride+4);
            auto sum = [&](int k) { return p[k]+p[k+4]+p[stride+k]+p[stride+k+4]; };
            int b = sum(0), g = sum(1), r = sum(2);
            *uv++ = BYTE(128 + ((112*b-74*g-38*r+512)>>10));
            *uv++ = BYTE(128 + ((112*r-94*g-18*b+512)>>10));
        }
    }
}

void toRGB(const BYTE* y, const BYTE* uv, int stride, BYTE* rgb, int w, int h) {
    auto clip = [](int v) { return BYTE(std::clamp(v >> 8, 0, 255)); };
    for (int j = 0; j < h; ++j, y += stride) {
        for (int i = 0; i < w; ++i, rgb += 4) {
            int u = uv[i & ~1] - 128, v = uv[i | 1] - 128;
            int c = 298 * (y[i] - 16) + 128;
            rgb[0] = clip(c + 516*u);
            rgb[1] = clip(c - 100*u - 208*v);
            rgb[2] = clip(c + 409*v);
            rgb[3] = 255;
        }
        if (j & 1) uv += stride;
    }
}

struct Video {
    CO_MTA_USAGE_COOKIE apartment = nullptr;
    ComPtr<IMFTransform> transform;
    ComPtr<IMFMediaEventGenerator> events;
    ComPtr<IMFActivate> activation;
    UINT width, height, pitch = 0, rows = 0, credits = 0;
    LONGLONG timestamp = 0;

    Video(UINT w, UINT h) : width(w), height(h) {
        check(CoIncrementMTAUsage(&apartment));
        HRESULT hr = MFStartup(MF_VERSION);
        if (FAILED(hr)) { CoDecrementMTAUsage(apartment); throw hr; }
    }
    ~Video() {
        if (transform) transform->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, 0);
        if (activation) activation->ShutdownObject();
        events.Reset(); transform.Reset(); activation.Reset();
        MFShutdown();
        CoDecrementMTAUsage(apartment);
    }

    void configure(bool encode) {
        ComPtr<IMFAttributes> attrs;
        if (SUCCEEDED(transform->GetAttributes(&attrs))) {
            if (encode) check(attrs->SetUINT32(MF_TRANSFORM_ASYNC_UNLOCK, TRUE));
            attrs->SetUINT32(MF_LOW_LATENCY, TRUE);
        }
        ComPtr<ICodecAPI> codec;
        if (SUCCEEDED(transform.As(&codec))) {
            VARIANT value{};
            value.vt = VT_BOOL; value.boolVal = VARIANT_TRUE;
            codec->SetValue(&CODECAPI_AVLowLatencyMode, &value);
            if (encode) {
                value.vt = VT_UI4; value.ulVal = 0;
                codec->SetValue(&CODECAPI_AVEncMPVDefaultBPictureCount, &value);
                value.ulVal = fps;
                codec->SetValue(&CODECAPI_AVEncMPVGOPSize, &value);
            }
        }
        auto compressed = format(MFVideoFormat_H264, width, height);
        if (encode) {
            check(compressed->SetUINT32(MF_MT_AVG_BITRATE, 16000000));
            check(compressed->SetUINT32(MF_MT_MPEG2_PROFILE, eAVEncH264VProfile_Base));
            check(transform->SetOutputType(0, compressed.Get(), 0));
            auto raw = format(MFVideoFormat_NV12, width, height);
            check(transform->SetInputType(0, raw.Get(), 0));
            check(transform.As(&events));
        } else {
            check(transform->SetInputType(0, compressed.Get(), 0));
            selectOutput();
        }
        check(transform->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0));
        check(transform->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0));
    }

    void selectOutput() {
        for (DWORD i = 0;; ++i) {
            ComPtr<IMFMediaType> type;
            check(transform->GetOutputAvailableType(0, i, &type));
            GUID subtype;
            check(type->GetGUID(MF_MT_SUBTYPE, &subtype));
            if (subtype != MFVideoFormat_NV12) continue;
            UINT x, y;
            check(MFGetAttributeSize(type.Get(), MF_MT_FRAME_SIZE, &x, &y));
            if (x < width || x > width+15 || y < height || y > height+15 || (x | y) & 1) throw E_INVALIDARG;
            rows = y;
            pitch = MFGetAttributeUINT32(type.Get(), MF_MT_DEFAULT_STRIDE, x);
            if (pitch < x || pitch > 4096) throw E_INVALIDARG;
            check(transform->SetOutputType(0, type.Get(), 0));
            return;
        }
    }

    // Never block a session indefinitely waiting for a stalled GPU driver.
    void waitFor(MediaEventType wanted) {
        ULONGLONG until = GetTickCount64() + (timestamp ? 150 : 1000);
        do {
            ComPtr<IMFMediaEvent> event;
            HRESULT hr = events->GetEvent(MF_EVENT_FLAG_NO_WAIT, &event);
            if (hr == MF_E_NO_EVENTS_AVAILABLE) { Sleep(1); continue; }
            check(hr);
            MediaEventType type;
            check(event->GetType(&type));
            check(event->GetStatus(&hr)); check(hr);
            if (type == METransformNeedInput) ++credits;
            if (type == wanted) return;
        } while (GetTickCount64() < until);
        throw E_ABORT;
    }

    ComPtr<IMFMediaBuffer> process(const BYTE* data, int size) {
        if (events && !credits) waitFor(METransformNeedInput);
        DWORD bytes = events ? width * height * 3 / 2 : DWORD(size);
        ComPtr<IMFSample> input;
        ComPtr<IMFMediaBuffer> buffer;
        check(MFCreateSample(&input));
        check(MFCreateMemoryBuffer(bytes, &buffer));
        {
            Locked lock(buffer.Get());
            if (events) toNV12(data, size, lock.data, width, height);
            else memcpy(lock.data, data, bytes);
        }
        check(buffer->SetCurrentLength(bytes));
        check(input->AddBuffer(buffer.Get()));
        check(input->SetSampleTime(timestamp));
        check(input->SetSampleDuration(period));
        check(transform->ProcessInput(0, input.Get(), 0));
        if (events) { --credits; waitFor(METransformHaveOutput); }
        timestamp += period;
        for (int attempt = 0; attempt < 2; ++attempt) {
            MFT_OUTPUT_STREAM_INFO info{};
            check(transform->GetOutputStreamInfo(0, &info));
            MFT_OUTPUT_DATA_BUFFER output{};
            ComPtr<IMFSample> sample;
            if (!(info.dwFlags & MFT_OUTPUT_STREAM_PROVIDES_SAMPLES)) {
                if (info.cbSize > 16 * 1024 * 1024) throw E_INVALIDARG;
                ComPtr<IMFMediaBuffer> dest;
                check(MFCreateAlignedMemoryBuffer(info.cbSize, info.cbAlignment, &dest));
                check(MFCreateSample(&sample));
                check(sample->AddBuffer(dest.Get()));
                output.pSample = sample.Get();
            }
            DWORD flags;
            HRESULT hr = transform->ProcessOutput(0, 1, &output, &flags);
            if (output.pEvents) output.pEvents->Release();
            if (!sample) sample.Attach(output.pSample);
            if (!events && hr == MF_E_TRANSFORM_STREAM_CHANGE) { selectOutput(); continue; }
            check(hr);
            if (!sample) throw E_FAIL;
            ComPtr<IMFMediaBuffer> result;
            check(sample->ConvertToContiguousBuffer(&result));
            return result;
        }
        throw E_FAIL;
    }
};
}

#define API extern "C" __declspec(dllexport)
API Video* OpenVideo(UINT w, UINT h, int encode) {
    if (w < 16 || w > 1600 || h < 16 || h > 900 || ((w | h) & 1)) return nullptr;
    try {
        auto video = std::make_unique<Video>(w, h);
        if (!encode) {
            check(CoCreateInstance(CLSID_CMSH264DecoderMFT, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&video->transform)));
            video->configure(false);
        } else {
            MFT_REGISTER_TYPE_INFO in{MFMediaType_Video, MFVideoFormat_NV12}, out{MFMediaType_Video, MFVideoFormat_H264};
            IMFActivate** list = nullptr;
            UINT count = 0;
            check(MFTEnumEx(MFT_CATEGORY_VIDEO_ENCODER, MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG_SORTANDFILTER,
                &in, &out, &list, &count));
            for (UINT i = 0; i < count; ++i) {
                if (!video->activation && SUCCEEDED(list[i]->ActivateObject(IID_PPV_ARGS(&video->transform)))) {
                    try { video->configure(true); video->activation = list[i]; }
                    catch (HRESULT) { list[i]->ShutdownObject(); video->events.Reset(); video->transform.Reset(); }
                }
                list[i]->Release();
            }
            CoTaskMemFree(list);
            if (!video->activation) return nullptr;
        }
        return video.release();
    } catch (...) { return nullptr; }
}

API int ConvertVideo(Video* video, const BYTE* data, int size, BYTE* dest, int capacity) {
    if (!video || !data || !dest || size <= 0 || capacity <= 0) return -1;
    if (video->events ? (size < int(video->width*4) || size > 65536) :
        (DWORD(size) > maxPacket || DWORD(capacity) < video->width*video->height*4)) return -1;
    try {
        auto buffer = video->process(data, size);
        Locked lock(buffer.Get());
        if (video->events) {
            if (!lock.length || lock.length > DWORD(capacity)) return -1;
            memcpy(dest, lock.data, lock.length);
            return int(lock.length);
        }
        if (lock.length < video->pitch * video->rows * 3 / 2) return -1;
        toRGB(lock.data, lock.data + video->pitch * video->rows, video->pitch, dest, video->width, video->height);
        return int(video->width * video->height * 4);
    } catch (HRESULT hr) { return int(hr); } catch (...) { return -1; }
}

API void CloseVideo(Video* video) { delete video; }
