#include "DxgiD3d11Helper.h"
#include <mferror.h>
#include <cstring>
#include <map>
#include <mutex>
#include <tuple>
#include <chrono>

int32_t RunMfNativeDecode(const NativeDecodeRequest* req, NativeBenchResult* res);
int32_t RunMfNativeEncode(const NativeEncodeRequest* req, NativeBenchResult* res);

namespace {

using ProbeCacheKey = std::tuple<uint32_t, int32_t, int32_t, int32_t, int32_t>; // luidLow, luidHigh, codecId, chroma, bitDepth
struct ProbeCacheVal {
    bool ok = true;
    std::string detail;
};
std::mutex g_probeFormatCacheMutex;
std::map<ProbeCacheKey, ProbeCacheVal> g_probeFormatCache;

std::string FormatChromaLabel(int32_t chroma) {
    if (chroma == CHROMA_422) return "4:2:2";
    if (chroma == CHROMA_444) return "4:4:4";
    if (chroma == CHROMA_420) return "4:2:0";
    return std::to_string(chroma);
}

// Encodes 1 tiny 256x256 frame on a fresh probe MFT to verify the emitted SPS/SeqHdr actually matches (chroma, bitDepth).
// Catches silent down-conversion (e.g. NVIDIA HEVC MFT accepting YUY2/Y210 on Ada and outputting 4:2:0).
ProbeCacheVal VerifyMfEncoderOutputFormatCached(
    uint32_t vendorId,
    LUID adapterLuid,
    IMFDXGIDeviceManager* dxgiMgr,
    int32_t codecId,
    int32_t chroma,
    int32_t bitDepth,
    const std::string& mftName)
{
    ProbeCacheKey key{ adapterLuid.LowPart, adapterLuid.HighPart, codecId, chroma, bitDepth };
    {
        std::lock_guard<std::mutex> lk(g_probeFormatCacheMutex);
        auto it = g_probeFormatCache.find(key);
        if (it != g_probeFormatCache.end()) return it->second;
    }

    ProbeCacheVal result{ false, "MF HW 编码探针未产出匹配格式的码流 (" + mftName + ")" };
    constexpr int32_t kW = 256, kH = 256;

    ComPtr<IMFTransform> mft;
    ComPtr<IMFActivate> mftAct;
    std::string actName, actErr;
    bool isAsync = false;
    if (SUCCEEDED(FindAndActivateHwEncoderMft(vendorId, adapterLuid, dxgiMgr, codecId, mft, mftAct, actName, isAsync, actErr)) && mft) {
        ComPtr<IMFMediaType> outType, inType;
        MFCreateMediaType(&outType);
        outType->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
        outType->SetGUID(MF_MT_SUBTYPE, GetMfVideoSubtypeForCodec(codecId));
        MFSetAttributeSize(outType.Get(), MF_MT_FRAME_SIZE, kW, kH);
        MFSetAttributeRatio(outType.Get(), MF_MT_FRAME_RATE, 30, 1);
        MFSetAttributeRatio(outType.Get(), MF_MT_PIXEL_ASPECT_RATIO, 1, 1);
        outType->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
        outType->SetUINT32(MF_MT_AVG_BITRATE, 4'000'000);
        if (codecId == CODEC_HEVC && chroma == CHROMA_420 && bitDepth == 10) {
            outType->SetUINT32(MF_MT_MPEG2_PROFILE, eAVEncH265VProfile_Main_420_10);
        }

        MFCreateMediaType(&inType);
        inType->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
        inType->SetGUID(MF_MT_SUBTYPE, GetMfVideoSubtypeForPixel(chroma, bitDepth));
        MFSetAttributeSize(inType.Get(), MF_MT_FRAME_SIZE, kW, kH);
        MFSetAttributeRatio(inType.Get(), MF_MT_FRAME_RATE, 30, 1);
        MFSetAttributeRatio(inType.Get(), MF_MT_PIXEL_ASPECT_RATIO, 1, 1);
        inType->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);

        HRESULT hrOut = mft->SetOutputType(0, outType.Get(), 0);
        if (FAILED(hrOut)) {
            outType->DeleteItem(MF_MT_MPEG2_PROFILE);
            hrOut = mft->SetOutputType(0, outType.Get(), 0);
        }
        HRESULT hrIn = SUCCEEDED(hrOut) ? mft->SetInputType(0, inType.Get(), 0) : E_FAIL;

        if (SUCCEEDED(hrOut) && SUCCEEDED(hrIn) && SUCCEEDED(mft->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0))) {
            mft->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);

