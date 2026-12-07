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
    std::string& outError);

// Shared dynamic frame generator (NV12 / P010 / YUY2 / Y210 / AYUV / Y410)
void FillDynamicTestFrame(
    int32_t width,
    int32_t height,
    int32_t chroma,
    int32_t bitDepth,
    int32_t frameIdx,
    std::vector<uint8_t>& buffer,
    uint32_t& outRowPitch);
