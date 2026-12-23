#include "DxgiD3d11Helper.h"
#include <mferror.h>
#include <chrono>
#include <thread>
#include <memory>

static HRESULT SetCodecApiUint32(ICodecAPI* api, const GUID* prop, UINT32 value) {
    if (!api) return E_NOINTERFACE;
    VARIANT v;
    VariantInit(&v);
    v.vt = VT_UI4;
    v.ulVal = value;
    return api->SetValue(prop, &v);
}

static bool CreateRingSamples(
    ID3D11Device* dev,
    int32_t width,
    int32_t height,
    int32_t chroma,
    int32_t bitDepth,
    bool zeroCopy,
    int32_t ringCount,
    std::vector<ComPtr<ID3D11Texture2D>>& outTextures,
    std::vector<std::vector<uint8_t>>& outRamFrames,
    uint32_t& outRowPitch,
    std::string& outError)
{
    DXGI_FORMAT fmt = GetTargetDxgiFormat(chroma, bitDepth);
    outTextures.clear();
    outRamFrames.clear();
    outRamFrames.resize(ringCount);
    outRowPitch = 0;

    for (int i = 0; i < ringCount; ++i) {
        uint32_t rowPitch = 0;
        FillDynamicTestFrame(width, height, chroma, bitDepth, i, outRamFrames[i], rowPitch);
        outRowPitch = rowPitch;

        if (zeroCopy) {
            D3D11_TEXTURE2D_DESC td{};
            td.Width = (UINT)width;
            td.Height = (UINT)height;
            td.MipLevels = 1;
            td.ArraySize = 1;
            td.Format = fmt;
            td.SampleDesc.Count = 1;
            td.Usage = D3D11_USAGE_DEFAULT;
            td.BindFlags = D3D11_BIND_SHADER_RESOURCE;

            D3D11_SUBRESOURCE_DATA initData{};
            initData.pSysMem = outRamFrames[i].data();
            initData.SysMemPitch = rowPitch;

            ComPtr<ID3D11Texture2D> tex;
            HRESULT hr = dev->CreateTexture2D(&td, &initData, &tex);
            if (FAILED(hr)) {
                // Retry without BindFlags (some drivers disallow SRV on Y210/Y410/P010)
                td.BindFlags = 0;
                hr = dev->CreateTexture2D(&td, &initData, &tex);
                if (FAILED(hr)) {
                    outError = "创建显存零拷贝测试纹理失败: " + FormatHr(hr);
                    return false;
                }
            }
            outTextures.push_back(tex);
        }
    }
    return true;
}

static HRESULT BuildInputSample(
    bool zeroCopy,
    int32_t ringIdx,
    int64_t frameIndex,
    int32_t fps,
    const std::vector<ComPtr<ID3D11Texture2D>>& textures,
    const std::vector<std::vector<uint8_t>>& ramFrames,
    ComPtr<IMFSample>& outSample)
{
    HRESULT hr = MFCreateSample(&outSample);
    if (FAILED(hr)) return hr;

    ComPtr<IMFMediaBuffer> buf;
    if (zeroCopy) {
        hr = MFCreateDXGISurfaceBuffer(__uuidof(ID3D11Texture2D), textures[ringIdx].Get(), 0, FALSE, &buf);
        if (FAILED(hr)) return hr;
        ComPtr<IMF2DBuffer> buf2d;
        if (SUCCEEDED(buf.As(&buf2d)) && buf2d) {
            DWORD len = 0;
            if (SUCCEEDED(buf2d->GetContiguousLength(&len)) && len > 0) {
                buf->SetCurrentLength(len);
            }
        }
    } else {
        const auto& raw = ramFrames[ringIdx];
        hr = MFCreateMemoryBuffer((DWORD)raw.size(), &buf);
        if (FAILED(hr)) return hr;
        BYTE* dst = nullptr;
        hr = buf->Lock(&dst, nullptr, nullptr);
        if (FAILED(hr)) return hr;
        memcpy(dst, raw.data(), raw.size());
        buf->Unlock();
        buf->SetCurrentLength((DWORD)raw.size());
    }

    outSample->AddBuffer(buf.Get());
    LONGLONG dur = 10'000'000LL / std::max(1, fps);
    outSample->SetSampleTime(frameIndex * dur);
    outSample->SetSampleDuration(dur);
    return S_OK;
}

namespace {

struct EncodeWorkerSession {
    ComPtr<IDXGIAdapter1> adapter;
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> ctx;
    ComPtr<IMFDXGIDeviceManager> dxgiMgr;
    ComPtr<IMFTransform> mft;
    ComPtr<IMFActivate> activate;
    std::string mftName;
    bool isAsync = false;
    bool mftProvidesSamples = false;
    DWORD outCbSize = 0;
    bool useGpuUploadSurface = false;
    std::vector<ComPtr<ID3D11Texture2D>> uploadTexRing;

    ~EncodeWorkerSession() {
        if (mft) {
            mft->ProcessMessage(MFT_MESSAGE_NOTIFY_END_OF_STREAM, 0);
            mft->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, 0);
            mft.Reset();
        }
        if (activate) {
            activate->ShutdownObject();
            activate.Reset();
        }
    }
};

