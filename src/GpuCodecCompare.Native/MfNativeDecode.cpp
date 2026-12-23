#include "DxgiD3d11Helper.h"
#include <mfreadwrite.h>
#include <mferror.h>
#include <propvarutil.h>
#include <chrono>
#include <thread>
#include <memory>

static bool ReadbackTextureOnce(
    ID3D11Device* dev,
    ID3D11DeviceContext* ctx,
    ID3D11Texture2D* srcTex,
    UINT subresource,
    ComPtr<ID3D11Texture2D>& stagingCache,
    volatile uint8_t& sink)
{
    D3D11_TEXTURE2D_DESC desc{};
    srcTex->GetDesc(&desc);
    if (!stagingCache) {
        D3D11_TEXTURE2D_DESC st{};
        st.Width = desc.Width;
        st.Height = desc.Height;
        st.MipLevels = 1;
        st.ArraySize = 1;
        st.Format = desc.Format;
        st.SampleDesc.Count = 1;
        st.Usage = D3D11_USAGE_STAGING;
        st.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        if (FAILED(dev->CreateTexture2D(&st, nullptr, &stagingCache))) return false;
    }
    ctx->CopySubresourceRegion(stagingCache.Get(), 0, 0, 0, 0, srcTex, subresource, nullptr);
    D3D11_MAPPED_SUBRESOURCE mapped{};
    if (FAILED(ctx->Map(stagingCache.Get(), 0, D3D11_MAP_READ, 0, &mapped))) return false;
    sink ^= reinterpret_cast<const uint8_t*>(mapped.pData)[0];
    ctx->Unmap(stagingCache.Get(), 0);
    return true;
}

namespace {

// Simulates real browser/player video presentation pipeline (YUV -> BGRA8 color conversion + viewport scaling via GPU VideoProcessor/3D engine)
// with 1-frame-in-flight GPU event query completion sync so drivers cannot elide unpresented frames.
struct VideoProcessorRenderSink {
    struct CachedInputView {
        ID3D11Texture2D* tex = nullptr;
        UINT subres = 0;
        ComPtr<ID3D11VideoProcessorInputView> view;
    };

    ComPtr<ID3D11VideoDevice> vdev;
    ComPtr<ID3D11VideoContext> vctx;
    ComPtr<ID3D11VideoProcessorEnumerator> vpEnum;
    ComPtr<ID3D11VideoProcessor> vp;
    ComPtr<ID3D11Texture2D> dstTex;
    ComPtr<ID3D11VideoProcessorOutputView> outView;
    ComPtr<ID3D11Query> queries[2];
    bool queryPending[2]{ false, false };
    std::vector<CachedInputView> inputViews;
    bool initAttempted = false;
    bool vpReady = false;
    UINT texW = 0;
    UINT texH = 0;
    uint64_t frameCounter = 0;

    void ClearInputCache() {
        inputViews.clear();
    }

    void WaitQuery(ID3D11DeviceContext* ctx, int slot) {
        if (!queryPending[slot] || !queries[slot]) return;
        BOOL done = FALSE;
        auto t0 = std::chrono::steady_clock::now();
        int spins = 0;
        while (ctx->GetData(queries[slot].Get(), &done, sizeof(done), 0) == S_FALSE) {
            if (g_stopRequested.load()) break;
            if (++spins < 64) {
                YieldProcessor();
            } else {
                if (std::chrono::duration<double>(std::chrono::steady_clock::now() - t0).count() > 0.25)
                    break;
                std::this_thread::sleep_for(std::chrono::microseconds(150));
            }
        }
        queryPending[slot] = false;
    }

