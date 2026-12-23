#include "DxgiD3d11Helper.h"
#include <cstdio>
#include <cstring>
#include <algorithm>
#include <mferror.h>

std::atomic<bool> g_stopRequested{ false };

// Extended DXVA / D3D11 Video Decoder Profile GUIDs (per Microsoft DXVA 2.0 & AV1/HEVC RExt specs)
static const GUID kDxvaHevcMain422_8   = { 0xe484dcb8, 0xcac9, 0x4859, { 0x99, 0xf5, 0x5c, 0x0d, 0x45, 0x06, 0x90, 0x89 } };
// Official Windows SDK d3d11.h D3D11_DECODER_PROFILE_HEVC_VLD_MAIN10_422 & MAIN10_444 & 12-bit RExt / AV1 12-bit profiles
static const GUID kDxvaHevcMain12      = { 0x1a72925f, 0x0c2c, 0x4f15, { 0x96, 0xfb, 0xb1, 0x7d, 0x14, 0x73, 0x60, 0x3f } };
static const GUID kDxvaHevcMain10_422  = { 0x0bac4fe5, 0x1532, 0x4429, { 0xa8, 0x54, 0xf8, 0x4d, 0xe0, 0x49, 0x53, 0xdb } };
static const GUID kDxvaHevcMain12_422  = { 0x55bcac81, 0xf311, 0x4093, { 0xa7, 0xd0, 0x1c, 0xbc, 0x0b, 0x84, 0x9b, 0xee } };
static const GUID kDxvaHevcMain444_8   = { 0x4008018f, 0xf537, 0x4b36, { 0x98, 0xcf, 0x61, 0xaf, 0x8a, 0x2c, 0x1a, 0x33 } };
static const GUID kDxvaHevcMain10_444  = { 0x0dabeffa, 0x4458, 0x4602, { 0xbc, 0x03, 0x07, 0x95, 0x65, 0x9d, 0x61, 0x7c } };
static const GUID kDxvaHevcMain12_444  = { 0x9798634d, 0xfe9d, 0x48e5, { 0xb4, 0xda, 0xdb, 0xec, 0x45, 0xb3, 0xdf, 0x01 } };
static const GUID kDxvaAv1Profile0     = { 0xb8be4ccb, 0xcf53, 0x46ba, { 0x8d, 0x59, 0xd6, 0xb8, 0xa6, 0xda, 0x5d, 0x2a } };
static const GUID kDxvaAv1Profile1     = { 0x6936ff0f, 0x45b1, 0x4163, { 0x9c, 0xc1, 0x64, 0x6e, 0xf6, 0x94, 0x61, 0x08 } };
static const GUID kDxvaAv1Profile2     = { 0x0c5f2aa1, 0xe541, 0x4089, { 0xbb, 0x7b, 0x98, 0x11, 0x0a, 0x19, 0xd7, 0xc8 } };
static const GUID kDxvaAv1Profile2_12     = { 0x17127009, 0xa00f, 0x4ce1, { 0x99, 0x4e, 0xbf, 0x40, 0x81, 0xf6, 0xf3, 0xf0 } };
static const GUID kDxvaAv1Profile2_12_420 = { 0x2d80bed6, 0x9cac, 0x4835, { 0x9e, 0x91, 0x32, 0x7b, 0xbc, 0x4f, 0x9e, 0xe8 } };
static const GUID kDxvaVp9Profile0     = { 0x463707f8, 0xa1d0, 0x4585, { 0x87, 0x6d, 0x83, 0xaa, 0x6d, 0x60, 0xb8, 0x9e } };
static const GUID kDxvaVp9Profile2_10  = { 0xa4c749ef, 0x6ecf, 0x48aa, { 0x84, 0x48, 0x50, 0xa7, 0xa1, 0x16, 0x5f, 0xf7 } };
static const GUID kDxvaHevcMain        = { 0x5b11d51b, 0x2f4c, 0x4452, { 0xbc, 0xc3, 0x09, 0xf2, 0xa1, 0x16, 0x0c, 0xc0 } };
static const GUID kDxvaHevcMain10      = { 0x107af0e0, 0xef1a, 0x4d19, { 0xab, 0xa8, 0x67, 0xa1, 0x63, 0x07, 0x3d, 0x13 } };
static const GUID kDxvaH264NoFgt       = { 0x1b81be68, 0xa0c7, 0x11d3, { 0xb9, 0x84, 0x00, 0xc0, 0x4f, 0x2e, 0x73, 0xc5 } };

static const GUID kDxvaVp8 = { 0x90b899ea, 0x3a62, 0x4705, { 0x88, 0xb3, 0x8d, 0xf0, 0x4b, 0x27, 0x44, 0xe7 } };
static const GUID kDxvaMpeg2 = { 0xee27417f, 0x5e28, 0x4e65, { 0xbe, 0xea, 0x1d, 0x26, 0xb5, 0x08, 0xad, 0xc9 } };
static const GUID kDxvaMpeg1And2 = { 0x86695f12, 0x340e, 0x4f04, { 0x9f, 0xd3, 0x92, 0x53, 0xdd, 0x32, 0x74, 0x60 } };

// Windows SDK D3D11_DECODER_PROFILE_MJPEG_VLD_* GUIDs, for SDK/linker compatibility.
static const GUID kDxvaMjpeg420 = { 0x725cb506, 0x0c29, 0x43c4, { 0x94, 0x40, 0x8e, 0x93, 0x97, 0x90, 0x3a, 0x04 } };
static const GUID kDxvaMjpeg422 = { 0x5b77b9cd, 0x1a35, 0x4c30, { 0x9f, 0xd8, 0xef, 0x4b, 0x60, 0xc0, 0x35, 0xdd } };
static const GUID kDxvaMjpeg444 = { 0xd95161f9, 0x0d44, 0x47e6, { 0xbc, 0xf5, 0x1b, 0xfb, 0xfb, 0x26, 0x8f, 0x97 } };

// MFVideoFormat_AV1 / VP9 / P016 / Y210 / Y216 / Y410 / Y416 (defined explicitly for SDK compatibility)
static const GUID kMfSubAv1  = { 0x31305641, 0x0000, 0x0010, { 0x80, 0x00, 0x00, 0xaa, 0x00, 0x38, 0x9b, 0x71 } }; // 'AV01'
static const GUID kMfSubVp9  = { 0x30395056, 0x0000, 0x0010, { 0x80, 0x00, 0x00, 0xaa, 0x00, 0x38, 0x9b, 0x71 } }; // 'VP90'
static const GUID kMfSubP016 = { 0x36313050, 0x0000, 0x0010, { 0x80, 0x00, 0x00, 0xaa, 0x00, 0x38, 0x9b, 0x71 } }; // 'P016'
static const GUID kMfSubY210 = { 0x30313259, 0x0000, 0x0010, { 0x80, 0x00, 0x00, 0xaa, 0x00, 0x38, 0x9b, 0x71 } }; // 'Y210'
static const GUID kMfSubY216 = { 0x36313259, 0x0000, 0x0010, { 0x80, 0x00, 0x00, 0xaa, 0x00, 0x38, 0x9b, 0x71 } }; // 'Y216'
static const GUID kMfSubY410 = { 0x30313459, 0x0000, 0x0010, { 0x80, 0x00, 0x00, 0xaa, 0x00, 0x38, 0x9b, 0x71 } }; // 'Y410'
static const GUID kMfSubY416 = { 0x36313459, 0x0000, 0x0010, { 0x80, 0x00, 0x00, 0xaa, 0x00, 0x38, 0x9b, 0x71 } }; // 'Y416'

ScopedComMf::ScopedComMf() {
    HRESULT hr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    if (SUCCEEDED(hr)) comInit = true;
    hr = MFStartup(MF_VERSION, MFSTARTUP_NOSOCKET);
    if (SUCCEEDED(hr)) mfInit = true;
}