static bool OpenHardwareEncoderSession(
    const NativeEncodeRequest* req,
    int32_t sessionIndex,
    EncodeWorkerSession& sess,
    std::string& outErr)
{
    uint32_t vendorId = 0;
    std::string adapterName;
    HRESULT hr = CreateD3d11DeviceForAdapter(
        req->luidLow, req->luidHigh, req->dxgiIndex,
        sess.adapter, sess.device, sess.ctx, vendorId, adapterName, outErr);
    if (FAILED(hr)) return false;

    DXGI_ADAPTER_DESC1 adDesc{};
    LUID adapterLuid{};
    if (sess.adapter && SUCCEEDED(sess.adapter->GetDesc1(&adDesc))) {
        adapterLuid = adDesc.AdapterLuid;
    }

    UINT resetToken = 0;
    if (FAILED(MFCreateDXGIDeviceManager(&resetToken, &sess.dxgiMgr)) ||
        FAILED(sess.dxgiMgr->ResetDevice(sess.device.Get(), resetToken))) {
        outErr = "创建 IMFDXGIDeviceManager 失败";
        return false;
    }

    hr = FindAndActivateHwEncoderMft(
        vendorId, adapterLuid, sess.dxgiMgr.Get(), req->codecId,
        sess.mft, sess.activate, sess.mftName, sess.isAsync, outErr, sessionIndex);
    if (FAILED(hr) || !sess.mft) return false;

    GUID outSub = GetMfVideoSubtypeForCodec(req->codecId);
    ComPtr<IMFMediaType> outType;
    MFCreateMediaType(&outType);
    outType->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
    outType->SetGUID(MF_MT_SUBTYPE, outSub);
    MFSetAttributeSize(outType.Get(), MF_MT_FRAME_SIZE, (UINT32)req->width, (UINT32)req->height);
    MFSetAttributeRatio(outType.Get(), MF_MT_FRAME_RATE, (UINT32)std::max(1, req->fps), 1);
    MFSetAttributeRatio(outType.Get(), MF_MT_PIXEL_ASPECT_RATIO, 1, 1);
    outType->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
    outType->SetUINT32(MF_MT_AVG_BITRATE, (UINT32)std::max(1'000'000, req->targetBitrateBps));

    if (req->codecId == CODEC_HEVC) {
        if (req->chroma == CHROMA_420 && req->bitDepth == 10)
            outType->SetUINT32(MF_MT_MPEG2_PROFILE, eAVEncH265VProfile_Main_420_10);
        else if (req->chroma == CHROMA_420 && req->bitDepth == 8)
            outType->SetUINT32(MF_MT_MPEG2_PROFILE, eAVEncH265VProfile_Main_420_8);
    } else if (req->codecId == CODEC_H264 && req->chroma == CHROMA_420 && req->bitDepth == 8) {
        outType->SetUINT32(MF_MT_MPEG2_PROFILE, eAVEncH264VProfile_High);
    }

    hr = sess.mft->SetOutputType(0, outType.Get(), 0);
    if (FAILED(hr)) {
        outType->DeleteItem(MF_MT_MPEG2_PROFILE);
        hr = sess.mft->SetOutputType(0, outType.Get(), 0);
        if (FAILED(hr)) {
            outErr = "硬件 MFT 拒绝输出规格 (" + std::to_string(req->width) + "x" + std::to_string(req->height) + "): " + FormatHr(hr);
            return false;
        }
    }

    GUID inSub = GetMfVideoSubtypeForPixel(req->chroma, req->bitDepth);
    ComPtr<IMFMediaType> inType;
    MFCreateMediaType(&inType);
    inType->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
    inType->SetGUID(MF_MT_SUBTYPE, inSub);
    MFSetAttributeSize(inType.Get(), MF_MT_FRAME_SIZE, (UINT32)req->width, (UINT32)req->height);
    MFSetAttributeRatio(inType.Get(), MF_MT_FRAME_RATE, (UINT32)std::max(1, req->fps), 1);
    MFSetAttributeRatio(inType.Get(), MF_MT_PIXEL_ASPECT_RATIO, 1, 1);
    inType->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);

    hr = sess.mft->SetInputType(0, inType.Get(), 0);
    if (FAILED(hr)) {
        outErr = "硬件 MFT 不支持该输入像素格式 (" + std::to_string(req->chroma) + " " + std::to_string(req->bitDepth) + "-bit): " + FormatHr(hr);
        return false;
    }

    ComPtr<ICodecAPI> codecApi;
    if (SUCCEEDED(sess.mft.As(&codecApi)) && codecApi) {
        UINT32 meanBps = (UINT32)std::max(1'000'000, req->targetBitrateBps);
        UINT32 maxBps = req->uniformBitrate
            ? (UINT32)std::min<uint64_t>(0x7FFFFFFFu, (uint64_t)meanBps * 5 / 4)
            : (UINT32)std::min<uint64_t>(0x7FFFFFFFu, (uint64_t)meanBps * 3 / 2);
        UINT32 bufBps = (UINT32)std::min<uint64_t>(0x7FFFFFFFu, (uint64_t)meanBps * 3 / 2);
        if (req->uniformBitrate) {
            if (FAILED(SetCodecApiUint32(codecApi.Get(), &CODECAPI_AVEncCommonRateControlMode, eAVEncCommonRateControlMode_PeakConstrainedVBR)))
                SetCodecApiUint32(codecApi.Get(), &CODECAPI_AVEncCommonRateControlMode, eAVEncCommonRateControlMode_UnconstrainedVBR);
        } else {
            if (FAILED(SetCodecApiUint32(codecApi.Get(), &CODECAPI_AVEncCommonRateControlMode, eAVEncCommonRateControlMode_UnconstrainedVBR)))
                SetCodecApiUint32(codecApi.Get(), &CODECAPI_AVEncCommonRateControlMode, eAVEncCommonRateControlMode_PeakConstrainedVBR);
        }
        SetCodecApiUint32(codecApi.Get(), &CODECAPI_AVEncCommonMeanBitRate, meanBps);
        SetCodecApiUint32(codecApi.Get(), &CODECAPI_AVEncCommonMaxBitRate, maxBps);
        SetCodecApiUint32(codecApi.Get(), &CODECAPI_AVEncCommonBufferSize, bufBps);
        SetCodecApiUint32(codecApi.Get(), &CODECAPI_AVEncCommonQualityVsSpeed, (UINT32)std::clamp(req->qualityVsSpeed, 0, 100));
        SetCodecApiUint32(codecApi.Get(), &CODECAPI_AVEncMPVGOPSize, (UINT32)std::max(30, req->fps * 2));
    }

    // Create 8-frame (4-frame at 8K) dynamic GPU upload surface ring so async hardware lookahead/B-frame queues never stall on in-flight input textures
    const int32_t uploadRingLen = (req->width >= 7680 || req->height >= 4320) ? 4 : 8;
    DXGI_FORMAT dxgiFmt = GetTargetDxgiFormat(req->chroma, req->bitDepth);
    D3D11_TEXTURE2D_DESC td{};
    td.Width = (UINT)req->width;
    td.Height = (UINT)req->height;
    td.MipLevels = 1;
    td.ArraySize = 1;
    td.Format = dxgiFmt;
    td.SampleDesc.Count = 1;
    td.Usage = D3D11_USAGE_DEFAULT;
    td.BindFlags = D3D11_BIND_SHADER_RESOURCE;

    auto tryAllocRing = [&](UINT bindFlags) -> bool {
        td.BindFlags = bindFlags;
        sess.uploadTexRing.clear();
        sess.uploadTexRing.resize((size_t)uploadRingLen);
        for (int32_t k = 0; k < uploadRingLen; ++k) {
            if (FAILED(sess.device->CreateTexture2D(&td, nullptr, &sess.uploadTexRing[k]))) {
                sess.uploadTexRing.clear();
                return false;
            }
        }
        return true;
    };

    if (tryAllocRing(D3D11_BIND_SHADER_RESOURCE) || tryAllocRing(0)) {
        sess.useGpuUploadSurface = true;
    }

    hr = sess.mft->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0);
    if (FAILED(hr)) {
        outErr = "MFT_MESSAGE_NOTIFY_BEGIN_STREAMING 失败: " + FormatHr(hr);
        return false;
    }
    sess.mft->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);

    MFT_OUTPUT_STREAM_INFO osi{};
    sess.mft->GetOutputStreamInfo(0, &osi);
    sess.mftProvidesSamples = (osi.dwFlags & (MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES)) != 0;
    sess.outCbSize = osi.cbSize;
    return true;
}