            std::vector<uint8_t> rawFrame;
            uint32_t pitch = 0;
            FillDynamicTestFrame(kW, kH, chroma, bitDepth, 0, rawFrame, pitch);

            MFT_OUTPUT_STREAM_INFO osi{};
            mft->GetOutputStreamInfo(0, &osi);
            bool mftProvides = (osi.dwFlags & (MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES)) != 0;

            auto makeSample = [&](int64_t idx) -> ComPtr<IMFSample> {
                ComPtr<IMFSample> s;
                ComPtr<IMFMediaBuffer> b;
                if (FAILED(MFCreateSample(&s)) || FAILED(MFCreateMemoryBuffer((DWORD)rawFrame.size(), &b))) return nullptr;
                BYTE* dst = nullptr;
                if (FAILED(b->Lock(&dst, nullptr, nullptr))) return nullptr;
                memcpy(dst, rawFrame.data(), rawFrame.size());
                b->Unlock();
                b->SetCurrentLength((DWORD)rawFrame.size());
                s->AddBuffer(b.Get());
                const LONGLONG dur = 10'000'000LL / 30;
                s->SetSampleTime(idx * dur);
                s->SetSampleDuration(dur);
                return s;
            };

            bool checked = false;
            auto checkOutput = [&]() -> bool {
                MFT_OUTPUT_DATA_BUFFER ob{};
                ob.dwStreamID = 0;
                ComPtr<IMFSample> alloc;
                if (!mftProvides) {
                    MFCreateSample(&alloc);
                    ComPtr<IMFMediaBuffer> mb;
                    MFCreateMemoryBuffer(std::max<DWORD>(osi.cbSize, (DWORD)(kW * kH)), &mb);
                    alloc->AddBuffer(mb.Get());
                    ob.pSample = alloc.Get();
                }
                DWORD status = 0;
                HRESULT ohr = mft->ProcessOutput(0, 1, &ob, &status);
                if (ob.pEvents) ob.pEvents->Release();
                if (ohr == MF_E_TRANSFORM_STREAM_CHANGE) {
                    ComPtr<IMFMediaType> nt;
                    if (SUCCEEDED(mft->GetOutputAvailableType(0, 0, &nt)) && nt)
                        mft->SetOutputType(0, nt.Get(), 0);
                    return false;
                }
                if (FAILED(ohr)) return false;

                ComPtr<IMFSample> prod;
                if (mftProvides && ob.pSample) prod.Attach(ob.pSample);
                else prod = alloc;
                if (!prod) return false;

                ComPtr<IMFMediaBuffer> contig;
                if (SUCCEEDED(prod->ConvertToContiguousBuffer(&contig)) && contig) {
                    BYTE* p = nullptr;
                    DWORD cb = 0;
                    if (SUCCEEDED(contig->Lock(&p, nullptr, &cb)) && p && cb > 0) {
                        bool parsed = false;
                        int32_t actChroma = 0, actBits = 0;
                        bool matched = VerifyEncodedBitstreamFormat(codecId, p, cb, chroma, bitDepth, parsed, actChroma, actBits);
                        contig->Unlock();
                        if (parsed) {
                            checked = true;
                            if (matched) {
                                result.ok = true;
                                result.detail.clear();
                            } else {
                                result.ok = false;
                                result.detail = "MF HW 编码器静默降级输出 (请求 " + FormatChromaLabel(chroma) + " " + std::to_string(bitDepth) +
                                                "-bit，实测码流 " + FormatChromaLabel(actChroma) + " " + std::to_string(actBits) + "-bit · " + mftName + ")";
                            }
                            return true;
                        }
                    }
                }
                return false;
            };

            auto t0 = std::chrono::steady_clock::now();
            int64_t submitted = 0;
            bool drained = false;