ScopedComMf::~ScopedComMf() {
    if (mfInit) MFShutdown();
    if (comInit) CoUninitialize();
}

std::string WideToUtf8(const std::wstring& w) {
    if (w.empty()) return {};
    int needed = WideCharToMultiByte(CP_UTF8, 0, w.data(), (int)w.size(), nullptr, 0, nullptr, nullptr);
    if (needed <= 0) return {};
    std::string out(needed, '\0');
    WideCharToMultiByte(CP_UTF8, 0, w.data(), (int)w.size(), out.data(), needed, nullptr, nullptr);
    return out;
}

std::wstring Utf8ToWide(const char* s) {
    if (!s || !*s) return {};
    int len = (int)strlen(s);
    int needed = MultiByteToWideChar(CP_UTF8, 0, s, len, nullptr, 0);
    if (needed <= 0) return {};
    std::wstring out(needed, L'\0');
    MultiByteToWideChar(CP_UTF8, 0, s, len, out.data(), needed);
    return out;
}

void CopyUtf8(char* dst, size_t dstSize, const std::string& src) {
    if (!dst || dstSize == 0) return;
    size_t n = std::min(dstSize - 1, src.size());
    if (n > 0) memcpy(dst, src.data(), n);
    dst[n] = '\0';
}

std::string FormatHr(HRESULT hr) {
    char buf[64];
    snprintf(buf, sizeof(buf), "0x%08X", (unsigned int)hr);
    return buf;
}

DXGI_FORMAT GetTargetDxgiFormat(int32_t chroma, int32_t bitDepth) {
    if (chroma == CHROMA_422) return bitDepth >= 12 ? DXGI_FORMAT_Y216 : (bitDepth >= 10 ? DXGI_FORMAT_Y210 : DXGI_FORMAT_YUY2);
    if (chroma == CHROMA_444) return bitDepth >= 12 ? DXGI_FORMAT_Y416 : (bitDepth >= 10 ? DXGI_FORMAT_Y410 : DXGI_FORMAT_AYUV);
    return bitDepth >= 12 ? DXGI_FORMAT_P016 : (bitDepth >= 10 ? DXGI_FORMAT_P010 : DXGI_FORMAT_NV12);
}

GUID GetMfVideoSubtypeForPixel(int32_t chroma, int32_t bitDepth) {
    if (chroma == CHROMA_422) return bitDepth >= 12 ? kMfSubY216 : (bitDepth >= 10 ? kMfSubY210 : MFVideoFormat_YUY2);
    if (chroma == CHROMA_444) return bitDepth >= 12 ? kMfSubY416 : (bitDepth >= 10 ? kMfSubY410 : MFVideoFormat_AYUV);
    return bitDepth >= 12 ? kMfSubP016 : (bitDepth >= 10 ? MFVideoFormat_P010 : MFVideoFormat_NV12);
}

GUID GetMfVideoSubtypeForCodec(int32_t codecId) {
    switch (codecId) {
        case CODEC_H264: return MFVideoFormat_H264;
        case CODEC_HEVC: return MFVideoFormat_HEVC;
        case CODEC_VP9:  return kMfSubVp9;
        case CODEC_AV1:  return kMfSubAv1;
        case CODEC_MJPEG: return MFVideoFormat_MJPG;
        case CODEC_VP8: return MFVideoFormat_VP80;
        case CODEC_MPEG2: return MFVideoFormat_MPEG2;
        default:         return GUID_NULL;
    }
}

const char* GetCodecShortName(int32_t codecId) {
    switch (codecId) {
        case CODEC_H264: return "H.264";
        case CODEC_HEVC: return "HEVC";
        case CODEC_VP9:  return "VP9";
        case CODEC_AV1:  return "AV1";
        case CODEC_MJPEG: return "MJPEG";
        case CODEC_VP8: return "VP8";
        case CODEC_MPEG2: return "MPEG-2";
        case CODEC_VVC: return "H.266";
        default:         return "Unknown";
    }
}

HRESULT CreateD3d11DeviceForAdapter(
    uint32_t luidLow,
    int32_t luidHigh,
    int32_t dxgiIndex,
    ComPtr<IDXGIAdapter1>& outAdapter,
    ComPtr<ID3D11Device>& outDevice,
    ComPtr<ID3D11DeviceContext>& outContext,
    uint32_t& outVendorId,
    std::string& outAdapterName,
    std::string& outError)
{
    ComPtr<IDXGIFactory1> factory;
    HRESULT hr = CreateDXGIFactory1(IID_PPV_ARGS(&factory));
    if (FAILED(hr)) {
        outError = "CreateDXGIFactory1 失败: " + FormatHr(hr);
        return hr;
    }

    bool hasLuid = (luidLow != 0 || luidHigh != 0);
    ComPtr<IDXGIAdapter1> fallbackAdapter;
    DXGI_ADAPTER_DESC1 chosenDesc{};

    for (UINT i = 0;; ++i) {
        ComPtr<IDXGIAdapter1> cand;
        hr = factory->EnumAdapters1(i, &cand);
        if (hr == DXGI_ERROR_NOT_FOUND) break;
        if (FAILED(hr)) break;

        DXGI_ADAPTER_DESC1 desc{};
        if (FAILED(cand->GetDesc1(&desc))) continue;
        if (desc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) continue;

        if (hasLuid && desc.AdapterLuid.LowPart == luidLow && desc.AdapterLuid.HighPart == luidHigh) {
            outAdapter = cand;
            chosenDesc = desc;
            break;
        }
        if ((int32_t)i == dxgiIndex) {
            fallbackAdapter = cand;
            if (!hasLuid) chosenDesc = desc;
        }
    }

    if (!outAdapter && fallbackAdapter) {
        outAdapter = fallbackAdapter;
        outAdapter->GetDesc1(&chosenDesc);
    }

    if (!outAdapter) {
        outError = "未能通过 LUID/DXGI 索引匹配到目标物理显卡";
        return E_FAIL;
    }

    outVendorId = chosenDesc.VendorId;
    outAdapterName = WideToUtf8(chosenDesc.Description);

    const D3D_FEATURE_LEVEL levels[] = {
        D3D_FEATURE_LEVEL_11_1,
        D3D_FEATURE_LEVEL_11_0,
        D3D_FEATURE_LEVEL_10_1
    };
    UINT flags = D3D11_CREATE_DEVICE_VIDEO_SUPPORT | D3D11_CREATE_DEVICE_BGRA_SUPPORT;
    D3D_FEATURE_LEVEL achieved{};

    hr = D3D11CreateDevice(
        outAdapter.Get(),
        D3D_DRIVER_TYPE_UNKNOWN,
        nullptr,
        flags,
        levels,
        (UINT)std::size(levels),
        D3D11_SDK_VERSION,
        &outDevice,
        &achieved,
        &outContext);

    if (FAILED(hr)) {
        outError = "D3D11CreateDevice 失败 (" + outAdapterName + "): " + FormatHr(hr);
        return hr;
    }

    ComPtr<ID3D11Multithread> mt;
    if (SUCCEEDED(outDevice.As(&mt)) && mt) {
        mt->SetMultithreadProtected(TRUE);
    }
    return S_OK;
}

