#pragma once
#include <cstdint>

#ifdef GPUCODECNATIVE_EXPORTS
#define NATIVE_API extern "C" __declspec(dllexport)
#else
#define NATIVE_API extern "C" __declspec(dllimport)
#endif

// Codec IDs matching C# NativeCodecId
enum NativeCodecId : int32_t {
    CODEC_H264 = 1,
    CODEC_HEVC = 2,
    CODEC_VP9  = 3,
    CODEC_AV1  = 4,
    CODEC_MJPEG = 5,
    CODEC_VP8 = 6,
    CODEC_MPEG2 = 7,
    CODEC_VVC = 8
};

// Chroma IDs
enum NativeChromaId : int32_t {
    CHROMA_420 = 420,
    CHROMA_422 = 422,
    CHROMA_444 = 444
};

// Pipeline modes
enum NativePipelineMode : int32_t {
    NATIVE_PIPE_GPU_ONLY      = 0,
    NATIVE_PIPE_PLATFORM      = 1,
    NATIVE_PIPE_REAL_PLAYBACK = 2
};

#pragma pack(push, 8)
struct NativeCapQuery {
    uint32_t luidLow;
    int32_t  luidHigh;
    int32_t  dxgiIndex;
    int32_t  codecId;
    int32_t  width;
    int32_t  height;
    int32_t  chroma;
    int32_t  bitDepth;
};

struct NativeCapResult {
    int32_t d3d11DecodeSupported;
    int32_t mfHwEncodeSupported;
    char    d3d11ProfileName[128];
    char    mfEncoderName[128];
    char    decodeDetail[256];
    char    encodeDetail[256];
};

struct NativeDecodeRequest {
    uint32_t luidLow;
    int32_t  luidHigh;
    int32_t  dxgiIndex;
    int32_t  codecId;
    int32_t  width;
    int32_t  height;
    int32_t  chroma;
    int32_t  bitDepth;
    int32_t  zeroCopy;
    int32_t  quickCheckOnly;
    int32_t  dumpRawFrames;
    int32_t  pipelineMode;
    int32_t  streamCount;
    int32_t  reserved0;
    double   durationSec;
    double   warmupSec;
    char     inputPathUtf8[1024];
    char     dumpOutPathUtf8[1024];
};

struct NativeEncodeRequest {
    uint32_t luidLow;
    int32_t  luidHigh;
    int32_t  dxgiIndex;
    int32_t  codecId;
    int32_t  width;
    int32_t  height;
    int32_t  fps;
    int32_t  chroma;
    int32_t  bitDepth;
    int32_t  zeroCopy;
    int32_t  uniformBitrate;
    int32_t  targetBitrateBps;
    int32_t  quality;
    int32_t  qualityVsSpeed;
    int32_t  quickCheckOnly;
    int32_t  probeFrames;
    int32_t  pipelineMode;
    int32_t  streamCount;
    double   durationSec;
    double   warmupSec;
    char     probeOutPathUtf8[1024];
    char     refRawOutPathUtf8[1024];
};

struct NativeBenchResult {
    int32_t supported;
    int32_t hardwareVerified;
    int32_t frames;
    int32_t probeFramesWritten;
    int32_t activeStreams;
    int32_t vpRendered;
    double  elapsedSec;
    double  fps;
    double  bitrateMbps;
    int32_t psnrVerified;
    double  psnrDb;
    char    toolName[128];
    char    note[512];
    char    errorMessage[512];
};
#pragma pack(pop)

NATIVE_API void    NativeGetEngineVersion(char* buf, int32_t bufLen);
NATIVE_API void    NativeRequestStop(int32_t stop);
NATIVE_API int32_t NativeProbeCapability(const NativeCapQuery* req, NativeCapResult* res);
NATIVE_API void    NativeResetIntelVplCapabilities();
NATIVE_API int32_t NativeQueryIntelVplCapability(const NativeCapQuery* req, int32_t encode, char* detail, int32_t len);
NATIVE_API int32_t NativeRunDecodeBench(const NativeDecodeRequest* req, NativeBenchResult* res);
NATIVE_API int32_t NativeRunEncodeBench(const NativeEncodeRequest* req, NativeBenchResult* res);

// Per calling thread, so the managed sampler follows the actual measurement window.
using MeasurementObserver = int32_t (__cdecl *)(int32_t phase, int64_t frames, double elapsed);
NATIVE_API void NativeSetRealtimeFps(int32_t fps);
int32_t RealtimeFps();
NATIVE_API void NativeSetMeasurementObserver(MeasurementObserver observer);
void NotifyMeasurement(int32_t phase, int64_t slowestFrames = 0);
int32_t MeasurementDecision(double seconds, int64_t frames, double legacyDuration);
