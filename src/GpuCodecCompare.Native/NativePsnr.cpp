#include "DxgiD3d11Helper.h"
#include <d3dcompiler.h>
#include <mfreadwrite.h>
#include <mferror.h>
#include <immintrin.h>
#include <cmath>
#include <mutex>

namespace {

static const char* kNv12MseHlsl = R"(
cbuffer Params : register(b0) {
    uint Width;
    uint Height;
    uint Mode; // 0 = NV12 (R8/R8G8), 1 = P010 (R16/R16G16 >> 6), 2 = P016 12-bit (R16/R16G16 >> 4)
    uint GroupsX;
};
Texture2D<uint>   TexA_Y  : register(t0);
Texture2D<uint>   TexB_Y  : register(t1);
Texture2D<uint2>  TexA_UV : register(t2);
Texture2D<uint2>  TexB_UV : register(t3);
RWStructuredBuffer<uint2> GroupSums : register(u0);

groupshared uint sLo[256];
groupshared uint sHi[256];

[numthreads(16, 16, 1)]
void CSMain(uint3 gid : SV_GroupID, uint3 gtid : SV_GroupThreadID, uint gidx : SV_GroupIndex, uint3 dtid : SV_DispatchThreadID) {
    uint sum = 0;
    if (dtid.x < Width && dtid.y < Height) {
        int ya = (int)TexA_Y.Load(int3(dtid.xy, 0));
        int yb = (int)TexB_Y.Load(int3(dtid.xy, 0));
        if (Mode == 1) { ya >>= 6; yb >>= 6; }
        else if (Mode == 2) { ya >>= 4; yb >>= 4; }
        int dy = ya - yb;
        sum += (uint)(dy * dy);

        if ((dtid.x & 1) == 0 && (dtid.y & 1) == 0 && (dtid.x >> 1) < (Width >> 1) && (dtid.y >> 1) < (Height >> 1)) {
            int2 uva = (int2)TexA_UV.Load(int3(dtid.xy >> 1, 0));
            int2 uvb = (int2)TexB_UV.Load(int3(dtid.xy >> 1, 0));
            if (Mode == 1) { uva >>= 6; uvb >>= 6; }
            else if (Mode == 2) { uva >>= 4; uvb >>= 4; }
            int2 duv = uva - uvb;
            sum += (uint)(duv.x * duv.x + duv.y * duv.y);
        }
    }
    sLo[gidx] = sum;
    sHi[gidx] = 0;
    GroupMemoryBarrierWithGroupSync();

    [unroll]
    for (uint stride = 128; stride > 0; stride >>= 1) {
        if (gidx < stride) {
            uint aLo = sLo[gidx];
            uint bLo = sLo[gidx + stride];
            uint nLo = aLo + bLo;
            uint carry = (nLo < aLo) ? 1u : 0u;
            sLo[gidx] = nLo;
            sHi[gidx] = sHi[gidx] + sHi[gidx + stride] + carry;
        }
        GroupMemoryBarrierWithGroupSync();
    }

    if (gidx == 0) {
        GroupSums[gid.y * GroupsX + gid.x] = uint2(sLo[0], sHi[0]);
    }
}
)";

std::mutex g_csBlobMutex;
ComPtr<ID3DBlob> g_csBytecode;

ID3DBlob* GetCompiledMseShader() {
    std::lock_guard<std::mutex> lk(g_csBlobMutex);
    if (g_csBytecode) return g_csBytecode.Get();
    ComPtr<ID3DBlob> err;
    HRESULT hr = D3DCompile(
        kNv12MseHlsl, strlen(kNv12MseHlsl),
        "NativePsnrMse.hlsl", nullptr, nullptr,
        "CSMain", "cs_5_0", D3DCOMPILE_OPTIMIZATION_LEVEL3, 0,
        &g_csBytecode, &err);
    if (FAILED(hr)) g_csBytecode.Reset();
    return g_csBytecode.Get();
}

