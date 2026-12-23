// Optional Intel driver capability enumeration. Official oneVPL headers are build-only.
#include "NativeExports.h"
#include "DxgiD3d11Helper.h"
#include "third_party/onevpl/mfxdispatcher.h"
#include "third_party/onevpl/mfxstructures.h"
#include <cstring>
#include <map>
#include <mutex>
#include <vector>
#include <algorithm>

namespace {
struct SurfaceCapability {
    mfxU32 codec;
    mfxU32 profile;
    mfxRange32U width;
    mfxRange32U height;
    std::vector<mfxU32> formats;
};

struct DriverCapabilities {
    bool decodeAvailable = false;
    bool encodeAvailable = false;
    std::vector<SurfaceCapability> decode;
    std::vector<SurfaceCapability> encode;
};

std::mutex capabilityMutex;
std::map<uint64_t, DriverCapabilities> capabilities;

template<class Description>
void Capture(const Description& desc, bool& available, std::vector<SurfaceCapability>& destination) {
    if (desc.NumCodecs == 0 || !desc.Codecs) return;
    // Legacy dispatchers sometimes expose empty codec lists. Require at least one
    // fully populated profile before interpreting any absent profile as a limit.
    for (unsigned i = 0; i < desc.NumCodecs; ++i) {
        const auto& codec = desc.Codecs[i];
        if (!codec.Profiles) continue;
        for (unsigned j = 0; j < codec.NumProfiles; ++j) {
            const auto& profile = codec.Profiles[j];
            if (!profile.MemDesc) continue;
            for (unsigned k = 0; k < profile.NumMemTypes; ++k) {
                const auto& mem = profile.MemDesc[k];
                if (!mem.ColorFormats || mem.NumColorFormats == 0) continue;
                if (mem.Width.Max == 0 || mem.Height.Max == 0) continue;
                available = true;
                destination.push_back({codec.CodecID, profile.Profile, mem.Width, mem.Height,
                    std::vector<mfxU32>(mem.ColorFormats, mem.ColorFormats + mem.NumColorFormats)});
            }
        }
    }
}

DriverCapabilities ReadCapabilities(uint64_t luid) {
    DriverCapabilities result;
    HMODULE dll = LoadLibraryExW(L"libvpl.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
    if (!dll) return result;
    auto load = reinterpret_cast<decltype(&MFXLoad)>(GetProcAddress(dll, "MFXLoad"));
    auto enumerate = reinterpret_cast<decltype(&MFXEnumImplementations)>(GetProcAddress(dll, "MFXEnumImplementations"));
    auto release = reinterpret_cast<decltype(&MFXDispReleaseImplDescription)>(GetProcAddress(dll, "MFXDispReleaseImplDescription"));
    auto unload = reinterpret_cast<decltype(&MFXUnload)>(GetProcAddress(dll, "MFXUnload"));
    if (!load || !enumerate || !release || !unload) { FreeLibrary(dll); return result; }

    mfxLoader loader = load();
    if (!loader) { FreeLibrary(dll); return result; }
    for (mfxU32 i = 0; i < 64; ++i) {
        mfxHDL handle = nullptr;
        if (enumerate(loader, i, MFX_IMPLCAPS_IMPLDESCSTRUCTURE, &handle) != MFX_ERR_NONE || !handle) break;
        auto* impl = static_cast<mfxImplDescription*>(handle);
        if (impl->Impl == MFX_IMPL_TYPE_HARDWARE && impl->VendorID == 0x8086 && impl->ApiVersion.Major >= 2) {
            mfxHDL id = nullptr;
            if (enumerate(loader, i, MFX_IMPLCAPS_DEVICE_ID_EXTENDED, &id) == MFX_ERR_NONE && id) {
                const auto* device = static_cast<mfxExtendedDeviceId*>(id);
                uint64_t actual = 0;
                std::memcpy(&actual, device->DeviceLUID, sizeof(actual));
                if (device->LUIDValid && actual == luid && device->VendorID == 0x8086) {
                    Capture(impl->Dec, result.decodeAvailable, result.decode);
                    Capture(impl->Enc, result.encodeAvailable, result.encode);
                }
                release(loader, id);
            }
        }
        release(loader, handle);
    }
    unload(loader);
    FreeLibrary(dll);
    return result;
}

mfxU32 CodecId(int codec) {
    switch (codec) {
    case CODEC_H264: return MFX_CODEC_AVC;
    case CODEC_HEVC: return MFX_CODEC_HEVC;
    case CODEC_VP9: return MFX_CODEC_VP9;
    case CODEC_AV1: return MFX_CODEC_AV1;
    case CODEC_VP8: return MFX_MAKEFOURCC('V','P','8',' ');
    case CODEC_MJPEG: return MFX_MAKEFOURCC('J','P','E','G');
    case CODEC_MPEG2: return MFX_CODEC_MPEG2;
    case CODEC_VVC: return MFX_CODEC_VVC;
    default: return 0;
    }
}

bool MatchesProfile(const NativeCapQuery& q, mfxU32 profile) {
    if (profile == 0) return true; // unknown profile cannot prove rejection
    switch (q.codecId) {
    case CODEC_H264:
        profile &= 0xff; // constraint flags are in the high bits
        if (q.chroma == CHROMA_444 || q.bitDepth == 12) return profile == 244;
        if (q.chroma == CHROMA_422) return profile == MFX_PROFILE_AVC_HIGH_422 || profile == 244;
        if (q.bitDepth == 10) return profile == MFX_PROFILE_AVC_HIGH10 ||
            profile == MFX_PROFILE_AVC_HIGH_422 || profile == 244;
        return true;
    case CODEC_AV1:
        if (q.bitDepth == 12 || q.chroma == CHROMA_422) return profile == MFX_PROFILE_AV1_PRO;
        if (q.chroma == CHROMA_444) return profile == MFX_PROFILE_AV1_HIGH || profile == MFX_PROFILE_AV1_PRO;
        return profile == MFX_PROFILE_AV1_MAIN || profile == MFX_PROFILE_AV1_PRO;
    case CODEC_VP9:
        return profile == (q.chroma == CHROMA_420
            ? (q.bitDepth == 8 ? MFX_PROFILE_VP9_0 : MFX_PROFILE_VP9_2)
            : (q.bitDepth == 8 ? MFX_PROFILE_VP9_1 : MFX_PROFILE_VP9_3));
    default:
        // Surface and resolution constraints are still useful for formats whose
        // profiles do not map unambiguously to this matrix's combinations.
        return true;
    }
}

bool MatchesSurface(const NativeCapQuery& q, mfxU32 format) {
    if (q.chroma == CHROMA_420) {
        if (q.bitDepth == 8) return format == MFX_FOURCC_NV12 || format == MFX_FOURCC_YV12 || format == MFX_FOURCC_I420;
        if (q.bitDepth == 10) return format == MFX_FOURCC_P010 || format == MFX_FOURCC_P016;
        return format == MFX_FOURCC_P016 || format == MFX_MAKEFOURCC('P','0','1','2');
    }
    if (q.chroma == CHROMA_422) {
        if (q.bitDepth == 8) return format == MFX_FOURCC_YUY2 || format == MFX_FOURCC_NV16 ||
            format == MFX_FOURCC_UYVY || format == MFX_FOURCC_I422;
        if (q.bitDepth == 10) return format == MFX_FOURCC_Y210 || format == MFX_FOURCC_P210 || format == MFX_FOURCC_Y216;
        return format == MFX_FOURCC_Y216 || format == MFX_MAKEFOURCC('Y','2','1','2') ||
            format == MFX_MAKEFOURCC('P','2','1','2');
    }
    if (q.bitDepth == 8) return format == MFX_FOURCC_AYUV || format == MFX_MAKEFOURCC('Y','4','4','4') ||
        (q.codecId == CODEC_MJPEG && (format == MFX_FOURCC_RGB4 || format == MFX_FOURCC_BGR4));
    if (q.bitDepth == 10) return format == MFX_FOURCC_Y410 || format == MFX_FOURCC_Y416;
    return format == MFX_FOURCC_Y416 || format == MFX_MAKEFOURCC('Y','4','1','2');
}
}

NATIVE_API void NativeResetIntelVplCapabilities() {
    std::lock_guard guard(capabilityMutex);
    capabilities.clear();
}

// 0 = no reliable capability record, 1 = potential matching route advertised,
// 2 = codec/profile absent, 3 = exact surface absent, 4 = dimensions outside range.
NATIVE_API int32_t NativeQueryIntelVplCapability(const NativeCapQuery* req, int32_t encode, char* detail, int32_t len) {
    if (!req || !detail || len <= 0) return 0;
    uint64_t luid = (static_cast<uint64_t>(static_cast<uint32_t>(req->luidHigh)) << 32) | req->luidLow;
    if (luid == 0 || CodecId(req->codecId) == 0) return 0;
    std::lock_guard guard(capabilityMutex);
    auto it = capabilities.find(luid);
    if (it == capabilities.end()) it = capabilities.emplace(luid, ReadCapabilities(luid)).first;
    const auto& caps = it->second;
    if (!(encode ? caps.encodeAvailable : caps.decodeAvailable)) {
        CopyUtf8(detail, len, "oneVPL 未返回与目标 LUID 匹配的完整硬件能力清单");
        return 0;
    }

    bool profile = false, surface = false;
    for (const auto& entry : encode ? caps.encode : caps.decode) {
        if (entry.codec != CodecId(req->codecId) || !MatchesProfile(*req, entry.profile)) continue;
        profile = true;
        if (!std::any_of(entry.formats.begin(), entry.formats.end(), [&](mfxU32 f) { return MatchesSurface(*req, f); })) continue;
        surface = true;
        if (req->width >= static_cast<int>(entry.width.Min) && req->width <= static_cast<int>(entry.width.Max) &&
            req->height >= static_cast<int>(entry.height.Min) && req->height <= static_cast<int>(entry.height.Max)) {
            CopyUtf8(detail, len, "oneVPL 目标 GPU 驱动声明了相符的 Profile、表面和分辨率范围");
            return 1;
        }
    }

    if (!profile) {
        CopyUtf8(detail, len, "oneVPL 目标 GPU 驱动能力清单无请求编码格式/Profile");
        return 2;
    }
    if (!surface) {
        CopyUtf8(detail, len, "oneVPL 目标 GPU 驱动能力清单无请求位深/色度表面");
        return 3;
    }
    CopyUtf8(detail, len, "oneVPL 目标 GPU 驱动能力清单的分辨率范围不覆盖请求");
    return 4;
}
