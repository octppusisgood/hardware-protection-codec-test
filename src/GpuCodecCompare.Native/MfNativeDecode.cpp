#include "DxgiD3d11Helper.h"
#include <mfreadwrite.h>
#include <mferror.h>
#include <propvarutil.h>
#include <chrono>
#include <fstream>

static bool CopyDxgiTextureToRawFile(
    ID3D11Device* dev,
    ID3D11DeviceContext* ctx,
    ID3D11Texture2D* srcTex,
    UINT subresource,
    int32_t width,
    int32_t height,
    int32_t chroma,
    int32_t bitDepth,
    std::ofstream& out,
    ComPtr<ID3D11Texture2D>& stagingCache)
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

    bool ok = true;
    const uint8_t* base = reinterpret_cast<const uint8_t*>(mapped.pData);
    if (chroma == CHROMA_420 && bitDepth == 8) {
        // NV12
        for (int y = 0; y < height; ++y) out.write(reinterpret_cast<const char*>(base + (size_t)y * mapped.RowPitch), width);
        const uint8_t* uvBase = base + (size_t)desc.Height * mapped.RowPitch;
        for (int y = 0; y < height / 2; ++y) out.write(reinterpret_cast<const char*>(uvBase + (size_t)y * mapped.RowPitch), width);
    } else if (chroma == CHROMA_420 && bitDepth >= 10) {
        // P010
        size_t rowBytes = (size_t)width * 2;
        for (int y = 0; y < height; ++y) out.write(reinterpret_cast<const char*>(base + (size_t)y * mapped.RowPitch), (std::streamsize)rowBytes);
        const uint8_t* uvBase = base + (size_t)desc.Height * mapped.RowPitch;
        for (int y = 0; y < height / 2; ++y) out.write(reinterpret_cast<const char*>(uvBase + (size_t)y * mapped.RowPitch), (std::streamsize)rowBytes);
    } else {
        size_t bpp = (chroma == CHROMA_422 && bitDepth == 8) ? 2 : 4;
        size_t rowBytes = (size_t)width * bpp;
        for (int y = 0; y < height; ++y) out.write(reinterpret_cast<const char*>(base + (size_t)y * mapped.RowPitch), (std::streamsize)rowBytes);
    }

    ctx->Unmap(stagingCache.Get(), 0);
    return ok && out.good();
}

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

