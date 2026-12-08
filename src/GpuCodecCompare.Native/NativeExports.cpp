#include "DxgiD3d11Helper.h"
#include <cstring>

int32_t RunMfNativeDecode(const NativeDecodeRequest* req, NativeBenchResult* res);
int32_t RunMfNativeEncode(const NativeEncodeRequest* req, NativeBenchResult* res);

NATIVE_API void NativeGetEngineVersion(char* buf, int32_t bufLen) {
    if (!buf || bufLen <= 0) return;
    CopyUtf8(buf, (size_t)bufLen, "Windows Native D3D11 Video + Media Foundation HW MFT v1.2 (x64)");
}

NATIVE_API void NativeRequestStop(int32_t stop) {
    g_stopRequested.store(stop != 0);
}

NATIVE_API int32_t NativeProbeCapability(const NativeCapQuery* req, NativeCapResult* res) {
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

    // 2. Media Foundation HW Encoder MFT capability (checks MFT + SetOutputType + SetInputType)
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

            if (SUCCEEDED(mft->SetOutputType(0, outType.Get(), 0)) &&
                SUCCEEDED(mft->SetInputType(0, inType.Get(), 0))) {
                res->mfHwEncodeSupported = 1;
                encDetail = "MF HW 编码支持 (" + mftName + ")";
            } else {
                encDetail = "MF HW 编码器不支持该分辨率/格式";
            }
            mft.Reset();
            if (mftActivate) mftActivate->ShutdownObject();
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
