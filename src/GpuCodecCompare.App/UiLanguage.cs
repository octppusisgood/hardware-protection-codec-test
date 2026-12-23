global using static GpuCodecCompare.Core.LocalText;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Data;
using System.Windows.Markup;
using GpuCodecCompare.Core;

namespace GpuCodecCompare.App;

public sealed class UiLanguage : INotifyPropertyChanged
{
    public static UiLanguage Current { get; } = new();
    private static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GpuCodecCompare", "language.txt");
    public event PropertyChangedEventHandler? PropertyChanged;
    public string Selected => Code;

    public void Restore()
    {
        try { SetLanguage(File.Exists(SettingsPath) ? File.ReadAllText(SettingsPath).Trim() : "zh-CN"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { SetLanguage("zh-CN"); }
    }

    public void Change(string code)
    {
        if (code == Code || !Codes.Contains(code)) return;
        SetLanguage(code);
        PropertyChanged?.Invoke(this, new(nameof(Selected)));
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllText(SettingsPath, code);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.WriteLine(ex);
        }
    }

    public static MessageBoxResult Show(string text, string caption, MessageBoxButton buttons, MessageBoxImage icon)
        => MessageBox.Show(T(text), T(caption), buttons, icon);
}

// A literal has only a language dependency. A live value also tracks its original binding.
public sealed class TrExtension(string text) : MarkupExtension, IValueConverter
{
    public override object ProvideValue(IServiceProvider provider) =>
        new Binding(nameof(UiLanguage.Selected)) { Source = UiLanguage.Current, Mode = BindingMode.OneWay,
            Converter = this }.ProvideValue(provider);

    public object Convert(object value, Type type, object parameter, CultureInfo culture) => T(text);
    public object ConvertBack(object value, Type type, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class LiveExtension(string path) : MarkupExtension, IMultiValueConverter
{
    public MultiBinding Create() => new()
    {
        Mode = BindingMode.OneWay, Converter = this,
        Bindings = { new Binding(path) { Mode = BindingMode.OneWay },
            new Binding(nameof(UiLanguage.Selected)) { Source = UiLanguage.Current, Mode = BindingMode.OneWay } }
    };

    public override object ProvideValue(IServiceProvider provider) => Create().ProvideValue(provider);
    public object Convert(object[] values, Type type, object parameter, CultureInfo culture) =>
        values[0] is string s ? T(s) : values[0] == DependencyProperty.UnsetValue ? "" : values[0];
    public object[] ConvertBack(object value, Type[] types, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
