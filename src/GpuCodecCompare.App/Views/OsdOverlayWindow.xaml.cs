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
    private static readonly SolidColorBrush RecIdleBg = new(Color.FromRgb(33, 38, 45));
    private static readonly SolidColorBrush RecIdleFg = new(Color.FromRgb(248, 81, 73));
    private static readonly SolidColorBrush RecActiveBg = new(Color.FromRgb(153, 27, 27));
    private static readonly SolidColorBrush RecActiveFg = new(Colors.White);

    public bool IsClickThrough { get; private set; }
    public event Action? LaunchMonitorBrowserRequested;
    public event Action? ToggleRecordingRequested;

    public OsdOverlayWindow()
    {
        InitializeComponent();
        RefreshLanguage();
        Left = Math.Max(20, SystemParameters.WorkArea.Right - Width);
        Top = 24;
    }

    private OsdDisplaySnapshot? _last;
    public void RefreshLanguage()
    {
        if (_last != null) UpdateSnapshot(_last);
        ClickThroughBtn.Content = T(IsClickThrough ? "已穿透" : "穿透");
        FontFamily = Application.Current.MainWindow.FontFamily;
    }

    public void UpdateSnapshot(OsdDisplaySnapshot snap)
    {
        _last = snap;
        switch (snap.Mode)
        {
            case OsdDecodeMode.HardwareDecode:
                ModeBadgeBorder.Background = HwBg;
                ModeBadgeText.Foreground = HwFg;
                ModeBadgeText.Text = T("✅ 硬件解码");
                break;
            case OsdDecodeMode.HardwareEncode:
                ModeBadgeBorder.Background = HwBg;
                ModeBadgeText.Foreground = HwFg;
                ModeBadgeText.Text = T("✅ 硬件编码");
                break;
            case OsdDecodeMode.HardwareCodecBoth:
                ModeBadgeBorder.Background = HwBg;
                ModeBadgeText.Foreground = HwFg;
                ModeBadgeText.Text = T("✅ 硬件编解码");
                break;
            case OsdDecodeMode.SoftwareDecode:
                ModeBadgeBorder.Background = SwBg;
                ModeBadgeText.Foreground = SwFg;
                ModeBadgeText.Text = T("⚠ CPU 软解");
                break;
            case OsdDecodeMode.GpuRender3D:
                ModeBadgeBorder.Background = RenderBg;
                ModeBadgeText.Foreground = RenderFg;
                ModeBadgeText.Text = T("🎨 GPU 3D/渲染");
                break;
            default:
                ModeBadgeBorder.Background = IdleBg;
                ModeBadgeText.Foreground = IdleFg;
                ModeBadgeText.Text = T("⏸ 空闲待机");
                break;
        }

        HardwareNameText.Text = T(snap.HardwareName);
        PowerLabelText.Text = T(snap.PowerLabel);

        if (snap.PowerAvailable)
            PowerValueText.Text = T(snap.PowerWatts < 1.0 ? $"{snap.PowerWatts:F2} W" : $"{snap.PowerWatts:F1} W");
        else
            PowerValueText.Text = T("N/A");

        DecodeValueText.Text = T(snap.Mode == OsdDecodeMode.SoftwareDecode
            ? "软解"
            : (snap.DecodePercent >= 0 ? $"{snap.DecodePercent:0.#}%" : "--"));
        EncodeValueText.Text = T(snap.EncodePercent >= 0 ? $"{snap.EncodePercent:0.#}%" : "--");
        Render3DValueText.Text = T(snap.Render3DPercent >= 0 ? $"{snap.Render3DPercent:0.#}%" : "--");

        ProcessLineText.Text = T(string.IsNullOrWhiteSpace(snap.ActiveProcessText)
            ? "活跃进程 · 空闲"
            : snap.ActiveProcessText);

        if (snap.Stream != null)
        {
            if (snap.Stream.IsLocalFile)
            {
                MediaCardTitleText.Text = T("本地视频编码");
                SiteHostText.Text = T(string.IsNullOrWhiteSpace(snap.Stream.SiteHost) ? "本地播放器" : snap.Stream.SiteHost);
                CodecSpecText.Text = T(snap.Stream.Codec.DisplayLine);
                ResFpsText.Text = T(snap.Stream.ResolutionFpsText);
                FileNameText.Text = snap.Stream.PageTitle;
                FileNameText.Visibility = string.IsNullOrWhiteSpace(snap.Stream.PageTitle) ? Visibility.Collapsed : Visibility.Visible;
            }
            else
            {
                MediaCardTitleText.Text = T("流媒体视频编码");
                SiteHostText.Text = T(string.IsNullOrWhiteSpace(snap.Stream.SiteHost) ? "浏览器视频" : snap.Stream.SiteHost);
                CodecSpecText.Text = T(snap.Stream.Codec.DisplayLine);
                ResFpsText.Text = T(snap.Stream.ResolutionFpsText);
                FileNameText.Visibility = Visibility.Collapsed;
            }
            QuickLaunchBrowserBtn.Visibility = Visibility.Collapsed;
        }
        else
        {
            MediaCardTitleText.Text = T("视频编码信息");
            SiteHostText.Text = T(snap.BridgeListening ? "监听 127.0.0.1:47621" : "桥接未启动");
            CodecSpecText.Text = T("等待网页或本地视频播放...");
            ResFpsText.Text = T("支持浏览器流媒体及本地播放器自动识别编码与位深");
            FileNameText.Visibility = Visibility.Collapsed;
            QuickLaunchBrowserBtn.Visibility = Visibility.Visible;
        }

        if (snap.IsRecording)
        {
            var ts = TimeSpan.FromSeconds(snap.RecordedSeconds);
            RecordBtn.Content = T($"⏹ {ts:mm\\:ss}");
            RecordBtn.Background = RecActiveBg;
            RecordBtn.Foreground = RecActiveFg;
        }
        else
        {
            RecordBtn.Content = T("⏺ 录制");
            RecordBtn.Background = RecIdleBg;
            RecordBtn.Foreground = RecIdleFg;
        }

        if (!string.IsNullOrWhiteSpace(snap.RecordingNote))
            PowerSourceText.Text = T(snap.RecordingNote);
        else
            PowerSourceText.Text = T(string.IsNullOrWhiteSpace(snap.PowerSource) ? "" : $"功耗来源: {snap.PowerSource}");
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
        ClickThroughBtn.Content = T(enable ? "已穿透" : "穿透");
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
    private void OnToggleRecordClick(object sender, RoutedEventArgs e) => ToggleRecordingRequested?.Invoke();
    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
