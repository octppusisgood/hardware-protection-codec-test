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
    private sealed record FfmpegChoice(FfmpegVersionProfile? Profile, string Label, bool Active);
    private bool _syncingFfmpeg;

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
        LanguagePicker.SelectedValue = Code;
        ApplyLanguage();
        LanguagePicker.SelectionChanged += (_, _) =>
        {
            if (LanguagePicker.SelectedValue is not string code) return;
            UiLanguage.Current.Change(code);
            ApplyLanguage();
            SyncFfmpegSelection();
            _osdWindow?.RefreshLanguage();
        };
        _vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.CurrentFfmpegTag) && FfmpegVersionCombo.IsLoaded)
                SyncFfmpegSelection();
        };
        foreach (var column in new[] { EncodeColumn, DecodeColumn, LoadColumn, RetentionColumn, PeakColumn, IdleColumn, DeltaColumn })
            BindingOperations.SetBinding(column, DataGridColumn.VisibilityProperty,
                new Binding(nameof(MainViewModel.FullLoadVisibility)) { Source = _vm });
        foreach (var column in new[] { ExtraMetric0, ExtraMetric1, ExtraMetric2, ExtraMetric3, ExtraMetric4, ExtraMetric5 })
            BindingOperations.SetBinding(column, DataGridColumn.VisibilityProperty,
                new Binding(nameof(MainViewModel.ExtraMetricsVisibility)) { Source = _vm });
        BindingOperations.SetBinding(RateColumn, DataGridColumn.VisibilityProperty,
            new Binding(nameof(MainViewModel.NormalRateVisibility)) { Source = _vm });
        BindingOperations.SetBinding(SlowestColumn, DataGridColumn.VisibilityProperty,
            new Binding(nameof(MainViewModel.IsRealtimeMode)) { Source = _vm, Converter = new BooleanToVisibilityConverter() });
        BindingOperations.SetBinding(CapacityColumn, DataGridColumn.VisibilityProperty,
            new Binding(nameof(MainViewModel.CapacityVisibility)) { Source = _vm });
        Matrix2DGrid.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(OnMatrixScrollChanged));
        Matrix2DGrid.LayoutUpdated += (_, _) => UpdateMatrixGroupWidths();
        _vm.MatrixStructureChanged += RebuildMatrix2DColumns;
        RebuildMatrix2DColumns();
        Loaded += async (_, _) => await _vm.InitializeHardwareAsync();
        Closed += (_, _) =>
        {
            try { _osdWindow?.Close(); } catch { }
            _vm.Dispose();
        };
    }

    private void ApplyLanguage()
    {
        Language = System.Windows.Markup.XmlLanguage.GetLanguage(Code);
        FontFamily = new FontFamily(Code switch
        {
            "ja-JP" => "Yu Gothic UI, Meiryo, Segoe UI",
            "zh-TW" => "Microsoft JhengHei UI, Microsoft JhengHei, Segoe UI",
            "en-US" => "Segoe UI",
            _ => "Microsoft YaHei UI, Segoe UI"
        });
        OsdToggleBtn.Content = _osdWindow == null ? "OSD" : T("📺 关闭 OSD");
    }

    private void RebuildMatrix2DColumns()
    {
        if (Matrix2DGrid == null) return;
        Matrix2DGrid.Columns.Clear();

        // Column 0: Frozen Format/Direction header column (lock MinWidth so Star columns never crush it)
        var col0 = new DataGridTemplateColumn
        {
            Header = "",
            Width = new DataGridLength(138),
            MinWidth = 138,
            MaxWidth = 138,
            CanUserResize = false,
            CellTemplate = BuildRowHeaderTemplate()
        };
        Matrix2DGrid.Columns.Add(col0);

        // Dynamic Columns: Resolution x Combo (e.g. 1080p\n420-8 ... 8K\n444-10)
        int columnIndex = 0;
        foreach (var colSpec in _vm.Matrix2DColumns)
        {
            var col = new DataGridTemplateColumn
            {
                Header = colSpec.ComboKey,
                Width = new DataGridLength(1, DataGridLengthUnitType.Star),
                MinWidth = 64,
                CellTemplate = BuildMatrixCellTemplate(colSpec.Key)
            };
            columnIndex++;
            Matrix2DGrid.Columns.Add(col);
        }
    }

    private double _matrixHorizontalOffset;
    private string _dividerSignature = "";
    private string _matrixGroupWidths = "";

    private void OnMatrixScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.OriginalSource is not ScrollViewer viewer) return;
        MatrixGroupScroll.Margin = new Thickness(0, 0,
            SystemParameters.VerticalScrollBarWidth > 0 && viewer.ScrollableHeight > 0 ? 12 : 0, 0);
        _matrixHorizontalOffset = e.HorizontalOffset;
        MatrixGroupScroll.ScrollToHorizontalOffset(e.HorizontalOffset);
        UpdateMatrixDividers();
    }

    private void UpdateMatrixGroupWidths()
    {
        if (Matrix2DGrid.Columns.Count != _vm.Matrix2DColumns.Count + 1) return;
        UpdateMatrixDividers();
        var groups = _vm.Matrix2DColumns.Select((spec, index) => new
        {
            spec.ResolutionName,
            Width = Matrix2DGrid.Columns[index + 1].ActualWidth
        }).GroupBy(c => c.ResolutionName)
          .Select(g => (Name: g.Key, Width: g.Sum(c => c.Width))).ToArray();
        if (groups.Any(g => g.Width <= 0)) return;
        string signature = string.Join("|", groups.Select(g => $"{g.Name}:{g.Width:F1}"));
        if (signature == _matrixGroupWidths) return;
        _matrixGroupWidths = signature;
        MatrixGroupPanel.Children.Clear();
        foreach (var group in groups)
        {
            var label = new TextBlock
            {
                Text = group.Name,
                FontWeight = FontWeights.SemiBold,
                TextAlignment = TextAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            label.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            var border = new Border
            {
                Width = group.Width,
                Height = 26,
                BorderThickness = new Thickness(0, 0, 0, 1),
                Child = label
            };
            border.SetResourceReference(Border.BackgroundProperty, "GridHeaderBgBrush");
            border.SetResourceReference(Border.BorderBrushProperty, "BorderBrushMain");
            MatrixGroupPanel.Children.Add(border);
        }
    }
    private void UpdateMatrixDividers()
    {
        if (MatrixDividers == null || Matrix2DGrid.Columns.Count != _vm.Matrix2DColumns.Count + 1) return;
        var positions = new List<double>();
        double x = -_matrixHorizontalOffset;
        for (int i = 0; i < _vm.Matrix2DColumns.Count; i++)
        {
            x += Matrix2DGrid.Columns[i + 1].ActualWidth;
            if (i + 1 < _vm.Matrix2DColumns.Count &&
                _vm.Matrix2DColumns[i].ResolutionName != _vm.Matrix2DColumns[i + 1].ResolutionName && x > 0)
                positions.Add(x);
        }
        string signature = string.Join("|", positions.Select(p => p.ToString("F2"))) + "/" + MatrixDividers.ActualHeight.ToString("F2");
        if (signature == _dividerSignature) return;
        _dividerSignature = signature;
        MatrixDividers.Children.Clear();
        foreach (double position in positions)
        {
            var line = new Border { Width = 3, Height = MatrixDividers.ActualHeight };
            line.SetResourceReference(Border.BackgroundProperty, "TextSecondaryBrush");
            Canvas.SetLeft(line, Math.Max(0, position - 3));
            Canvas.SetTop(line, 0);
            MatrixDividers.Children.Add(line);
        }
    }
    private static DataTemplate BuildRowHeaderTemplate()
    {
        var borderFactory = new FrameworkElementFactory(typeof(Border));
        borderFactory.SetResourceReference(Border.BackgroundProperty, "GridHeaderBgBrush");
        borderFactory.SetValue(Border.PaddingProperty, new Thickness(8, 0, 4, 0));

        var txtFactory = new FrameworkElementFactory(typeof(TextBlock));
        txtFactory.SetBinding(TextBlock.TextProperty, new LiveExtension(nameof(MatrixRowViewModel.RowHeader)).Create());
        txtFactory.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
        txtFactory.SetValue(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center);
        txtFactory.SetValue(TextBlock.HorizontalAlignmentProperty, HorizontalAlignment.Left);
        txtFactory.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

        var fit = new FrameworkElementFactory(typeof(Viewbox));
        fit.SetValue(Viewbox.StretchDirectionProperty, StretchDirection.DownOnly);
        fit.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Left);
        fit.AppendChild(txtFactory);
        borderFactory.AppendChild(fit);
        return new DataTemplate { VisualTree = borderFactory };
    }

    private DataTemplate BuildMatrixCellTemplate(string colKey)
    {
        var content = new FrameworkElementFactory(typeof(ContentPresenter));
        content.SetBinding(ContentPresenter.ContentProperty, new Binding($"[{colKey}]"));
        content.SetValue(ContentPresenter.ContentTemplateProperty, (DataTemplate)FindResource("MatrixResultTemplate"));
        return new DataTemplate { VisualTree = content };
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

    private void OnFfmpegVersionComboLoaded(object sender, RoutedEventArgs e) => SyncFfmpegSelection();

    private void SyncFfmpegSelection()
    {
        _syncingFfmpeg = true;
        try
        {
            var current = _vm.CurrentFfmpegTag;
            var choices = _vm.FfmpegProfiles.Select(profile =>
            {
                bool active = profile.VersionTag == current;
                string suffix = active ? " · 正在使用" : _vm.IsProfileInstalled(profile) ? " · 已安装" : " · 下载";
                return new FfmpegChoice(profile, profile.VersionTag + T(suffix), active);
            }).ToList();
            if (current == null) choices.Insert(0, new FfmpegChoice(null, T("未就绪"), true));
            FfmpegVersionCombo.ItemsSource = choices;
            FfmpegVersionCombo.SelectedItem = choices.First(c => c.Active);
            FfmpegVersionCombo.ToolTip = T(_vm.FfmpegSelectionHint);
        }
        finally { _syncingFfmpeg = false; }
    }

    private async void OnFfmpegVersionSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingFfmpeg || FfmpegVersionCombo.SelectedItem is not FfmpegChoice { Active: false, Profile: { } profile }) return;
        // Keep the verified version selected until the new binary is ready.
        SyncFfmpegSelection();
        try { await _vm.SelectOrDownloadFfmpegProfileAsync(profile); }
        finally { SyncFfmpegSelection(); }
    }

    private void OnSelectScopeClick(object sender, RoutedEventArgs e) => _vm.SetTestScope(true);
    private void OnClearScopeClick(object sender, RoutedEventArgs e) => _vm.SetTestScope(false);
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
            OsdToggleBtn.Content = "OSD";
        };
        _osdWindow = osd;
        osd.UpdateSnapshot(_vm.BuildInitialOsdSnapshot());
        osd.Show();
        OsdToggleBtn.Content = T("📺 关闭 OSD");
    }

    private bool ShowAppUpdateDialog(AppUpdateInfo info)
    {
        bool confirmed = false;
        var dlg = new Window
        {
            Title = T($"发现新版本 {info.LatestTag}"),
            Owner = this,
            Width = 620,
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
            Text = T($"发现新版本：{info.ReleaseTitle}"),
            FontSize = 15,
            FontWeight = FontWeights.Bold,
            Margin = new Thickness(0, 0, 0, 6)
        });

        string sizeInfo = info.AssetSizeBytes > 0 ? $" · 更新包约 {info.AssetSizeBytes / 1048576.0:F1} MB" : "";
        root.Children.Add(new TextBlock
        {
            Text = T($"当前版本：v{info.CurrentVersion}   →   最新版本：{info.LatestTag}{sizeInfo}（保留已缓存的 FFmpeg 与测试素材）"),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Foreground = (Brush)FindResource("TextSecondaryBrush"),
            Margin = new Thickness(0, 0, 0, 12)
        });

        var notesBox = new TextBox
        {
            Text = string.IsNullOrWhiteSpace(info.ReleaseNotes) ? T("暂无更新说明。") : info.ReleaseNotes,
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
            Content = T("查看发布页"),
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
            Content = T($"立即更新并重启 ({info.LatestTag})"),
            Style = (Style)FindResource("PrimaryBtn"),
            Padding = new Thickness(14, 7, 14, 7),
            Margin = new Thickness(0, 0, 8, 0),
            IsDefault = true
        };
        btnUpdate.Click += (_, _) => { confirmed = true; dlg.DialogResult = true; };

        var btnLater = new Button
        {
            Content = T("稍后"),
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

    private FfmpegMismatchAction ShowFfmpegMismatchDialog(string reason, string currentVer, string recommendedVer)
    {
        var result = FfmpegMismatchAction.Cancel;
        var dlg = new Window
        {
            Title = T("FFmpeg 版本不适配提示"),
            Owner = this,
            Width = 580,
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
            Text = T("检测到当前 FFmpeg 版本与显卡驱动不适配"),
            FontSize = 15,
            FontWeight = FontWeights.Bold,
            Margin = new Thickness(0, 0, 0, 10)
        });
        root.Children.Add(new TextBlock
        {
            Text = T($"{reason}。\n\n继续使用当前 {currentVer} 可能导致老显卡硬件编码器（NVENC）无法打开。请选择："),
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
            Content = T($"下载适配的版本 (FFmpeg {recommendedVer})"),
            Style = (Style)FindResource("PrimaryBtn"),
            Padding = new Thickness(14, 7, 14, 7),
            Margin = new Thickness(0, 0, 10, 0),
            IsDefault = true
        };
        btnDownload.Click += (_, _) => { result = FfmpegMismatchAction.DownloadCompatible; dlg.DialogResult = true; };

        var btnContinue = new Button
        {
            Content = T("继续测试"),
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
            Title = T("选择报告导出文件夹（将保存 CSV 数据与合并图表 HTML 网页报告）"),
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