    bool RenderOrConsumeFrame(
        ID3D11Device* dev,
        ID3D11DeviceContext* ctx,
        ID3D11Texture2D* srcTex,
        UINT subres,
        int32_t cropW,
        int32_t cropH,
        ComPtr<ID3D11Texture2D>& fallbackStaging,
        volatile uint8_t& sink,
        bool& outUsedVp)
    {
        outUsedVp = false;
        D3D11_TEXTURE2D_DESC sd{};
        srcTex->GetDesc(&sd);

        if (!initAttempted || (vpReady && (sd.Width != texW || sd.Height != texH))) {
            initAttempted = true;
            vpReady = false;
            inputViews.clear();
            outView.Reset();
            dstTex.Reset();
            vp.Reset();
            vpEnum.Reset();
            texW = sd.Width;
            texH = sd.Height;

            if (SUCCEEDED(dev->QueryInterface(IID_PPV_ARGS(&vdev))) && vdev &&
                SUCCEEDED(ctx->QueryInterface(IID_PPV_ARGS(&vctx))) && vctx) {
                int32_t dstW = std::min<int32_t>(1920, std::max<int32_t>(640, cropW));
                int32_t dstH = std::min<int32_t>(1080, std::max<int32_t>(360, cropH));

                D3D11_VIDEO_PROCESSOR_CONTENT_DESC cd{};
                cd.InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE;
                cd.InputFrameRate = { 30, 1 };
                cd.InputWidth = sd.Width;
                cd.InputHeight = sd.Height;
                cd.OutputFrameRate = { 30, 1 };
                cd.OutputWidth = (UINT)dstW;
                cd.OutputHeight = (UINT)dstH;
                cd.Usage = D3D11_VIDEO_USAGE_PLAYBACK_NORMAL;

                if (SUCCEEDED(vdev->CreateVideoProcessorEnumerator(&cd, &vpEnum)) && vpEnum &&
                    SUCCEEDED(vdev->CreateVideoProcessor(vpEnum.Get(), 0, &vp)) && vp) {
                    D3D11_TEXTURE2D_DESC td{};
                    td.Width = (UINT)dstW;
                    td.Height = (UINT)dstH;
                    td.MipLevels = 1;
                    td.ArraySize = 1;
                    td.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
                    td.SampleDesc.Count = 1;
                    td.Usage = D3D11_USAGE_DEFAULT;
                    td.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;

                    D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC ovd{};
                    ovd.ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D;
                    ovd.Texture2D.MipSlice = 0;

                    if (SUCCEEDED(dev->CreateTexture2D(&td, nullptr, &dstTex)) && dstTex &&
                        SUCCEEDED(vdev->CreateVideoProcessorOutputView(dstTex.Get(), vpEnum.Get(), &ovd, &outView)) && outView) {
                        RECT sRect{ 0, 0, std::min<LONG>(cropW, (LONG)sd.Width), std::min<LONG>(cropH, (LONG)sd.Height) };
                        RECT dRect{ 0, 0, dstW, dstH };
                        vctx->VideoProcessorSetStreamFrameFormat(vp.Get(), 0, D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE);
                        vctx->VideoProcessorSetStreamSourceRect(vp.Get(), 0, TRUE, &sRect);
                        vctx->VideoProcessorSetStreamDestRect(vp.Get(), 0, TRUE, &dRect);

                        if (!queries[0]) {
                            D3D11_QUERY_DESC qd{ D3D11_QUERY_EVENT, 0 };
                            dev->CreateQuery(&qd, &queries[0]);
                            dev->CreateQuery(&qd, &queries[1]);
                        }
                        vpReady = true;
                    }
                }
            }
        }

        if (vpReady) {
            ID3D11VideoProcessorInputView* targetView = nullptr;
            for (auto& item : inputViews) {
                if (item.tex == srcTex && item.subres == subres) {
                    targetView = item.view.Get();
                    break;
                }
            }
            if (!targetView) {
                if (inputViews.size() >= 32) inputViews.clear();
                D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC ivd{};
                ivd.FourCC = 0;
                ivd.ViewDimension = D3D11_VPIV_DIMENSION_TEXTURE2D;
                ivd.Texture2D.MipSlice = 0;
                ivd.Texture2D.ArraySlice = subres;
                ComPtr<ID3D11VideoProcessorInputView> created;
                if (SUCCEEDED(vdev->CreateVideoProcessorInputView(srcTex, vpEnum.Get(), &ivd, &created)) && created) {
                    targetView = created.Get();
                    inputViews.push_back({ srcTex, subres, created });
                } else {
                    vpReady = false;
                }
            }

            if (vpReady && targetView) {
                D3D11_VIDEO_PROCESSOR_STREAM st{};
                st.Enable = TRUE;
                st.pInputSurface = targetView;
                if (SUCCEEDED(vctx->VideoProcessorBlt(vp.Get(), outView.Get(), (UINT)frameCounter, 1, &st))) {
                    int curSlot = (int)(frameCounter & 1);
                    int prevSlot = 1 - curSlot;
                    if (queries[curSlot]) {
                        ctx->End(queries[curSlot].Get());
                        queryPending[curSlot] = true;
                    }
                    ctx->Flush();
                    WaitQuery(ctx, prevSlot);
                    ++frameCounter;
                    outUsedVp = true;
                    return true;
                }
                vpReady = false;
            }
        }

        // Fallback for exotic formats (e.g. 12-bit 4:4:4 Y416) where VideoProcessorBlt is unsupported by driver
        return ReadbackTextureOnce(dev, ctx, srcTex, subres, fallbackStaging, sink);
    }
};

struct DecodeWorkerSession {
    ComPtr<IDXGIAdapter1> adapter;
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> ctx;
    ComPtr<IMFDXGIDeviceManager> dxgiMgr;
    ComPtr<IMFSourceReader> reader;
    LONGLONG duration100ns = 0;
};

static bool OpenHardwareSourceReaderSession(
    const NativeDecodeRequest* req,
    const std::wstring& wPath,
    GUID wantedPix,
    DecodeWorkerSession& outSess,
    HRESULT& outFailHr,
    std::string& outErr)
{
    outFailHr = S_OK;
    uint32_t vendorId = 0;
    std::string adapterName;
    HRESULT hr = CreateD3d11DeviceForAdapter(
        req->luidLow, req->luidHigh, req->dxgiIndex,
        outSess.adapter, outSess.device, outSess.ctx, vendorId, adapterName, outErr);
    if (FAILED(hr)) {
        outFailHr = hr;
        return false;
    }

    UINT resetToken = 0;
    hr = MFCreateDXGIDeviceManager(&resetToken, &outSess.dxgiMgr);
    if (FAILED(hr) || FAILED(hr = outSess.dxgiMgr->ResetDevice(outSess.device.Get(), resetToken))) {
        outFailHr = hr;
        outErr = "MFCreateDXGIDeviceManager/ResetDevice 失败: " + FormatHr(hr);
        return false;
    }

    ComPtr<IMFAttributes> srAttrs;
    MFCreateAttributes(&srAttrs, 6);
    srAttrs->SetUnknown(MF_SOURCE_READER_D3D_MANAGER, outSess.dxgiMgr.Get());
    srAttrs->SetUINT32(MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS, TRUE);
    srAttrs->SetUINT32(MF_SOURCE_READER_DISABLE_DXVA, FALSE);
    srAttrs->SetUINT32(MF_SOURCE_READER_ENABLE_VIDEO_PROCESSING, FALSE);
    srAttrs->SetUINT32(MF_SOURCE_READER_ENABLE_ADVANCED_VIDEO_PROCESSING, FALSE);
    srAttrs->SetUINT32(MF_LOW_LATENCY, FALSE);

    hr = MFCreateSourceReaderFromURL(wPath.c_str(), srAttrs.Get(), &outSess.reader);
    if (FAILED(hr) || !outSess.reader) {
        outFailHr = hr;
        outErr = "MFCreateSourceReaderFromURL 失败: " + FormatHr(hr);
        return false;
    }

    outSess.reader->SetStreamSelection((DWORD)MF_SOURCE_READER_ALL_STREAMS, FALSE);
    outSess.reader->SetStreamSelection((DWORD)MF_SOURCE_READER_FIRST_VIDEO_STREAM, TRUE);

    ComPtr<IMFMediaType> outType;
    MFCreateMediaType(&outType);
    outType->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
    outType->SetGUID(MF_MT_SUBTYPE, wantedPix);
    hr = outSess.reader->SetCurrentMediaType((DWORD)MF_SOURCE_READER_FIRST_VIDEO_STREAM, nullptr, outType.Get());
    if (FAILED(hr)) {
        outFailHr = hr;
        outErr = "MF 原生解码器拒绝目标像素格式/未安装对应系统扩展: " + FormatHr(hr);
        return false;
    }

    ComPtr<IMFMediaType> actualType;
    if (SUCCEEDED(outSess.reader->GetCurrentMediaType((DWORD)MF_SOURCE_READER_FIRST_VIDEO_STREAM, &actualType)) && actualType) {
        GUID actualSub{};
        if (SUCCEEDED(actualType->GetGUID(MF_MT_SUBTYPE, &actualSub)) && !IsEqualGUID(actualSub, wantedPix)) {
            outFailHr = MF_E_INVALIDMEDIATYPE;
            outErr = "MF 协商输出格式与请求位深/色度不匹配（拒绝降级）";
            return false;
        }
    }

    PROPVARIANT durVar;
    PropVariantInit(&durVar);
    if (SUCCEEDED(outSess.reader->GetPresentationAttribute((DWORD)MF_SOURCE_READER_MEDIASOURCE, MF_PD_DURATION, &durVar))) {
        if (durVar.vt == VT_UI8) outSess.duration100ns = (LONGLONG)durVar.uhVal.QuadPart;
        else if (durVar.vt == VT_I8) outSess.duration100ns = durVar.hVal.QuadPart;
    }
    PropVariantClear(&durVar);
    return true;
}

static bool SeekReaderTo100ns(IMFSourceReader* reader, LONGLONG pos100ns, bool flushFirst = false) {
    if (flushFirst) {
        reader->Flush((DWORD)MF_SOURCE_READER_FIRST_VIDEO_STREAM);
    }
    PROPVARIANT pos;
    PropVariantInit(&pos);
    pos.vt = VT_I8;
    pos.hVal.QuadPart = std::max<LONGLONG>(0, pos100ns);
    HRESULT hr = reader->SetCurrentPosition(GUID_NULL, pos);
    PropVariantClear(&pos);
    return SUCCEEDED(hr);
}

} // namespace