bool QueryD3d11DecodeSupport(
    ID3D11Device* device,
    int32_t codecId,
    int32_t width,
    int32_t height,
    int32_t chroma,
    int32_t bitDepth,
    std::string& outProfileName,
    std::string& outDetail)
{
    if (!device) { outDetail = "无效的 D3D11 设备"; return false; }

    ComPtr<ID3D11VideoDevice> vdev;
    HRESULT hr = device->QueryInterface(IID_PPV_ARGS(&vdev));
    if (FAILED(hr) || !vdev) {
        outDetail = "该显卡未暴露 ID3D11VideoDevice 接口";
        return false;
    }

    GUID wantedProfile = GUID_NULL;
    GUID altProfile = GUID_NULL;
    std::string wantedName;
    std::string altName;

    if (codecId == CODEC_H264) {
        if (chroma == CHROMA_420 && bitDepth == 8) {
            wantedProfile = kDxvaH264NoFgt;
            wantedName = "H264_VLD_NOFGT";
        } else {
            outDetail = "D3D11 Video 标准规范不支持 H.264 10/12-bit 或 4:2:2/4:4:4 硬件 Profile";
            return false;
        }
    } else if (codecId == CODEC_HEVC) {
        if (chroma == CHROMA_420 && bitDepth == 8)       { wantedProfile = kDxvaHevcMain;       wantedName = "HEVC_VLD_MAIN"; }
        else if (chroma == CHROMA_420 && bitDepth == 10) { wantedProfile = kDxvaHevcMain10;     wantedName = "HEVC_VLD_MAIN10"; }
        else if (chroma == CHROMA_420 && bitDepth == 12) { wantedProfile = kDxvaHevcMain12;     wantedName = "HEVC_VLD_MAIN12"; }
        else if (chroma == CHROMA_422 && bitDepth == 8)  { wantedProfile = kDxvaHevcMain422_8;  wantedName = "HEVC_VLD_MAIN422_8"; }
        else if (chroma == CHROMA_422 && bitDepth == 10) { wantedProfile = kDxvaHevcMain10_422; wantedName = "HEVC_VLD_MAIN10_422"; }
        else if (chroma == CHROMA_422 && bitDepth == 12) { wantedProfile = kDxvaHevcMain12_422; wantedName = "HEVC_VLD_MAIN12_422"; }
        else if (chroma == CHROMA_444 && bitDepth == 8)  { wantedProfile = kDxvaHevcMain444_8;  wantedName = "HEVC_VLD_MAIN444_8"; }
        else if (chroma == CHROMA_444 && bitDepth == 10) { wantedProfile = kDxvaHevcMain10_444; wantedName = "HEVC_VLD_MAIN10_444"; }
        else if (chroma == CHROMA_444 && bitDepth == 12) { wantedProfile = kDxvaHevcMain12_444; wantedName = "HEVC_VLD_MAIN12_444"; }
        else { outDetail = "不支持的 HEVC 色度/位深组合"; return false; }
    } else if (codecId == CODEC_VP8) {
        if (chroma != CHROMA_420 || bitDepth != 8) {
            outDetail = "VP8 仅支持 4:2:0 8-bit";
            return false;
        }
        wantedProfile = kDxvaVp8;
        wantedName = "VP8_VLD";
    } else if (codecId == CODEC_MPEG2) {
        if ((chroma != CHROMA_420 && chroma != CHROMA_422) || bitDepth != 8) {
            outDetail = "MPEG-2 测试路径仅支持 4:2:0/4:2:2 8-bit";
            return false;
        }
        wantedProfile = kDxvaMpeg2;
        wantedName = "MPEG2_VLD";
        altProfile = kDxvaMpeg1And2;
        altName = "MPEG2and1_VLD";
    } else if (codecId == CODEC_VVC) {
        outDetail = "本程序的 D3D11/MF 路径尚未提供 H.266 原生接口；请使用 FFmpeg/QSV";
        return false;
    } else if (codecId == CODEC_MJPEG) {
        if (bitDepth != 8) {
            outDetail = "当前 MJPEG 测试路径仅支持 8-bit";
            return false;
        }
        if (chroma == CHROMA_420) { wantedProfile = kDxvaMjpeg420; wantedName = "MJPEG_VLD_420"; }
        else if (chroma == CHROMA_422) { wantedProfile = kDxvaMjpeg422; wantedName = "MJPEG_VLD_422"; }
        else if (chroma == CHROMA_444) { wantedProfile = kDxvaMjpeg444; wantedName = "MJPEG_VLD_444"; }
        else { outDetail = "不支持的 MJPEG 色度组合"; return false; }
    } else if (codecId == CODEC_VP9) {
        if (chroma == CHROMA_420 && bitDepth == 8)       { wantedProfile = kDxvaVp9Profile0;    wantedName = "VP9_VLD_PROFILE0"; }
        else if (chroma == CHROMA_420 && bitDepth == 10) { wantedProfile = kDxvaVp9Profile2_10; wantedName = "VP9_VLD_10BIT_PROFILE2"; }
        else if (bitDepth == 12) { outDetail = "D3D11 Video 标准规范未定义 VP9 12-bit 硬件解码 Profile"; return false; }
        else { outDetail = "D3D11 Video 无 VP9 4:2:2/4:4:4 硬件解码 Profile"; return false; }
    } else if (codecId == CODEC_AV1) {
        if (bitDepth == 12) {
            if (chroma == CHROMA_420) {
                wantedProfile = kDxvaAv1Profile2_12_420;
                wantedName = "AV1_VLD_12BIT_PROFILE2_420";
                altProfile = kDxvaAv1Profile2_12;
                altName = "AV1_VLD_12BIT_PROFILE2";
            } else if (chroma == CHROMA_422 || chroma == CHROMA_444) {
                wantedProfile = kDxvaAv1Profile2_12;
                wantedName = "AV1_VLD_12BIT_PROFILE2";
            } else {
                outDetail = "不支持的 AV1 12-bit 色度组合";
                return false;
            }
        } else if (bitDepth == 8 || bitDepth == 10) {
            if (chroma == CHROMA_420)      { wantedProfile = kDxvaAv1Profile0; wantedName = "AV1_VLD_PROFILE0"; }
            else if (chroma == CHROMA_444) { wantedProfile = kDxvaAv1Profile1; wantedName = "AV1_VLD_PROFILE1"; }
            else if (chroma == CHROMA_422) { wantedProfile = kDxvaAv1Profile2; wantedName = "AV1_VLD_PROFILE2"; }
            else { outDetail = "不支持的 AV1 色度组合"; return false; }
        } else {
            outDetail = "不支持的 AV1 位深";
            return false;
        }
    } else {
        outDetail = "未知编码格式";
        return false;
    }

    UINT profileCount = vdev->GetVideoDecoderProfileCount();
    bool hasProfile = false;
    HRESULT profileQueryFailure = S_OK;
    for (UINT i = 0; i < profileCount; ++i) {
        GUID g{};
        HRESULT profileHr = vdev->GetVideoDecoderProfile(i, &g);
        if (FAILED(profileHr)) {
            profileQueryFailure = profileHr;
            continue;
        }
        {
            if (IsEqualGUID(g, wantedProfile)) {
                hasProfile = true;
                break;
            }
            if (!IsEqualGUID(altProfile, GUID_NULL) && IsEqualGUID(g, altProfile)) {
                wantedProfile = altProfile;
                wantedName = altName;
                hasProfile = true;
                break;
            }
        }
    }

    if (!hasProfile) {
        if (FAILED(profileQueryFailure)) {
            outDetail = "D3D11 解码 Profile 枚举失败: " + FormatHr(profileQueryFailure);
            return false;
        }
        outDetail = "驱动未暴露 D3D11 解码 Profile (" + wantedName + ")";
        return false;
    }

    DXGI_FORMAT fmt = GetTargetDxgiFormat(chroma, bitDepth);
    BOOL fmtOk = FALSE;
    hr = vdev->CheckVideoDecoderFormat(&wantedProfile, fmt, &fmtOk);
    if (FAILED(hr)) {
        outDetail = "D3D11 查询输出表面格式失败: " + FormatHr(hr);
        return false;
    }
    if (!fmtOk) {
        outDetail = "Profile " + wantedName + " 不支持目标输出表面格式";
        return false;
    }

    // Check decoder config at requested resolution (filters out H.264 8K where driver caps at 4096x4096)
    D3D11_VIDEO_DECODER_DESC desc{};
    desc.Guid = wantedProfile;
    desc.SampleWidth = (UINT)width;
    desc.SampleHeight = (UINT)height;
    desc.OutputFormat = fmt;

    UINT cfgCount = 0;
    hr = vdev->GetVideoDecoderConfigCount(&desc, &cfgCount);
    if (FAILED(hr)) {
        outDetail = "D3D11 查询解码配置失败: " + FormatHr(hr);
        return false;
    }
    if (cfgCount == 0) {
        outDetail = "Profile " + wantedName + " 不支持 " + std::to_string(width) + "x" + std::to_string(height);
        return false;
    }

    // H.264 hardware decoder max dimension guard (DXVA drivers occasionally return cfgCount>0 for 8K H.264 before failing at CreateVideoDecoder)
    if (codecId == CODEC_H264 && (width > 4096 || height > 4096)) {
        D3D11_VIDEO_DECODER_CONFIG cfg{};
        if (SUCCEEDED(vdev->GetVideoDecoderConfig(&desc, 0, &cfg))) {
            ComPtr<ID3D11VideoDecoder> testDec;
            if (FAILED(vdev->CreateVideoDecoder(&desc, &cfg, &testDec)) || !testDec) {
                outDetail = "CreateVideoDecoder 拒绝 8K H.264 (" + std::to_string(width) + "x" + std::to_string(height) + ")";
                return false;
            }
        }
    }

    outProfileName = wantedName;
    outDetail = "D3D11 Video 原生硬件解码支持 (" + wantedName + ", 配置数=" + std::to_string(cfgCount) + ")";
    return true;
}

