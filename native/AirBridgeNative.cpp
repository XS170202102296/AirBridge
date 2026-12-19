// AirBridge native low-overhead desktop mirror producer.
// WGC -> D3D11 VideoProcessor (scale + NV12) -> Media Foundation H.264 -> Annex-B stdout.
// No ffmpeg, no CLR, no per-frame BGRA readback. CPU NV12 readback is only a fallback.

#include <windows.h>
#include <d3d11.h>
#include <dxgi.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mftransform.h>
#include <mferror.h>
#include <codecapi.h>
#include <wmcodecdsp.h>
#include <mmdeviceapi.h>
#include <audioclient.h>
#include <ksmedia.h>
#include <windows.graphics.capture.interop.h>
#include <windows.graphics.directx.direct3d11.interop.h>
#include <wrl.h>
#include <winrt/base.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Graphics.h>
#include <winrt/Windows.Graphics.Capture.h>
#include <winrt/Windows.Graphics.DirectX.h>
#include <winrt/Windows.Graphics.DirectX.Direct3D11.h>

#include <algorithm>
#include <atomic>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <fcntl.h>
#include <io.h>
#include <memory>
#include <mutex>
#include <stdexcept>
#include <string>
#include <thread>
#include <vector>

using Microsoft::WRL::ComPtr;
namespace WGC = winrt::Windows::Graphics::Capture;
namespace WG = winrt::Windows::Graphics;
namespace WGD = winrt::Windows::Graphics::DirectX;
namespace WGD3D = winrt::Windows::Graphics::DirectX::Direct3D11;
namespace WF = winrt::Windows::Foundation;
using IDirect3DDxgiInterfaceAccess = ::Windows::Graphics::DirectX::Direct3D11::IDirect3DDxgiInterfaceAccess;

static void Log(const std::string& s) {
    std::fprintf(stderr, "[native] %s\n", s.c_str());
    std::fflush(stderr);
}

static int64_t Qpc() {
    LARGE_INTEGER v{}; QueryPerformanceCounter(&v); return v.QuadPart;
}
static double TicksToMs(uint64_t ticks) {
    LARGE_INTEGER f{}; QueryPerformanceFrequency(&f);
    return f.QuadPart ? static_cast<double>(ticks) * 1000.0 / f.QuadPart : 0.0;
}

static std::string HrText(HRESULT hr) {
    char b[32];
    std::snprintf(b, sizeof(b), "0x%08lX", static_cast<unsigned long>(hr));
    return b;
}

static void Check(HRESULT hr, const char* where) {
    if (FAILED(hr)) throw std::runtime_error(std::string(where) + " failed: " + HrText(hr));
}

static uint32_t Be32(const uint8_t* p) {
    return (uint32_t(p[0]) << 24) | (uint32_t(p[1]) << 16) | (uint32_t(p[2]) << 8) | p[3];
}

static void StartCode(std::vector<uint8_t>& out) {
    out.insert(out.end(), {0, 0, 0, 1});
}

static bool IsStartCode(const uint8_t* p, size_t n, size_t i) {
    return (i + 3 <= n && p[i] == 0 && p[i + 1] == 0 && p[i + 2] == 1) ||
           (i + 4 <= n && p[i] == 0 && p[i + 1] == 0 && p[i + 2] == 0 && p[i + 3] == 1);
}

static bool ToAnnexB(const uint8_t* data, size_t size, std::vector<uint8_t>& out) {
    out.clear();
    if (!data || size < 4) return false;

    if (IsStartCode(data, size, 0)) {
        out.assign(data, data + size);
        return true;
    }

    // AVCDecoderConfigurationRecord (avcC), used by MF_MT_MPEG_SEQUENCE_HEADER.
    if (data[0] == 1 && size >= 7 && (data[5] & 0x1F) != 0) {
        size_t pos = 6;
        unsigned spsCount = data[5] & 0x1F;
        for (unsigned i = 0; i < spsCount; ++i) {
            if (pos + 2 > size) return false;
            size_t len = (size_t(data[pos]) << 8) | data[pos + 1]; pos += 2;
            if (!len || pos + len > size) return false;
            StartCode(out); out.insert(out.end(), data + pos, data + pos + len); pos += len;
        }
        if (pos >= size) return false;
        unsigned ppsCount = data[pos++];
        for (unsigned i = 0; i < ppsCount; ++i) {
            if (pos + 2 > size) return false;
            size_t len = (size_t(data[pos]) << 8) | data[pos + 1]; pos += 2;
            if (!len || pos + len > size) return false;
            StartCode(out); out.insert(out.end(), data + pos, data + pos + len); pos += len;
        }
        return !out.empty();
    }

    // AVCC access unit: four-byte big-endian NAL lengths.
    size_t pos = 0;
    while (pos + 4 <= size) {
        size_t len = Be32(data + pos); pos += 4;
        if (!len || len > size - pos) { out.clear(); return false; }
        StartCode(out); out.insert(out.end(), data + pos, data + pos + len); pos += len;
    }
    return pos == size && !out.empty();
}

static bool HasNalType(const std::vector<uint8_t>& b, int wanted) {
    for (size_t i = 0; i + 4 < b.size();) {
        if (!IsStartCode(b.data(), b.size(), i)) { ++i; continue; }
        size_t sc = (b[i + 2] == 1) ? 3 : 4;
        size_t n = i + sc;
        if (n < b.size() && (b[n] & 0x1F) == wanted) return true;
        i = n + 1;
    }
    return false;
}

class Encoder {
public:
    Encoder(ID3D11Device* dev, ID3D11DeviceContext* ctx, int w, int h, int fps, int bitrate, int threads, bool multi,
            bool realtime = false, bool singleRef = false, int qualityVsSpeed = 0)
        : device(dev), context(ctx), width(w), height(h), frameRate(fps), bitRate(bitrate), workerThreads(threads),
          multiFrame(multi), realTime(realtime), oneRef(singleRef), qvs(qualityVsSpeed) {}