            if (isAsync) {
                ComPtr<IMFMediaEventGenerator> evGen;
                if (SUCCEEDED(mft.As(&evGen)) && evGen) {
                    while (!checked && std::chrono::duration<double>(std::chrono::steady_clock::now() - t0).count() < 2.0) {
                        ComPtr<IMFMediaEvent> ev;
                        if (FAILED(evGen->GetEvent(0, &ev)) || !ev) break;
                        MediaEventType met = MEUnknown;
                        ev->GetType(&met);
                        if (met == METransformNeedInput) {
                            if (submitted < 8) {
                                auto s = makeSample(submitted++);
                                HRESULT ihr = s ? mft->ProcessInput(0, s.Get(), 0) : E_FAIL;
                                if (FAILED(ihr)) {
                                    result.ok = false;
                                    result.detail = "MF HW 编码器不支持该格式 (ProcessInput " + FormatHr(ihr) + " · " + mftName + ")";
                                    break;
                                }
                            } else if (!drained) {
                                drained = true;
                                mft->ProcessMessage(MFT_MESSAGE_COMMAND_DRAIN, 0);
                            }
                        } else if (met == METransformHaveOutput) {
                            if (checkOutput()) break;
                        } else if (met == METransformDrainComplete || met == MEError) {
                            break;
                        }
                    }
                }
            } else {
                for (int i = 0; i < 8 && !checked; ++i) {
                    auto s = makeSample(submitted++);
                    if (!s) break;
                    HRESULT ihr = mft->ProcessInput(0, s.Get(), 0);
                    if (FAILED(ihr) && ihr != MF_E_NOTACCEPTING) {
                        result.ok = false;
                        result.detail = "MF HW 编码器不支持该格式 (ProcessInput " + FormatHr(ihr) + " · " + mftName + ")";
                        break;
                    }
                    if (checkOutput()) break;
                }
                if (!checked) {
                    mft->ProcessMessage(MFT_MESSAGE_COMMAND_DRAIN, 0);
                    for (int i = 0; i < 8 && !checked; ++i) {
                        if (checkOutput()) break;
                    }
                }
            }

            mft->ProcessMessage(MFT_MESSAGE_NOTIFY_END_OF_STREAM, 0);
            mft->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, 0);
        }
        mft.Reset();
        if (mftAct) mftAct->ShutdownObject();
    }

    {
        std::lock_guard<std::mutex> lk(g_probeFormatCacheMutex);
        g_probeFormatCache[key] = result;
    }
    return result;
}

} // namespace

NATIVE_API void NativeGetEngineVersion(char* buf, int32_t bufLen) {
    if (!buf || bufLen <= 0) return;
    CopyUtf8(buf, (size_t)bufLen, "Windows Native D3D11 Video + Media Foundation HW MFT v1.5 (x64 · Multi-Stream + VideoProcessor Render)");
}

NATIVE_API void NativeRequestStop(int32_t stop) {
    g_stopRequested.store(stop != 0);
}

