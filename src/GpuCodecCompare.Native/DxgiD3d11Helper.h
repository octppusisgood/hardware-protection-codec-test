#pragma once
#define NOMINMAX
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <algorithm>
#include <d3d11.h>
#include <d3d11_4.h>
#include <dxgi1_4.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mftransform.h>
#include <strmif.h>
#include <codecapi.h>
#include <wrl/client.h>
#include <atomic>
#include <string>
#include <vector>
#include "NativeExports.h"

using Microsoft::WRL::ComPtr;

extern std::atomic<bool> g_stopRequested;

struct ScopedComMf {
    bool comInit = false;
    bool mfInit = false;
    ScopedComMf();
    ~ScopedComMf();
};

std::string WideToUtf8(const std::wstring& w);
std::wstring Utf8ToWide(const char* s);
void CopyUtf8(char* dst, size_t dstSize, const std::string& src);
std::string FormatHr(HRESULT hr);

DXGI_FORMAT GetTargetDxgiFormat(int32_t chroma, int32_t bitDepth);
GUID GetMfVideoSubtypeForPixel(int32_t chroma, int32_t bitDepth);
GUID GetMfVideoSubtypeForCodec(int32_t codecId);
const char* GetCodecShortName(int32_t codecId);

HRESULT CreateD3d11DeviceForAdapter(
    uint32_t luidLow,
    int32_t luidHigh,
    int32_t dxgiIndex,
    ComPtr<IDXGIAdapter1>& outAdapter,
    ComPtr<ID3D11Device>& outDevice,
    ComPtr<ID3D11DeviceContext>& outContext,
    uint32_t& outVendorId,
    std::string& outAdapterName,
    std::string& outError);

bool QueryD3d11DecodeSupport(
    ID3D11Device* device,
    int32_t codecId,
    int32_t width,
    int32_t height,
    int32_t chroma,
    int32_t bitDepth,
    std::string& outProfileName,
    std::string& outDetail);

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
    int32_t preferredInstanceIndex = 0);

// Shared dynamic frame generator (NV12 / P010 / YUY2 / Y210 / AYUV / Y410)
void FillDynamicTestFrame(
    int32_t width,
    int32_t height,
    int32_t chroma,
    int32_t bitDepth,
    int32_t frameIdx,
    std::vector<uint8_t>& buffer,
    uint32_t& outRowPitch);

// Pure-C++ bitstream format verifier (H.264 SPS, HEVC SPS, AV1 Sequence Header OBU).
// Sets outParsed=true when SPS/SeqHdr is found and populates outActualChroma (420/422/444) and outActualBitDepth (8/10/12).
// Returns true if outParsed==false (header not in this packet) or if actual (chroma, bitDepth) matches expected.
bool VerifyEncodedBitstreamFormat(
    int32_t codecId,
    const uint8_t* data,
    size_t size,
    int32_t expectedChroma,
    int32_t expectedBitDepth,
    bool& outParsed,
    int32_t& outActualChroma,
    int32_t& outActualBitDepth);

// In-process GPU/SIMD PSNR helpers (NativePsnr.cpp — zero .raw disk I/O)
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
    ComPtr<ID3D11Texture2D>& stagingCache);

bool ComputeD3d11TexturePsnr(
    ID3D11Device* dev,
    ID3D11DeviceContext* ctx,
    ID3D11Texture2D* texA,
    ID3D11Texture2D* texB,
    int32_t width,
    int32_t height,
    int32_t chroma,
    int32_t bitDepth,
    double& outPsnrDb);

double ComputeFramePsnrCpu(
    const uint8_t* frameA,
    const uint8_t* frameB,
    int32_t width,
    int32_t height,
    int32_t chroma,
    int32_t bitDepth);

bool ComputeFramesPsnrCpu(
    const std::vector<std::vector<uint8_t>>& framesA,
    const std::vector<std::vector<uint8_t>>& framesB,
    int32_t width,
    int32_t height,
    int32_t chroma,
    int32_t bitDepth,
    double& outAvgPsnrDb);

bool DecodeReferenceFramesSwMf(
    const char* inputPathUtf8,
    int32_t width,
    int32_t height,
    int32_t chroma,
    int32_t bitDepth,
    int32_t maxFrames,
    std::vector<std::vector<uint8_t>>& outFrames);

bool DecodeEncodedPacketsMf(
    int32_t codecId,
    int32_t width,
    int32_t height,
    int32_t fps,
    int32_t chroma,
    int32_t bitDepth,
    const std::vector<std::vector<uint8_t>>& packets,
    std::vector<std::vector<uint8_t>>& outFrames);