    void Init(bool allowGpu) {
        mft.Reset(); codecApi.Reset(); manager.Reset(); outSample.Reset(); outBuffer.Reset();
        sequence.clear(); firstOutput = true; gpuInput = false; providesSamples = false;

        Check(CoCreateInstance(CLSID_CMSH264EncoderMFT, nullptr, CLSCTX_INPROC_SERVER,
                               IID_PPV_ARGS(&mft)), "create Microsoft H.264 MFT");
        Check(mft->QueryInterface(IID_PPV_ARGS(&codecApi)), "query ICodecAPI");

        if (allowGpu) {
            UINT token = 0;
            HRESULT hr = MFCreateDXGIDeviceManager(&token, &manager);
            if (SUCCEEDED(hr)) hr = manager->ResetDevice(device.Get(), token);
            if (SUCCEEDED(hr)) hr = mft->ProcessMessage(MFT_MESSAGE_SET_D3D_MANAGER,
                                                         reinterpret_cast<ULONG_PTR>(manager.Get()));
            gpuInput = SUCCEEDED(hr);
            Log(std::string("MFT D3D11 input: ") + (gpuInput ? "enabled" : HrText(hr)));
        }

        SetU32(CODECAPI_AVEncCommonQualityVsSpeed, static_cast<ULONG>(qvs), "QualityVsSpeed");
        SetBool(CODECAPI_AVLowLatencyMode, !multiFrame, "LowLatencyMode");
        SetU32(CODECAPI_AVEncMPVDefaultBPictureCount, 0, "BPictureCount");
        // GOP = 2 秒。丢包不再干等下一个 IDR：电视端会发 KEYFRAME 请求（见 ControlLoop），
        // 由编码器现场插一个 IDR；平时把关键帧频率减半，省掉每秒一次的 IDR 码率尖峰。
        SetU32(CODECAPI_AVEncMPVGOPSize, static_cast<ULONG>(frameRate * 2), "GOPSize");
        SetU32(CODECAPI_AVEncNumWorkerThreads, static_cast<ULONG>(workerThreads), "WorkerThreads");
        SetU32(CODECAPI_AVEncCommonMeanBitRate, static_cast<ULONG>(bitRate), "MeanBitRate");
        // 实时编码：让编码器按"尽快出帧"而不是"攒一批再出"来调度，能压低排队深度。
        if (realTime) SetBool(CODECAPI_AVEncCommonRealTime, true, "RealTime");
        // 单参考帧：减少参考帧管理开销，老电视解码端也更省内存。
        if (oneRef) SetU32(CODECAPI_AVEncVideoMaxNumRefFrame, 1, "MaxNumRefFrame");

        ComPtr<IMFMediaType> out;
        Check(MFCreateMediaType(&out), "create output type");
        Check(out->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video), "output major type");
        Check(out->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_H264), "output H264");
        Check(out->SetUINT32(MF_MT_AVG_BITRATE, bitRate), "output bitrate");
        Check(MFSetAttributeSize(out.Get(), MF_MT_FRAME_SIZE, width, height), "output size");
        Check(MFSetAttributeRatio(out.Get(), MF_MT_FRAME_RATE, frameRate, 1), "output fps");
        Check(out->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive), "output progressive");
        Check(out->SetUINT32(MF_MT_MPEG2_PROFILE, eAVEncH264VProfile_Base), "baseline profile");
        Check(mft->SetOutputType(0, out.Get(), 0), "set H264 output type");

        ComPtr<IMFMediaType> in;
        Check(MFCreateMediaType(&in), "create input type");
        Check(in->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video), "input major type");
        Check(in->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_NV12), "input NV12");
        Check(MFSetAttributeSize(in.Get(), MF_MT_FRAME_SIZE, width, height), "input size");
        Check(MFSetAttributeRatio(in.Get(), MF_MT_FRAME_RATE, frameRate, 1), "input fps");
        Check(MFSetAttributeRatio(in.Get(), MF_MT_PIXEL_ASPECT_RATIO, 1, 1), "square pixels");
        Check(in->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive), "input progressive");
        Check(mft->SetInputType(0, in.Get(), 0), "set NV12 input type");

        MFT_OUTPUT_STREAM_INFO si{};
        Check(mft->GetOutputStreamInfo(0, &si), "get output stream info");
        providesSamples = (si.dwFlags & MFT_OUTPUT_STREAM_PROVIDES_SAMPLES) != 0;
        if (!providesSamples) {
            Check(MFCreateSample(&outSample), "create output sample");
            Check(MFCreateMemoryBuffer(std::max<DWORD>(si.cbSize, static_cast<DWORD>(width * height * 2 + 65536)),
                                       &outBuffer), "create output buffer");
            Check(outSample->AddBuffer(outBuffer.Get()), "attach output buffer");
        }

        ComPtr<IMFMediaType> current;
        if (SUCCEEDED(mft->GetOutputCurrentType(0, &current))) {
            UINT32 bytes = 0; UINT8* blob = nullptr;
            if (SUCCEEDED(current->GetAllocatedBlob(MF_MT_MPEG_SEQUENCE_HEADER, &blob, &bytes)) && blob && bytes) {
                std::vector<uint8_t> parsed;
                if (ToAnnexB(blob, bytes, parsed)) sequence.swap(parsed);
                CoTaskMemFree(blob);
            }
        }
        Log(std::string("sequence-header bytes: ") + std::to_string(sequence.size()));

        Check(mft->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0), "begin streaming");
        Check(mft->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0), "start stream");
        if (!gpuInput) EnsureStaging();
    }

    void Encode(ID3D11Texture2D* nv12, int64_t pts100ns, FILE* output) {
        // 控制指令（动态码率 / 强制关键帧）只在编码线程里动 ICodecAPI，避免跨线程碰 MFT。
        ApplyControl();
        if (gpuInput) {
            try {
                ComPtr<IMFSample> sample;
                Check(MFCreateSample(&sample), "create GPU sample");
                ComPtr<IMFMediaBuffer> buffer;
                Check(MFCreateDXGISurfaceBuffer(__uuidof(ID3D11Texture2D), nv12, 0, FALSE, &buffer),
                      "wrap NV12 texture");
                Check(sample->AddBuffer(buffer.Get()), "add GPU buffer");
                Process(sample.Get(), pts100ns, output);
                return;
            } catch (const std::exception& e) {
                Log(std::string("GPU input rejected; switching to NV12 readback: ") + e.what());
                Init(false); // fresh encoder, next output carries fresh SPS/PPS
            }
        }

        ComPtr<IMFSample> sample = MakeCpuSample(nv12, pts100ns);
        Process(sample.Get(), pts100ns, output);
    }

    void Flush(FILE* output) {
        if (!mft) return;
        mft->ProcessMessage(MFT_MESSAGE_NOTIFY_END_OF_STREAM, 0);
        mft->ProcessMessage(MFT_MESSAGE_COMMAND_DRAIN, 0);
        Drain(output);
    }

    bool GpuInput() const { return gpuInput; }
    uint64_t Accepted() const { return accepted; }
    uint64_t Emitted() const { return emitted; }
    uint64_t Pending() const { return accepted - emitted; }

    // 供控制线程（读 stdin）调用：只写原子变量，真正的 ICodecAPI 调用发生在 Encode 里。
    void RequestKeyFrame() { keyFrameAge.store(0); keyFrameCooldown.store(0); keyFrameAttempts.store(0); keyFrameRequested.store(true); }
    void SetBitrate(uint32_t bps) { pendingBitrate.store(bps); }