static uint64_t SumSqDiffU8Simd(const uint8_t* a, const uint8_t* b, size_t count) {
    uint64_t total = 0;
    size_t i = 0;
#if defined(__AVX2__)
    __m256i zero = _mm256_setzero_si256();
    __m256i acc = _mm256_setzero_si256();
    size_t blockLimit = count & ~size_t(31);
    while (i < blockLimit) {
        size_t chunkEnd = std::min(blockLimit, i + 32 * 4096);
        acc = _mm256_setzero_si256();
        for (; i < chunkEnd; i += 32) {
            __m256i va = _mm256_loadu_si256(reinterpret_cast<const __m256i*>(a + i));
            __m256i vb = _mm256_loadu_si256(reinterpret_cast<const __m256i*>(b + i));
            __m256i diff = _mm256_or_si256(_mm256_subs_epu8(va, vb), _mm256_subs_epu8(vb, va));
            __m256i lo = _mm256_unpacklo_epi8(diff, zero);
            __m256i hi = _mm256_unpackhi_epi8(diff, zero);
            acc = _mm256_add_epi32(acc, _mm256_madd_epi16(lo, lo));
            acc = _mm256_add_epi32(acc, _mm256_madd_epi16(hi, hi));
        }
        alignas(32) uint32_t lanes[8];
        _mm256_store_si256(reinterpret_cast<__m256i*>(lanes), acc);
        for (int k = 0; k < 8; ++k) total += lanes[k];
    }
#else
    __m128i zero = _mm_setzero_si128();
    size_t blockLimit = count & ~size_t(15);
    while (i < blockLimit) {
        size_t chunkEnd = std::min(blockLimit, i + 16 * 4096);
        __m128i acc = _mm_setzero_si128();
        for (; i < chunkEnd; i += 16) {
            __m128i va = _mm_loadu_si128(reinterpret_cast<const __m128i*>(a + i));
            __m128i vb = _mm_loadu_si128(reinterpret_cast<const __m128i*>(b + i));
            __m128i diff = _mm_or_si128(_mm_subs_epu8(va, vb), _mm_subs_epu8(vb, va));
            __m128i lo = _mm_unpacklo_epi8(diff, zero);
            __m128i hi = _mm_unpackhi_epi8(diff, zero);
            acc = _mm_add_epi32(acc, _mm_madd_epi16(lo, lo));
            acc = _mm_add_epi32(acc, _mm_madd_epi16(hi, hi));
        }
        alignas(16) uint32_t lanes[4];
        _mm_store_si128(reinterpret_cast<__m128i*>(lanes), acc);
        for (int k = 0; k < 4; ++k) total += lanes[k];
    }
#endif
    for (; i < count; ++i) {
        int d = (int)a[i] - (int)b[i];
        total += (uint64_t)(d * d);
    }
    return total;
}

static uint64_t SumSqDiffU16Shift6Simd(const uint16_t* a, const uint16_t* b, size_t count) {
    uint64_t total = 0;
    size_t i = 0;
    size_t blockLimit = count & ~size_t(7);
    while (i < blockLimit) {
        size_t chunkEnd = std::min(blockLimit, i + 8 * 512);
        __m128i acc = _mm_setzero_si128();
        for (; i < chunkEnd; i += 8) {
            __m128i va = _mm_srli_epi16(_mm_loadu_si128(reinterpret_cast<const __m128i*>(a + i)), 6);
            __m128i vb = _mm_srli_epi16(_mm_loadu_si128(reinterpret_cast<const __m128i*>(b + i)), 6);
            __m128i diff = _mm_sub_epi16(va, vb);
            acc = _mm_add_epi32(acc, _mm_madd_epi16(diff, diff));
        }
        alignas(16) uint32_t lanes[4];
        _mm_store_si128(reinterpret_cast<__m128i*>(lanes), acc);
        for (int k = 0; k < 4; ++k) total += lanes[k];
    }
    for (; i < count; ++i) {
        int d = (int)(a[i] >> 6) - (int)(b[i] >> 6);
        total += (uint64_t)(d * d);
    }
    return total;
}

static uint64_t SumSqDiffU16Shift4(const uint16_t* a, const uint16_t* b, size_t count) {
    uint64_t total = 0;
    for (size_t i = 0; i < count; ++i) {
        int d = (int)(a[i] >> 4) - (int)(b[i] >> 4);
        total += (uint64_t)(d * d);
    }
    return total;
}

size_t GetTightFrameBytes(int32_t width, int32_t height, int32_t chroma, int32_t bitDepth) {
    if (chroma == CHROMA_420 && bitDepth == 8)   return (size_t)width * height * 3 / 2;
    if (chroma == CHROMA_420 && bitDepth >= 10)  return (size_t)width * height * 3;
    if (chroma == CHROMA_422 && bitDepth == 8)   return (size_t)width * height * 2;
    if (chroma == CHROMA_444 && bitDepth >= 12)  return (size_t)width * height * 8;
    return (size_t)width * height * 4;
}