int32_t RunMfNativeDecode(const NativeDecodeRequest* req, NativeBenchResult* res) {
    if (!req || !res) return E_INVALIDARG;
    memset(res, 0, sizeof(*res));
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
        CopyUtf8(res->errorMessage, sizeof(res->errorMessage), err);
        return hr;
    }

    // Step 1: Fail-Closed D3D11 Video Driver native capability check
    std::string profileName, capDetail;
    if (!QueryD3d11DecodeSupport(device.Get(), req->codecId, req->width, req->height, req->chroma, req->bitDepth, profileName, capDetail)) {
        CopyUtf8(res->toolName, sizeof(res->toolName), std::string(GetCodecShortName(req->codecId)) + " (D3D11/MF)");
        CopyUtf8(res->errorMessage, sizeof(res->errorMessage), capDetail);
        return S_OK;
    }

    CopyUtf8(res->toolName, sizeof(res->toolName), std::string(GetCodecShortName(req->codecId)) + " (" + profileName + ")");

    // Step 2: Create IMFDXGIDeviceManager bound to target GPU
    UINT resetToken = 0;
    ComPtr<IMFDXGIDeviceManager> dxgiMgr;
    hr = MFCreateDXGIDeviceManager(&resetToken, &dxgiMgr);
    if (FAILED(hr)) {
        CopyUtf8(res->errorMessage, sizeof(res->errorMessage), "MFCreateDXGIDeviceManager 失败: " + FormatHr(hr));
        return hr;
    }
    hr = dxgiMgr->ResetDevice(device.Get(), resetToken);
    if (FAILED(hr)) {
        CopyUtf8(res->errorMessage, sizeof(res->errorMessage), "IMFDXGIDeviceManager::ResetDevice 失败: " + FormatHr(hr));
        return hr;
    }

    // Step 3: Create SourceReader with hardware DXVA strictly enabled & no hidden color-conversion
    ComPtr<IMFAttributes> srAttrs;
    MFCreateAttributes(&srAttrs, 6);
    srAttrs->SetUnknown(MF_SOURCE_READER_D3D_MANAGER, dxgiMgr.Get());
    srAttrs->SetUINT32(MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS, TRUE);
    srAttrs->SetUINT32(MF_SOURCE_READER_DISABLE_DXVA, FALSE);
    srAttrs->SetUINT32(MF_SOURCE_READER_ENABLE_VIDEO_PROCESSING, FALSE);
    srAttrs->SetUINT32(MF_SOURCE_READER_ENABLE_ADVANCED_VIDEO_PROCESSING, FALSE);
    srAttrs->SetUINT32(MF_LOW_LATENCY, FALSE);

    auto missingOsExtMsg = [&](HRESULT errHr) -> std::string {
        const char* extName = (req->codecId == CODEC_HEVC) ? "HEVC 视频扩展"
                            : (req->codecId == CODEC_AV1)  ? "AV1 视频扩展"
                            : (req->codecId == CODEC_VP9)  ? "VP9 视频扩展"
                            : "对应视频解码扩展";
        return "硬件驱动支持 " + profileName + "，但系统未安装 Windows「" + std::string(extName) + "」(" + FormatHr(errHr) + ")；请到 Microsoft Store 安装或改用 FFmpeg 引擎";
    };

    std::wstring wPath = Utf8ToWide(req->inputPathUtf8);
    ComPtr<IMFSourceReader> reader;
    hr = MFCreateSourceReaderFromURL(wPath.c_str(), srAttrs.Get(), &reader);
    if (FAILED(hr) || !reader) {
        CopyUtf8(res->errorMessage, sizeof(res->errorMessage),
            (hr == MF_E_TOPO_CODEC_NOT_FOUND)
                ? missingOsExtMsg(hr)
                : ("MFCreateSourceReaderFromURL 失败 (请确认已安装系统对应编解码扩展): " + FormatHr(hr)));
        return S_OK;
    }

    reader->SetStreamSelection((DWORD)MF_SOURCE_READER_ALL_STREAMS, FALSE);
    reader->SetStreamSelection((DWORD)MF_SOURCE_READER_FIRST_VIDEO_STREAM, TRUE);

    // Explicitly request target uncompressed hardware surface format (NV12/P010/YUY2/Y210/AYUV/Y410)
    GUID wantedPix = GetMfVideoSubtypeForPixel(req->chroma, req->bitDepth);
    ComPtr<IMFMediaType> outType;
    MFCreateMediaType(&outType);
    outType->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
    outType->SetGUID(MF_MT_SUBTYPE, wantedPix);
    hr = reader->SetCurrentMediaType((DWORD)MF_SOURCE_READER_FIRST_VIDEO_STREAM, nullptr, outType.Get());
    if (FAILED(hr)) {
        CopyUtf8(res->errorMessage, sizeof(res->errorMessage),
            (hr == MF_E_TOPO_CODEC_NOT_FOUND)
                ? missingOsExtMsg(hr)
                : ("MF 原生解码器拒绝目标像素格式/未安装对应系统扩展: " + FormatHr(hr)));
        return S_OK;
    }

    // Verify actual negotiated output subtype
    ComPtr<IMFMediaType> actualType;
    if (SUCCEEDED(reader->GetCurrentMediaType((DWORD)MF_SOURCE_READER_FIRST_VIDEO_STREAM, &actualType)) && actualType) {
        GUID actualSub{};
        if (SUCCEEDED(actualType->GetGUID(MF_MT_SUBTYPE, &actualSub)) && !IsEqualGUID(actualSub, wantedPix)) {
            CopyUtf8(res->errorMessage, sizeof(res->errorMessage), "MF 协商输出格式与请求位深/色度不匹配（拒绝降级）");
            return S_OK;
        }
    }

    std::ofstream dumpFile;
    if (req->dumpRawFrames > 0 && req->dumpOutPathUtf8[0] != '\0') {
        dumpFile.open(Utf8ToWide(req->dumpOutPathUtf8), std::ios::binary | std::ios::trunc);
    }

    ComPtr<ID3D11Texture2D> stagingTex;
    volatile uint8_t readbackSink = 0;

    bool hwVerified = false;
    int32_t totalDecoded = 0;
    int32_t dumpedFrames = 0;
    int32_t measuredFrames = 0;
    bool measuring = false;

    const double warmupSec = req->warmupSec > 0 ? req->warmupSec : 0.35;
    const double targetSec = req->quickCheckOnly ? 0.25 : (req->durationSec > 0 ? req->durationSec : 2.0);
    const double hardMaxSec = std::max(12.0, targetSec + 10.0);

    auto tStart = std::chrono::steady_clock::now();
    auto tMeasureStart = tStart;
    auto tMeasureEnd = tStart;

    while (!g_stopRequested.load()) {
        auto now = std::chrono::steady_clock::now();
        double totalElapsed = std::chrono::duration<double>(now - tStart).count();
        if (totalElapsed > hardMaxSec) break;

        DWORD streamIdx = 0, flags = 0;
        LONGLONG ts = 0;
        ComPtr<IMFSample> sample;
        hr = reader->ReadSample((DWORD)MF_SOURCE_READER_FIRST_VIDEO_STREAM, 0, &streamIdx, &flags, &ts, &sample);
        if (FAILED(hr)) {
            CopyUtf8(res->errorMessage, sizeof(res->errorMessage), "MF ReadSample 解码失败: " + FormatHr(hr));
            return S_OK;
        }

        if (flags & MF_SOURCE_READERF_ENDOFSTREAM) {
            if (totalDecoded == 0) {
                CopyUtf8(res->errorMessage, sizeof(res->errorMessage), "MF 解码 0 帧即到达流末尾");
                return S_OK;
            }
            PROPVARIANT pos;
            PropVariantInit(&pos);
            pos.vt = VT_I8;
            pos.hVal.QuadPart = 0;
            HRESULT seekHr = reader->SetCurrentPosition(GUID_NULL, pos);
            PropVariantClear(&pos);
            if (FAILED(seekHr)) break;
            continue;
        }

        if (!sample) continue;

        // Strict Fail-Closed hardware surface verification on first frames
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
                        if (texDev.Get() != device.Get()) {
                            CopyUtf8(res->errorMessage, sizeof(res->errorMessage), "MF 解码纹理不属于目标显卡（已拦截跨卡解码）");
                            return S_OK;
                        }
                        hwVerified = true;
                    }
                    if (dumpFile.is_open() && dumpedFrames < req->dumpRawFrames) {
                        if (CopyDxgiTextureToRawFile(device.Get(), ctx.Get(), tex2d.Get(), subres,
                                                     req->width, req->height, req->chroma, req->bitDepth, dumpFile, stagingTex)) {
                            ++dumpedFrames;
                        }
                    }
                    if (!req->zeroCopy && measuring) {
                        ReadbackTextureOnce(device.Get(), ctx.Get(), tex2d.Get(), subres, stagingTex, readbackSink);
                    }
                }
            }
        }

        if (totalDecoded == 0 && !hwVerified) {
            CopyUtf8(res->errorMessage, sizeof(res->errorMessage), "MF 未返回目标显卡 D3D11 硬件表面（已拦截软件解码回退）");
            return S_OK;
        }

        ++totalDecoded;
        now = std::chrono::steady_clock::now();

        if (req->quickCheckOnly) {
            int need = std::max(8, req->dumpRawFrames);
            if (totalDecoded >= need) {
                measuredFrames = totalDecoded;
                tMeasureEnd = now;
                break;
            }
            continue;
        }

        if (!measuring) {
            double warmElapsed = std::chrono::duration<double>(now - tStart).count();
            if (warmElapsed >= warmupSec && totalDecoded >= 8) {
                measuring = true;
                tMeasureStart = now;
                measuredFrames = 0;
            }
        } else {
            ++measuredFrames;
            double mElapsed = std::chrono::duration<double>(now - tMeasureStart).count();
            if (mElapsed >= targetSec) {
                tMeasureEnd = now;
                break;
            }
        }
    }

    if (dumpFile.is_open()) dumpFile.close();

    if (!hwVerified || totalDecoded == 0) {
        if (res->errorMessage[0] == '\0')
            CopyUtf8(res->errorMessage, sizeof(res->errorMessage), "原生 D3D11/MF 解码未产出有效硬件帧");
        return S_OK;
    }

    double elapsed = measuring
        ? std::chrono::duration<double>(tMeasureEnd - tMeasureStart).count()
        : std::chrono::duration<double>(std::chrono::steady_clock::now() - tStart).count();

    if (elapsed <= 0.001) elapsed = 0.001;
    int finalFrames = measuring ? measuredFrames : totalDecoded;

    res->supported = 1;
    res->hardwareVerified = 1;
    res->frames = finalFrames;
    res->probeFramesWritten = dumpedFrames;
    res->elapsedSec = elapsed;
    res->fps = req->quickCheckOnly ? 0.0 : (finalFrames / elapsed);

    std::string modeTag = req->zeroCopy ? "原生D3D11/MF·显存零拷回" : "原生D3D11/MF·平台拷回内存";
    CopyUtf8(res->note, sizeof(res->note), modeTag + " · Profile=" + profileName);
    return S_OK;
}
