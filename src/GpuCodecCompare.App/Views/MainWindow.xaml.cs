using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using GpuCodecCompare.App.ViewModels;
using GpuCodecCompare.Core.Engines;
using GpuCodecCompare.Core.Models;

namespace GpuCodecCompare.App.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private OsdOverlayWindow? _osdWindow;

    public MainWindow()
    {
        InitializeComponent();
        _vm = new MainViewModel();
        _vm.PromptFfmpegMismatch = ShowFfmpegMismatchDialog;
        _vm.ConfirmAppUpdate = ShowAppUpdateDialog;
        _vm.OsdSnapshotUpdated += snap =>
        {
            _osdWindow?.UpdateSnapshot(snap);
        };
        DataContext = _vm;
        _vm.MatrixStructureChanged += RebuildMatrix2DColumns;
        RebuildMatrix2DColumns();
        Closed += (_, _) =>
        {
            try { _osdWindow?.Close(); } catch { }
            _vm.Dispose();
        };
    }

    private void RebuildMatrix2DColumns()
    {
        if (Matrix2DGrid == null) return;
        Matrix2DGrid.Columns.Clear();

        // Column 0: Frozen Format/Direction header column (lock MinWidth so Star columns never crush it)
        var col0 = new DataGridTemplateColumn
        {
            Header = "格式 / 分辨率·位深色度",
            Width = new DataGridLength(148),
            MinWidth = 148,
            MaxWidth = 200,
            CanUserResize = false,
            CellTemplate = BuildRowHeaderTemplate()
        };
        Matrix2DGrid.Columns.Add(col0);

        // Dynamic Columns: Resolution x Combo (e.g. 1080p\n420-8 ... 8K\n444-10)
        foreach (var colSpec in _vm.Matrix2DColumns)
        {
            var col = new DataGridTemplateColumn
            {
                Header = colSpec.HeaderText,
                Width = new DataGridLength(1, DataGridLengthUnitType.Star),
                MinWidth = 92,
                CellTemplate = BuildMatrixCellTemplate(colSpec.Key)
            };
            Matrix2DGrid.Columns.Add(col);
        }
    }

    private static DataTemplate BuildRowHeaderTemplate()
    {
        var borderFactory = new FrameworkElementFactory(typeof(Border));
        borderFactory.SetResourceReference(Border.BackgroundProperty, "GridHeaderBgBrush");
        borderFactory.SetValue(Border.PaddingProperty, new Thickness(10, 0, 6, 0));

        var txtFactory = new FrameworkElementFactory(typeof(TextBlock));
        txtFactory.SetBinding(TextBlock.TextProperty, new Binding(nameof(MatrixRowViewModel.RowHeader)));
        txtFactory.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
        txtFactory.SetValue(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center);
        txtFactory.SetValue(TextBlock.HorizontalAlignmentProperty, HorizontalAlignment.Left);
        txtFactory.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

        borderFactory.AppendChild(txtFactory);
        return new DataTemplate { VisualTree = borderFactory };
    }

    private DataTemplate BuildMatrixCellTemplate(string colKey)
    {
        // Bind Border DataContext directly to Row[colKey] (BenchCellRowViewModel)
        var borderFactory = new FrameworkElementFactory(typeof(Border));
        borderFactory.SetBinding(FrameworkElement.DataContextProperty, new Binding($"[{colKey}]"));
        borderFactory.SetValue(FrameworkElement.CursorProperty, Cursors.Hand);
        borderFactory.SetBinding(FrameworkElement.ToolTipProperty, new Binding(nameof(BenchCellRowViewModel.CellTooltip)) { Mode = BindingMode.OneWay });
        borderFactory.SetValue(Border.PaddingProperty, new Thickness(2));
        borderFactory.AddHandler(UIElement.MouseLeftButtonUpEvent, new MouseButtonEventHandler(OnMatrixCellClick));

        // Visual state triggers matching legacy green/red/blue/idle matrix cells
        var style = new Style(typeof(Border));
        style.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension("CardAltBgBrush")));

        var tSup = new DataTrigger { Binding = new Binding(nameof(BenchCellRowViewModel.State)), Value = CellRunState.Supported };
        tSup.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension("SuccessBgBrush")));
        style.Triggers.Add(tSup);

        var tUnsup = new DataTrigger { Binding = new Binding(nameof(BenchCellRowViewModel.State)), Value = CellRunState.Unsupported };
        tUnsup.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension("DangerBgBrush")));
        style.Triggers.Add(tUnsup);

        var tErr = new DataTrigger { Binding = new Binding(nameof(BenchCellRowViewModel.State)), Value = CellRunState.Error };
        tErr.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension("CardAltBgBrush")));
        tErr.Setters.Add(new Setter(Border.BorderBrushProperty, new DynamicResourceExtension("WarningBrush")));
        tErr.Setters.Add(new Setter(Border.BorderThicknessProperty, new Thickness(1)));
        style.Triggers.Add(tErr);

        var tRun = new DataTrigger { Binding = new Binding(nameof(BenchCellRowViewModel.State)), Value = CellRunState.Running };
        tRun.Setters.Add(new Setter(Border.BackgroundProperty, new DynamicResourceExtension("RunningBgBrush")));
        style.Triggers.Add(tRun);

        borderFactory.SetValue(FrameworkElement.StyleProperty, style);

        var cellGridFactory = new FrameworkElementFactory(typeof(Grid));

        var txtFactory = new FrameworkElementFactory(typeof(TextBlock));
        txtFactory.SetBinding(TextBlock.TextProperty, new Binding(nameof(BenchCellRowViewModel.MatrixCellText)) { Mode = BindingMode.OneWay });
        txtFactory.SetValue(TextBlock.TextAlignmentProperty, TextAlignment.Center);
        txtFactory.SetValue(TextBlock.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        txtFactory.SetValue(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center);
        txtFactory.SetValue(TextBlock.MarginProperty, new Thickness(1, 5, 1, 1));
        txtFactory.SetValue(TextBlock.LineHeightProperty, 14.5);
        txtFactory.SetValue(TextBlock.FontSizeProperty, 10.8);

        var txtStyle = new Style(typeof(TextBlock));
        txtStyle.Setters.Add(new Setter(TextBlock.ForegroundProperty, new DynamicResourceExtension("TextSecondaryBrush")));

        var tsSup = new DataTrigger { Binding = new Binding(nameof(BenchCellRowViewModel.State)), Value = CellRunState.Supported };
        tsSup.Setters.Add(new Setter(TextBlock.ForegroundProperty, new DynamicResourceExtension("SuccessBrush")));
        tsSup.Setters.Add(new Setter(TextBlock.FontWeightProperty, FontWeights.Bold));
        txtStyle.Triggers.Add(tsSup);

        var tsUnsup = new DataTrigger { Binding = new Binding(nameof(BenchCellRowViewModel.State)), Value = CellRunState.Unsupported };
        tsUnsup.Setters.Add(new Setter(TextBlock.ForegroundProperty, new DynamicResourceExtension("DangerBrush")));
        tsUnsup.Setters.Add(new Setter(TextBlock.FontWeightProperty, FontWeights.SemiBold));
        txtStyle.Triggers.Add(tsUnsup);

        var tsErr = new DataTrigger { Binding = new Binding(nameof(BenchCellRowViewModel.State)), Value = CellRunState.Error };
        tsErr.Setters.Add(new Setter(TextBlock.ForegroundProperty, new DynamicResourceExtension("WarningBrush")));
        tsErr.Setters.Add(new Setter(TextBlock.FontWeightProperty, FontWeights.Bold));
        txtStyle.Triggers.Add(tsErr);

        var tsRun = new DataTrigger { Binding = new Binding(nameof(BenchCellRowViewModel.State)), Value = CellRunState.Running };
        tsRun.Setters.Add(new Setter(TextBlock.ForegroundProperty, Brushes.White));
        tsRun.Setters.Add(new Setter(TextBlock.FontWeightProperty, FontWeights.Bold));
        txtStyle.Triggers.Add(tsRun);

        txtFactory.SetValue(FrameworkElement.StyleProperty, txtStyle);
        cellGridFactory.AppendChild(txtFactory);

        // Top-right micro-badge displaying dual/multi hardware codec engine count (e.g. "×2", "×3")
        var badgeBorderFactory = new FrameworkElementFactory(typeof(Border));
        badgeBorderFactory.SetBinding(UIElement.VisibilityProperty, new Binding(nameof(BenchCellRowViewModel.EngineBadgeVisibility)) { Mode = BindingMode.OneWay });
        badgeBorderFactory.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Right);
        badgeBorderFactory.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Top);
        badgeBorderFactory.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 1, 0));
        badgeBorderFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(3));
        badgeBorderFactory.SetValue(Border.PaddingProperty, new Thickness(3, 0, 3, 0.5));
        badgeBorderFactory.SetValue(Border.BorderThicknessProperty, new Thickness(0.8));
        badgeBorderFactory.SetResourceReference(Border.BackgroundProperty, "BadgeBgBrush");
        badgeBorderFactory.SetResourceReference(Border.BorderBrushProperty, "BadgeBorderBrush");
        badgeBorderFactory.SetValue(UIElement.IsHitTestVisibleProperty, false);

        var badgeTxtFactory = new FrameworkElementFactory(typeof(TextBlock));
        badgeTxtFactory.SetBinding(TextBlock.TextProperty, new Binding(nameof(BenchCellRowViewModel.EngineBadgeText)) { Mode = BindingMode.OneWay });
        badgeTxtFactory.SetValue(TextBlock.FontSizeProperty, 9.0);
        badgeTxtFactory.SetValue(TextBlock.FontFamilyProperty, new FontFamily("Consolas"));
        badgeTxtFactory.SetValue(TextBlock.FontWeightProperty, FontWeights.Bold);
        badgeTxtFactory.SetResourceReference(TextBlock.ForegroundProperty, "BadgeFgBrush");

        badgeBorderFactory.AppendChild(badgeTxtFactory);
        cellGridFactory.AppendChild(badgeBorderFactory);

        borderFactory.AppendChild(cellGridFactory);
        return new DataTemplate { VisualTree = borderFactory };
    }

    private async void OnMatrixCellClick(object sender, MouseButtonEventArgs e)
    {
        if (_vm.IsRunning) return;
        if (sender is FrameworkElement fe && fe.DataContext is BenchCellRowViewModel cellVm)
        {
            await _vm.RunSingleCellAsync(cellVm);
        }
    }

    private void OnToggleThemeClick(object sender, RoutedEventArgs e)
    {
        _vm.IsDarkTheme = !_vm.IsDarkTheme;
        if (Application.Current is App app)
            app.ApplyTheme(_vm.IsDarkTheme);
    }

    private async void OnStartClick(object sender, RoutedEventArgs e) => await _vm.StartBenchmarkAsync();
    private void OnStopClick(object sender, RoutedEventArgs e) => _vm.StopBenchmark();
    private async void OnDownloadFfmpegClick(object sender, RoutedEventArgs e) => await _vm.DownloadFfmpegAsync();
    private async void OnCheckUpdateClick(object sender, RoutedEventArgs e) => await _vm.CheckAndApplyUpdateAsync();

    private void OnToggleOsdClick(object sender, RoutedEventArgs e)
    {
        if (_osdWindow != null)
        {
            if (_osdWindow.IsClickThrough)
            {
                _osdWindow.SetClickThrough(false);
                _osdWindow.Activate();
                return;
            }
            _osdWindow.Close();
            return;
        }

        _vm.StartOsdMonitoring();
        var osd = new OsdOverlayWindow();
        osd.LaunchMonitorBrowserRequested += () => _vm.LaunchMonitorBrowser();
        osd.ToggleRecordingRequested += () => _vm.ToggleOsdRecording();
        osd.Closed += (_, _) =>
        {
            _vm.StopOsdMonitoring();
            _osdWindow = null;
            OsdToggleBtn.Content = "📺 悬浮 OSD";
        };
        _osdWindow = osd;
        osd.UpdateSnapshot(_vm.BuildInitialOsdSnapshot());
        osd.Show();
        OsdToggleBtn.Content = "📺 关闭 OSD";
    }

    private bool ShowAppUpdateDialog(AppUpdateInfo info)
    {
        bool confirmed = false;
        var dlg = new Window
        {
            Title = $"发现新版本 {info.LatestTag}",
            Owner = this,
            Width = 540,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = (Brush)FindResource("AppBgBrush"),
            Foreground = (Brush)FindResource("TextPrimaryBrush"),
            FontFamily = FontFamily
        };

        var root = new StackPanel { Margin = new Thickness(20) };
        root.Children.Add(new TextBlock
        {
            Text = $"发现新版本：{info.ReleaseTitle}",
            FontSize = 15,
            FontWeight = FontWeights.Bold,
            Margin = new Thickness(0, 0, 0, 6)
        });

        string sizeInfo = info.AssetSizeBytes > 0 ? $" · 更新包约 {info.AssetSizeBytes / 1048576.0:F1} MB" : "";
        root.Children.Add(new TextBlock
        {
            Text = $"当前版本：v{info.CurrentVersion}   →   最新版本：{info.LatestTag}{sizeInfo}（保留已缓存的 FFmpeg 与测试素材）",
            FontSize = 12,
            Foreground = (Brush)FindResource("TextSecondaryBrush"),
            Margin = new Thickness(0, 0, 0, 12)
        });

        var notesBox = new TextBox
        {
            Text = string.IsNullOrWhiteSpace(info.ReleaseNotes) ? "暂无更新说明。" : info.ReleaseNotes,
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxHeight = 220,
            MinHeight = 100,
            Padding = new Thickness(10),
            FontSize = 12,
            Background = (Brush)FindResource("CardBgBrush"),
            Foreground = (Brush)FindResource("TextPrimaryBrush"),
            BorderBrush = (Brush)FindResource("BorderBrushMain"),
            Margin = new Thickness(0, 0, 0, 16)
        };
        root.Children.Add(notesBox);

        var btnPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };

        var btnWeb = new Button
        {
            Content = "查看发布页",
            Style = (Style)FindResource("ModernBtn"),
            Padding = new Thickness(12, 7, 12, 7),
            Margin = new Thickness(0, 0, 8, 0)
        };
        btnWeb.Click += (_, _) =>
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = info.HtmlUrl, UseShellExecute = true }); } catch { }
        };

        var btnUpdate = new Button
        {
            Content = $"立即更新并重启 ({info.LatestTag})",
            Style = (Style)FindResource("PrimaryBtn"),
            Padding = new Thickness(14, 7, 14, 7),
            Margin = new Thickness(0, 0, 8, 0),
            IsDefault = true
        };
        btnUpdate.Click += (_, _) => { confirmed = true; dlg.DialogResult = true; };

        var btnLater = new Button
        {
            Content = "稍后",
            Style = (Style)FindResource("ModernBtn"),
            Padding = new Thickness(14, 7, 14, 7)
        };
        btnLater.Click += (_, _) => { confirmed = false; dlg.DialogResult = false; };

        btnPanel.Children.Add(btnWeb);
        btnPanel.Children.Add(btnUpdate);
        btnPanel.Children.Add(btnLater);
        root.Children.Add(btnPanel);

        dlg.Content = root;
        dlg.ShowDialog();
        return confirmed;
    }

    private void OnSelectFfmpegVersionClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn) return;
        var menu = new ContextMenu();

        foreach (var profile in FfmpegAutoDownloader.AllProfiles)
        {
            bool installed = _vm.IsProfileInstalled(profile);
            string tag = installed ? "[已下载 · 点击切换]" : "[点击下载]";
            string hint = profile.VersionTag == "8.0"
                ? $"FFmpeg {profile.VersionTag}（{profile.NvencApiLabel} · 驱动 ≥ {profile.MinNvidiaDriver:F0} / AMD & Intel 推荐）  {tag}"
                : $"FFmpeg {profile.VersionTag}（{profile.NvencApiLabel} · NVIDIA 驱动 ≥ {profile.MinNvidiaDriver:F2}）  {tag}";
            var item = new MenuItem { Header = hint };
            var captured = profile;
            item.Click += async (_, _) => await _vm.SelectOrDownloadFfmpegProfileAsync(captured, forceDownload: false);
            menu.Items.Add(item);
        }

        menu.Items.Add(new Separator());
        var redlItem = new MenuItem { Header = "重新下载当前显卡推荐的适配版 FFmpeg" };
        redlItem.Click += async (_, _) => await _vm.DownloadFfmpegAsync();
        menu.Items.Add(redlItem);

        menu.PlacementTarget = btn;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private FfmpegMismatchAction ShowFfmpegMismatchDialog(string reason, string currentVer, string recommendedVer)
    {
        var result = FfmpegMismatchAction.Cancel;
        var dlg = new Window
        {
            Title = "FFmpeg 版本不适配提示",
            Owner = this,
            Width = 480,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = (Brush)FindResource("AppBgBrush"),
            Foreground = (Brush)FindResource("TextPrimaryBrush"),
            FontFamily = FontFamily
        };

        var root = new StackPanel { Margin = new Thickness(20) };
        root.Children.Add(new TextBlock
        {
            Text = "检测到当前 FFmpeg 版本与显卡驱动不适配",
            FontSize = 15,
            FontWeight = FontWeights.Bold,
            Margin = new Thickness(0, 0, 0, 10)
        });
        root.Children.Add(new TextBlock
        {
            Text = $"{reason}。\n\n继续使用当前 {currentVer} 可能导致老显卡硬件编码器（NVENC）无法打开。请选择：",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13,
            LineHeight = 20,
            Foreground = (Brush)FindResource("TextSecondaryBrush"),
            Margin = new Thickness(0, 0, 0, 18)
        });

        var btnPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };

        var btnDownload = new Button
        {
            Content = $"下载适配的版本 (FFmpeg {recommendedVer})",
            Style = (Style)FindResource("PrimaryBtn"),
            Padding = new Thickness(14, 7, 14, 7),
            Margin = new Thickness(0, 0, 10, 0),
            IsDefault = true
        };
        btnDownload.Click += (_, _) => { result = FfmpegMismatchAction.DownloadCompatible; dlg.DialogResult = true; };

        var btnContinue = new Button
        {
            Content = "继续测试",
            Style = (Style)FindResource("ModernBtn"),
            Padding = new Thickness(14, 7, 14, 7)
        };
        btnContinue.Click += (_, _) => { result = FfmpegMismatchAction.ContinueTesting; dlg.DialogResult = true; };

        btnPanel.Children.Add(btnDownload);
        btnPanel.Children.Add(btnContinue);
        root.Children.Add(btnPanel);

        dlg.Content = root;
        dlg.ShowDialog();
        return result;
    }
    private async void OnProbeNativeClick(object sender, RoutedEventArgs e) => await _vm.ProbeNativeCapabilitiesOnlyAsync();
    private void OnExportClick(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择报告导出文件夹（将保存 CSV 数据与合并图表 HTML 网页报告）",
            Multiselect = false
        };
        if (System.IO.Directory.Exists(_vm.LastExportDirectory))
            dlg.InitialDirectory = _vm.LastExportDirectory;

        if (dlg.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
        {
            _vm.ExportReportToFolder(dlg.FolderName);
        }
    }
    private void OnOpenSourcesClick(object sender, RoutedEventArgs e) => _vm.OpenSourcesFolder();
    private void OnClearSourcesClick(object sender, RoutedEventArgs e) => _vm.ClearSourceCache();
}