bool ExtractMfSampleToTightMemory(
    IMFSample* sample,
    int32_t width,
    int32_t height,
    int32_t chroma,
    int32_t bitDepth,
    int32_t srcStrideOverride,
    int32_t srcPlaneHeightOverride,
    std::vector<uint8_t>& outFrame)
{
    if (!sample) return false;
    ComPtr<IMFMediaBuffer> buf;
    if (FAILED(sample->ConvertToContiguousBuffer(&buf)) || !buf) {
        if (FAILED(sample->GetBufferByIndex(0, &buf)) || !buf) return false;
    }

    const size_t expectedSize = GetTightFrameBytes(width, height, chroma, bitDepth);
    outFrame.resize(expectedSize);

    DWORD curLen = 0;
    buf->GetCurrentLength(&curLen);

    ComPtr<IMF2DBuffer> buf2d;
    if (SUCCEEDED(buf.As(&buf2d)) && buf2d) {
        BYTE* scan0 = nullptr;
        LONG pitch = 0;
        if (SUCCEEDED(buf2d->Lock2D(&scan0, &pitch)) && scan0 && pitch > 0) {
            int32_t planeH = srcPlaneHeightOverride >= height ? srcPlaneHeightOverride : height;
            if (chroma == CHROMA_420 && curLen > 0) {
                size_t exactTight = (size_t)height * (size_t)pitch * 3 / 2;
                if (curLen == exactTight) {
                    planeH = height;
                } else {
                    int32_t inferredH = (int32_t)(((size_t)curLen / (size_t)pitch) * 2 / 3);
                    if (inferredH >= height) planeH = inferredH;
                }
            }
            if (chroma == CHROMA_420 && bitDepth == 8) {
                uint8_t* dst = outFrame.data();
                for (int y = 0; y < height; ++y)
                    memcpy(dst + (size_t)y * width, scan0 + (size_t)y * pitch, (size_t)width);
                const uint8_t* uvSrc = scan0 + (size_t)planeH * pitch;
                uint8_t* uvDst = dst + (size_t)width * height;
                for (int y = 0; y < height / 2; ++y)
                    memcpy(uvDst + (size_t)y * width, uvSrc + (size_t)y * pitch, (size_t)width);
            } else if (chroma == CHROMA_420 && bitDepth >= 10) {
                size_t rowBytes = (size_t)width * 2;
                uint8_t* dst = outFrame.data();
                for (int y = 0; y < height; ++y)
                    memcpy(dst + (size_t)y * rowBytes, scan0 + (size_t)y * pitch, rowBytes);
                const uint8_t* uvSrc = scan0 + (size_t)planeH * pitch;
                uint8_t* uvDst = dst + (size_t)height * rowBytes;
                for (int y = 0; y < height / 2; ++y)
                    memcpy(uvDst + (size_t)y * rowBytes, uvSrc + (size_t)y * pitch, rowBytes);
            } else {
                size_t bpp = (chroma == CHROMA_422 && bitDepth == 8) ? 2 : ((chroma == CHROMA_444 && bitDepth >= 12) ? 8 : 4);
                size_t rowBytes = (size_t)width * bpp;
                uint8_t* dst = outFrame.data();
                for (int y = 0; y < height; ++y)
                    memcpy(dst + (size_t)y * rowBytes, scan0 + (size_t)y * pitch, rowBytes);
            }
            buf2d->Unlock2D();
            return true;
        }
    }

    BYTE* data = nullptr;
    DWORD cbLen = 0;
    if (FAILED(buf->Lock(&data, nullptr, &cbLen)) || !data || cbLen < expectedSize) {
        if (data) buf->Unlock();
        return false;
    }

    size_t rowBytes = (chroma == CHROMA_420 && bitDepth == 8) ? (size_t)width
                    : (chroma == CHROMA_420 && bitDepth >= 10) ? (size_t)width * 2
                    : (chroma == CHROMA_422 && bitDepth == 8) ? (size_t)width * 2
                    : (chroma == CHROMA_444 && bitDepth >= 12) ? (size_t)width * 8
                    : (size_t)width * 4;
    size_t pitch = (srcStrideOverride > 0 && (size_t)srcStrideOverride >= rowBytes) ? (size_t)srcStrideOverride : rowBytes;
    int32_t planeH = srcPlaneHeightOverride >= height ? srcPlaneHeightOverride : height;

    if (chroma == CHROMA_420) {
        size_t exactTight = (size_t)height * pitch * 3 / 2;
        if (cbLen == exactTight) {
            planeH = height;
        }
        size_t uvOffset = (size_t)planeH * pitch;
        if (uvOffset + (size_t)(height / 2) * pitch > cbLen) {
            uvOffset = (size_t)height * pitch;
        }
        if (uvOffset + (size_t)(height / 2) * rowBytes <= cbLen) {
            uint8_t* dst = outFrame.data();
            for (int y = 0; y < height; ++y)
                memcpy(dst + (size_t)y * rowBytes, data + (size_t)y * pitch, rowBytes);
            uint8_t* uvDst = dst + (size_t)height * rowBytes;
            for (int y = 0; y < height / 2; ++y)
                memcpy(uvDst + (size_t)y * rowBytes, data + uvOffset + (size_t)y * pitch, rowBytes);
            buf->Unlock();
            return true;
        }
    } else if ((size_t)height * pitch <= cbLen) {
        uint8_t* dst = outFrame.data();
        for (int y = 0; y < height; ++y)
            memcpy(dst + (size_t)y * rowBytes, data + (size_t)y * pitch, rowBytes);
        buf->Unlock();
        return true;
    }

    memcpy(outFrame.data(), data, expectedSize);
    buf->Unlock();
    return true;
}

} // namespace