private:
    std::atomic<bool> keyFrameRequested{false};
    std::atomic<int> keyFrameAttempts{0};
    std::atomic<int> keyFrameAge{0};
    std::atomic<int> keyFrameCooldown{0};
    std::atomic<uint32_t> pendingBitrate{0};
    bool keyFramePropFailed = false;
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> context;
    ComPtr<IMFTransform> mft;
    ComPtr<ICodecAPI> codecApi;
    ComPtr<IMFDXGIDeviceManager> manager;
    ComPtr<ID3D11Texture2D> staging;
    ComPtr<IMFSample> outSample;
    ComPtr<IMFMediaBuffer> outBuffer;
    int width = 0, height = 0, frameRate = 60, bitRate = 4000000, workerThreads = 2;
    bool gpuInput = false, providesSamples = false, firstOutput = true;
    bool multiFrame = false;
    bool realTime = false;
    bool oneRef = false;
    int qvs = 0;
    uint64_t accepted = 0, emitted = 0;
    std::vector<uint8_t> sequence;
    std::vector<uint8_t> converted;
    std::vector<uint8_t> accessUnit;

    void SetU32(const GUID& key, ULONG value, const char* name) {
        VARIANT v; VariantInit(&v); v.vt = VT_UI4; v.ulVal = value;
        HRESULT hr = codecApi->SetValue(&key, &v);
        if (FAILED(hr)) Log(std::string("codec property ") + name + "=" + std::to_string(value) +
                            " failed: " + HrText(hr));
        VariantClear(&v);
    }

    void SetBool(const GUID& key, bool value, const char* name) {
        VARIANT v; VariantInit(&v); v.vt = VT_BOOL; v.boolVal = value ? VARIANT_TRUE : VARIANT_FALSE;
        HRESULT hr = codecApi->SetValue(&key, &v);
        if (FAILED(hr)) Log(std::string("codec property ") + name + "=" + (value ? "true" : "false") +
                            " failed: " + HrText(hr));
        VariantClear(&v);
    }

    void ApplyControl() {
        // 多帧模式下这个 MFT 对单次 ForceKeyFrame 时灵时不灵（实测：连设多次会连续出多个 IDR，
        // 只设一次偶尔完全没反应）。所以按"设一次 → 等 6 帧看有没有 IDR → 没有再设"的节奏重试，
        // 直到 Emit 里真的看到 IDR（或 2 秒超时放弃）。正常情况只多出 1 个 IDR，不会连环爆关键帧。
        if (keyFrameRequested.load()) {
            int age = ++keyFrameAge;
            if (age > 120) {
                keyFrameRequested.store(false);
                Log("ctrl keyframe: gave up after " + std::to_string(age) + " frames");
            } else if (keyFrameCooldown.load() > 0) {
                keyFrameCooldown.store(keyFrameCooldown.load() - 1);
            } else {
                VARIANT v; VariantInit(&v); v.vt = VT_UI4; v.ulVal = 1;
                HRESULT hr = codecApi->SetValue(&CODECAPI_AVEncVideoForceKeyFrame, &v);
                VariantClear(&v);
                if (SUCCEEDED(hr)) {
                    Log("ctrl keyframe: requested (attempt " + std::to_string(keyFrameAttempts.load() + 1) + ")");
                    keyFrameAttempts.store(keyFrameAttempts.load() + 1);
                    keyFrameCooldown.store(6);
                    keyFramePropFailed = false;
                } else if (!keyFramePropFailed) {
                    keyFramePropFailed = true;
                    Log("ctrl keyframe failed: " + HrText(hr));
                }
            }
        }
        ULONG next = pendingBitrate.exchange(0);
        if (next && next != static_cast<ULONG>(bitRate)) {
            SetU32(CODECAPI_AVEncCommonMeanBitRate, next, "MeanBitRate(ctrl)");
            Log("ctrl bitrate: " + std::to_string(bitRate) + " -> " + std::to_string(next));
            bitRate = static_cast<int>(next);
        }
    }

    void EnsureStaging() {
        if (staging) return;
        D3D11_TEXTURE2D_DESC d{};
        d.Width = width; d.Height = height; d.MipLevels = 1; d.ArraySize = 1;
        d.Format = DXGI_FORMAT_NV12; d.SampleDesc.Count = 1;
        d.Usage = D3D11_USAGE_STAGING; d.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        Check(device->CreateTexture2D(&d, nullptr, &staging), "create NV12 staging texture");
    }

    ComPtr<IMFSample> MakeCpuSample(ID3D11Texture2D* nv12, int64_t pts100ns) {
        EnsureStaging();
        context->CopyResource(staging.Get(), nv12);
        D3D11_MAPPED_SUBRESOURCE map{};
        Check(context->Map(staging.Get(), 0, D3D11_MAP_READ, 0, &map), "map NV12");
        struct UnmapGuard {
            ID3D11DeviceContext* c; ID3D11Texture2D* t;
            ~UnmapGuard() { c->Unmap(t, 0); }
        } unmap{context.Get(), staging.Get()};

        const size_t bytes = size_t(width) * height * 3 / 2;
        ComPtr<IMFSample> sample;
        ComPtr<IMFMediaBuffer> buffer;
        Check(MFCreateSample(&sample), "create CPU sample");
        Check(MFCreateMemoryBuffer(static_cast<DWORD>(bytes), &buffer), "create NV12 memory buffer");
        BYTE* dst = nullptr; DWORD maxBytes = 0, current = 0;
        Check(buffer->Lock(&dst, &maxBytes, &current), "lock NV12 memory buffer");
        if (maxBytes < bytes) { buffer->Unlock(); throw std::runtime_error("NV12 buffer too small"); }
        const uint8_t* src = static_cast<const uint8_t*>(map.pData);
        for (int y = 0; y < height; ++y) {
            std::memcpy(dst + size_t(y) * width, src + size_t(y) * map.RowPitch, width);
        }
        const uint8_t* uv = src + size_t(map.RowPitch) * height;
        uint8_t* dstUv = dst + size_t(width) * height;
        for (int y = 0; y < height / 2; ++y) {
            std::memcpy(dstUv + size_t(y) * width, uv + size_t(y) * map.RowPitch, width);
        }
        buffer->Unlock();
        Check(buffer->SetCurrentLength(static_cast<DWORD>(bytes)), "set NV12 length");
        Check(sample->AddBuffer(buffer.Get()), "add CPU buffer");
        Check(sample->SetSampleTime(pts100ns), "set CPU PTS");
        Check(sample->SetSampleDuration(10000000LL / frameRate), "set CPU duration");
        return sample;
    }

    void Process(IMFSample* sample, int64_t pts100ns, FILE* output) {
        Check(sample->SetSampleTime(pts100ns), "set PTS");
        Check(sample->SetSampleDuration(10000000LL / frameRate), "set duration");
        HRESULT hr = mft->ProcessInput(0, sample, 0);
        if (hr == MF_E_NOTACCEPTING) {
            Drain(output);
            hr = mft->ProcessInput(0, sample, 0);
        }
        Check(hr, "MFT ProcessInput");
        ++accepted;
        Drain(output);
    }

    void Drain(FILE* output) {
        for (int guard = 0; guard < 32; ++guard) {
            MFT_OUTPUT_DATA_BUFFER od{};
            if (!providesSamples) {
                outBuffer->SetCurrentLength(0);
                od.pSample = outSample.Get();
            }
            DWORD status = 0;
            HRESULT hr = mft->ProcessOutput(0, 1, &od, &status);
            if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT) {
                if (od.pEvents) od.pEvents->Release();
                return;
            }
            if (FAILED(hr)) {
                if (od.pEvents) od.pEvents->Release();
                throw std::runtime_error("MFT ProcessOutput failed: " + HrText(hr));
            }
            if (od.pEvents) od.pEvents->Release();
            if (od.pSample) {
                DWORD total = 0;
                if (SUCCEEDED(od.pSample->GetTotalLength(&total)) && total) Emit(od.pSample, output);
                if (providesSamples) od.pSample->Release();
            }
        }
        throw std::runtime_error("MFT output drain exceeded guard");
    }

    void Emit(IMFSample* sample, FILE* output) {
        ComPtr<IMFMediaBuffer> buffer;
        Check(sample->ConvertToContiguousBuffer(&buffer), "contiguous H264 buffer");
        BYTE* data = nullptr; DWORD maxBytes = 0, bytes = 0;
        Check(buffer->Lock(&data, &maxBytes, &bytes), "lock H264 buffer");
        struct UnlockGuard {
            IMFMediaBuffer* b; ~UnlockGuard() { b->Unlock(); }
        } unlock{buffer.Get()};

        if (!ToAnnexB(data, bytes, converted)) {
            char detail[128];
            unsigned long first = bytes >= 4 ? Be32(data) : 0;
            std::snprintf(detail, sizeof(detail), "unknown H264 packet layout, bytes=%lu first=%08lX",
                          static_cast<unsigned long>(bytes), first);
            throw std::runtime_error(detail);
        }
        bool idr = HasNalType(converted, 5);
        if (idr && keyFrameRequested.load()) {
            keyFrameRequested.store(false);
            keyFrameAttempts.store(0);
            keyFrameAge.store(0);
            Log("ctrl keyframe: IDR emitted");
        }
        accessUnit.clear();
        accessUnit.reserve(converted.size() + sequence.size() + 6);
        accessUnit.insert(accessUnit.end(), {0, 0, 0, 1, 9, 0xF0});
        if ((firstOutput || idr) && !sequence.empty()) {
            accessUnit.insert(accessUnit.end(), sequence.begin(), sequence.end());
        }
        accessUnit.insert(accessUnit.end(), converted.begin(), converted.end());
        firstOutput = false;
        if (!accessUnit.empty() && std::fwrite(accessUnit.data(), 1, accessUnit.size(), output) != accessUnit.size())
            throw std::runtime_error("H264 output pipe closed");
        std::fflush(output);
        ++emitted;
    }
};