NATIVE_API int32_t NativeProbeCapability(const NativeCapQuery* req, NativeCapResult* res) {
    if (!req || !res) return E_INVALIDARG;
    memset(res, 0, sizeof(*res));
    if (req->codecId == CODEC_VVC) {
        CopyUtf8(res->decodeDetail, sizeof(res->decodeDetail), "当前 D3D11/MF 路径尚未接入 H.266；请使用 FFmpeg/QSV");
        CopyUtf8(res->encodeDetail, sizeof(res->encodeDetail), "当前 D3D11/MF 路径尚未接入 H.266");
        return S_OK;
    }
    if (req->codecId == CODEC_MJPEG && req->bitDepth != 8) {
        CopyUtf8(res->decodeDetail, sizeof(res->decodeDetail), "当前 MJPEG 测试路径仅支持 8-bit");
        CopyUtf8(res->encodeDetail, sizeof(res->encodeDetail), "当前 MJPEG 测试路径仅支持 8-bit");
        return S_OK;
    }
    ScopedComMf comMf;

    ComPtr<IDXGIAdapter1> adapter;
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> ctx;
    uint32_t vendorId = 0;
    std::string adapterName, err;

    HRESULT hr = CreateD3d11DeviceForAdapter(
        req->luidLow, req->luidHigh, req->dxgiIndex,
        adapter, device, ctx, vendorId, adapterName, err);
    if (FAILED(hr)) {
        CopyUtf8(res->decodeDetail, sizeof(res->decodeDetail), err);
        CopyUtf8(res->encodeDetail, sizeof(res->encodeDetail), err);
        return hr;
    }

    // 1. D3D11 Video Decode capability
    std::string profileName, decDetail;
    bool decOk = QueryD3d11DecodeSupport(
        device.Get(), req->codecId, req->width, req->height,
        req->chroma, req->bitDepth, profileName, decDetail);
    res->d3d11DecodeSupported = decOk ? 1 : 0;
    CopyUtf8(res->d3d11ProfileName, sizeof(res->d3d11ProfileName), profileName);

    DXGI_ADAPTER_DESC1 adDesc{};
    LUID adapterLuid{};
    if (adapter && SUCCEEDED(adapter->GetDesc1(&adDesc))) {
        adapterLuid = adDesc.AdapterLuid;
    }

    // 2. Media Foundation HW Encoder MFT capability (checks MFT + SetOutputType + SetInputType + bitstream format)
    std::string encDetail;
    UINT resetToken = 0;
    ComPtr<IMFDXGIDeviceManager> dxgiMgr;
    if (SUCCEEDED(MFCreateDXGIDeviceManager(&resetToken, &dxgiMgr)) &&
        SUCCEEDED(dxgiMgr->ResetDevice(device.Get(), resetToken))) {
        ComPtr<IMFTransform> mft;
        ComPtr<IMFActivate> mftActivate;
        std::string mftName, mftErr;
        bool isAsync = false;
        if (SUCCEEDED(FindAndActivateHwEncoderMft(vendorId, adapterLuid, dxgiMgr.Get(), req->codecId, mft, mftActivate, mftName, isAsync, mftErr)) && mft) {
            CopyUtf8(res->mfEncoderName, sizeof(res->mfEncoderName), mftName);
            ComPtr<IMFMediaType> outType, inType;
            MFCreateMediaType(&outType);
            outType->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
            outType->SetGUID(MF_MT_SUBTYPE, GetMfVideoSubtypeForCodec(req->codecId));
            MFSetAttributeSize(outType.Get(), MF_MT_FRAME_SIZE, (UINT32)req->width, (UINT32)req->height);
            MFSetAttributeRatio(outType.Get(), MF_MT_FRAME_RATE, 30, 1);
            outType->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
            outType->SetUINT32(MF_MT_AVG_BITRATE, 15'000'000);

            MFCreateMediaType(&inType);
            inType->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
            inType->SetGUID(MF_MT_SUBTYPE, GetMfVideoSubtypeForPixel(req->chroma, req->bitDepth));
            MFSetAttributeSize(inType.Get(), MF_MT_FRAME_SIZE, (UINT32)req->width, (UINT32)req->height);
            MFSetAttributeRatio(inType.Get(), MF_MT_FRAME_RATE, 30, 1);
            inType->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);

            bool typeOk = SUCCEEDED(mft->SetOutputType(0, outType.Get(), 0)) &&
                          SUCCEEDED(mft->SetInputType(0, inType.Get(), 0));
            mft.Reset();
            if (mftActivate) mftActivate->ShutdownObject();

            if (typeOk) {
                if (req->codecId == CODEC_MJPEG || req->codecId == CODEC_VP8 || req->codecId == CODEC_MPEG2 || req->chroma != CHROMA_420 || req->bitDepth > 8) {
                    auto fmtCheck = VerifyMfEncoderOutputFormatCached(
                        vendorId, adapterLuid, dxgiMgr.Get(),
                        req->codecId, req->chroma, req->bitDepth, mftName);
                    if (fmtCheck.ok) {
                        res->mfHwEncodeSupported = 1;
                        encDetail = "MF HW 编码支持 (" + mftName + ")";
                    } else {
                        res->mfHwEncodeSupported = 0;
                        encDetail = fmtCheck.detail;
                    }
                } else {
                    res->mfHwEncodeSupported = 1;
                    encDetail = "MF HW 编码支持 (" + mftName + ")";
                }
            } else {
                encDetail = "MF HW 编码器不支持该分辨率/格式";
            }
        } else {
            encDetail = mftErr;
        }
    }

    CopyUtf8(res->decodeDetail, sizeof(res->decodeDetail), decDetail);
    CopyUtf8(res->encodeDetail, sizeof(res->encodeDetail), encDetail);
    return S_OK;
}

NATIVE_API int32_t NativeRunDecodeBench(const NativeDecodeRequest* req, NativeBenchResult* res) {
    return RunMfNativeDecode(req, res);
}

NATIVE_API int32_t NativeRunEncodeBench(const NativeEncodeRequest* req, NativeBenchResult* res) {
    return RunMfNativeEncode(req, res);
}

static thread_local int32_t realtimeFps = 0;
NATIVE_API void NativeSetRealtimeFps(int32_t fps) { realtimeFps = fps; }
int32_t RealtimeFps() { return realtimeFps; }
static thread_local MeasurementObserver measurementObserver = nullptr;
NATIVE_API void NativeSetMeasurementObserver(MeasurementObserver observer) {
    measurementObserver = observer;
    if (!observer) realtimeFps = 0;
}
void NotifyMeasurement(int32_t phase, int64_t slowestFrames) {
    if (measurementObserver) measurementObserver(phase, slowestFrames, 0);
}

int32_t MeasurementDecision(double seconds, int64_t frames, double legacyDuration) {
    if (!measurementObserver) return seconds >= legacyDuration;
    return seconds >= 1.0 ? measurementObserver(3, frames, seconds) : 0;
}