bool CopyDxgiTextureToMemory(
    ID3D11Device* dev,
    ID3D11DeviceContext* ctx,
    ID3D11Texture2D* srcTex,
    UINT subresource,
    int32_t width,
    int32_t height,
    int32_t chroma,
    int32_t bitDepth,
    std::vector<uint8_t>& outFrame,
    ComPtr<ID3D11Texture2D>& stagingCache)
{
    if (!dev || !ctx || !srcTex) return false;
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

    outFrame.resize(GetTightFrameBytes(width, height, chroma, bitDepth));
    const uint8_t* base = reinterpret_cast<const uint8_t*>(mapped.pData);
    uint8_t* dst = outFrame.data();

    if (chroma == CHROMA_420 && bitDepth == 8) {
        for (int y = 0; y < height; ++y)
            memcpy(dst + (size_t)y * width, base + (size_t)y * mapped.RowPitch, (size_t)width);
        const uint8_t* uvBase = base + (size_t)desc.Height * mapped.RowPitch;
        uint8_t* uvDst = dst + (size_t)width * height;
        for (int y = 0; y < height / 2; ++y)
            memcpy(uvDst + (size_t)y * width, uvBase + (size_t)y * mapped.RowPitch, (size_t)width);
    } else if (chroma == CHROMA_420 && bitDepth >= 10) {
        size_t rowBytes = (size_t)width * 2;
        for (int y = 0; y < height; ++y)
            memcpy(dst + (size_t)y * rowBytes, base + (size_t)y * mapped.RowPitch, rowBytes);
        const uint8_t* uvBase = base + (size_t)desc.Height * mapped.RowPitch;
        uint8_t* uvDst = dst + (size_t)height * rowBytes;
        for (int y = 0; y < height / 2; ++y)
            memcpy(uvDst + (size_t)y * rowBytes, uvBase + (size_t)y * mapped.RowPitch, rowBytes);
    } else {
        size_t bpp = (chroma == CHROMA_422 && bitDepth == 8) ? 2 : ((chroma == CHROMA_444 && bitDepth >= 12) ? 8 : 4);
        size_t rowBytes = (size_t)width * bpp;
        for (int y = 0; y < height; ++y)
            memcpy(dst + (size_t)y * rowBytes, base + (size_t)y * mapped.RowPitch, rowBytes);
    }

    ctx->Unmap(stagingCache.Get(), 0);
    return true;
}

bool ComputeD3d11TexturePsnr(
    ID3D11Device* dev,
    ID3D11DeviceContext* ctx,
    ID3D11Texture2D* texA,
    ID3D11Texture2D* texB,
    int32_t width,
    int32_t height,
    int32_t chroma,
    int32_t bitDepth,
    double& outPsnrDb)
{
    if (!dev || !ctx || !texA || !texB || chroma != CHROMA_420) return false;
    ID3DBlob* blob = GetCompiledMseShader();
    if (!blob) return false;

    D3D11_TEXTURE2D_DESC da{}, db{};
    texA->GetDesc(&da);
    texB->GetDesc(&db);
    if ((da.BindFlags & D3D11_BIND_SHADER_RESOURCE) == 0 || (db.BindFlags & D3D11_BIND_SHADER_RESOURCE) == 0)
        return false;
    if (da.Format != db.Format) return false;
    if (da.Format != DXGI_FORMAT_NV12 && da.Format != DXGI_FORMAT_P010 && da.Format != DXGI_FORMAT_P016) return false;

    bool is16 = (da.Format == DXGI_FORMAT_P010 || da.Format == DXGI_FORMAT_P016);
    UINT mode = (da.Format == DXGI_FORMAT_P016 && bitDepth >= 12) ? 2u : (is16 ? 1u : 0u);
    DXGI_FORMAT yFmt = is16 ? DXGI_FORMAT_R16_UINT : DXGI_FORMAT_R8_UINT;
    DXGI_FORMAT uvFmt = is16 ? DXGI_FORMAT_R16G16_UINT : DXGI_FORMAT_R8G8_UINT;

    ComPtr<ID3D11ShaderResourceView> srvAY, srvBY, srvAUV, srvBUV;
    D3D11_SHADER_RESOURCE_VIEW_DESC srvd{};
    srvd.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D;
    srvd.Texture2D.MipLevels = 1;
    srvd.Format = yFmt;
    if (FAILED(dev->CreateShaderResourceView(texA, &srvd, &srvAY)) ||
        FAILED(dev->CreateShaderResourceView(texB, &srvd, &srvBY)))
        return false;
    srvd.Format = uvFmt;
    if (FAILED(dev->CreateShaderResourceView(texA, &srvd, &srvAUV)) ||
        FAILED(dev->CreateShaderResourceView(texB, &srvd, &srvBUV)))
        return false;

    ComPtr<ID3D11ComputeShader> cs;
    if (FAILED(dev->CreateComputeShader(blob->GetBufferPointer(), blob->GetBufferSize(), nullptr, &cs)))
        return false;

    UINT gx = (UINT)((width + 15) / 16);
    UINT gy = (UINT)((height + 15) / 16);
    UINT numGroups = gx * gy;

    struct CbParams { UINT w, h, mode, groupsX; } cbData{ (UINT)width, (UINT)height, mode, gx };
    D3D11_BUFFER_DESC cbd{};
    cbd.ByteWidth = sizeof(cbData);
    cbd.Usage = D3D11_USAGE_IMMUTABLE;
    cbd.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
    D3D11_SUBRESOURCE_DATA cbi{ &cbData, 0, 0 };
    ComPtr<ID3D11Buffer> cb;
    if (FAILED(dev->CreateBuffer(&cbd, &cbi, &cb))) return false;

    D3D11_BUFFER_DESC outDesc{};
    outDesc.ByteWidth = numGroups * 8;
    outDesc.Usage = D3D11_USAGE_DEFAULT;
    outDesc.BindFlags = D3D11_BIND_UNORDERED_ACCESS;
    outDesc.MiscFlags = D3D11_RESOURCE_MISC_BUFFER_STRUCTURED;
    outDesc.StructureByteStride = 8;
    ComPtr<ID3D11Buffer> outBuf;
    if (FAILED(dev->CreateBuffer(&outDesc, nullptr, &outBuf))) return false;

    D3D11_UNORDERED_ACCESS_VIEW_DESC uavd{};
    uavd.Format = DXGI_FORMAT_UNKNOWN;
    uavd.ViewDimension = D3D11_UAV_DIMENSION_BUFFER;
    uavd.Buffer.NumElements = numGroups;
    ComPtr<ID3D11UnorderedAccessView> uav;
    if (FAILED(dev->CreateUnorderedAccessView(outBuf.Get(), &uavd, &uav))) return false;

    ID3D11ShaderResourceView* srvs[4] = { srvAY.Get(), srvBY.Get(), srvAUV.Get(), srvBUV.Get() };
    ID3D11UnorderedAccessView* uavs[1] = { uav.Get() };
    ID3D11Buffer* cbs[1] = { cb.Get() };

    ctx->CSSetShader(cs.Get(), nullptr, 0);
    ctx->CSSetConstantBuffers(0, 1, cbs);
    ctx->CSSetShaderResources(0, 4, srvs);
    ctx->CSSetUnorderedAccessViews(0, 1, uavs, nullptr);
    ctx->Dispatch(gx, gy, 1);

    ID3D11ShaderResourceView* nullSrvs[4]{};
    ID3D11UnorderedAccessView* nullUavs[1]{};
    ctx->CSSetShaderResources(0, 4, nullSrvs);
    ctx->CSSetUnorderedAccessViews(0, 1, nullUavs, nullptr);
    ctx->CSSetShader(nullptr, nullptr, 0);

    D3D11_BUFFER_DESC stDesc = outDesc;
    stDesc.Usage = D3D11_USAGE_STAGING;
    stDesc.BindFlags = 0;
    stDesc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
    ComPtr<ID3D11Buffer> stBuf;
    if (FAILED(dev->CreateBuffer(&stDesc, nullptr, &stBuf))) return false;
    ctx->CopyResource(stBuf.Get(), outBuf.Get());

    D3D11_MAPPED_SUBRESOURCE mapped{};
    if (FAILED(ctx->Map(stBuf.Get(), 0, D3D11_MAP_READ, 0, &mapped))) return false;
    const uint32_t* pairs = reinterpret_cast<const uint32_t*>(mapped.pData);
    uint64_t sumSq = 0;
    for (UINT i = 0; i < numGroups; ++i) {
        sumSq += (uint64_t)pairs[i * 2] + ((uint64_t)pairs[i * 2 + 1] << 32);
    }
    ctx->Unmap(stBuf.Get(), 0);

    double samples = (double)width * height * 1.5;
    double mse = sumSq / samples;
    double maxVal = (mode == 2u) ? 4095.0 : (is16 ? 1023.0 : 255.0);
    outPsnrDb = (mse <= 1e-12) ? 99.9 : std::min(99.9, 10.0 * std::log10((maxVal * maxVal) / mse));
    return true;
}