class NativeMirror {
public:
    NativeMirror(int w, int h, int fps, int bitrate, int threads, bool gpu, bool captureOnly, bool multi,
                 bool realtime = false, bool singleRef = false, int qualityVsSpeed = 0)
        : outW(w), outH(h), outFps(fps), bitRate(bitrate), workerThreads(threads),
          wantGpu(gpu), onlyCapture(captureOnly), multiFrame(multi), realTime(realtime), oneRef(singleRef),
          qvs(qualityVsSpeed) {}

    int Run(int seconds, FILE* output) {
        winrt::init_apartment(winrt::apartment_type::multi_threaded);
        if (!onlyCapture) Check(MFStartup(MF_VERSION, MFSTARTUP_LITE), "MFStartup");
        try {
            InitDevice();
            InitCaptureItem();
            if (!onlyCapture) {
                InitConverter();
                encoder = std::make_unique<Encoder>(device.Get(), context.Get(), outW, outH, outFps,
                                                    bitRate, workerThreads, multiFrame, realTime, oneRef, qvs);
                encoder->Init(wantGpu && gpuTexture);
                // 控制通道：父进程（AirBridge.exe）通过 stdin 发 "bitrate <bps>" / "keyframe"。
                // 不是管道时 PeekNamedPipe 失败，线程直接退出，独立运行（--dump 基准）不受影响。
                controlStop.store(false);
                controlThread = std::thread([this] { ControlLoop(); });
            }
            InitPool();
            Log("READY WGC " + std::to_string(srcW) + "x" + std::to_string(srcH) + " -> " +
                std::to_string(outW) + "x" + std::to_string(outH) + "@" + std::to_string(outFps) +
                (onlyCapture ? " capture-only" : (encoder->GpuInput() ? " gpu-input" : " nv12-readback")) +
                " threads=" + std::to_string(workerThreads) + " multi=" + (multiFrame ? "1" : "0"));
            session.StartCapture();
            running = true;

            ULONGLONG begin = GetTickCount64();
            ULONGLONG lastStat = begin;
            uint64_t lastOut = 0;
            while (WaitForSingleObject(stopEvent, 100) == WAIT_TIMEOUT) {
                ULONGLONG now = GetTickCount64();
                if (seconds > 0 && now - begin >= static_cast<ULONGLONG>(seconds) * 1000) break;
                if (now - lastStat >= 1000) {
                    uint64_t c = captured.exchange(0), e = encoded.exchange(0), d = skipped.exchange(0);
                    uint64_t ct = convertTicks.exchange(0), et = encodeTicks.exchange(0);
                    double cm = e ? TicksToMs(ct) / e : 0.0, em = e ? TicksToMs(et) / e : 0.0;
                    uint64_t outNow = encoder ? encoder->Emitted() : 0;
                    uint64_t outDelta = outNow - lastOut; lastOut = outNow;
                    uint64_t pending = encoder ? encoder->Pending() : 0;
                    Log("stat captured=" + std::to_string(c) + " input=" + std::to_string(e) +
                        " output=" + std::to_string(outDelta) + " pending=" + std::to_string(pending) +
                        " skipped=" + std::to_string(d) + " convert_ms=" + std::to_string(cm) +
                        " encode_ms=" + std::to_string(em));
                    lastStat = now;
                }
            }
            running = false;
            CloseCapture();
            // Real-time shutdown intentionally drops pending encoder frames instead of draining them.
            // Release every MFT before MFShutdown; some old Intel drivers crash on a late drain.
            StopControl();
            encoder.reset();
            if (onlyCapture) Log("capture-only completed");
            if (!onlyCapture) MFShutdown();
            winrt::uninit_apartment();
            return failed ? 3 : 0;
        } catch (...) {
            running = false;
            CloseCapture();
            StopControl();
            if (!onlyCapture) MFShutdown();
            winrt::uninit_apartment();
            throw;
        }
    }

private:
    int outW, outH, outFps, bitRate, workerThreads;
    int srcW = 0, srcH = 0;
    bool wantGpu, onlyCapture, gpuTexture = false;
    bool multiFrame = false;
    bool realTime = false;
    bool oneRef = false;
    int qvs = 0;
    std::thread controlThread;
    std::atomic<bool> controlStop{false};