static bool VendorNameMatches(uint32_t vendorId, const std::string& mftName, const std::string& vendorAttr) {
    auto containsCi = [](const std::string& hay, const char* needle) {
        std::string a = hay;
        std::string b = needle;
        std::transform(a.begin(), a.end(), a.begin(), [](unsigned char c) { return (char)tolower(c); });
        std::transform(b.begin(), b.end(), b.begin(), [](unsigned char c) { return (char)tolower(c); });
        return a.find(b) != std::string::npos;
    };

    if (vendorId == 0x10DE) {
        return containsCi(vendorAttr, "VEN_10DE") || containsCi(mftName, "NVIDIA") || containsCi(mftName, "NVENC");
    }
    if (vendorId == 0x8086) {
        return containsCi(vendorAttr, "VEN_8086") || containsCi(mftName, "Intel") || containsCi(mftName, "QSV") || containsCi(mftName, "Quick Sync");
    }
    if (vendorId == 0x1002 || vendorId == 0x1022) {
        return containsCi(vendorAttr, "VEN_1002") || containsCi(vendorAttr, "VEN_1022") || containsCi(mftName, "AMD") || containsCi(mftName, "AMF");
    }
    return false;
}

static std::string GetActivateString(IMFActivate* act, REFGUID key) {
    UINT32 len = 0;
    if (FAILED(act->GetStringLength(key, &len)) || len == 0) return {};
    std::wstring buf(len + 1, L'\0');
    if (FAILED(act->GetString(key, buf.data(), len + 1, &len))) return {};
    buf.resize(len);
    return WideToUtf8(buf);
}

HRESULT FindAndActivateHwEncoderMft(
    uint32_t targetVendorId,
    LUID adapterLuid,
    IMFDXGIDeviceManager* dxgiMgr,
    int32_t codecId,
    ComPtr<IMFTransform>& outMft,
    ComPtr<IMFActivate>& outActivate,
    std::string& outMftName,
    bool& outIsAsync,
    std::string& outError,
    int32_t preferredInstanceIndex)
{
    GUID subtype = GetMfVideoSubtypeForCodec(codecId);
    if (IsEqualGUID(subtype, GUID_NULL)) {
        outError = "不支持的编码格式 ID";
        return E_INVALIDARG;
    }

    MFT_REGISTER_TYPE_INFO outInfo{ MFMediaType_Video, subtype };
    IMFActivate** ppActivates = nullptr;
    UINT32 count = 0;
    bool enumeratedByLuid = false;

    // Prefer MFTEnum2 with MFT_ENUM_ADAPTER_LUID so multi-GPU & AMD hardware MFTs bind to the exact target GPU
    if (adapterLuid.LowPart != 0 || adapterLuid.HighPart != 0) {
        ComPtr<IMFAttributes> enumAttrs;
        if (SUCCEEDED(MFCreateAttributes(&enumAttrs, 1)) && enumAttrs &&
            SUCCEEDED(enumAttrs->SetBlob(MFT_ENUM_ADAPTER_LUID, reinterpret_cast<const UINT8*>(&adapterLuid), sizeof(LUID)))) {
            HRESULT hr2 = MFTEnum2(
                MFT_CATEGORY_VIDEO_ENCODER,
                MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG_SORTANDFILTER,
                nullptr,
                &outInfo,
                enumAttrs.Get(),
                &ppActivates,
                &count);
            if (SUCCEEDED(hr2) && count > 0) {
                enumeratedByLuid = true;
            } else {
                if (ppActivates) {
                    for (UINT32 i = 0; i < count; ++i) ppActivates[i]->Release();
                    CoTaskMemFree(ppActivates);
                    ppActivates = nullptr;
                    count = 0;
                }
            }
        }
    }

    // Fallback to MFTEnumEx when driver does not advertise per-LUID hardware MFTs
    if (!enumeratedByLuid) {
        HRESULT hr = MFTEnumEx(
            MFT_CATEGORY_VIDEO_ENCODER,
            MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG_SORTANDFILTER,
            nullptr,
            &outInfo,
            &ppActivates,
            &count);

        if (FAILED(hr) || count == 0) {
            if (ppActivates) CoTaskMemFree(ppActivates);
            outError = std::string("系统未注册 ") + GetCodecShortName(codecId) + " 硬件编码器 MFT";
            return E_FAIL;
        }
    }

    // Order candidates: exact vendor match first (when enumerated by LUID, also allow unmatched friendly names as fallback)
    std::vector<UINT32> ordered;
    for (UINT32 i = 0; i < count; ++i) {
        std::string name = GetActivateString(ppActivates[i], MFT_FRIENDLY_NAME_Attribute);
        std::string ven  = GetActivateString(ppActivates[i], MFT_ENUM_HARDWARE_VENDOR_ID_Attribute);
        if (VendorNameMatches(targetVendorId, name, ven)) ordered.push_back(i);
    }
    if (enumeratedByLuid && ordered.empty()) {
        for (UINT32 i = 0; i < count; ++i) ordered.push_back(i);
    }

    // Rotate candidate MFTs by preferredInstanceIndex so multi-encoder GPUs (e.g. NVIDIA Encoder MFT 1 / 2 / 3) distribute sessions across all physical encoders
    if (ordered.size() > 1 && preferredInstanceIndex > 0) {
        size_t rot = (size_t)preferredInstanceIndex % ordered.size();
        std::rotate(ordered.begin(), ordered.begin() + rot, ordered.end());
    }

    HRESULT lastHr = E_FAIL;
    std::string lastErr = "未找到匹配目标显卡厂商的硬件编码器 MFT";

    for (UINT32 idx : ordered) {
        IMFActivate* act = ppActivates[idx];
        std::string name = GetActivateString(act, MFT_FRIENDLY_NAME_Attribute);
        ComPtr<IMFTransform> mft;
        HRESULT hr = act->ActivateObject(IID_PPV_ARGS(&mft));
        if (FAILED(hr) || !mft) {
            lastHr = hr;
            lastErr = "激活 MFT (" + name + ") 失败: " + FormatHr(hr);
            continue;
        }

        // Unlock Async MFT if required (standard for almost all Windows hardware video encoder MFTs)
        ComPtr<IMFAttributes> attrs;
        bool isAsync = false;
        if (SUCCEEDED(mft->GetAttributes(&attrs)) && attrs) {
            UINT32 asyncFlag = 0;
            if (SUCCEEDED(attrs->GetUINT32(MF_TRANSFORM_ASYNC, &asyncFlag)) && asyncFlag != 0) {
                isAsync = true;
                attrs->SetUINT32(MF_TRANSFORM_ASYNC_UNLOCK, TRUE);
            }
        }

        // Bind to our exact target GPU's IMFDXGIDeviceManager
        if (dxgiMgr) {
            hr = mft->ProcessMessage(MFT_MESSAGE_SET_D3D_MANAGER, reinterpret_cast<ULONG_PTR>(dxgiMgr));
            if (FAILED(hr)) {
                mft.Reset();
                act->ShutdownObject();
                lastHr = hr;
                lastErr = "MFT (" + name + ") 绑定目标显卡 D3D11 设备失败: " + FormatHr(hr);
                continue;
            }
        }

        outMft = mft;
        outActivate = act;
        outMftName = name.empty() ? "Hardware MFT" : name;
        outIsAsync = isAsync;
        for (UINT32 i = 0; i < count; ++i) ppActivates[i]->Release();
        CoTaskMemFree(ppActivates);
        return S_OK;
    }

    for (UINT32 i = 0; i < count; ++i) ppActivates[i]->Release();
    CoTaskMemFree(ppActivates);
    outError = lastErr;
    return lastHr;
}

