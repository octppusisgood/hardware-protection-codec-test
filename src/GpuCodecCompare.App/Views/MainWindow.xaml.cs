using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using GpuCodecCompare.App.ViewModels;
using GpuCodecCompare.Core.Models;

namespace GpuCodecCompare.App.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;

    public MainWindow()
    {
        InitializeComponent();
        _vm = new MainViewModel();
        DataContext = _vm;
        _vm.MatrixStructureChanged += RebuildMatrix2DColumns;
        RebuildMatrix2DColumns();
        Closed += (_, _) => _vm.Dispose();
    }

    private void RebuildMatrix2DColumns()
    {
        if (Matrix2DGrid == null) return;
        Matrix2DGrid.Columns.Clear();

        // Column 0: Frozen Format/Direction header column (matches legacy table)
        var col0 = new DataGridTemplateColumn
        {
            Header = "格式 / 分辨率·位深色度",
            Width = new DataGridLength(142),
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
                MinWidth = 64,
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

        var txtFactory = new FrameworkElementFactory(typeof(TextBlock));
        txtFactory.SetBinding(TextBlock.TextProperty, new Binding(nameof(BenchCellRowViewModel.MatrixCellText)) { Mode = BindingMode.OneWay });
        txtFactory.SetValue(TextBlock.TextAlignmentProperty, TextAlignment.Center);
        txtFactory.SetValue(TextBlock.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        txtFactory.SetValue(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center);
        txtFactory.SetValue(TextBlock.LineHeightProperty, 14.0);
        txtFactory.SetValue(TextBlock.FontSizeProperty, 11.5);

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

        borderFactory.AppendChild(txtFactory);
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
    private async void OnProbeNativeClick(object sender, RoutedEventArgs e) => await _vm.ProbeNativeCapabilitiesOnlyAsync();
    private void OnExportClick(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择报告导出文件夹（将保存结果矩阵图 PNG、CSV、Excel 与 HTML）",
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