    void StopControl() {
        controlStop.store(true);
        if (controlThread.joinable()) controlThread.join();
    }

    // stdin 控制通道：最多 15ms 轮询一次，不占 CPU；指令只在编码线程（OnFrame）里生效。
    void ControlLoop() {
        HANDLE h = GetStdHandle(STD_INPUT_HANDLE);
        if (!h || h == INVALID_HANDLE_VALUE || h == nullptr) return;
        std::string buf;
        while (!controlStop.load()) {
            DWORD avail = 0;
            if (!PeekNamedPipe(h, nullptr, 0, nullptr, &avail, nullptr)) break;
            if (avail == 0) { Sleep(15); continue; }
            char tmp[512];
            DWORD want = avail < sizeof(tmp) ? avail : static_cast<DWORD>(sizeof(tmp)), got = 0;
            if (!ReadFile(h, tmp, want, &got, nullptr)) break;
            if (got == 0) break;
            buf.append(tmp, got);
            size_t nl;
            while ((nl = buf.find('\n')) != std::string::npos) {
                std::string line = buf.substr(0, nl);
                buf.erase(0, nl + 1);
                while (!line.empty() && (line.back() == '\r' || line.back() == ' ' || line.back() == '\t')) line.pop_back();
                if (line.empty()) continue;
                if (line == "keyframe") {
                    if (encoder) encoder->RequestKeyFrame();
                } else if (line.rfind("bitrate ", 0) == 0) {
                    long v = std::atol(line.c_str() + 8);
                    if (v >= 150000 && v <= 12000000 && encoder) encoder->SetBitrate(static_cast<uint32_t>(v));
                }
            }
            if (buf.size() > 4096) buf.clear();
        }
    }
    std::atomic<bool> running{false}, failed{false};
    std::atomic<uint64_t> captured{0}, encoded{0}, skipped{0};
    std::atomic<uint64_t> convertTicks{0}, encodeTicks{0};
    HANDLE stopEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    std::mutex callbackMutex;
    int64_t nextFrameTs = 0;

    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> context;
    ComPtr<ID3D11VideoDevice> videoDevice;
    ComPtr<ID3D11VideoContext> videoContext;
    ComPtr<ID3D11VideoProcessorEnumerator> processorEnum;
    ComPtr<ID3D11VideoProcessor> processor;
    static const int NV_POOL = 8;
    ComPtr<ID3D11Texture2D> nv12Pool[NV_POOL];
    ComPtr<ID3D11VideoProcessorOutputView> outputViews[NV_POOL];
    uint64_t slotInUse[NV_POOL] = {0, 0, 0, 0, 0, 0, 0, 0};   // 该槽上一帧的"输出后累计帧数"；emitted 达到它才算空闲
    int poolNext = 0;
    ComPtr<ID3D11Texture2D> cachedTexture;
    ComPtr<ID3D11VideoProcessorInputView> cachedInput;

    WGD3D::IDirect3DDevice winDevice{nullptr};
    WGC::GraphicsCaptureItem item{nullptr};
    WGC::Direct3D11CaptureFramePool pool{nullptr};
    WGC::GraphicsCaptureSession session{nullptr};
    winrt::event_token frameToken{};
    std::unique_ptr<Encoder> encoder;

    void CloseCapture() {
        try { if (pool) pool.FrameArrived(frameToken); } catch (...) {}
        try { if (session) session.Close(); } catch (...) {}
        try { if (pool) pool.Close(); } catch (...) {}
        { std::lock_guard<std::mutex> lock(callbackMutex); }
        session = nullptr;
        pool = nullptr;
        item = nullptr;
        winDevice = nullptr;
    }

    void InitDevice() {
        UINT flags = D3D11_CREATE_DEVICE_BGRA_SUPPORT | D3D11_CREATE_DEVICE_VIDEO_SUPPORT;
        D3D_FEATURE_LEVEL levels[] = {D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0,
                                      D3D_FEATURE_LEVEL_10_1, D3D_FEATURE_LEVEL_10_0};
        D3D_FEATURE_LEVEL got{};
        Check(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, flags, levels,
                                ARRAYSIZE(levels), D3D11_SDK_VERSION, &device, &got, &context),
              "D3D11CreateDevice");
        ComPtr<ID3D10Multithread> mt;
        if (SUCCEEDED(device->QueryInterface(IID_PPV_ARGS(&mt)))) mt->SetMultithreadProtected(TRUE);