void FillDynamicTestFrame(
    int32_t width,
    int32_t height,
    int32_t chroma,
    int32_t bitDepth,
    int32_t frameIdx,
    std::vector<uint8_t>& buffer,
    uint32_t& outRowPitch)
{
    uint32_t shift = (uint32_t)(frameIdx * 17);
    uint32_t seed = 0x9E3779B9u ^ (uint32_t)(frameIdx * 2654435761u);

    // Mild film-grain dither [-3, +3] in 8-bit (scaled 4x to [-12, +12] in 10-bit) combined with
    // moving structured blocks/bars/gradients so encoders see realistic detail without incompressible
    // white static capping denoised VCN/QSV/NVENC encodes below 28 dB.
    auto nextDither = [&seed]() -> int32_t {
        seed = seed * 1664525u + 1013904223u;
        return (int32_t)((seed >> 24) & 0x07) - 3; // [-3, +4] -> clamped small grain
    };

    if (chroma == CHROMA_420 && bitDepth == 8) {
        // NV12: Y plane (W*H bytes) + interleaved UV plane (W*(H/2) bytes)
        outRowPitch = (uint32_t)width;
        buffer.resize((size_t)width * height * 3 / 2);
        uint8_t* yPlane = buffer.data();
        uint8_t* uvPlane = buffer.data() + (size_t)width * height;

        for (int y = 0; y < height; ++y) {
            uint8_t* row = yPlane + (size_t)y * width;
            int ys = y + (int)shift;
            int barBase = (ys >> 4) & 0x7;
            int yBlk = (ys >> 4) & 1;
            for (int x = 0; x < width; ++x) {
                int xs = x + (int)shift;
                int checker = (((xs >> 4) & 1) ^ yBlk) ? 14 : -14;
                int v = 40 + ((xs * 140) / width) + (barBase * 7) + checker + nextDither();
                row[x] = (uint8_t)std::clamp(v, 16, 235);
            }
        }
        int uvH = height / 2;
        for (int y = 0; y < uvH; ++y) {
            uint8_t* row = uvPlane + (size_t)y * width;
            for (int x = 0; x < width; x += 2) {
                int u = 80 + (((x + (int)shift) * 96) / width) + (nextDither() >> 1);
                int v = 80 + (((y * 2 + (int)shift) * 96) / height) + (nextDither() >> 1);
                row[x]     = (uint8_t)std::clamp(u, 16, 240);
                row[x + 1] = (uint8_t)std::clamp(v, 16, 240);
            }
        }
        return;
    }

    if (chroma == CHROMA_420 && bitDepth >= 10) {
        // P010 (<< 6) or P016 for 12-bit (<< 4): 16-bit per sample MSB aligned
        const int shiftBits = (bitDepth >= 12) ? 4 : 6;
        const int scale = (bitDepth >= 12) ? 16 : 4;
        const int loY = 16 * scale, hiY = 235 * scale, hiUV = 240 * scale;
        outRowPitch = (uint32_t)(width * 2);
        buffer.resize((size_t)width * height * 3);
        uint16_t* yPlane = reinterpret_cast<uint16_t*>(buffer.data());
        uint16_t* uvPlane = yPlane + (size_t)width * height;

        for (int y = 0; y < height; ++y) {
            uint16_t* row = yPlane + (size_t)y * width;
            int ys = y + (int)shift;
            int barBase = (ys >> 4) & 0x7;
            int yBlk = (ys >> 4) & 1;
            for (int x = 0; x < width; ++x) {
                int xs = x + (int)shift;
                int checker = (((xs >> 4) & 1) ^ yBlk) ? (14 * scale) : -(14 * scale);
                int vN = (40 * scale) + ((xs * 140 * scale) / width) + (barBase * 7 * scale) + checker + (nextDither() * scale);
                row[x] = (uint16_t)(std::clamp(vN, loY, hiY) << shiftBits);
            }
        }
        int uvH = height / 2;
        for (int y = 0; y < uvH; ++y) {
            uint16_t* row = uvPlane + (size_t)y * width;
            for (int x = 0; x < width; x += 2) {
                int uN = (80 * scale) + (((x + (int)shift) * 96 * scale) / width) + (nextDither() * (scale / 2));
                int vN = (80 * scale) + (((y * 2 + (int)shift) * 96 * scale) / height) + (nextDither() * (scale / 2));
                row[x]     = (uint16_t)(std::clamp(uN, loY, hiUV) << shiftBits);
                row[x + 1] = (uint16_t)(std::clamp(vN, loY, hiUV) << shiftBits);
            }
        }
        return;
    }

    if (chroma == CHROMA_422 && bitDepth == 8) {
        // YUY2: Y0 U0 Y1 V0 (2 bytes per pixel)
        outRowPitch = (uint32_t)(width * 2);
        buffer.resize((size_t)width * height * 2);
        for (int y = 0; y < height; ++y) {
            uint8_t* row = buffer.data() + (size_t)y * outRowPitch;
            int ys = y + (int)shift;
            int yBlk = (ys >> 4) & 1;
            for (int x = 0; x < width; x += 2) {
                int xs = x + (int)shift;
                int checker = (((xs >> 4) & 1) ^ yBlk) ? 14 : -14;
                int y0 = std::clamp(40 + ((xs * 140) / width) + checker + nextDither(), 16, 235);
                int y1 = std::clamp(y0 + (nextDither() >> 1), 16, 235);
                int u  = std::clamp(80 + ((xs * 96) / width), 16, 240);
                int v  = std::clamp(80 + ((ys * 96) / height), 16, 240);
                row[x * 2 + 0] = (uint8_t)y0;
                row[x * 2 + 1] = (uint8_t)u;
                row[x * 2 + 2] = (uint8_t)y1;
                row[x * 2 + 3] = (uint8_t)v;
            }
        }
        return;
    }

    if (chroma == CHROMA_422 && bitDepth >= 10) {
        // Y210 (<< 6) or Y216 for 12-bit (<< 4): Y0 U0 Y1 V0 as 16-bit MSB aligned (4 bytes per pixel)
        const int shiftBits = (bitDepth >= 12) ? 4 : 6;
        const int scale = (bitDepth >= 12) ? 16 : 4;
        const int loY = 16 * scale, hiY = 235 * scale, hiUV = 240 * scale;
        outRowPitch = (uint32_t)(width * 4);
        buffer.resize((size_t)width * height * 4);
        for (int y = 0; y < height; ++y) {
            uint16_t* row = reinterpret_cast<uint16_t*>(buffer.data() + (size_t)y * outRowPitch);
            int ys = y + (int)shift;
            int yBlk = (ys >> 4) & 1;
            for (int x = 0; x < width; x += 2) {
                int xs = x + (int)shift;
                int checker = (((xs >> 4) & 1) ^ yBlk) ? (14 * scale) : -(14 * scale);
                int y0 = std::clamp((40 * scale) + ((xs * 140 * scale) / width) + checker + nextDither() * scale, loY, hiY);
                int y1 = std::clamp(y0 + nextDither() * (scale / 2), loY, hiY);
                int u  = std::clamp((80 * scale) + ((xs * 96 * scale) / width), loY, hiUV);
                int v  = std::clamp((80 * scale) + ((ys * 96 * scale) / height), loY, hiUV);
                row[x * 2 + 0] = (uint16_t)(y0 << shiftBits);
                row[x * 2 + 1] = (uint16_t)(u << shiftBits);
                row[x * 2 + 2] = (uint16_t)(y1 << shiftBits);
                row[x * 2 + 3] = (uint16_t)(v << shiftBits);
            }
        }
        return;
    }

    if (chroma == CHROMA_444 && bitDepth >= 12) {
        // Y416: U, Y, V, A as 16-bit MSB aligned (12-bit << 4, 8 bytes per pixel)
        outRowPitch = (uint32_t)(width * 8);
        buffer.resize((size_t)width * height * 8);
        for (int y = 0; y < height; ++y) {
            uint16_t* row = reinterpret_cast<uint16_t*>(buffer.data() + (size_t)y * outRowPitch);
            int ys = y + (int)shift;
            int yBlk = (ys >> 4) & 1;
            for (int x = 0; x < width; ++x) {
                int xs = x + (int)shift;
                int checker = (((xs >> 4) & 1) ^ yBlk) ? 224 : -224;
                int u12 = std::clamp(1280 + ((xs * 1536) / width), 256, 3840);
                int y12 = std::clamp(640 + ((xs * 2240) / width) + checker + nextDither() * 16, 256, 3760);
                int v12 = std::clamp(1280 + ((ys * 1536) / height), 256, 3840);
                row[x * 4 + 0] = (uint16_t)(u12 << 4);
                row[x * 4 + 1] = (uint16_t)(y12 << 4);
                row[x * 4 + 2] = (uint16_t)(v12 << 4);
                row[x * 4 + 3] = 0xFFF0u;
            }
        }
        return;
    }

    if (chroma == CHROMA_444 && bitDepth == 8) {
        // AYUV: V, U, Y, A (4 bytes per pixel)
        outRowPitch = (uint32_t)(width * 4);
        buffer.resize((size_t)width * height * 4);
        for (int y = 0; y < height; ++y) {
            uint8_t* row = buffer.data() + (size_t)y * outRowPitch;
            int ys = y + (int)shift;
            int yBlk = (ys >> 4) & 1;
            for (int x = 0; x < width; ++x) {
                int xs = x + (int)shift;
                int checker = (((xs >> 4) & 1) ^ yBlk) ? 14 : -14;
                row[x * 4 + 0] = (uint8_t)std::clamp(80 + ((ys * 96) / height), 16, 240);
                row[x * 4 + 1] = (uint8_t)std::clamp(80 + ((xs * 96) / width), 16, 240);
                row[x * 4 + 2] = (uint8_t)std::clamp(40 + ((xs * 140) / width) + checker + nextDither(), 16, 235);
                row[x * 4 + 3] = 255;
            }
        }
        return;
    }

    // Y410: packed 10-bit U(0..9), Y(10..19), V(20..29), A(30..31) (4 bytes per pixel)
    outRowPitch = (uint32_t)(width * 4);
    buffer.resize((size_t)width * height * 4);
    for (int y = 0; y < height; ++y) {
        uint32_t* row = reinterpret_cast<uint32_t*>(buffer.data() + (size_t)y * outRowPitch);
        int ys = y + (int)shift;
        int yBlk = (ys >> 4) & 1;
        for (int x = 0; x < width; ++x) {
            int xs = x + (int)shift;
            int checker = (((xs >> 4) & 1) ^ yBlk) ? 56 : -56;
            uint32_t u = (uint32_t)std::clamp(320 + ((xs * 384) / width), 64, 960);
            uint32_t l = (uint32_t)std::clamp(160 + ((xs * 560) / width) + checker + nextDither() * 4, 64, 940);
            uint32_t v = (uint32_t)std::clamp(320 + ((ys * 384) / height), 64, 960);
            row[x] = (3u << 30) | (v << 20) | (l << 10) | u;
        }
    }
}