static HRESULT BuildDynamicUploadSample(
    EncodeWorkerSession& sess,
    const std::vector<uint8_t>& rawFrame,
    uint32_t rowPitch,
    int64_t submittedIdx,
    int32_t fps,
    ComPtr<IMFSample>& outSample)
{
    HRESULT hr = MFCreateSample(&outSample);
    if (FAILED(hr)) return hr;

    ComPtr<IMFMediaBuffer> buf;
    if (sess.useGpuUploadSurface && !sess.uploadTexRing.empty()) {
        ID3D11Texture2D* tex = sess.uploadTexRing[(size_t)(submittedIdx % (int64_t)sess.uploadTexRing.size())].Get();
        sess.ctx->UpdateSubresource(tex, 0, nullptr, rawFrame.data(), rowPitch, 0);
        if (SUCCEEDED(MFCreateDXGISurfaceBuffer(__uuidof(ID3D11Texture2D), tex, 0, FALSE, &buf)) && buf) {
            ComPtr<IMF2DBuffer> buf2d;
            if (SUCCEEDED(buf.As(&buf2d)) && buf2d) {
                DWORD len = 0;
                if (SUCCEEDED(buf2d->GetContiguousLength(&len)) && len > 0)
                    buf->SetCurrentLength(len);
            }
        } else {
            sess.useGpuUploadSurface = false;
        }
    }

    if (!buf) {
        hr = MFCreateMemoryBuffer((DWORD)rawFrame.size(), &buf);
        if (FAILED(hr)) return hr;
        BYTE* dst = nullptr;
        hr = buf->Lock(&dst, nullptr, nullptr);
        if (FAILED(hr)) return hr;
        memcpy(dst, rawFrame.data(), rawFrame.size());
        buf->Unlock();
        buf->SetCurrentLength((DWORD)rawFrame.size());
    }

    outSample->AddBuffer(buf.Get());
    LONGLONG dur = 10'000'000LL / std::max(1, fps);
    outSample->SetSampleTime(submittedIdx * dur);
    outSample->SetSampleDuration(dur);
    return S_OK;
}

} // namespace