int32_t RunMfNativeDecode(const NativeDecodeRequest* req, NativeBenchResult* res) {
    if (!req || !res) return E_INVALIDARG;
    memset(res, 0, sizeof(*res));
    ScopedComMf comMf;

    ComPtr<IDXGIAdapter1> probeAdapter;
    ComPtr<ID3D11Device> probeDev;
    ComPtr<ID3D11DeviceContext> probeCtx;
    uint32_t vendorId = 0;
    std::string adapterName, err;

    HRESULT hr = CreateD3d11DeviceForAdapter(
        req->luidLow, req->luidHigh, req->dxgiIndex,
        probeAdapter, probeDev, probeCtx, vendorId, adapterName, err);
    if (FAILED(hr)) {
        CopyUtf8(res->errorMessage, sizeof(res->errorMessage), err);
        return hr;
    }

    // Step 1: Fail-Closed D3D11 Video Driver native capability check
    std::string profileName, capDetail;
    if (!QueryD3d11DecodeSupport(probeDev.Get(), req->codecId, req->width, req->height, req->chroma, req->bitDepth, profileName, capDetail)) {
        CopyUtf8(res->toolName, sizeof(res->toolName), std::string(GetCodecShortName(req->codecId)) + " (D3D11/MF)");
        CopyUtf8(res->errorMessage, sizeof(res->errorMessage), capDetail);
        return S_OK;
    }
    probeCtx.Reset();
    probeDev.Reset();
    probeAdapter.Reset();

    CopyUtf8(res->toolName, sizeof(res->toolName), std::string(GetCodecShortName(req->codecId)) + " (" + profileName + ")");

    auto missingOsExtMsg = [&](HRESULT errHr) -> std::string {
        const char* extName = (req->codecId == CODEC_HEVC) ? "HEVC 视频扩展"
                            : (req->codecId == CODEC_AV1)  ? "AV1 视频扩展"
                            : (req->codecId == CODEC_VP9)  ? "VP9 视频扩展"
                            : (req->codecId == CODEC_VP8)  ? "Web 媒体扩展"
                            : (req->codecId == CODEC_MPEG2) ? "MPEG-2 视频扩展"
                            : "对应视频解码扩展";
        return "硬件驱动支持 " + profileName + "，但系统未安装 Windows「" + std::string(extName) + "」(" + FormatHr(errHr) + ")；请到 Microsoft Store 安装或改用 FFmpeg 引擎";
    };

    std::wstring wPath = Utf8ToWide(req->inputPathUtf8);
    GUID wantedPix = GetMfVideoSubtypeForPixel(req->chroma, req->bitDepth);

    // Step 2: Open primary hardware decode session & verify strict DXGI surface + lossless PSNR upfront
    DecodeWorkerSession primary;
    HRESULT openHr = S_OK;
    std::string openErr;
    if (!OpenHardwareSourceReaderSession(req, wPath, wantedPix, primary, openHr, openErr)) {
        CopyUtf8(res->errorMessage, sizeof(res->errorMessage),
            (openHr == MF_E_TOPO_CODEC_NOT_FOUND) ? missingOsExtMsg(openHr) : openErr);
        return S_OK;
    }

    const int32_t maxProbeFrames = std::clamp(req->dumpRawFrames > 0 ? req->dumpRawFrames : 4, 1, 4);
    std::vector<std::vector<uint8_t>> hwProbeFrames;
    hwProbeFrames.reserve((size_t)maxProbeFrames);
    ComPtr<ID3D11Texture2D> probeStaging;
    bool hwVerified = false;
    int32_t initialDecoded = 0;
    const int32_t needInitial = req->quickCheckOnly ? std::max(8, req->dumpRawFrames) : maxProbeFrames;

    while (!g_stopRequested.load() && initialDecoded < needInitial) {
        DWORD streamIdx = 0, flags = 0;
        LONGLONG ts = 0;
        ComPtr<IMFSample> sample;
        hr = primary.reader->ReadSample((DWORD)MF_SOURCE_READER_FIRST_VIDEO_STREAM, 0, &streamIdx, &flags, &ts, &sample);
        if (FAILED(hr)) {
            CopyUtf8(res->errorMessage, sizeof(res->errorMessage), "MF ReadSample 解码失败: " + FormatHr(hr));
            return S_OK;
        }
        if (flags & MF_SOURCE_READERF_ENDOFSTREAM) {
            if (initialDecoded == 0) {
                CopyUtf8(res->errorMessage, sizeof(res->errorMessage), "MF 解码 0 帧即到达流末尾");
                return S_OK;
            }
            if (!SeekReaderTo100ns(primary.reader.Get(), 0)) break;
            continue;
        }
        if (!sample) continue;

        ComPtr<IMFMediaBuffer> mediaBuf;
        if (SUCCEEDED(sample->GetBufferByIndex(0, &mediaBuf)) && mediaBuf) {
            ComPtr<IMFDXGIBuffer> dxgiBuf;
            if (SUCCEEDED(mediaBuf.As(&dxgiBuf)) && dxgiBuf) {
                ComPtr<ID3D11Texture2D> tex2d;
                UINT subres = 0;
                if (SUCCEEDED(dxgiBuf->GetResource(IID_PPV_ARGS(&tex2d))) && tex2d) {
                    dxgiBuf->GetSubresourceIndex(&subres);
                    if (!hwVerified) {
                        ComPtr<ID3D11Device> texDev;
                        tex2d->GetDevice(&texDev);
                        if (texDev.Get() != primary.device.Get()) {
                            CopyUtf8(res->errorMessage, sizeof(res->errorMessage), "MF 解码纹理不属于目标显卡（已拦截跨卡解码）");
                            return S_OK;
                        }
                        hwVerified = true;
                    }
                    if ((int32_t)hwProbeFrames.size() < maxProbeFrames) {
                        std::vector<uint8_t> memFrame;
                        if (CopyDxgiTextureToMemory(primary.device.Get(), primary.ctx.Get(), tex2d.Get(), subres,
                                                    req->width, req->height, req->chroma, req->bitDepth, memFrame, probeStaging)) {
                            hwProbeFrames.push_back(std::move(memFrame));
                        }
                    }
                }
            }
        }

        if (initialDecoded == 0 && !hwVerified) {
            CopyUtf8(res->errorMessage, sizeof(res->errorMessage), "MF 未返回目标显卡 D3D11 硬件表面（已拦截软件解码回退）");
            return S_OK;
        }
        ++initialDecoded;
    }

    if (!hwVerified || initialDecoded == 0) {
        if (res->errorMessage[0] == '\0')
            CopyUtf8(res->errorMessage, sizeof(res->errorMessage), "原生 D3D11/MF 解码未产出有效硬件帧");
        return S_OK;
    }

    auto verifyPsnrInMemory = [&]() {
        if (!hwProbeFrames.empty()) {
            std::vector<std::vector<uint8_t>> swRefFrames;
            if (DecodeReferenceFramesSwMf(req->inputPathUtf8, req->width, req->height, req->chroma, req->bitDepth,
                                          (int32_t)hwProbeFrames.size(), swRefFrames)) {
                double psnrDb = 0.0;
                if (ComputeFramesPsnrCpu(hwProbeFrames, swRefFrames, req->width, req->height, req->chroma, req->bitDepth, psnrDb)) {
                    res->psnrVerified = 1;
                    res->psnrDb = psnrDb;
                }
            }
        }
    };

    if (req->quickCheckOnly) {
        primary = DecodeWorkerSession{};
        verifyPsnrInMemory();
        res->supported = 1;
        res->hardwareVerified = 1;
        res->frames = initialDecoded;
        res->probeFramesWritten = (int32_t)hwProbeFrames.size();
        res->activeStreams = 1;
        res->elapsedSec = 0.01;
        res->fps = 0.0;
        CopyUtf8(res->note, sizeof(res->note), "原生D3D11/MF快速探针 · Profile=" + profileName);
        return S_OK;
    }

    const bool isRealPlayback = (req->pipelineMode == NATIVE_PIPE_REAL_PLAYBACK);
    constexpr int32_t maxStreams = 32;
    const int32_t wantedStreams = isRealPlayback ? std::clamp(req->streamCount > 0 ? req->streamCount : 4, 1, maxStreams) : 1;
    const double warmupSec = req->warmupSec > 0 ? req->warmupSec : (isRealPlayback ? 3.2 : 0.35);
    const double targetSec = req->durationSec > 0 ? req->durationSec : 2.0;
    const double hardMaxSec = std::max(20.0, warmupSec + targetSec + 12.0);

    // Step 3A: Real-World Multi-Stream Concurrent Hardware Decode + D3D11 VideoProcessor Scaling/Compositing
    if (isRealPlayback) {
        std::vector<std::unique_ptr<DecodeWorkerSession>> sessions;
        sessions.reserve((size_t)wantedStreams);
        sessions.push_back(std::make_unique<DecodeWorkerSession>(std::move(primary)));

        for (int32_t i = 1; i < wantedStreams; ++i) {
            auto extra = std::make_unique<DecodeWorkerSession>();
            HRESULT extraHr = S_OK;
            std::string extraErr;
            // Gracefully cap stream count if low-VRAM GPU runs out of DPB surface memory on additional 8K streams
            if (!OpenHardwareSourceReaderSession(req, wPath, wantedPix, *extra, extraHr, extraErr)) {
                break;
            }
            sessions.push_back(std::move(extra));
        }

        const int32_t activeStreams = (int32_t)sessions.size();
        const LONGLONG dur100ns = sessions[0]->duration100ns;
        // Session 0 continues naturally from frame 4 (no mid-stream seek on active async HEVC/AV1 MFTs);
        // freshly opened sessions 1..N-1 seek to staggered offsets BEFORE their first ReadSample.
        for (int32_t i = 1; i < activeStreams; ++i) {
            LONGLONG offset = (dur100ns > 1'000'000LL) ? ((dur100ns * i) / activeStreams) : 0;
            SeekReaderTo100ns(sessions[i]->reader.Get(), offset, false);
        }

        const int32_t inputFps = RealtimeFps();
        std::atomic<bool> startGate{ false };
        std::atomic<bool> measuring{ false };
        std::atomic<bool> stopWorkers{ false };
        std::atomic<bool> anyVpRendered{ false };
        std::atomic<int64_t> workerTotal[maxStreams]{};
        std::atomic<int64_t> workerMeasured[maxStreams]{};
        std::atomic<bool> workerAlive[maxStreams]{};
        for (int32_t i = 0; i < activeStreams; ++i) workerAlive[i].store(true);

        std::vector<std::thread> threads;
        threads.reserve((size_t)activeStreams);

        for (int32_t idx = 0; idx < activeStreams; ++idx) {
            threads.emplace_back([&, idx]() {
                ScopedComMf workerCom;
                auto* sess = sessions[idx].get();
                VideoProcessorRenderSink vpSink;
                ComPtr<ID3D11Texture2D> stagingTex;
                volatile uint8_t sink = 0;

                while (!startGate.load(std::memory_order_acquire) && !stopWorkers.load(std::memory_order_relaxed)) {
                    YieldProcessor();
                }

                const auto inputStart = std::chrono::steady_clock::now();
                while (!stopWorkers.load(std::memory_order_relaxed) && !g_stopRequested.load(std::memory_order_relaxed)) {
                    if (inputFps > 0) {
                        const auto frame = workerTotal[idx].load(std::memory_order_relaxed);
                        std::this_thread::sleep_until(inputStart + std::chrono::nanoseconds(frame * 1000000000LL / inputFps));
                        if (stopWorkers.load()) break;
                    } else if (!req->zeroCopy && activeStreams > 1) {
                        int64_t myProg = workerTotal[idx].load(std::memory_order_relaxed);
                        for (int waitSlice = 0; waitSlice < 16 && !stopWorkers.load(std::memory_order_relaxed); ++waitSlice) {
                            int64_t minProg = myProg;
                            for (int32_t j = 0; j < activeStreams; ++j) {
                                if (workerAlive[j].load(std::memory_order_relaxed)) {
                                    minProg = std::min(minProg, workerTotal[j].load(std::memory_order_relaxed));
                                }
                            }
                            if (myProg - minProg < 3) break;
                            std::this_thread::sleep_for(std::chrono::microseconds(500));
                        }
                    }

                    DWORD sIdx = 0, flags = 0;
                    LONGLONG ts = 0;
                    ComPtr<IMFSample> sample;
                    HRESULT rhr = sess->reader->ReadSample((DWORD)MF_SOURCE_READER_FIRST_VIDEO_STREAM, 0, &sIdx, &flags, &ts, &sample);
                    if (FAILED(rhr)) {
                        break;
                    }
                    if (flags & MF_SOURCE_READERF_ENDOFSTREAM) {
                        vpSink.ClearInputCache();
                        if (!SeekReaderTo100ns(sess->reader.Get(), 0)) break;
                        continue;
                    }
                    if (flags & MF_SOURCE_READERF_CURRENTMEDIATYPECHANGED) {
                        vpSink.ClearInputCache();
                    }
                    if (!sample) continue;

                    ComPtr<IMFMediaBuffer> mediaBuf;
                    if (req->zeroCopy) {
                        ComPtr<IMFDXGIBuffer> surface;
                        if (FAILED(sample->GetBufferByIndex(0, &mediaBuf)) || !mediaBuf ||
                            FAILED(mediaBuf.As(&surface)) || !surface) break;
                    } else if (SUCCEEDED(sample->GetBufferByIndex(0, &mediaBuf)) && mediaBuf) {
                        ComPtr<IMFDXGIBuffer> dxgiBuf;
                        if (SUCCEEDED(mediaBuf.As(&dxgiBuf)) && dxgiBuf) {
                            ComPtr<ID3D11Texture2D> tex2d;
                            UINT subres = 0;
                            if (SUCCEEDED(dxgiBuf->GetResource(IID_PPV_ARGS(&tex2d))) && tex2d) {
                                dxgiBuf->GetSubresourceIndex(&subres);
                                bool usedVp = false;
                                vpSink.RenderOrConsumeFrame(
                                    sess->device.Get(), sess->ctx.Get(), tex2d.Get(), subres,
                                    req->width, req->height, stagingTex, sink, usedVp);
                                if (usedVp) anyVpRendered.store(true, std::memory_order_relaxed);
                            }
                        }
                    }

                    workerTotal[idx].fetch_add(1, std::memory_order_relaxed);
                    if (measuring.load(std::memory_order_acquire)) {
                        workerMeasured[idx].fetch_add(1, std::memory_order_relaxed);
                    }
                }
                workerAlive[idx].store(false, std::memory_order_relaxed);
            });
        }

        auto tStart = std::chrono::steady_clock::now();
        auto tMeasureStart = tStart;
        auto tMeasureEnd = tStart;
        startGate.store(true, std::memory_order_release);
        bool didMeasure = false;
        int64_t lastProgressFrames = 0;
        double lastProgressTime = 0;

        while (!g_stopRequested.load(std::memory_order_relaxed)) {
            std::this_thread::sleep_for(std::chrono::milliseconds(15));
            auto now = std::chrono::steady_clock::now();
            double totalElapsed = std::chrono::duration<double>(now - tStart).count();
            if (totalElapsed - lastProgressTime > hardMaxSec) break;

            bool anyAlive = false;
            int64_t sumTotal = 0;
            for (int32_t i = 0; i < activeStreams; ++i) {
                if (workerAlive[i].load(std::memory_order_relaxed)) anyAlive = true;
                sumTotal += workerTotal[i].load(std::memory_order_relaxed);
            }
            if (!anyAlive) break;
            if (sumTotal > lastProgressFrames) {
                lastProgressTime = totalElapsed;
                lastProgressFrames = sumTotal;
            }

            if (!didMeasure) {
                if (totalElapsed >= warmupSec && sumTotal >= (int64_t)activeStreams * 4) {
                    tMeasureStart = now;
                    for (int32_t i = 0; i < activeStreams; ++i)
                        workerMeasured[i].store(0, std::memory_order_relaxed);
                    measuring.store(true, std::memory_order_release);
                    didMeasure = true;
                    NotifyMeasurement(1);
                }
            } else {
                double mElapsed = std::chrono::duration<double>(now - tMeasureStart).count();
                int64_t progress = 0;
                for (int32_t i = 0; i < activeStreams; ++i) progress += workerMeasured[i].load();
                if (inputFps > 0) {
                    auto minimum = workerMeasured[0].load();
                    for (int i = 1; i < activeStreams; ++i) minimum = std::min(minimum, workerMeasured[i].load());
                    NotifyMeasurement(4, minimum);
                }
                const int decision = MeasurementDecision(mElapsed, progress, targetSec);
                if (decision == 2) {
                    measuring.store(false, std::memory_order_release);
                    NotifyMeasurement(0);
                    didMeasure = false;
                } else if (decision == 1) {
                    tMeasureEnd = now;
                    break;
                }
            }
        }

        if (didMeasure && tMeasureEnd <= tMeasureStart) {
            tMeasureEnd = std::chrono::steady_clock::now();
        }

        measuring.store(false, std::memory_order_release);
        stopWorkers.store(true, std::memory_order_release);
        if (didMeasure) NotifyMeasurement(0);
        for (auto& th : threads) {
            if (th.joinable()) th.join();
        }

        int64_t sumTotalFrames = 0;
        int64_t sumMeasuredFrames = 0;
        int64_t slowestFrames = workerMeasured[0].load();
        for (int32_t i = 0; i < activeStreams; ++i) {
            sumTotalFrames += workerTotal[i].load();
            sumMeasuredFrames += workerMeasured[i].load();
            slowestFrames = std::min(slowestFrames, workerMeasured[i].load());
        }

        if (didMeasure) NotifyMeasurement(2, slowestFrames);
        sessions.clear();
        verifyPsnrInMemory();

        if (sumTotalFrames <= 0) {
            CopyUtf8(res->errorMessage, sizeof(res->errorMessage), "多路原生硬解+渲染未产出有效帧");
            return S_OK;
        }

        double elapsed = (didMeasure && sumMeasuredFrames > 0)
            ? std::chrono::duration<double>(tMeasureEnd - tMeasureStart).count()
            : std::chrono::duration<double>(std::chrono::steady_clock::now() - tStart).count();
        if (elapsed <= 0.001) elapsed = 0.001;
        int32_t finalFrames = (int32_t)((didMeasure && sumMeasuredFrames > 0) ? sumMeasuredFrames : sumTotalFrames);

        res->supported = 1;
        res->hardwareVerified = 1;
        res->frames = finalFrames;
        res->probeFramesWritten = (int32_t)hwProbeFrames.size();
        res->activeStreams = activeStreams;
        res->vpRendered = anyVpRendered.load() ? 1 : 0;
        res->elapsedSec = elapsed;
        res->fps = finalFrames / elapsed;

        std::string vpTag = req->zeroCopy ? "显存零拷回" : anyVpRendered.load() ? "VP硬件缩放渲染合成" : "显存回读合成";
        CopyUtf8(res->note, sizeof(res->note),
            "原生D3D11/MF·" + std::to_string(activeStreams) + "路错峰并发+" + vpTag + " · Profile=" + profileName);
        return S_OK;
    }

    // Step 3B: Classic Single-Stream Benchmark (GpuOnly Zero-Copy or Platform Readback)
    // Continue naturally from primary.reader without mid-stream seek (avoids async HEVC/AV1 MFT seek stall)
    ComPtr<ID3D11Texture2D> stagingTex;
    volatile uint8_t readbackSink = 0;
    int32_t totalDecoded = initialDecoded;
    int32_t measuredFrames = 0;
    bool measuring = false;

    auto tStart = std::chrono::steady_clock::now();
    auto tMeasureStart = tStart;
    auto tMeasureEnd = tStart;

    while (!g_stopRequested.load()) {
        auto now = std::chrono::steady_clock::now();
        double totalElapsed = std::chrono::duration<double>(now - tStart).count();
        if (!measuring && totalElapsed > hardMaxSec) break;

        DWORD streamIdx = 0, flags = 0;
        LONGLONG ts = 0;
        ComPtr<IMFSample> sample;
        hr = primary.reader->ReadSample((DWORD)MF_SOURCE_READER_FIRST_VIDEO_STREAM, 0, &streamIdx, &flags, &ts, &sample);
        if (FAILED(hr)) {
            CopyUtf8(res->errorMessage, sizeof(res->errorMessage), "MF ReadSample 解码失败: " + FormatHr(hr));
            return S_OK;
        }

        if (flags & MF_SOURCE_READERF_ENDOFSTREAM) {
            if (!SeekReaderTo100ns(primary.reader.Get(), 0)) break;
            continue;
        }
        if (!sample) continue;

        if (!req->zeroCopy && measuring) {
            ComPtr<IMFMediaBuffer> mediaBuf;
            if (SUCCEEDED(sample->GetBufferByIndex(0, &mediaBuf)) && mediaBuf) {
                ComPtr<IMFDXGIBuffer> dxgiBuf;
                if (SUCCEEDED(mediaBuf.As(&dxgiBuf)) && dxgiBuf) {
                    ComPtr<ID3D11Texture2D> tex2d;
                    UINT subres = 0;
                    if (SUCCEEDED(dxgiBuf->GetResource(IID_PPV_ARGS(&tex2d))) && tex2d) {
                        dxgiBuf->GetSubresourceIndex(&subres);
                        ReadbackTextureOnce(primary.device.Get(), primary.ctx.Get(), tex2d.Get(), subres, stagingTex, readbackSink);
                    }
                }
            }
        }

        ++totalDecoded;
        now = std::chrono::steady_clock::now();

        if (!measuring) {
            double warmElapsed = std::chrono::duration<double>(now - tStart).count();
            if (warmElapsed >= warmupSec && totalDecoded >= 8) {
                measuring = true;
                NotifyMeasurement(1);
                tMeasureStart = now;
                measuredFrames = 0;
            }
        } else {
            ++measuredFrames;
            double mElapsed = std::chrono::duration<double>(now - tMeasureStart).count();
            const int decision = MeasurementDecision(mElapsed, measuredFrames, targetSec);
            if (decision == 2) {
                NotifyMeasurement(0);
                measuredFrames = 0;
                tMeasureStart = now;
                NotifyMeasurement(1);
            } else if (decision == 1) {
                tMeasureEnd = now;
                break;
            }
        }
    }

    if (measuring) NotifyMeasurement(0);
    double elapsed = measuring
        ? std::chrono::duration<double>(tMeasureEnd - tMeasureStart).count()
        : std::chrono::duration<double>(std::chrono::steady_clock::now() - tStart).count();
    if (elapsed <= 0.001) elapsed = 0.001;
    int finalFrames = measuring ? measuredFrames : totalDecoded;

    primary = DecodeWorkerSession{};
    verifyPsnrInMemory();

    res->supported = 1;
    res->hardwareVerified = 1;
    res->frames = finalFrames;
    res->probeFramesWritten = (int32_t)hwProbeFrames.size();
    res->activeStreams = 1;
    res->vpRendered = 0;
    res->elapsedSec = elapsed;
    res->fps = finalFrames / elapsed;

    std::string modeTag = req->zeroCopy ? "原生D3D11/MF·单流显存零拷回" : "原生D3D11/MF·单流平台拷回内存";
    CopyUtf8(res->note, sizeof(res->note), modeTag + " · Profile=" + profileName);
    return S_OK;
}