        ComPtr<IDXGIDevice> dxgi;
        Check(device->QueryInterface(IID_PPV_ARGS(&dxgi)), "query DXGI device");
        ComPtr<IInspectable> inspectable;
        Check(CreateDirect3D11DeviceFromDXGIDevice(dxgi.Get(), &inspectable), "create WinRT D3D device");
        Check(inspectable->QueryInterface(winrt::guid_of<WGD3D::IDirect3DDevice>(), winrt::put_abi(winDevice)),
              "query WinRT D3D device");
        Check(device->QueryInterface(IID_PPV_ARGS(&videoDevice)), "query video device");
        Check(context->QueryInterface(IID_PPV_ARGS(&videoContext)), "query video context");
    }

    void InitCaptureItem() {
        POINT p{0, 0};
        HMONITOR monitor = MonitorFromPoint(p, MONITOR_DEFAULTTOPRIMARY);
        auto interop = winrt::get_activation_factory<WGC::GraphicsCaptureItem, IGraphicsCaptureItemInterop>();
        Check(interop->CreateForMonitor(monitor, winrt::guid_of<WGC::GraphicsCaptureItem>(), winrt::put_abi(item)),
              "WGC CreateForMonitor");
        auto size = item.Size();
        srcW = size.Width; srcH = size.Height;
        if (srcW <= 0 || srcH <= 0) throw std::runtime_error("WGC returned empty monitor size");
    }

    void InitConverter() {
        D3D11_VIDEO_PROCESSOR_CONTENT_DESC d{};
        d.InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE;
        d.InputWidth = srcW; d.InputHeight = srcH;
        d.InputFrameRate.Numerator = outFps; d.InputFrameRate.Denominator = 1;
        d.OutputWidth = outW; d.OutputHeight = outH;
        d.OutputFrameRate.Numerator = outFps; d.OutputFrameRate.Denominator = 1;
        d.Usage = D3D11_VIDEO_USAGE_PLAYBACK_NORMAL;
        Check(videoDevice->CreateVideoProcessorEnumerator(&d, &processorEnum), "create video processor enumerator");
        UINT support = 0;
        Check(processorEnum->CheckVideoProcessorFormat(DXGI_FORMAT_B8G8R8A8_UNORM, &support), "check BGRA input");
        if (!(support & D3D11_VIDEO_PROCESSOR_FORMAT_SUPPORT_INPUT)) throw std::runtime_error("BGRA video input unsupported");
        support = 0;
        Check(processorEnum->CheckVideoProcessorFormat(DXGI_FORMAT_NV12, &support), "check NV12 output");
        if (!(support & D3D11_VIDEO_PROCESSOR_FORMAT_SUPPORT_OUTPUT)) throw std::runtime_error("NV12 video output unsupported");
        Check(videoDevice->CreateVideoProcessor(processorEnum.Get(), 0, &processor), "create video processor");

        D3D11_TEXTURE2D_DESC td{};
        td.Width = outW; td.Height = outH; td.MipLevels = 1; td.ArraySize = 1;
        td.Format = DXGI_FORMAT_NV12; td.SampleDesc.Count = 1; td.Usage = D3D11_USAGE_DEFAULT;
        td.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_VIDEO_ENCODER;
        HRESULT hr = device->CreateTexture2D(&td, nullptr, &nv12Pool[0]);
        if (SUCCEEDED(hr)) gpuTexture = true;
        else {
            Log("NV12 encoder-bind texture failed, using readback-capable output: " + HrText(hr));
            td.BindFlags = D3D11_BIND_RENDER_TARGET;
            Check(device->CreateTexture2D(&td, nullptr, &nv12Pool[0]), "create NV12 output texture");
        }
        // 8 块 NV12 轮转：多帧模式编码器内部会同时攥着 3–4 帧输入，早先用同一块纹理
        // 被下一帧 Blt 覆盖，编码出来的帧会拼着旧帧的一部分（拖动鼠标时出现"两个鼠标"的残影）。
        for (int i = 1; i < NV_POOL; ++i)
            Check(device->CreateTexture2D(&td, nullptr, &nv12Pool[i]), "create NV12 pool texture");
        for (int i = 0; i < NV_POOL; ++i) {
            D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC od{};
            od.ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D;
            Check(videoDevice->CreateVideoProcessorOutputView(nv12Pool[i].Get(), processorEnum.Get(), &od,
                                                              &outputViews[i]),
                  "create NV12 output view");
            slotInUse[i] = 0;
        }
        poolNext = 0;

        D3D11_VIDEO_PROCESSOR_COLOR_SPACE inputCs{};
        inputCs.Usage = 0; inputCs.RGB_Range = 0; inputCs.Nominal_Range = D3D11_VIDEO_PROCESSOR_NOMINAL_RANGE_0_255;
        D3D11_VIDEO_PROCESSOR_COLOR_SPACE outputCs{};
        outputCs.Usage = 0; outputCs.YCbCr_Matrix = 1; outputCs.Nominal_Range = D3D11_VIDEO_PROCESSOR_NOMINAL_RANGE_16_235;
        videoContext->VideoProcessorSetStreamColorSpace(processor.Get(), 0, &inputCs);
        videoContext->VideoProcessorSetOutputColorSpace(processor.Get(), &outputCs);
        videoContext->VideoProcessorSetStreamOutputRate(processor.Get(), 0, D3D11_VIDEO_PROCESSOR_OUTPUT_RATE_NORMAL,
                                                        TRUE, nullptr);
        videoContext->VideoProcessorSetStreamFrameFormat(processor.Get(), 0, D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE);
        RECT src{0, 0, srcW, srcH}, dst{0, 0, outW, outH};
        videoContext->VideoProcessorSetStreamSourceRect(processor.Get(), 0, TRUE, &src);
        videoContext->VideoProcessorSetStreamDestRect(processor.Get(), 0, TRUE, &dst);
    }

    void InitPool() {
        pool = WGC::Direct3D11CaptureFramePool::CreateFreeThreaded(
            winDevice, WGD::DirectXPixelFormat::B8G8R8A8UIntNormalized, 1, item.Size());
        frameToken = pool.FrameArrived([this](WGC::Direct3D11CaptureFramePool const& sender, WF::IInspectable const&) {
            OnFrame(sender);
        });
        session = pool.CreateCaptureSession(item);
    }

    void OnFrame(WGC::Direct3D11CaptureFramePool const& sender) {
        std::unique_lock<std::mutex> lock(callbackMutex, std::try_to_lock);
        if (!lock.owns_lock()) { ++skipped; return; }
        try {
            auto frame = sender.TryGetNextFrame();
            if (!frame) return;
            ++captured;
            int64_t ts = frame.SystemRelativeTime().count();
            int64_t interval = 10000000LL / outFps;
            if (ts < nextFrameTs) { ++skipped; return; }
            // 按"截止时刻"累加，而不是按当前帧时间重新计算：
            // 后者在 60 Hz 桌面源上会把 45 fps 目标量化成 30 fps（每两帧才放一帧）。
            nextFrameTs += interval;
            if (nextFrameTs < ts) nextFrameTs = ts + interval;   // 落后超过一帧：重新对齐，不追帧
            if (onlyCapture) { ++encoded; return; }
            // 注：试过在积压超过 N 帧时主动丢帧来钉住延迟（--max-pending），实测会死锁：
            // 这个 MFT 需要攒够 N 帧输入才吐一帧输出，一停喂就再也不出帧。故不做队列上限。

            ComPtr<IDirect3DDxgiInterfaceAccess> access;
            Check(winrt::get_unknown(frame.Surface())->QueryInterface(IID_PPV_ARGS(&access)), "query frame DXGI access");
            ComPtr<ID3D11Texture2D> texture;
            Check(access->GetInterface(IID_PPV_ARGS(&texture)), "get frame D3D texture");

            if (texture.Get() != cachedTexture.Get()) {
                cachedTexture = texture; cachedInput.Reset();
                D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC id{};
                id.FourCC = 0; id.ViewDimension = D3D11_VPIV_DIMENSION_TEXTURE2D;
                Check(videoDevice->CreateVideoProcessorInputView(texture.Get(), processorEnum.Get(), &id, &cachedInput),
                      "create BGRA input view");
            }
            // 选一块空闲 NV12 槽。编码器还没把上一帧吐出来（emitted < slotInUse）时绝不能复用，
            // 否则 Blt 会和编码器读纹理撞车；8 块对 pending≤4 绰绰有余，真没空闲就丢这一帧。
            int slot = -1;
            for (int k = 0; k < NV_POOL; ++k) {
                int i = (poolNext + k) % NV_POOL;
                if (slotInUse[i] == 0 || encoder->Emitted() >= slotInUse[i]) { slot = i; poolNext = (i + 1) % NV_POOL; break; }
            }
            if (slot < 0) { ++skipped; return; }

            D3D11_VIDEO_PROCESSOR_STREAM stream{};
            stream.Enable = TRUE; stream.pInputSurface = cachedInput.Get();
            int64_t t0 = Qpc();
            Check(videoContext->VideoProcessorBlt(processor.Get(), outputViews[slot].Get(), 0, 1, &stream),
                  "VideoProcessorBlt");
            int64_t t1 = Qpc();
            slotInUse[slot] = encoder->Accepted() + 1;    // 这一帧输出后，emitted 达到这个数槽位才释放
            encoder->Encode(nv12Pool[slot].Get(), ts, outputFile);
            int64_t t2 = Qpc();
            convertTicks += static_cast<uint64_t>(t1 - t0);
            encodeTicks += static_cast<uint64_t>(t2 - t1);
            ++encoded;
        } catch (const std::exception& e) {
            if (!failed.exchange(true)) Log(std::string("fatal: ") + e.what());
            SetEvent(stopEvent);
        }
    }