double ComputeFramePsnrCpu(
    const uint8_t* frameA,
    const uint8_t* frameB,
    int32_t width,
    int32_t height,
    int32_t chroma,
    int32_t bitDepth)
{
    if (!frameA || !frameB || width <= 0 || height <= 0) return 0.0;

    uint64_t sumSq = 0;
    double sampleCount = 0.0;
    double maxVal = (bitDepth >= 12) ? 4095.0 : ((bitDepth >= 10) ? 1023.0 : 255.0);

    if (chroma == CHROMA_420 && bitDepth == 8) {
        size_t n = (size_t)width * height * 3 / 2;
        sumSq = SumSqDiffU8Simd(frameA, frameB, n);
        sampleCount = (double)n;
    } else if (chroma == CHROMA_420 && bitDepth >= 12) {
        size_t n = (size_t)width * height * 3 / 2;
        sumSq = SumSqDiffU16Shift4(reinterpret_cast<const uint16_t*>(frameA), reinterpret_cast<const uint16_t*>(frameB), n);
        sampleCount = (double)n;
    } else if (chroma == CHROMA_420 && bitDepth >= 10) {
        size_t n = (size_t)width * height * 3 / 2;
        sumSq = SumSqDiffU16Shift6Simd(reinterpret_cast<const uint16_t*>(frameA), reinterpret_cast<const uint16_t*>(frameB), n);
        sampleCount = (double)n;
    } else if (chroma == CHROMA_422 && bitDepth == 8) {
        size_t n = (size_t)width * height * 2;
        sumSq = SumSqDiffU8Simd(frameA, frameB, n);
        sampleCount = (double)n;
    } else if (chroma == CHROMA_422 && bitDepth >= 12) {
        size_t n = (size_t)width * height * 2;
        sumSq = SumSqDiffU16Shift4(reinterpret_cast<const uint16_t*>(frameA), reinterpret_cast<const uint16_t*>(frameB), n);
        sampleCount = (double)n;
    } else if (chroma == CHROMA_422 && bitDepth >= 10) {
        size_t n = (size_t)width * height * 2;
        sumSq = SumSqDiffU16Shift6Simd(reinterpret_cast<const uint16_t*>(frameA), reinterpret_cast<const uint16_t*>(frameB), n);
        sampleCount = (double)n;
    } else if (chroma == CHROMA_444 && bitDepth == 8) {
        // AYUV: compare V, U, Y (bytes 0, 1, 2) ignoring undefined Alpha byte 3;
        // also check reversed-channel (bytes 1, 2, 3) if driver flips AYUV byte order.
        size_t px = (size_t)width * height;
        uint64_t sumPrimary = 0;
        uint64_t sumAlt = 0;
        for (size_t i = 0; i < px; ++i) {
            size_t o = i * 4;
            int d0 = (int)frameA[o + 0] - (int)frameB[o + 0];
            int d1 = (int)frameA[o + 1] - (int)frameB[o + 1];
            int d2 = (int)frameA[o + 2] - (int)frameB[o + 2];
            int d3 = (int)frameA[o + 3] - (int)frameB[o + 3];
            sumPrimary += (uint64_t)(d0 * d0 + d1 * d1 + d2 * d2);
            sumAlt     += (uint64_t)(d1 * d1 + d2 * d2 + d3 * d3);
        }
        sumSq = std::min(sumPrimary, sumAlt);
        sampleCount = (double)px * 3.0;
    } else if (chroma == CHROMA_444 && bitDepth >= 12) {
        // Y416: U(0), Y(1), V(2), ignoring Alpha(3) (12-bit MSB aligned << 4)
        size_t px = (size_t)width * height;
        const uint16_t* pa = reinterpret_cast<const uint16_t*>(frameA);
        const uint16_t* pb = reinterpret_cast<const uint16_t*>(frameB);
        for (size_t i = 0; i < px; ++i) {
            size_t o = i * 4;
            int du = (int)(pa[o + 0] >> 4) - (int)(pb[o + 0] >> 4);
            int dy = (int)(pa[o + 1] >> 4) - (int)(pb[o + 1] >> 4);
            int dv = (int)(pa[o + 2] >> 4) - (int)(pb[o + 2] >> 4);
            sumSq += (uint64_t)(du * du + dy * dy + dv * dv);
        }
        sampleCount = (double)px * 3.0;
    } else {
        // Y410: packed 10-bit U(0..9), Y(10..19), V(20..29), ignoring 2-bit Alpha(30..31)
        size_t px = (size_t)width * height;
        const uint32_t* pa = reinterpret_cast<const uint32_t*>(frameA);
        const uint32_t* pb = reinterpret_cast<const uint32_t*>(frameB);
        for (size_t i = 0; i < px; ++i) {
            uint32_t a = pa[i], b = pb[i];
            int du = (int)(a & 0x3FFu) - (int)(b & 0x3FFu);
            int dy = (int)((a >> 10) & 0x3FFu) - (int)((b >> 10) & 0x3FFu);
            int dv = (int)((a >> 20) & 0x3FFu) - (int)((b >> 20) & 0x3FFu);
            sumSq += (uint64_t)(du * du + dy * dy + dv * dv);
        }
        sampleCount = (double)px * 3.0;
    }

    if (sampleCount <= 0.0) return 0.0;
    double mse = (double)sumSq / sampleCount;
    if (mse <= 1e-12) return 99.9;
    return std::min(99.9, 10.0 * std::log10((maxVal * maxVal) / mse));
}