static int32_t RunSingleStreamMfEncodeCore(
    const NativeEncodeRequest* req,
    NativeBenchResult* res,
    std::vector<std::vector<uint8_t>>* outSharedRamRing = nullptr,
    uint32_t* outRowPitch = nullptr)
{
    ComPtr<IDXGIAdapter1> adapter;
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> ctx;
    uint32_t vendorId = 0;
    std::string adapterName, err;

    HRESULT hr = CreateD3d11DeviceForAdapter(
        req->luidLow, req->luidHigh, req->dxgiIndex,
        adapter, device, ctx, vendorId, adapterName, err);
    if (FAILED(hr)) {
        CopyUtf8(res->errorMessage, sizeof(res->errorMessage), err);
        return hr;
    }

    DXGI_ADAPTER_DESC1 adDesc{};
    LUID adapterLuid{};
    if (adapter && SUCCEEDED(adapter->GetDesc1(&adDesc))) {
        adapterLuid = adDesc.AdapterLuid;
    }

    UINT resetToken = 0;
    ComPtr<IMFDXGIDeviceManager> dxgiMgr;
    hr = MFCreateDXGIDeviceManager(&resetToken, &dxgiMgr);
    if (FAILED(hr) || FAILED(hr = dxgiMgr->ResetDevice(device.Get(), resetToken))) {
        CopyUtf8(res->errorMessage, sizeof(res->errorMessage), "创建 IMFDXGIDeviceManager 失败: " + FormatHr(hr));
        return hr;
    }

    ComPtr<IMFActivate> mftActivate;
    struct ScopedMftShutdown {
        ComPtr<IMFTransform>* mftPtr = nullptr;
        ComPtr<IMFActivate>* actPtr = nullptr;
        ~ScopedMftShutdown() {
            if (mftPtr) mftPtr->Reset();
            if (actPtr && *actPtr) {
                (*actPtr)->ShutdownObject();
                actPtr->Reset();
            }
        }
    };

    ComPtr<IMFTransform> mft;
    ScopedMftShutdown mftGuard{ &mft, &mftActivate };
    std::string mftName;
    bool isAsync = false;
    hr = FindAndActivateHwEncoderMft(vendorId, adapterLuid, dxgiMgr.Get(), req->codecId, mft, mftActivate, mftName, isAsync, err);
    if (FAILED(hr) || !mft) {
        CopyUtf8(res->toolName, sizeof(res->toolName), std::string(GetCodecShortName(req->codecId)) + " (MF HW)");
        CopyUtf8(res->errorMessage, sizeof(res->errorMessage), err);
        return S_OK;
    }

    CopyUtf8(res->toolName, sizeof(res->toolName), mftName);

    GUID outSub = GetMfVideoSubtypeForCodec(req->codecId);
    ComPtr<IMFMediaType> outType;
    MFCreateMediaType(&outType);
    outType->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
    outType->SetGUID(MF_MT_SUBTYPE, outSub);
    MFSetAttributeSize(outType.Get(), MF_MT_FRAME_SIZE, (UINT32)req->width, (UINT32)req->height);
    MFSetAttributeRatio(outType.Get(), MF_MT_FRAME_RATE, (UINT32)std::max(1, req->fps), 1);
    MFSetAttributeRatio(outType.Get(), MF_MT_PIXEL_ASPECT_RATIO, 1, 1);
    outType->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
    outType->SetUINT32(MF_MT_AVG_BITRATE, (UINT32)std::max(1'000'000, req->targetBitrateBps));

    if (req->codecId == CODEC_HEVC) {
        if (req->chroma == CHROMA_420 && req->bitDepth == 10)
            outType->SetUINT32(MF_MT_MPEG2_PROFILE, eAVEncH265VProfile_Main_420_10);
        else if (req->chroma == CHROMA_420 && req->bitDepth == 8)
            outType->SetUINT32(MF_MT_MPEG2_PROFILE, eAVEncH265VProfile_Main_420_8);
    } else if (req->codecId == CODEC_H264 && req->chroma == CHROMA_420 && req->bitDepth == 8) {
        outType->SetUINT32(MF_MT_MPEG2_PROFILE, eAVEncH264VProfile_High);
    }

    hr = mft->SetOutputType(0, outType.Get(), 0);
    if (FAILED(hr)) {
        outType->DeleteItem(MF_MT_MPEG2_PROFILE);
        hr = mft->SetOutputType(0, outType.Get(), 0);
        if (FAILED(hr)) {
            CopyUtf8(res->errorMessage, sizeof(res->errorMessage), "硬件 MFT 拒绝输出规格 (" + std::to_string(req->width) + "x" + std::to_string(req->height) + "): " + FormatHr(hr));
            return S_OK;
        }
    }

    GUID inSub = GetMfVideoSubtypeForPixel(req->chroma, req->bitDepth);
    ComPtr<IMFMediaType> inType;
    MFCreateMediaType(&inType);
    inType->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
    inType->SetGUID(MF_MT_SUBTYPE, inSub);
    MFSetAttributeSize(inType.Get(), MF_MT_FRAME_SIZE, (UINT32)req->width, (UINT32)req->height);
    MFSetAttributeRatio(inType.Get(), MF_MT_FRAME_RATE, (UINT32)std::max(1, req->fps), 1);
    MFSetAttributeRatio(inType.Get(), MF_MT_PIXEL_ASPECT_RATIO, 1, 1);
    inType->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);

    hr = mft->SetInputType(0, inType.Get(), 0);
    if (FAILED(hr)) {
        CopyUtf8(res->errorMessage, sizeof(res->errorMessage), "硬件 MFT 不支持该输入像素格式 (" + std::to_string(req->chroma) + " " + std::to_string(req->bitDepth) + "-bit): " + FormatHr(hr));
        return S_OK;
    }

    ComPtr<ICodecAPI> codecApi;
    if (SUCCEEDED(mft.As(&codecApi)) && codecApi) {
        UINT32 meanBps = (UINT32)std::max(1'000'000, req->targetBitrateBps);
        UINT32 maxBps = req->uniformBitrate
            ? (UINT32)std::min<uint64_t>(0x7FFFFFFFu, (uint64_t)meanBps * 5 / 4)
            : (UINT32)std::min<uint64_t>(0x7FFFFFFFu, (uint64_t)meanBps * 3 / 2);
        UINT32 bufBps = (UINT32)std::min<uint64_t>(0x7FFFFFFFu, (uint64_t)meanBps * 3 / 2);
        if (req->uniformBitrate) {
            if (FAILED(SetCodecApiUint32(codecApi.Get(), &CODECAPI_AVEncCommonRateControlMode, eAVEncCommonRateControlMode_PeakConstrainedVBR)))
                SetCodecApiUint32(codecApi.Get(), &CODECAPI_AVEncCommonRateControlMode, eAVEncCommonRateControlMode_UnconstrainedVBR);
        } else {
            if (FAILED(SetCodecApiUint32(codecApi.Get(), &CODECAPI_AVEncCommonRateControlMode, eAVEncCommonRateControlMode_UnconstrainedVBR)))
                SetCodecApiUint32(codecApi.Get(), &CODECAPI_AVEncCommonRateControlMode, eAVEncCommonRateControlMode_PeakConstrainedVBR);
        }
        SetCodecApiUint32(codecApi.Get(), &CODECAPI_AVEncCommonMeanBitRate, meanBps);
        SetCodecApiUint32(codecApi.Get(), &CODECAPI_AVEncCommonMaxBitRate, maxBps);
        SetCodecApiUint32(codecApi.Get(), &CODECAPI_AVEncCommonBufferSize, bufBps);
        SetCodecApiUint32(codecApi.Get(), &CODECAPI_AVEncCommonQualityVsSpeed, (UINT32)std::clamp(req->qualityVsSpeed, 0, 100));
        SetCodecApiUint32(codecApi.Get(), &CODECAPI_AVEncMPVGOPSize, (UINT32)std::max(30, req->fps * 2));
    }

    int32_t ringCount = (req->width >= 7680 || req->height >= 4320) ? 6 : 12;
    bool useZeroCopy = (req->zeroCopy != 0);
    std::vector<ComPtr<ID3D11Texture2D>> vramRing;
    std::vector<std::vector<uint8_t>> ramRing;
    uint32_t rowPitch = 0;
    if (!CreateRingSamples(device.Get(), req->width, req->height, req->chroma, req->bitDepth, useZeroCopy, ringCount, vramRing, ramRing, rowPitch, err)) {
        if (useZeroCopy) {
            useZeroCopy = false;
            if (!CreateRingSamples(device.Get(), req->width, req->height, req->chroma, req->bitDepth, false, ringCount, vramRing, ramRing, rowPitch, err)) {
                CopyUtf8(res->errorMessage, sizeof(res->errorMessage), err);
                return S_OK;
            }
        } else {
            CopyUtf8(res->errorMessage, sizeof(res->errorMessage), err);
            return S_OK;
        }
    }

    hr = mft->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0);
    if (FAILED(hr)) {
        CopyUtf8(res->errorMessage, sizeof(res->errorMessage), "MFT_MESSAGE_NOTIFY_BEGIN_STREAMING 失败: " + FormatHr(hr));
        return S_OK;
    }
    mft->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);

    MFT_OUTPUT_STREAM_INFO outStreamInfo{};
    mft->GetOutputStreamInfo(0, &outStreamInfo);
    bool mftProvidesSamples = (outStreamInfo.dwFlags & (MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES)) != 0;

    const int32_t maxProbePackets = std::clamp(req->probeFrames > 0 ? req->probeFrames : 8, 1, 8);
    std::vector<std::vector<uint8_t>> probePackets;
    probePackets.reserve((size_t)maxProbePackets);

    const double warmupSec = req->warmupSec > 0 ? req->warmupSec : 0.35;
    const double targetSec = req->quickCheckOnly ? 0.35 : (req->durationSec > 0 ? req->durationSec : 2.0);
    const double hardMaxSec = std::max(16.0, warmupSec + targetSec + 10.0);

    int64_t submitted = 0;
    int32_t outputTotal = 0;
    int32_t probeWritten = 0;
    int32_t measuredFrames = 0;
    uint64_t measuredBytes = 0;
    uint64_t totalBytes = 0;
    bool measuring = false;
    bool bitstreamFormatVerified = false;
    bool bitstreamFormatMismatch = false;

    auto tStart = std::chrono::steady_clock::now();
    auto tMeasureStart = tStart;
    auto tMeasureEnd = tStart;

    auto collectOutput = [&](bool& gotFrame) -> HRESULT {
        gotFrame = false;
        MFT_OUTPUT_DATA_BUFFER outBuf{};
        outBuf.dwStreamID = 0;
        ComPtr<IMFSample> allocSample;
        if (!mftProvidesSamples) {
            MFCreateSample(&allocSample);
            ComPtr<IMFMediaBuffer> mb;
            DWORD cb = std::max<DWORD>(outStreamInfo.cbSize, (DWORD)(req->width * req->height));
            MFCreateMemoryBuffer(cb, &mb);
            allocSample->AddBuffer(mb.Get());
            outBuf.pSample = allocSample.Get();
        }
        DWORD status = 0;
        HRESULT ohr = mft->ProcessOutput(0, 1, &outBuf, &status);
        if (outBuf.pEvents) outBuf.pEvents->Release();

        if (ohr == MF_E_TRANSFORM_STREAM_CHANGE) {
            ComPtr<IMFMediaType> newType;
            if (SUCCEEDED(mft->GetOutputAvailableType(0, 0, &newType)) && newType) {
                mft->SetOutputType(0, newType.Get(), 0);
            }
            return S_OK;
        }
        if (ohr == MF_E_TRANSFORM_NEED_MORE_INPUT) return S_OK;
        if (FAILED(ohr)) return ohr;

        ComPtr<IMFSample> produced;
        if (mftProvidesSamples && outBuf.pSample) {
            produced.Attach(outBuf.pSample);
        } else if (allocSample) {
            produced = allocSample;
        }

        if (produced) {
            ComPtr<IMFMediaBuffer> contig;
            if (SUCCEEDED(produced->ConvertToContiguousBuffer(&contig)) && contig) {
                BYTE* pData = nullptr;
                DWORD cbLen = 0;
                if (SUCCEEDED(contig->Lock(&pData, nullptr, &cbLen)) && pData && cbLen > 0) {
                    if (!bitstreamFormatVerified) {
                        bool parsed = false;
                        int32_t actChroma = 0, actBits = 0;
                        bool matched = VerifyEncodedBitstreamFormat(req->codecId, pData, cbLen, req->chroma, req->bitDepth, parsed, actChroma, actBits);
                        if (parsed) {
                            bitstreamFormatVerified = true;
                            if (!matched) {
                                bitstreamFormatMismatch = true;
                                auto fmtC = [](int32_t c) { return c == CHROMA_422 ? "4:2:2" : (c == CHROMA_444 ? "4:4:4" : "4:2:0"); };
                                CopyUtf8(res->errorMessage, sizeof(res->errorMessage),
                                    std::string("原生硬件 MFT 实测码流 ") + fmtC(actChroma) + " " + std::to_string(actBits) +
                                    "-bit，不匹配请求的 " + fmtC(req->chroma) + " " + std::to_string(req->bitDepth) + "-bit");
                                contig->Unlock();
                                return E_ABORT;
                            }
                        }
                    }
                    totalBytes += cbLen;
                    if (measuring) measuredBytes += cbLen;
                    if ((int32_t)probePackets.size() < maxProbePackets) {
                        probePackets.emplace_back(pData, pData + cbLen);
                        ++probeWritten;
                    }
                    contig->Unlock();
                }
            }
            gotFrame = true;
            ++outputTotal;
            auto now = std::chrono::steady_clock::now();
            if (!req->quickCheckOnly) {
                if (!measuring) {
                    double warm = std::chrono::duration<double>(now - tStart).count();
                    if (warm >= warmupSec && outputTotal >= 8) {
                        measuring = true;
                        NotifyMeasurement(1);
                        tMeasureStart = now;
                        measuredFrames = 0;
                        measuredBytes = 0;
                    }
                } else {
                    ++measuredFrames;
                    tMeasureEnd = now;
                }
            } else {
                tMeasureEnd = now;
            }
        }
        return S_OK;
    };

    auto checkMeasurement = [&]() {
        const int decision = MeasurementDecision(std::chrono::duration<double>(tMeasureEnd - tMeasureStart).count(), measuredFrames, targetSec);
        if (decision == 2) {
            NotifyMeasurement(0);
            tMeasureStart = tMeasureEnd;
            measuredFrames = 0;
            measuredBytes = 0;
            NotifyMeasurement(1);
        }
        return decision == 1;
    };

    if (isAsync) {
        ComPtr<IMFMediaEventGenerator> evGen;
        hr = mft.As(&evGen);
        if (FAILED(hr) || !evGen) {
            CopyUtf8(res->errorMessage, sizeof(res->errorMessage), "异步硬件 MFT 未实现 IMFMediaEventGenerator");
            return S_OK;
        }

        while (!g_stopRequested.load()) {
            auto now = std::chrono::steady_clock::now();
            if (std::chrono::duration<double>(now - (measuring ? tMeasureEnd : tStart)).count() > hardMaxSec) break;
            if (req->quickCheckOnly && outputTotal >= std::max(8, req->probeFrames)) break;
            if (measuring && checkMeasurement()) break;

            ComPtr<IMFMediaEvent> ev;
            hr = evGen->GetEvent(0, &ev);
            if (FAILED(hr) || !ev) {
                CopyUtf8(res->errorMessage, sizeof(res->errorMessage), "异步硬件 MFT GetEvent 失败: " + FormatHr(hr));
                break;
            }

            MediaEventType met = MEUnknown;
            ev->GetType(&met);
            if (met == METransformNeedInput) {
                ComPtr<IMFSample> inSample;
                hr = BuildInputSample(useZeroCopy, (int32_t)(submitted % ringCount), submitted, req->fps, vramRing, ramRing, inSample);
                if (FAILED(hr)) {
                    CopyUtf8(res->errorMessage, sizeof(res->errorMessage), "构建输入样本失败: " + FormatHr(hr));
                    break;
                }
                hr = mft->ProcessInput(0, inSample.Get(), 0);
                if (FAILED(hr)) {
                    CopyUtf8(res->errorMessage, sizeof(res->errorMessage), "硬件 MFT ProcessInput 失败: " + FormatHr(hr));
                    break;
                }
                ++submitted;
            } else if (met == METransformHaveOutput) {
                bool got = false;
                hr = collectOutput(got);
                if (FAILED(hr)) {
                    if (!bitstreamFormatMismatch)
                        CopyUtf8(res->errorMessage, sizeof(res->errorMessage), "硬件 MFT ProcessOutput 失败: " + FormatHr(hr));
                    break;
                }
            } else if (met == MEError) {
                HRESULT evHr = E_FAIL;
                ev->GetStatus(&evHr);
                CopyUtf8(res->errorMessage, sizeof(res->errorMessage), "异步硬件 MFT 报错: " + FormatHr(evHr));
                break;
            }
        }
    } else {
        while (!g_stopRequested.load()) {
            auto now = std::chrono::steady_clock::now();
            if (std::chrono::duration<double>(now - (measuring ? tMeasureEnd : tStart)).count() > hardMaxSec) break;
            if (req->quickCheckOnly && outputTotal >= std::max(8, req->probeFrames)) break;
            if (measuring && checkMeasurement()) break;

            ComPtr<IMFSample> inSample;
            hr = BuildInputSample(useZeroCopy, (int32_t)(submitted % ringCount), submitted, req->fps, vramRing, ramRing, inSample);
            if (FAILED(hr)) break;

            hr = mft->ProcessInput(0, inSample.Get(), 0);
            if (SUCCEEDED(hr)) {
                ++submitted;
            } else if (hr != MF_E_NOTACCEPTING) {
                CopyUtf8(res->errorMessage, sizeof(res->errorMessage), "同步硬件 MFT ProcessInput 失败: " + FormatHr(hr));
                break;
            }

            bool got = false;
            do {
                hr = collectOutput(got);
                if (FAILED(hr)) break;
            } while (got);
            if (FAILED(hr)) break;
        }
    }

    if (measuring) NotifyMeasurement(0);
    mft->ProcessMessage(MFT_MESSAGE_NOTIFY_END_OF_STREAM, 0);
    mft->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, 0);

    if (bitstreamFormatMismatch) {
        return S_OK;
    }
    if ((req->quickCheckOnly == 2 || req->codecId == CODEC_MJPEG || req->codecId == CODEC_VP8 || req->codecId == CODEC_MPEG2) && !bitstreamFormatVerified) {
        CopyUtf8(res->errorMessage, sizeof(res->errorMessage), "未能验证实际码流色度及位深");
        return S_OK;
    }

    if (outputTotal == 0) {
        if (res->errorMessage[0] == '\0')
            CopyUtf8(res->errorMessage, sizeof(res->errorMessage), "硬件 MFT 未输出任何编码帧");
        return S_OK;
    }

    if (!probePackets.empty() && !ramRing.empty()) {
        std::vector<std::vector<uint8_t>> decodedProbe;
        if (DecodeEncodedPacketsMf(req->codecId, req->width, req->height, req->fps, req->chroma, req->bitDepth, probePackets, decodedProbe) &&
            !decodedProbe.empty()) {
            std::vector<std::vector<uint8_t>> refSeq;
            refSeq.reserve(decodedProbe.size());
            for (size_t i = 0; i < decodedProbe.size(); ++i) {
                refSeq.push_back(ramRing[i % ringCount]);
            }
            double psnrDb = 0.0;
            if (ComputeFramesPsnrCpu(decodedProbe, refSeq, req->width, req->height, req->chroma, req->bitDepth, psnrDb)) {
                if (psnrDb < 25.0 && decodedProbe.size() > 1) {
                    double idrPsnr = ComputeFramePsnrCpu(decodedProbe[0].data(), refSeq[0].data(), req->width, req->height, req->chroma, req->bitDepth);
                    if (idrPsnr >= 27.0) psnrDb = idrPsnr;
                }
                res->psnrVerified = 1;
                res->psnrDb = psnrDb;
            }
        }
    }

    if (outSharedRamRing) *outSharedRamRing = std::move(ramRing);
    if (outRowPitch) *outRowPitch = rowPitch;

    double elapsed = measuring
        ? std::chrono::duration<double>(tMeasureEnd - tMeasureStart).count()
        : std::chrono::duration<double>(tMeasureEnd - tStart).count();
    if (elapsed <= 0.001) elapsed = 0.001;

    int32_t finalFrames = measuring ? measuredFrames : outputTotal;
    uint64_t finalBytes = measuring ? measuredBytes : totalBytes;
    double streamDurSec = finalFrames / (double)std::max(1, req->fps);
    double bitrateMbps = streamDurSec > 0 ? ((finalBytes * 8.0) / streamDurSec / 1'000'000.0) : 0.0;

    res->supported = 1;
    res->hardwareVerified = 1;
    res->frames = finalFrames;
    res->probeFramesWritten = probeWritten;
    res->activeStreams = 1;
    res->elapsedSec = elapsed;
    res->fps = req->quickCheckOnly ? 0.0 : (finalFrames / elapsed);
    res->bitrateMbps = bitrateMbps;

    std::string feedTag = useZeroCopy ? "原生MF硬件MFT·单流显存零拷贝" : "原生MF硬件MFT·单流内存喂帧";
    std::string rcTag = req->uniformBitrate ? "同码率PeakVBR" : "标准VBR";
    CopyUtf8(res->note, sizeof(res->note), feedTag + " (" + rcTag + ") · " + mftName);
    return S_OK;
}