namespace {

class BitReader {
public:
    BitReader(const uint8_t* data, size_t size) : data_(data), bitLen_(size * 8) {}

    bool Eof() const { return bitPos_ >= bitLen_; }

    uint32_t ReadBit() {
        if (bitPos_ >= bitLen_) return 0;
        uint32_t b = (data_[bitPos_ >> 3] >> (7 - (bitPos_ & 7))) & 1u;
        ++bitPos_;
        return b;
    }

    uint32_t ReadBits(int n) {
        uint32_t v = 0;
        for (int i = 0; i < n; ++i) {
            v = (v << 1) | ReadBit();
        }
        return v;
    }

    void SkipBits(int n) {
        if (n <= 0) return;
        bitPos_ = std::min(bitLen_, bitPos_ + (size_t)n);
    }

    uint32_t ReadUE() {
        int zeros = 0;
        while (!Eof() && ReadBit() == 0 && zeros < 31) ++zeros;
        if (zeros == 0) return 0;
        return ((1u << zeros) - 1u) + ReadBits(zeros);
    }

    uint32_t ReadAv1Uvlc() {
        int zeros = 0;
        while (!Eof() && ReadBit() == 0 && zeros < 32) ++zeros;
        if (zeros >= 32) return 0xFFFFFFFFu;
        return ReadBits(zeros) + ((1u << zeros) - 1u);
    }

private:
    const uint8_t* data_;
    size_t bitLen_;
    size_t bitPos_ = 0;
};

std::vector<uint8_t> RemoveEmulationPrevention(const uint8_t* data, size_t len) {
    std::vector<uint8_t> out;
    out.reserve(len);
    for (size_t i = 0; i < len; ++i) {
        if (i + 2 < len && data[i] == 0x00 && data[i + 1] == 0x00 && data[i + 2] == 0x03) {
            out.push_back(0x00);
            out.push_back(0x00);
            i += 2; // skip 0x03
        } else {
            out.push_back(data[i]);
        }
    }
    return out;
}

struct NalSlice {
    const uint8_t* ptr;
    size_t len;
};

std::vector<NalSlice> SplitAnnexBNals(const uint8_t* data, size_t size) {
    std::vector<NalSlice> nals;
    auto findStart = [&](size_t from, size_t& scLen) -> size_t {
        for (size_t i = from; i + 2 < size; ++i) {
            if (data[i] == 0 && data[i + 1] == 0) {
                if (data[i + 2] == 1) { scLen = 3; return i; }
                if (i + 3 < size && data[i + 2] == 0 && data[i + 3] == 1) { scLen = 4; return i; }
            }
        }
        scLen = 0;
        return size;
    };

    size_t scLen = 0;
    size_t pos = findStart(0, scLen);
    while (pos < size) {
        size_t nalStart = pos + scLen;
        size_t nextScLen = 0;
        size_t nextPos = findStart(nalStart, nextScLen);
        if (nextPos > nalStart) {
            nals.push_back({ data + nalStart, nextPos - nalStart });
        }
        pos = nextPos;
        scLen = nextScLen;
    }
    return nals;
}

int32_t MapChromaFormatIdc(uint32_t idc) {
    switch (idc) {
        case 1: return CHROMA_420;
        case 2: return CHROMA_422;
        case 3: return CHROMA_444;
        default: return 0;
    }
}

bool ParseH264Sps(const uint8_t* data, size_t size, int32_t& outChroma, int32_t& outBitDepth) {
    for (const auto& nal : SplitAnnexBNals(data, size)) {
        if (nal.len < 4) continue;
        uint8_t nalType = nal.ptr[0] & 0x1Fu;
        if (nalType != 7) continue;

        auto rbsp = RemoveEmulationPrevention(nal.ptr + 1, nal.len - 1);
        if (rbsp.size() < 3) continue;
        BitReader br(rbsp.data(), rbsp.size());
        uint32_t profileIdc = br.ReadBits(8);
        br.SkipBits(16); // constraint flags + level_idc
        (void)br.ReadUE(); // seq_parameter_set_id

        uint32_t chromaIdc = 1;
        uint32_t bitDepthLumaMinus8 = 0;
        if (profileIdc == 100 || profileIdc == 110 || profileIdc == 122 || profileIdc == 244 ||
            profileIdc == 44 || profileIdc == 83 || profileIdc == 86 || profileIdc == 118 ||
            profileIdc == 128 || profileIdc == 138 || profileIdc == 139 || profileIdc == 134 || profileIdc == 135) {
            chromaIdc = br.ReadUE();
            if (chromaIdc == 3) {
                (void)br.ReadBit(); // separate_colour_plane_flag
            }
            bitDepthLumaMinus8 = br.ReadUE();
            (void)br.ReadUE(); // bit_depth_chroma_minus8
        }
        outChroma = MapChromaFormatIdc(chromaIdc);
        outBitDepth = (int32_t)(8 + bitDepthLumaMinus8);
        return outChroma != 0;
    }
    return false;
}

bool ParseHevcSps(const uint8_t* data, size_t size, int32_t& outChroma, int32_t& outBitDepth) {
    for (const auto& nal : SplitAnnexBNals(data, size)) {
        if (nal.len < 16) continue;
        uint8_t nalType = (nal.ptr[0] >> 1) & 0x3Fu;
        if (nalType != 33) continue;

        auto rbsp = RemoveEmulationPrevention(nal.ptr + 2, nal.len - 2);
        if (rbsp.size() < 14) continue;
        BitReader br(rbsp.data(), rbsp.size());
        br.SkipBits(4); // sps_video_parameter_set_id
        uint32_t maxSubLayersMinus1 = br.ReadBits(3);
        br.SkipBits(1); // sps_temporal_id_nesting_flag

        // profile_tier_level(1, maxSubLayersMinus1)
        br.SkipBits(8 + 32 + 48 + 8); // general profile + compat + constraints + level
        uint8_t subProf[8]{}, subLvl[8]{};
        for (uint32_t i = 0; i < maxSubLayersMinus1 && i < 8; ++i) {
            subProf[i] = (uint8_t)br.ReadBit();
            subLvl[i] = (uint8_t)br.ReadBit();
        }
        if (maxSubLayersMinus1 > 0) {
            for (uint32_t i = maxSubLayersMinus1; i < 8; ++i) br.SkipBits(2);
        }
        for (uint32_t i = 0; i < maxSubLayersMinus1 && i < 8; ++i) {
            if (subProf[i]) br.SkipBits(88);
            if (subLvl[i]) br.SkipBits(8);
        }

        (void)br.ReadUE(); // sps_seq_parameter_set_id
        uint32_t chromaIdc = br.ReadUE();
        if (chromaIdc == 3) {
            (void)br.ReadBit(); // separate_colour_plane_flag
        }
        (void)br.ReadUE(); // pic_width_in_luma_samples
        (void)br.ReadUE(); // pic_height_in_luma_samples
        if (br.ReadBit()) { // conformance_window_flag
            (void)br.ReadUE(); (void)br.ReadUE(); (void)br.ReadUE(); (void)br.ReadUE();
        }
        uint32_t bitDepthLumaMinus8 = br.ReadUE();
        (void)br.ReadUE(); // bit_depth_chroma_minus8
        if (br.Eof()) continue;

        outChroma = MapChromaFormatIdc(chromaIdc);
        outBitDepth = (int32_t)(8 + bitDepthLumaMinus8);
        return outChroma != 0;
    }
    return false;
}

bool ParseAv1SeqHeader(const uint8_t* data, size_t size, int32_t& outChroma, int32_t& outBitDepth) {
    size_t pos = 0;
    while (pos < size) {
        uint8_t hdr = data[pos++];
        if (hdr & 0x80u) break; // forbidden bit
        uint8_t obuType = (hdr >> 3) & 0x0Fu;
        bool hasExt = (hdr & 0x04u) != 0;
        bool hasSize = (hdr & 0x02u) != 0;
        if (hasExt) {
            if (pos >= size) break;
            ++pos;
        }
        size_t obuSize = 0;
        if (hasSize) {
            int shift = 0;
            bool ok = false;
            while (pos < size && shift < 56) {
                uint8_t b = data[pos++];
                obuSize |= (size_t)(b & 0x7Fu) << shift;
                if ((b & 0x80u) == 0) { ok = true; break; }
                shift += 7;
            }
            if (!ok || pos + obuSize > size) break;
        } else {
            obuSize = size - pos;
        }

        if (obuType == 1 && obuSize >= 4) { // OBU_SEQUENCE_HEADER
            BitReader br(data + pos, obuSize);
            uint32_t seqProfile = br.ReadBits(3);
            (void)br.ReadBit(); // still_picture
            uint32_t reducedHdr = br.ReadBit();
            if (reducedHdr) {
                br.SkipBits(5); // seq_level_idx[0]
            } else {
                uint32_t timingPresent = br.ReadBit();
                uint32_t decModelPresent = 0;
                uint32_t bufDelayLenMinus1 = 0;
                if (timingPresent) {
                    br.SkipBits(64); // num_units_in_display_tick + time_scale
                    if (br.ReadBit()) (void)br.ReadAv1Uvlc(); // equal_picture_interval
                    decModelPresent = br.ReadBit();
                    if (decModelPresent) {
                        bufDelayLenMinus1 = br.ReadBits(5);
                        br.SkipBits(32 + 5 + 5);
                    }
                }
                uint32_t initDelayPresent = br.ReadBit();
                uint32_t opCntMinus1 = br.ReadBits(5);
                for (uint32_t i = 0; i <= opCntMinus1; ++i) {
                    br.SkipBits(12); // operating_point_idc
                    uint32_t lvl = br.ReadBits(5);
                    if (lvl > 7) br.SkipBits(1); // seq_tier
                    if (decModelPresent && br.ReadBit()) {
                        br.SkipBits((int)(2 * (bufDelayLenMinus1 + 1) + 1));
                    }
                    if (initDelayPresent && br.ReadBit()) {
                        br.SkipBits(4);
                    }
                }
            }

            uint32_t fwBits = br.ReadBits(4) + 1;
            uint32_t fhBits = br.ReadBits(4) + 1;
            br.SkipBits((int)(fwBits + fhBits));
            if (!reducedHdr) {
                if (br.ReadBit()) br.SkipBits(7); // frame_id_numbers_present_flag
            }
            br.SkipBits(3); // sb128 + filter_intra + intra_edge_filter
            if (!reducedHdr) {
                br.SkipBits(4); // interintra + masked + warped + dual_filter
                uint32_t orderHint = br.ReadBit();
                if (orderHint) br.SkipBits(2); // jnt_comp + ref_frame_mvs
                uint32_t chooseSc = br.ReadBit();
                uint32_t forceSc = chooseSc ? 2u : br.ReadBit();
                if (forceSc > 0) {
                    if (!br.ReadBit()) br.SkipBits(1); // integer_mv
                }
                if (orderHint) br.SkipBits(3); // order_hint_bits_minus_1
            }
            br.SkipBits(3); // superres + cdef + restoration

            // color_config()
            uint32_t highBitdepth = br.ReadBit();
            int32_t bitDepth = 8;
            if (seqProfile == 2 && highBitdepth) {
                uint32_t twelveBit = br.ReadBit();
                bitDepth = twelveBit ? 12 : 10;
            } else {
                bitDepth = highBitdepth ? 10 : 8;
            }
            uint32_t mono = (seqProfile == 1) ? 0u : br.ReadBit();
            uint32_t colorDescPresent = br.ReadBit();
            uint32_t cp = 2, tc = 2, mc = 2;
            if (colorDescPresent) {
                cp = br.ReadBits(8);
                tc = br.ReadBits(8);
                mc = br.ReadBits(8);
            }
            if (br.Eof()) return false;

            int32_t chroma = CHROMA_420;
            if (mono) {
                chroma = 0;
            } else if (cp == 1 && tc == 13 && mc == 0) {
                chroma = CHROMA_444;
            } else {
                (void)br.ReadBit(); // color_range
                if (seqProfile == 0) {
                    chroma = CHROMA_420;
                } else if (seqProfile == 1) {
                    chroma = CHROMA_444;
                } else {
                    uint32_t subX = 1, subY = 0;
                    if (bitDepth == 12) {
                        subX = br.ReadBit();
                        subY = subX ? br.ReadBit() : 0u;
                    }
                    if (subX == 1 && subY == 1) chroma = CHROMA_420;
                    else if (subX == 1 && subY == 0) chroma = CHROMA_422;
                    else if (subX == 0 && subY == 0) chroma = CHROMA_444;
                    else chroma = 0;
                }
            }
            if (chroma != 0) {
                outChroma = chroma;
                outBitDepth = bitDepth;
                return true;
            }
        }
        pos += obuSize;
    }
    return false;
}

bool ParseVp9UncompressedHeader(const uint8_t* data, size_t size, int32_t& outChroma, int32_t& outBitDepth) {
    if (!data || size < 6) return false;
    BitReader br(data, size);
    uint32_t frameMarker = br.ReadBits(2);
    if (frameMarker != 2) return false;
    uint32_t profLow = br.ReadBit();
    uint32_t profHigh = br.ReadBit();
    uint32_t profile = profLow | (profHigh << 1);
    if (profile == 3) (void)br.ReadBit(); // reserved_zero
    if (br.ReadBit() != 0) return false; // show_existing_frame
    uint32_t frameType = br.ReadBit(); // 0 = KEY_FRAME
    if (frameType != 0) return false;
    (void)br.ReadBit(); // show_frame
    (void)br.ReadBit(); // error_resilient_mode

    uint32_t s0 = br.ReadBits(8), s1 = br.ReadBits(8), s2 = br.ReadBits(8);
    if (s0 != 0x49 || s1 != 0x83 || s2 != 0x42) return false;

    int32_t bitDepth = 8;
    if (profile >= 2) {
        bitDepth = br.ReadBit() ? 12 : 10;
    }
    uint32_t colorSpace = br.ReadBits(3);
    int32_t chroma = CHROMA_420;
    if (colorSpace != 7) { // not CS_RGB
        (void)br.ReadBit(); // color_range
        if (profile == 1 || profile == 3) {
            uint32_t subX = br.ReadBit();
            uint32_t subY = br.ReadBit();
            (void)br.ReadBit(); // reserved_zero
            if (subX == 0 && subY == 0) chroma = CHROMA_444;
            else if (subX == 1 && subY == 0) chroma = CHROMA_422;
            else if (subX == 1 && subY == 1) chroma = CHROMA_420;
            else return false;
        } else {
            chroma = CHROMA_420;
        }
    } else {
        chroma = CHROMA_444;
    }
    if (br.Eof()) return false;
    outChroma = chroma;
    outBitDepth = bitDepth;
    return true;
}

bool ParseVp8FrameHeader(const uint8_t* data, size_t size, int32_t& chroma, int32_t& bitDepth)
{
    if (size < 10 || (data[0] & 1) != 0 ||
        data[3] != 0x9d || data[4] != 0x01 || data[5] != 0x2a) return false;
    chroma = CHROMA_420;
    bitDepth = 8;
    return true;
}

bool ParseMpeg2SequenceHeader(const uint8_t* data, size_t size, int32_t& chroma, int32_t& bitDepth)
{
    bool sequenceHeader = false;
    for (size_t i = 0; i + 5 < size; ++i) {
        if (data[i] != 0 || data[i + 1] != 0 || data[i + 2] != 1) continue;
        if (data[i + 3] == 0xb3) sequenceHeader = true;
        if (sequenceHeader && data[i + 3] == 0xb5 && (data[i + 4] >> 4) == 1) {
            int sampling = (data[i + 5] >> 1) & 3;
            if (sampling == 1) chroma = CHROMA_420;
            else if (sampling == 2) chroma = CHROMA_422;
            else if (sampling == 3) chroma = CHROMA_444;
            else return false;
            bitDepth = 8;
            return true;
        }
    }
    return false;
}

bool ParseMjpegFrameHeader(const uint8_t* data, size_t size, int32_t& chroma, int32_t& bitDepth)
{
    if (size < 4 || data[0] != 0xff || data[1] != 0xd8) return false;
    size_t pos = 2;
    while (pos < size) {
        if (data[pos++] != 0xff) return false;
        while (pos < size && data[pos] == 0xff) ++pos;
        if (pos >= size) return false;
        uint8_t marker = data[pos++];
        if (marker == 0xda || marker == 0xd9) return false;
        if (marker == 0x01 || (marker >= 0xd0 && marker <= 0xd7)) continue;
        if (size - pos < 2) return false;
        size_t length = (size_t(data[pos]) << 8) | data[pos + 1];
        if (length < 2 || length > size - pos) return false;
        if (marker == 0xc0 || marker == 0xc1 || marker == 0xc2) {
            if (length < 17 || data[pos + 7] != 3) return false;
            // Require Y, Cb and Cr component identifiers; RGB JPEG does not verify YUV 4:4:4.
            if (data[pos + 8] != 1 || data[pos + 11] != 2 || data[pos + 14] != 3) return false;
            bitDepth = data[pos + 2];
            uint8_t y = data[pos + 9], cb = data[pos + 12], cr = data[pos + 15];
            if (cb != cr || (cb >> 4) == 0 || (cb & 15) == 0) return false;
            int yh = y >> 4, yv = y & 15, ch = cb >> 4, cv = cb & 15;
            if (yh == ch && yv == cv) chroma = CHROMA_444;
            else if (yh == 2 * ch && yv == cv) chroma = CHROMA_422;
            else if (yh == 2 * ch && yv == 2 * cv) chroma = CHROMA_420;
            else return false;
            return true;
        }
        pos += length;
    }
    return false;
}

} // namespace