bool ComputeFramesPsnrCpu(
    const std::vector<std::vector<uint8_t>>& framesA,
    const std::vector<std::vector<uint8_t>>& framesB,
    int32_t width,
    int32_t height,
    int32_t chroma,
    int32_t bitDepth,
    double& outAvgPsnrDb)
{
    size_t count = std::min(framesA.size(), framesB.size());
    if (count == 0) return false;
    size_t reqBytes = GetTightFrameBytes(width, height, chroma, bitDepth);
    double totalPsnr = 0.0;
    size_t valid = 0;
    for (size_t i = 0; i < count; ++i) {
        if (framesA[i].size() < reqBytes || framesB[i].size() < reqBytes) continue;
        totalPsnr += ComputeFramePsnrCpu(framesA[i].data(), framesB[i].data(), width, height, chroma, bitDepth);
        ++valid;
    }
    if (valid == 0) return false;
    outAvgPsnrDb = totalPsnr / (double)valid;
    return true;
}

bool DecodeReferenceFramesSwMf(
    const char* inputPathUtf8,
    int32_t width,
    int32_t height,
    int32_t chroma,
    int32_t bitDepth,
    int32_t maxFrames,
    std::vector<std::vector<uint8_t>>& outFrames)
{
    outFrames.clear();
    if (!inputPathUtf8 || !*inputPathUtf8 || maxFrames <= 0) return false;

    ComPtr<IMFAttributes> attrs;
    if (FAILED(MFCreateAttributes(&attrs, 4))) return false;
    attrs->SetUINT32(MF_SOURCE_READER_DISABLE_DXVA, TRUE);
    attrs->SetUINT32(MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS, FALSE);
    attrs->SetUINT32(MF_SOURCE_READER_ENABLE_VIDEO_PROCESSING, FALSE);
    attrs->SetUINT32(MF_SOURCE_READER_ENABLE_ADVANCED_VIDEO_PROCESSING, FALSE);

    std::wstring wPath = Utf8ToWide(inputPathUtf8);
    ComPtr<IMFSourceReader> reader;
    if (FAILED(MFCreateSourceReaderFromURL(wPath.c_str(), attrs.Get(), &reader)) || !reader)
        return false;

    reader->SetStreamSelection((DWORD)MF_SOURCE_READER_ALL_STREAMS, FALSE);
    reader->SetStreamSelection((DWORD)MF_SOURCE_READER_FIRST_VIDEO_STREAM, TRUE);

    GUID wantedPix = GetMfVideoSubtypeForPixel(chroma, bitDepth);
    ComPtr<IMFMediaType> outType;
    MFCreateMediaType(&outType);
    outType->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
    outType->SetGUID(MF_MT_SUBTYPE, wantedPix);
    if (FAILED(reader->SetCurrentMediaType((DWORD)MF_SOURCE_READER_FIRST_VIDEO_STREAM, nullptr, outType.Get())))
        return false;

    int32_t stride = 0, planeH = height;
    auto refreshTypeDims = [&]() {
        ComPtr<IMFMediaType> ct;
        if (SUCCEEDED(reader->GetCurrentMediaType((DWORD)MF_SOURCE_READER_FIRST_VIDEO_STREAM, &ct)) && ct) {
            UINT32 defStride = 0;
            if (SUCCEEDED(ct->GetUINT32(MF_MT_DEFAULT_STRIDE, &defStride)))
                stride = (int32_t)std::abs((int32_t)defStride);
            UINT32 mw = 0, mh = 0;
            if (SUCCEEDED(MFGetAttributeSize(ct.Get(), MF_MT_FRAME_SIZE, &mw, &mh)) && (int32_t)mh >= height)
                planeH = (int32_t)mh;
        }
    };
    refreshTypeDims();

    for (int guard = 0; guard < maxFrames * 6 && (int32_t)outFrames.size() < maxFrames; ++guard) {
        DWORD sIdx = 0, flags = 0;
        LONGLONG ts = 0;
        ComPtr<IMFSample> sample;
        HRESULT hr = reader->ReadSample((DWORD)MF_SOURCE_READER_FIRST_VIDEO_STREAM, 0, &sIdx, &flags, &ts, &sample);
        if (FAILED(hr) || (flags & MF_SOURCE_READERF_ENDOFSTREAM)) break;
        if (flags & MF_SOURCE_READERF_CURRENTMEDIATYPECHANGED) {
            refreshTypeDims();
        }
        if (!sample) continue;

        std::vector<uint8_t> frame;
        if (ExtractMfSampleToTightMemory(sample.Get(), width, height, chroma, bitDepth, stride, planeH, frame)) {
            outFrames.push_back(std::move(frame));
        }
    }
    return !outFrames.empty();
}

