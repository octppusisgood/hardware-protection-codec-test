using System.Runtime.InteropServices;
using System.Text;

namespace GpuCodecCompare.Core.Engines;

internal static class NativeInterop
{
    private const string DllName = "GpuCodecNative.dll";

    internal const int CodecH264 = 1;
    internal const int CodecHevc = 2;
    internal const int CodecVp9  = 3;
    internal const int CodecAv1  = 4;
    internal const int CodecMjpeg = 5;
    internal const int CodecVp8 = 6;
    internal const int CodecMpeg2 = 7;
    internal const int CodecVvc = 8;

    internal const int PipeGpuOnly      = 0;
    internal const int PipePlatform     = 1;
    internal const int PipeRealPlayback = 2;

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    internal struct NativeCapQuery
    {
        public uint LuidLow;
        public int LuidHigh;
        public int DxgiIndex;
        public int CodecId;
        public int Width;
        public int Height;
        public int Chroma;
        public int BitDepth;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    internal unsafe struct NativeCapResult
    {
        public int D3d11DecodeSupported;
        public int MfHwEncodeSupported;
        public fixed byte D3d11ProfileName[128];
        public fixed byte MfEncoderName[128];
        public fixed byte DecodeDetail[256];
        public fixed byte EncodeDetail[256];
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    internal unsafe struct NativeDecodeRequest
    {
        public uint LuidLow;
        public int LuidHigh;
        public int DxgiIndex;
        public int CodecId;
        public int Width;
        public int Height;
        public int Chroma;
        public int BitDepth;
        public int ZeroCopy;
        public int QuickCheckOnly;
        public int DumpRawFrames;
        public int PipelineMode;
        public int StreamCount;
        public int Reserved0;
        public double DurationSec;
        public double WarmupSec;
        public fixed byte InputPathUtf8[1024];
        public fixed byte DumpOutPathUtf8[1024];
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    internal unsafe struct NativeEncodeRequest
    {
        public uint LuidLow;
        public int LuidHigh;
        public int DxgiIndex;
        public int CodecId;
        public int Width;
        public int Height;
        public int Fps;
        public int Chroma;
        public int BitDepth;
        public int ZeroCopy;
        public int UniformBitrate;
        public int TargetBitrateBps;
        public int Quality;
        public int QualityVsSpeed;
        public int QuickCheckOnly;
        public int ProbeFrames;
        public int PipelineMode;
        public int StreamCount;
        public double DurationSec;
        public double WarmupSec;
        public fixed byte ProbeOutPathUtf8[1024];
        public fixed byte RefRawOutPathUtf8[1024];
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    internal unsafe struct NativeBenchResult
    {
        public int Supported;
        public int HardwareVerified;
        public int Frames;
        public int ProbeFramesWritten;
        public int ActiveStreams;
        public int VpRendered;
        public double ElapsedSec;
        public double Fps;
        public double BitrateMbps;
        public int PsnrVerified;
        public double PsnrDb;
        public fixed byte ToolName[128];
        public fixed byte Note[512];
        public fixed byte ErrorMessage[512];
    }

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern unsafe void NativeGetEngineVersion(byte* buf, int bufLen);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int MeasurementObserver(int phase, long frames, double seconds);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void NativeSetRealtimeFps(int fps);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void NativeSetMeasurementObserver(MeasurementObserver? observer);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void NativeRequestStop(int stop);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int NativeProbeCapability(ref NativeCapQuery req, out NativeCapResult res);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void NativeResetIntelVplCapabilities();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern unsafe int NativeQueryIntelVplCapability(ref NativeCapQuery req, int encode, byte* detail, int len);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int NativeRunDecodeBench(ref NativeDecodeRequest req, out NativeBenchResult res);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int NativeRunEncodeBench(ref NativeEncodeRequest req, out NativeBenchResult res);

    internal static int ToNativeCodecId(string codecKey) => codecKey.ToLowerInvariant() switch
    {
        "h264" => CodecH264,
        "hevc" => CodecHevc,
        "vp9"  => CodecVp9,
        "av1"  => CodecAv1,
        "mjpeg" => CodecMjpeg,
        "vp8" => CodecVp8,
        "mpeg2video" => CodecMpeg2,
        "vvc" => CodecVvc,
        _ => 0
    };

    internal static int ToNativeChroma(string chromaKey) => chromaKey switch
    {
        "422" => 422,
        "444" => 444,
        _ => 420
    };

    internal static unsafe void WriteUtf8(byte* dst, int capacity, string? value)
    {
        if (dst == null || capacity <= 0) return;
        new Span<byte>(dst, capacity).Clear();
        if (string.IsNullOrEmpty(value)) return;
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        int count = Math.Min(capacity - 1, bytes.Length);
        bytes.AsSpan(0, count).CopyTo(new Span<byte>(dst, capacity));
    }

    internal static unsafe string ReadUtf8(byte* src, int maxLen)
    {
        if (src == null || maxLen <= 0) return "";
        int len = 0;
        while (len < maxLen && src[len] != 0) len++;
        return len == 0 ? "" : Encoding.UTF8.GetString(src, len);
    }

    internal static bool IsNativeDllAvailable(out string versionOrError)
    {
        try
        {
            unsafe
            {
                byte* buf = stackalloc byte[256];
                NativeGetEngineVersion(buf, 256);
                versionOrError = ReadUtf8(buf, 256);
                return !string.IsNullOrEmpty(versionOrError);
            }
        }
        catch (Exception ex)
        {
            versionOrError = $"GpuCodecNative.dll 未就绪: {ex.Message}";
            return false;
        }
    }
}
