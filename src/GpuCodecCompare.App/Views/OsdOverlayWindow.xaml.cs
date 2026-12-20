using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using GpuCodecCompare.Core.Hardware;
using GpuCodecCompare.Power;

namespace GpuCodecCompare.App.Views;

public partial class OsdOverlayWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int newStyle);

    public bool IsClickThrough { get; private set; }
    public event Action? LaunchMonitorBrowserRequested;

    public OsdOverlayWindow()
    {
        InitializeComponent();
        Left = Math.Max(20, SystemParameters.WorkArea.Right - 340);
        Top = 24;
    }

    public void UpdateTelemetry(string gpuName, LiveReading live, StreamVideoSnapshot? stream, bool bridgeListening)
    {
        GpuTitleText.Text = string.IsNullOrWhiteSpace(gpuName) ? "GPU 实时监控" : gpuName;

        if (live.PowerAvailable)
            PowerValueText.Text = live.Watts < 1.0 ? $"{live.Watts:F2} W" : $"{live.Watts:F1} W";
        else
            PowerValueText.Text = "N/A";

        double decVal = live.DecodeAvailable ? live.DecodePercent : (live.SharedAvailable ? live.SharedPercent : -1);
        double encVal = live.EncodeAvailable ? live.EncodePercent : (live.SharedAvailable ? live.SharedPercent : -1);
        DecodeValueText.Text = decVal >= 0 ? $"{decVal:0.#}%" : "--";
        EncodeValueText.Text = encVal >= 0 ? $"{encVal:0.#}%" : "--";

        var procParts = new List<string>();
        if (!string.IsNullOrEmpty(live.ActiveDecodeProcess))
            procParts.Add($"硬解: {live.ActiveDecodeProcess}");
        if (!string.IsNullOrEmpty(live.ActiveEncodeProcess))
            procParts.Add($"硬编: {live.ActiveEncodeProcess}");
        ProcessLineText.Text = procParts.Count > 0 ? $"活跃进程 · {string.Join(" | ", procParts)}" : "活跃进程 · 空闲";

        if (stream != null)
        {
            SiteHostText.Text = string.IsNullOrWhiteSpace(stream.SiteHost) ? "浏览器视频" : stream.SiteHost;
            CodecSpecText.Text = stream.Codec.DisplayLine;
            ResFpsText.Text = stream.ResolutionFpsText;
            QuickLaunchBrowserBtn.Visibility = Visibility.Collapsed;
        }
        else
        {
            SiteHostText.Text = bridgeListening ? "监听 127.0.0.1:47621" : "桥接未启动";
            CodecSpecText.Text = "等待网页流媒体播放...";
            ResFpsText.Text = "在监控浏览器中播放视频即可自动识别编码与位深";
            QuickLaunchBrowserBtn.Visibility = Visibility.Visible;
        }

        string pSrc = live.PowerAvailable ? live.PowerSource : live.PowerReason;
        PowerSourceText.Text = string.IsNullOrWhiteSpace(pSrc) ? "" : $"功耗来源: {pSrc}";
    }

    public void SetClickThrough(bool enable)
    {
        IsClickThrough = enable;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
        if (enable) exStyle |= WS_EX_TRANSPARENT;
        else exStyle &= ~WS_EX_TRANSPARENT;
        SetWindowLong(hwnd, GWL_EXSTYLE, exStyle);
        ClickThroughBtn.Content = enable ? "已穿透" : "穿透";
    }

    private void OnDragMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!IsClickThrough && e.ChangedButton == MouseButton.Left)
        {
            try { DragMove(); } catch { }
        }
    }

    private void OnClickThroughClick(object sender, RoutedEventArgs e) => SetClickThrough(!IsClickThrough);
    private void OnLaunchBrowserClick(object sender, RoutedEventArgs e) => LaunchMonitorBrowserRequested?.Invoke();
    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