int32_t RunMfNativeEncode(const NativeEncodeRequest* req, NativeBenchResult* res) {
    if (!req || !res) return E_INVALIDARG;
    memset(res, 0, sizeof(*res));
    ScopedComMf comMf;

    const bool isRealPlayback = (req->pipelineMode == NATIVE_PIPE_REAL_PLAYBACK && !req->quickCheckOnly);
    if (!isRealPlayback) {
        return RunSingleStreamMfEncodeCore(req, res);
    }

    // Step 1: Fast 8-frame fail-closed bitstream SPS/SeqHdr + PSNR verification on primary MFT
    NativeEncodeRequest probeReq = *req;
    probeReq.quickCheckOnly = 1;
    probeReq.zeroCopy = 0;
    probeReq.probeFrames = 8;

    NativeBenchResult probeRes{};
    std::vector<std::vector<uint8_t>> sharedRamRing;
    uint32_t rowPitch = 0;
    int32_t probeHr = RunSingleStreamMfEncodeCore(&probeReq, &probeRes, &sharedRamRing, &rowPitch);
    if (FAILED(probeHr) || probeRes.supported == 0 || probeRes.hardwareVerified == 0 || sharedRamRing.empty()) {
        *res = probeRes;
        return probeHr;
    }

    CopyUtf8(res->toolName, sizeof(res->toolName), probeRes.toolName);
    res->psnrVerified = probeRes.psnrVerified;
    res->psnrDb = probeRes.psnrDb;
    res->probeFramesWritten = probeRes.probeFramesWritten;

    // Step 2: Open concurrent independent hardware MFT sessions to saturate dual/triple hardware encoders (VDBox x2 / NVENC x2-x3)
    constexpr int32_t maxStreams = 16;
    const int32_t wantedStreams = std::clamp(req->streamCount > 0 ? req->streamCount : 2, 1, maxStreams);
    std::vector<std::unique_ptr<EncodeWorkerSession>> sessions;
    sessions.reserve((size_t)wantedStreams);

    for (int32_t i = 0; i < wantedStreams; ++i) {
        auto sess = std::make_unique<EncodeWorkerSession>();
        std::string openErr;
        if (!OpenHardwareEncoderSession(req, i, *sess, openErr)) {
            if (i == 0) {
                CopyUtf8(res->errorMessage, sizeof(res->errorMessage), openErr);
                return S_OK;
            }
            // Gracefully respect GeForce NVENC concurrent session caps or 8K VRAM limits
            break;
        }
        sessions.push_back(std::move(sess));
    }

    const int32_t activeStreams = (int32_t)sessions.size();
    const int32_t ringCount = (int32_t)sharedRamRing.size();
    const double warmupSec = req->warmupSec > 0 ? req->warmupSec : 3.2;
    const double targetSec = req->durationSec > 0 ? req->durationSec : 2.5;
    const double hardMaxSec = std::max(20.0, warmupSec + targetSec + 12.0);

    const int32_t inputFps = RealtimeFps();
    std::atomic<bool> startGate{ false };
    std::atomic<bool> measuring{ false };
    std::atomic<bool> stopWorkers{ false };
    std::atomic<int64_t> workerTotalFrames[maxStreams]{};
    std::atomic<int64_t> workerMeasuredFrames[maxStreams]{};
    std::atomic<uint64_t> workerTotalBytes[maxStreams]{};
    std::atomic<uint64_t> workerMeasuredBytes[maxStreams]{};
    std::atomic<bool> workerAlive[maxStreams]{};
    for (int32_t i = 0; i < activeStreams; ++i) workerAlive[i].store(true);

    std::vector<std::thread> threads;
    threads.reserve((size_t)activeStreams);

    for (int32_t idx = 0; idx < activeStreams; ++idx) {
        threads.emplace_back([&, idx]() {
            ScopedComMf workerCom;
            auto* sess = sessions[idx].get();
            int64_t submitted = 0;

            while (!startGate.load(std::memory_order_acquire) && !stopWorkers.load(std::memory_order_relaxed)) {
                YieldProcessor();
            }

            const auto inputStart = std::chrono::steady_clock::now();
            auto paceIfAhead = [&]() {
                if (inputFps > 0) {
                    std::this_thread::sleep_until(inputStart + std::chrono::nanoseconds(submitted * 1000000000LL / inputFps));
                    return;
                }
                if (req->zeroCopy || activeStreams <= 1) return;
                int64_t myProg = workerTotalFrames[idx].load(std::memory_order_relaxed);
                for (int w = 0; w < 16 && !stopWorkers.load(std::memory_order_relaxed); ++w) {
                    int64_t minProg = myProg;
                    for (int32_t j = 0; j < activeStreams; ++j) {
                        if (workerAlive[j].load(std::memory_order_relaxed))
                            minProg = std::min(minProg, workerTotalFrames[j].load(std::memory_order_relaxed));
                    }
                    if (myProg - minProg < 3) break;
                    std::this_thread::sleep_for(std::chrono::microseconds(500));
                }
            };

            auto drainOneOutput = [&](bool& gotFrame) -> HRESULT {
                gotFrame = false;
                MFT_OUTPUT_DATA_BUFFER outBuf{};
                outBuf.dwStreamID = 0;
                ComPtr<IMFSample> allocSample;
                if (!sess->mftProvidesSamples) {
                    MFCreateSample(&allocSample);
                    ComPtr<IMFMediaBuffer> mb;
                    DWORD cb = std::max<DWORD>(sess->outCbSize, (DWORD)(req->width * req->height));
                    MFCreateMemoryBuffer(cb, &mb);
                    allocSample->AddBuffer(mb.Get());
                    outBuf.pSample = allocSample.Get();
                }
                DWORD status = 0;
                HRESULT ohr = sess->mft->ProcessOutput(0, 1, &outBuf, &status);
                if (outBuf.pEvents) outBuf.pEvents->Release();
                if (ohr == MF_E_TRANSFORM_STREAM_CHANGE) {
                    ComPtr<IMFMediaType> newType;
                    if (SUCCEEDED(sess->mft->GetOutputAvailableType(0, 0, &newType)) && newType)
                        sess->mft->SetOutputType(0, newType.Get(), 0);
                    return S_OK;
                }
                if (ohr == MF_E_TRANSFORM_NEED_MORE_INPUT) return S_OK;
                if (FAILED(ohr)) return ohr;

                ComPtr<IMFSample> produced;
                if (sess->mftProvidesSamples && outBuf.pSample) produced.Attach(outBuf.pSample);
                else produced = allocSample;

                if (produced) {
                    DWORD totalLen = 0;
                    produced->GetTotalLength(&totalLen);
                    workerTotalBytes[idx].fetch_add(totalLen, std::memory_order_relaxed);
                    workerTotalFrames[idx].fetch_add(1, std::memory_order_relaxed);
                    if (measuring.load(std::memory_order_acquire)) {
                        workerMeasuredBytes[idx].fetch_add(totalLen, std::memory_order_relaxed);
                        workerMeasuredFrames[idx].fetch_add(1, std::memory_order_relaxed);
                    }
                    gotFrame = true;
                }
                return S_OK;
            };

            if (sess->isAsync) {
                ComPtr<IMFMediaEventGenerator> evGen;
                if (SUCCEEDED(sess->mft.As(&evGen)) && evGen) {
                    while (!stopWorkers.load(std::memory_order_relaxed) && !g_stopRequested.load(std::memory_order_relaxed)) {
                        ComPtr<IMFMediaEvent> ev;
                        HRESULT evHr = evGen->GetEvent(MF_EVENT_FLAG_NO_WAIT, &ev);
                        if (evHr == MF_E_NO_EVENTS_AVAILABLE) {
                            std::this_thread::sleep_for(std::chrono::microseconds(200));
                            continue;
                        }
                        if (FAILED(evHr) || !ev) break;
                        MediaEventType met = MEUnknown;
                        ev->GetType(&met);
                        if (met == METransformNeedInput) {
                            if (stopWorkers.load(std::memory_order_relaxed)) break;
                            paceIfAhead();
                            const auto& raw = sharedRamRing[(submitted + idx * 3) % ringCount];
                            ComPtr<IMFSample> inSample;
                            if (FAILED(BuildDynamicUploadSample(*sess, raw, rowPitch, submitted, req->fps, inSample))) break;
                            HRESULT ihr = sess->mft->ProcessInput(0, inSample.Get(), 0);
                            if (FAILED(ihr) && submitted == 0 && sess->useGpuUploadSurface) {
                                // Fallback to RAM buffer if async MFT rejects uploaded D3D11 surface
                                sess->useGpuUploadSurface = false;
                                inSample.Reset();
                                if (FAILED(BuildDynamicUploadSample(*sess, raw, rowPitch, submitted, req->fps, inSample))) break;
                                ihr = sess->mft->ProcessInput(0, inSample.Get(), 0);
                            }
                            if (FAILED(ihr)) break;
                            ++submitted;
                        } else if (met == METransformHaveOutput) {
                            bool got = false;
                            if (FAILED(drainOneOutput(got))) break;
                        } else if (met == MEError) {
                            break;
                        }
                    }
                }
            } else {
                while (!stopWorkers.load(std::memory_order_relaxed) && !g_stopRequested.load(std::memory_order_relaxed)) {
                    paceIfAhead();
                    const auto& raw = sharedRamRing[(submitted + idx * 3) % ringCount];
                    ComPtr<IMFSample> inSample;
                    if (FAILED(BuildDynamicUploadSample(*sess, raw, rowPitch, submitted, req->fps, inSample))) break;
                    HRESULT ihr = sess->mft->ProcessInput(0, inSample.Get(), 0);
                    if (FAILED(ihr) && ihr != MF_E_NOTACCEPTING && submitted == 0 && sess->useGpuUploadSurface) {
                        sess->useGpuUploadSurface = false;
                        inSample.Reset();
                        if (FAILED(BuildDynamicUploadSample(*sess, raw, rowPitch, submitted, req->fps, inSample))) break;
                        ihr = sess->mft->ProcessInput(0, inSample.Get(), 0);
                    }
                    if (SUCCEEDED(ihr)) {
                        ++submitted;
                    } else if (ihr != MF_E_NOTACCEPTING) {
                        break;
                    }

                    bool got = false;
                    do {
                        if (FAILED(drainOneOutput(got))) { got = false; break; }
                    } while (got && !stopWorkers.load(std::memory_order_relaxed));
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
            sumTotal += workerTotalFrames[i].load(std::memory_order_relaxed);
        }
        if (!anyAlive) break;
        if (sumTotal > lastProgressFrames) {
            lastProgressTime = totalElapsed;
            lastProgressFrames = sumTotal;
        }

        if (!didMeasure) {
            if (totalElapsed >= warmupSec && sumTotal >= (int64_t)activeStreams * 4) {
                tMeasureStart = now;
                for (int32_t i = 0; i < activeStreams; ++i) {
                    workerMeasuredFrames[i].store(0, std::memory_order_relaxed);
                    workerMeasuredBytes[i].store(0, std::memory_order_relaxed);
                }
                measuring.store(true, std::memory_order_release);
                didMeasure = true;
                NotifyMeasurement(1);
            }
        } else {
            double mElapsed = std::chrono::duration<double>(now - tMeasureStart).count();
            int64_t progress = 0;
            for (int32_t i = 0; i < activeStreams; ++i) progress += workerMeasuredFrames[i].load();
            if (inputFps > 0) {
                auto minimum = workerMeasuredFrames[0].load();
                for (int i = 1; i < activeStreams; ++i) minimum = std::min(minimum, workerMeasuredFrames[i].load());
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
    int64_t slowestFrames = workerMeasuredFrames[0].load();
    uint64_t sumTotalBytes = 0;
    uint64_t sumMeasuredBytes = 0;
    std::string mftName = sessions[0]->mftName;
    for (int32_t i = 0; i < activeStreams; ++i) {
        sumTotalFrames += workerTotalFrames[i].load();
        sumMeasuredFrames += workerMeasuredFrames[i].load();
        slowestFrames = std::min(slowestFrames, workerMeasuredFrames[i].load());
        sumTotalBytes += workerTotalBytes[i].load();
        sumMeasuredBytes += workerMeasuredBytes[i].load();
    }

    if (didMeasure) NotifyMeasurement(2, slowestFrames);
    sessions.clear();

    if (sumTotalFrames <= 0) {
        CopyUtf8(res->errorMessage, sizeof(res->errorMessage), "多路原生硬件 MFT 编码未产出有效帧");
        return S_OK;
    }

    bool useMeasured = didMeasure && sumMeasuredFrames > 0;
    double elapsed = useMeasured
        ? std::chrono::duration<double>(tMeasureEnd - tMeasureStart).count()
        : std::chrono::duration<double>(std::chrono::steady_clock::now() - tStart).count();
    if (elapsed <= 0.001) elapsed = 0.001;

    int64_t finalFrames = useMeasured ? sumMeasuredFrames : sumTotalFrames;
    uint64_t finalBytes = useMeasured ? sumMeasuredBytes : sumTotalBytes;
    double streamDurSec = finalFrames / (double)std::max(1, req->fps);
    double bitrateMbps = streamDurSec > 0 ? ((finalBytes * 8.0) / streamDurSec / 1'000'000.0) : 0.0;

    res->supported = 1;
    res->hardwareVerified = 1;
    res->frames = (int32_t)finalFrames;
    res->activeStreams = activeStreams;
    res->elapsedSec = elapsed;
    res->fps = finalFrames / elapsed;
    res->bitrateMbps = bitrateMbps;

    std::string rcTag = req->uniformBitrate ? "同码率PeakVBR" : "标准VBR";
    CopyUtf8(res->note, sizeof(res->note),
        "原生MF硬件MFT·" + std::to_string(activeStreams) + "路并发动态上传 (" + rcTag + ") · " + mftName);
    return S_OK;
}