bool VerifyEncodedBitstreamFormat(
    int32_t codecId,
    const uint8_t* data,
    size_t size,
    int32_t expectedChroma,
    int32_t expectedBitDepth,
    bool& outParsed,
    int32_t& outActualChroma,
    int32_t& outActualBitDepth)
{
    outParsed = false;
    outActualChroma = 0;
    outActualBitDepth = 0;
    if (!data || size < 4) return true;

    bool parsed = false;
    if (codecId == CODEC_H264) {
        parsed = ParseH264Sps(data, size, outActualChroma, outActualBitDepth);
    } else if (codecId == CODEC_HEVC) {
        parsed = ParseHevcSps(data, size, outActualChroma, outActualBitDepth);
    } else if (codecId == CODEC_VP9) {
        parsed = ParseVp9UncompressedHeader(data, size, outActualChroma, outActualBitDepth);
    } else if (codecId == CODEC_AV1) {
        parsed = ParseAv1SeqHeader(data, size, outActualChroma, outActualBitDepth);
    } else if (codecId == CODEC_MJPEG) {
        parsed = ParseMjpegFrameHeader(data, size, outActualChroma, outActualBitDepth);
    } else if (codecId == CODEC_VP8) {
        parsed = ParseVp8FrameHeader(data, size, outActualChroma, outActualBitDepth);
    } else if (codecId == CODEC_MPEG2) {
        parsed = ParseMpeg2SequenceHeader(data, size, outActualChroma, outActualBitDepth);
    } else {
        return true;
    }

    if (!parsed) return true;
    outParsed = true;
    return outActualChroma == expectedChroma && outActualBitDepth == expectedBitDepth;
}