public:
    FILE* outputFile = nullptr;
};

// ---------------------------------------------------------------- 声音采集
// WASAPI loopback 抓的是「系统正在播放的声音」，不是麦克风：电脑放什么，电视就出什么。
// 沿用系统混音格式（多数机器 48 kHz 立体声浮点），不做重采样——采样率随首帧告诉电视端，
// 由 AudioTrack 按原率播放，省掉一次重采样也就省掉一份 CPU 和一份音质损失。
class LoopbackAudio {
public:
    int rate = 0, channels = 0, bits = 0;
    bool isFloat = false;
    ComPtr<IAudioClient> client;
    ComPtr<IAudioCaptureClient> capture;
    WAVEFORMATEX* fmt = nullptr;

    ~LoopbackAudio() { if (fmt) CoTaskMemFree(fmt); }

    bool Init(std::string& err) {
        HRESULT hr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
        if (FAILED(hr) && hr != RPC_E_CHANGED_MODE) { err = "CoInitializeEx " + HrText(hr); return false; }
        ComPtr<IMMDeviceEnumerator> en;
        hr = CoCreateInstance(__uuidof(MMDeviceEnumerator), nullptr, CLSCTX_ALL, IID_PPV_ARGS(&en));
        if (FAILED(hr)) { err = "MMDeviceEnumerator " + HrText(hr); return false; }
        ComPtr<IMMDevice> dev;
        hr = en->GetDefaultAudioEndpoint(eRender, eConsole, &dev);
        if (FAILED(hr)) { err = "GetDefaultAudioEndpoint " + HrText(hr); return false; }
        hr = dev->Activate(__uuidof(IAudioClient), CLSCTX_ALL, nullptr,
                           reinterpret_cast<void**>(client.GetAddressOf()));
        if (FAILED(hr)) { err = "Activate IAudioClient " + HrText(hr); return false; }
        hr = client->GetMixFormat(&fmt);
        if (FAILED(hr) || !fmt) { err = "GetMixFormat " + HrText(hr); return false; }

        rate = static_cast<int>(fmt->nSamplesPerSec);
        channels = static_cast<int>(fmt->nChannels);
        bits = static_cast<int>(fmt->wBitsPerSample);
        isFloat = fmt->wFormatTag == WAVE_FORMAT_IEEE_FLOAT;
        if (fmt->wFormatTag == WAVE_FORMAT_EXTENSIBLE)
            isFloat = IsEqualGUID(reinterpret_cast<WAVEFORMATEXTENSIBLE*>(fmt)->SubFormat,
                                  KSDATAFORMAT_SUBTYPE_IEEE_FLOAT);

        // 100 ms 环形缓冲 + LOOPBACK：渲染端点正在播放的内容回环成采集流。
        hr = client->Initialize(AUDCLNT_SHAREMODE_SHARED, AUDCLNT_STREAMFLAGS_LOOPBACK,
                                1000000, 0, fmt, nullptr);
        if (FAILED(hr)) { err = "Initialize loopback " + HrText(hr); return false; }
        hr = client->GetService(IID_PPV_ARGS(capture.GetAddressOf()));
        if (FAILED(hr)) { err = "GetService IAudioCaptureClient " + HrText(hr); return false; }
        hr = client->Start();
        if (FAILED(hr)) { err = "IAudioClient::Start " + HrText(hr); return false; }
        return true;
    }

    int Pop(std::vector<int16_t>& out, int64_t& qpc) {
        out.clear();
        UINT32 packet = 0;
        if (FAILED(capture->GetNextPacketSize(&packet)) || packet == 0) return 0;
        UINT32 frames = 0;
        BYTE* data = nullptr;
        DWORD flags = 0;
        UINT64 pos = 0, qp = 0;
        if (FAILED(capture->GetBuffer(&data, &frames, &flags, &pos, &qp))) return 0;
        qpc = static_cast<int64_t>(qp);
        out.resize(size_t(frames) * 2);
        if ((flags & AUDCLNT_BUFFERFLAGS_SILENT) || !data) {
            std::fill(out.begin(), out.end(), int16_t(0));
        } else {
            for (UINT32 i = 0; i < frames; ++i) {
                float l = 0.0f, r = 0.0f;
                if (isFloat) {
                    auto p = reinterpret_cast<const float*>(data) + size_t(i) * channels;
                    l = p[0]; r = channels > 1 ? p[1] : l;
                } else if (bits == 32) {
                    auto p = reinterpret_cast<const int32_t*>(data) + size_t(i) * channels;
                    l = float(p[0]) / 2147483648.0f;
                    r = channels > 1 ? float(p[1]) / 2147483648.0f : l;
                } else {
                    auto p = reinterpret_cast<const int16_t*>(data) + size_t(i) * channels;
                    l = float(p[0]) / 32768.0f;
                    r = channels > 1 ? float(p[1]) / 32768.0f : l;
                }
                l = std::max(-1.0f, std::min(1.0f, l));
                r = std::max(-1.0f, std::min(1.0f, r));
                out[size_t(i) * 2] = static_cast<int16_t>(l * 32767.0f);
                out[size_t(i) * 2 + 1] = static_cast<int16_t>(r * 32767.0f);
            }
        }
        capture->ReleaseBuffer(frames);
        return static_cast<int>(frames);
    }
};

// 子进程 → 主程序的帧格式：[u8 type][u8 保留][u16 长度][u64 QPC(100ns)] + 负载
// type 1 = 格式（u32 采样率 / u16 声道 / u16 位深），type 2 = PCM，type 3 = 静音（u32 帧数）
// 返回 false = 管道断了（主程序被强杀/崩溃）。必须退出，否则会留下一个还在抓声音的孤儿进程。
static bool WriteAudioRecord(uint8_t type, uint16_t len, int64_t qpc, const void* payload) {
    uint8_t head[12];
    head[0] = type; head[1] = 0;
    head[2] = static_cast<uint8_t>(len & 0xFF);
    head[3] = static_cast<uint8_t>(len >> 8);
    std::memcpy(head + 4, &qpc, 8);
    if (std::fwrite(head, 1, sizeof(head), stdout) != sizeof(head)) return false;
    if (len && payload && std::fwrite(payload, 1, len, stdout) != len) return false;
    std::fflush(stdout);
    return true;
}