bool DecodeEncodedPacketsMf(
    int32_t codecId,
    int32_t width,
    int32_t height,
    int32_t fps,
    int32_t chroma,
    int32_t bitDepth,
    const std::vector<std::vector<uint8_t>>& packets,
    std::vector<std::vector<uint8_t>>& outFrames)
{
    outFrames.clear();
    if (packets.empty()) return false;

    GUID inSub = GetMfVideoSubtypeForCodec(codecId);
    GUID outSub = GetMfVideoSubtypeForPixel(chroma, bitDepth);
    if (IsEqualGUID(inSub, GUID_NULL)) return false;

    MFT_REGISTER_TYPE_INFO inInfo{ MFMediaType_Video, inSub };
    IMFActivate** ppActs = nullptr;
    UINT32 count = 0;
    HRESULT hr = MFTEnumEx(
        MFT_CATEGORY_VIDEO_DECODER,
        MFT_ENUM_FLAG_SYNCMFT | MFT_ENUM_FLAG_ASYNCMFT | MFT_ENUM_FLAG_LOCALMFT | MFT_ENUM_FLAG_SORTANDFILTER,
        &inInfo, nullptr, &ppActs, &count);
    if (FAILED(hr) || count == 0) {
        if (ppActs) CoTaskMemFree(ppActs);
        return false;
    }

    for (UINT32 idx = 0; idx < count && outFrames.empty(); ++idx) {
        ComPtr<IMFTransform> dec;
        if (FAILED(ppActs[idx]->ActivateObject(IID_PPV_ARGS(&dec))) || !dec) continue;

        ComPtr<IMFAttributes> attrs;
        if (SUCCEEDED(dec->GetAttributes(&attrs)) && attrs) {
            UINT32 isAsync = 0;
            if (SUCCEEDED(attrs->GetUINT32(MF_TRANSFORM_ASYNC, &isAsync)) && isAsync != 0) {
                // Skip async-only decoders in synchronous probe loop
                dec.Reset();
                ppActs[idx]->ShutdownObject();
                continue;
            }
        }

        ComPtr<IMFMediaType> inType;
        MFCreateMediaType(&inType);
        inType->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
        inType->SetGUID(MF_MT_SUBTYPE, inSub);
        MFSetAttributeSize(inType.Get(), MF_MT_FRAME_SIZE, (UINT32)width, (UINT32)height);
        MFSetAttributeRatio(inType.Get(), MF_MT_FRAME_RATE, (UINT32)std::max(1, fps), 1);
        inType->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
        if (FAILED(dec->SetInputType(0, inType.Get(), 0))) {
            dec.Reset();
            ppActs[idx]->ShutdownObject();
            continue;
        }

        auto selectOutType = [&](int32_t& outStride, int32_t& outPlaneH) -> bool {
            for (DWORD t = 0;; ++t) {
                ComPtr<IMFMediaType> cand;
                if (FAILED(dec->GetOutputAvailableType(0, t, &cand)) || !cand) break;
                GUID sub{};
                if (SUCCEEDED(cand->GetGUID(MF_MT_SUBTYPE, &sub)) && IsEqualGUID(sub, outSub)) {
                    if (SUCCEEDED(dec->SetOutputType(0, cand.Get(), 0))) {
                        UINT32 ds = 0;
                        if (SUCCEEDED(cand->GetUINT32(MF_MT_DEFAULT_STRIDE, &ds)))
                            outStride = (int32_t)std::abs((int32_t)ds);
                        UINT32 mw = 0, mh = 0;
                        if (SUCCEEDED(MFGetAttributeSize(cand.Get(), MF_MT_FRAME_SIZE, &mw, &mh)) && (int32_t)mh >= height)
                            outPlaneH = (int32_t)mh;
                        return true;
                    }
                }
            }
            return false;
        };

        int32_t stride = 0, planeH = height;
        if (!selectOutType(stride, planeH)) {
            dec.Reset();
            ppActs[idx]->ShutdownObject();
            continue;
        }

        dec->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0);
        dec->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);

        MFT_OUTPUT_STREAM_INFO osi{};
        dec->GetOutputStreamInfo(0, &osi);
        bool decProvides = (osi.dwFlags & (MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES)) != 0;

        auto drainOutputs = [&]() {
            for (int guard = 0; guard < 32 && outFrames.size() < packets.size(); ++guard) {
                MFT_OUTPUT_DATA_BUFFER ob{};
                ob.dwStreamID = 0;
                ComPtr<IMFSample> alloc;
                if (!decProvides) {
                    MFCreateSample(&alloc);
                    ComPtr<IMFMediaBuffer> mb;
                    DWORD cb = std::max<DWORD>(osi.cbSize, (DWORD)GetTightFrameBytes(width, height, chroma, bitDepth));
                    MFCreateMemoryBuffer(cb, &mb);
                    alloc->AddBuffer(mb.Get());
                    ob.pSample = alloc.Get();
                }
                DWORD status = 0;
                HRESULT ohr = dec->ProcessOutput(0, 1, &ob, &status);
                if (ob.pEvents) ob.pEvents->Release();
                if (ohr == MF_E_TRANSFORM_STREAM_CHANGE) {
                    if (!selectOutType(stride, planeH)) break;
                    dec->GetOutputStreamInfo(0, &osi);
                    decProvides = (osi.dwFlags & (MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES)) != 0;
                    continue;
                }
                if (ohr == MF_E_TRANSFORM_NEED_MORE_INPUT || FAILED(ohr)) break;

                ComPtr<IMFSample> prod;
                if (decProvides && ob.pSample) prod.Attach(ob.pSample);
                else prod = alloc;
                if (!prod) break;

                std::vector<uint8_t> frame;
                if (ExtractMfSampleToTightMemory(prod.Get(), width, height, chroma, bitDepth, stride, planeH, frame)) {
                    outFrames.push_back(std::move(frame));
                }
            }
        };

        const LONGLONG dur = 10'000'000LL / std::max(1, fps);
        for (size_t i = 0; i < packets.size(); ++i) {
            ComPtr<IMFSample> inSample;
            ComPtr<IMFMediaBuffer> mb;
            if (FAILED(MFCreateSample(&inSample)) || FAILED(MFCreateMemoryBuffer((DWORD)packets[i].size(), &mb))) break;
            BYTE* dst = nullptr;
            if (FAILED(mb->Lock(&dst, nullptr, nullptr))) break;
            memcpy(dst, packets[i].data(), packets[i].size());
            mb->Unlock();
            mb->SetCurrentLength((DWORD)packets[i].size());
            inSample->AddBuffer(mb.Get());
            inSample->SetSampleTime((LONGLONG)i * dur);
            inSample->SetSampleDuration(dur);

            HRESULT ihr = dec->ProcessInput(0, inSample.Get(), 0);
            if (ihr == MF_E_NOTACCEPTING) {
                drainOutputs();
                ihr = dec->ProcessInput(0, inSample.Get(), 0);
            }
            if (FAILED(ihr)) break;
            drainOutputs();
        }
        dec->ProcessMessage(MFT_MESSAGE_COMMAND_DRAIN, 0);
        drainOutputs();
        dec->ProcessMessage(MFT_MESSAGE_NOTIFY_END_OF_STREAM, 0);

        dec.Reset();
        ppActs[idx]->ShutdownObject();
    }

    for (UINT32 i = 0; i < count; ++i) ppActs[i]->Release();
    CoTaskMemFree(ppActs);
    return !outFrames.empty();
}
