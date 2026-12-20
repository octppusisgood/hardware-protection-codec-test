using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using GpuCodecCompare.Core.Hardware;

namespace GpuCodecCompare.App.Views;

public partial class OsdOverlayWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int newStyle);

    private static readonly SolidColorBrush HwBg = new(Color.FromRgb(16, 60, 42));
    private static readonly SolidColorBrush HwFg = new(Color.FromRgb(52, 211, 153));
    private static readonly SolidColorBrush SwBg = new(Color.FromRgb(74, 46, 12));
    private static readonly SolidColorBrush SwFg = new(Color.FromRgb(251, 191, 36));
    private static readonly SolidColorBrush RenderBg = new(Color.FromRgb(59, 26, 84));
    private static readonly SolidColorBrush RenderFg = new(Color.FromRgb(192, 132, 252));
    private static readonly SolidColorBrush IdleBg = new(Color.FromRgb(31, 41, 55));
    private static readonly SolidColorBrush IdleFg = new(Color.FromRgb(156, 163, 175));

    public bool IsClickThrough { get; private set; }
    public event Action? LaunchMonitorBrowserRequested;

    public OsdOverlayWindow()
    {
        InitializeComponent();
        Left = Math.Max(20, SystemParameters.WorkArea.Right - 356);
        Top = 24;
    }

    public void UpdateSnapshot(OsdDisplaySnapshot snap)
    {
        switch (snap.Mode)
        {
            case OsdDecodeMode.HardwareDecode:
                ModeBadgeBorder.Background = HwBg;
                ModeBadgeText.Foreground = HwFg;
                ModeBadgeText.Text = "✅ 硬件解码";
                break;
            case OsdDecodeMode.HardwareEncode:
                ModeBadgeBorder.Background = HwBg;
                ModeBadgeText.Foreground = HwFg;
                ModeBadgeText.Text = "✅ 硬件编码";
                break;
            case OsdDecodeMode.HardwareCodecBoth:
                ModeBadgeBorder.Background = HwBg;
                ModeBadgeText.Foreground = HwFg;
                ModeBadgeText.Text = "✅ 硬件编解码";
                break;
            case OsdDecodeMode.SoftwareDecode:
                ModeBadgeBorder.Background = SwBg;
                ModeBadgeText.Foreground = SwFg;
                ModeBadgeText.Text = "⚠ CPU 软解";
                break;
            case OsdDecodeMode.GpuRender3D:
                ModeBadgeBorder.Background = RenderBg;
                ModeBadgeText.Foreground = RenderFg;
                ModeBadgeText.Text = "🎨 GPU 3D/渲染";
                break;
            default:
                ModeBadgeBorder.Background = IdleBg;
                ModeBadgeText.Foreground = IdleFg;
                ModeBadgeText.Text = "⏸ 空闲待机";
                break;
        }

        HardwareNameText.Text = snap.HardwareName;
        PowerLabelText.Text = snap.PowerLabel;

        if (snap.PowerAvailable)
            PowerValueText.Text = snap.PowerWatts < 1.0 ? $"{snap.PowerWatts:F2} W" : $"{snap.PowerWatts:F1} W";
        else
            PowerValueText.Text = "N/A";

        DecodeValueText.Text = snap.Mode == OsdDecodeMode.SoftwareDecode
            ? "软解"
            : (snap.DecodePercent >= 0 ? $"{snap.DecodePercent:0.#}%" : "--");
        EncodeValueText.Text = snap.EncodePercent >= 0 ? $"{snap.EncodePercent:0.#}%" : "--";
        Render3DValueText.Text = snap.Render3DPercent >= 0 ? $"{snap.Render3DPercent:0.#}%" : "--";

        ProcessLineText.Text = string.IsNullOrWhiteSpace(snap.ActiveProcessText)
            ? "活跃进程 · 空闲"
            : snap.ActiveProcessText;

        if (snap.Stream != null)
        {
            SiteHostText.Text = string.IsNullOrWhiteSpace(snap.Stream.SiteHost) ? "浏览器视频" : snap.Stream.SiteHost;
            CodecSpecText.Text = snap.Stream.Codec.DisplayLine;
            ResFpsText.Text = snap.Stream.ResolutionFpsText;
            QuickLaunchBrowserBtn.Visibility = Visibility.Collapsed;
        }
        else
        {
            SiteHostText.Text = snap.BridgeListening ? "监听 127.0.0.1:47621" : "桥接未启动";
            CodecSpecText.Text = "等待网页流媒体播放...";
            ResFpsText.Text = "在监控浏览器中播放视频即可自动识别编码与位深";
            QuickLaunchBrowserBtn.Visibility = Visibility.Visible;
        }

        PowerSourceText.Text = string.IsNullOrWhiteSpace(snap.PowerSource) ? "" : $"功耗来源: {snap.PowerSource}";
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