static int RunAudio(int seconds, int chunkMs) {
    LoopbackAudio audio;
    std::string err;
    if (!audio.Init(err)) { Log("audio init failed: " + err); return 2; }
    Log("AUDIO READY " + std::to_string(audio.rate) + "Hz ch=" + std::to_string(audio.channels) +
        " bits=" + std::to_string(audio.bits) + (audio.isFloat ? " float" : " int"));

    struct { uint32_t rate; uint16_t ch; uint16_t bits; } cfg{
        static_cast<uint32_t>(audio.rate), 2, 16 };
    WriteAudioRecord(1, sizeof(cfg), 0, &cfg);

    const int maxFrames = std::max(1, audio.rate * chunkMs / 1000);
    std::vector<int16_t> pcm;
    uint64_t emitted = 0, silent = 0;
    ULONGLONG begin = GetTickCount64();
    ULONGLONG lastLog = begin;

    while (seconds <= 0 || GetTickCount64() - begin < static_cast<ULONGLONG>(seconds) * 1000) {
        int64_t qpc = 0;
        int frames = audio.Pop(pcm, qpc);
        if (frames <= 0) { Sleep(2); continue; }

        for (int off = 0; off < frames; off += maxFrames) {
            int n = std::min(maxFrames, frames - off);
            const int16_t* src = pcm.data() + size_t(off) * 2;
            // 整段静音只发 4 字节标记，电视端补零：省带宽，也让播放时钟继续走
            bool isSilent = true;
            for (int i = 0; i < n * 2 && isSilent; ++i) if (src[i] != 0) isSilent = false;
            int64_t ts = qpc + static_cast<int64_t>(off) * 10000000LL / audio.rate;
            if (isSilent) {
                uint32_t nf = static_cast<uint32_t>(n);
                if (!WriteAudioRecord(3, 4, ts, &nf)) { Log("audio pipe closed"); return 0; }
                ++silent;
            } else {
                if (!WriteAudioRecord(2, static_cast<uint16_t>(n * 4), ts, src)) { Log("audio pipe closed"); return 0; }
            }
            emitted += n;
        }

        ULONGLONG now = GetTickCount64();
        if (now - lastLog >= 5000) {
            Log("audio stat frames=" + std::to_string(emitted) + " silent=" + std::to_string(silent));
            lastLog = now;
        }
    }
    Log("audio stop frames=" + std::to_string(emitted));
    return 0;
}

static int ArgInt(int argc, wchar_t** argv, const wchar_t* name, int fallback) {
    for (int i = 1; i + 1 < argc; ++i) if (!_wcsicmp(argv[i], name)) return _wtoi(argv[i + 1]);
    return fallback;
}
static bool HasArg(int argc, wchar_t** argv, const wchar_t* name) {
    for (int i = 1; i < argc; ++i) if (!_wcsicmp(argv[i], name)) return true;
    return false;
}
static const wchar_t* ArgText(int argc, wchar_t** argv, const wchar_t* name) {
    for (int i = 1; i + 1 < argc; ++i) if (!_wcsicmp(argv[i], name)) return argv[i + 1];
    return nullptr;
}

int wmain(int argc, wchar_t** argv) {
    int w = ArgInt(argc, argv, L"--width", 1280);
    int h = ArgInt(argc, argv, L"--height", 720);
    int fps = ArgInt(argc, argv, L"--fps", 60);
    int bitrate = ArgInt(argc, argv, L"--bitrate", 4000000);
    int threads = ArgInt(argc, argv, L"--threads", 2);
    int seconds = ArgInt(argc, argv, L"--seconds", 0);
    bool captureOnly = HasArg(argc, argv, L"--capture-only");
    bool multiFrame = HasArg(argc, argv, L"--multi-frame");
    bool realtime = HasArg(argc, argv, L"--realtime");
    bool oneRef = HasArg(argc, argv, L"--ref1");
    int speed = ArgInt(argc, argv, L"--speed", 0);
    bool gpu = !HasArg(argc, argv, L"--no-gpu-input");
    if (HasArg(argc, argv, L"--audio")) {
        _setmode(_fileno(stdout), _O_BINARY);
        setvbuf(stdout, nullptr, _IONBF, 0);
        return RunAudio(seconds, ArgInt(argc, argv, L"--chunk-ms", 20));
    }
    if (w < 16 || h < 16 || (w & 1) || (h & 1) || fps < 1 || fps > 60 || bitrate < 100000 || threads < 0 || threads > 4) {
        Log("invalid arguments"); return 2;
    }

    // 投屏是实时任务：后台程序（杀毒扫描、浏览器、AI 客户端）抢 CPU 时，单帧编码会从
    // 10 ms 涨到 200 ms 以上，表现为整段画面卡住。默认提到 AboveNormal，让编码线程
    // 在争抢时先拿到时间片；--prio normal 可还原，--prio high 用于极端场景（不推荐）。
    {
        const wchar_t* prio = ArgText(argc, argv, L"--prio");
        DWORD cls = ABOVE_NORMAL_PRIORITY_CLASS;
        std::string name = "above_normal";
        if (prio && !_wcsicmp(prio, L"normal")) { cls = NORMAL_PRIORITY_CLASS; name = "normal"; }
        else if (prio && !_wcsicmp(prio, L"high")) { cls = HIGH_PRIORITY_CLASS; name = "high"; }
        if (SetPriorityClass(GetCurrentProcess(), cls)) Log("priority " + name);
        else Log("priority " + name + " failed: " + HrText(HRESULT_FROM_WIN32(GetLastError())));
    }

    FILE* output = stdout;
    const wchar_t* dump = ArgText(argc, argv, L"--dump");
    if (dump) {
        if (_wfopen_s(&output, dump, L"wb") != 0 || !output) { Log("cannot open dump file"); return 2; }
    } else {
        _setmode(_fileno(stdout), _O_BINARY);
        setvbuf(stdout, nullptr, _IONBF, 0);
    }

    try {
        NativeMirror app(w, h, fps, bitrate, threads, gpu, captureOnly, multiFrame, realtime, oneRef, speed);
        app.outputFile = output;
        int rc = app.Run(seconds, output);
        if (dump && output) std::fclose(output);
        return rc;
    } catch (const std::exception& e) {
        Log(std::string("startup failed: ") + e.what());
        if (dump && output) std::fclose(output);
        return 2;
    }
}
