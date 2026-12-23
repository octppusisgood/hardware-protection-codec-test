using System.Windows;
using GpuCodecCompare.App.Views;

namespace GpuCodecCompare.App;

public partial class App : Application
{
    public void ApplyTheme(bool dark)
    {
        var uri = new Uri(dark ? "Themes/DarkTheme.xaml" : "Themes/LightTheme.xaml", UriKind.Relative);
        var dict = new ResourceDictionary { Source = uri };
        if (Resources.MergedDictionaries.Count > 0)
            Resources.MergedDictionaries[0] = dict;
        else
            Resources.MergedDictionaries.Add(dict);
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += (_, exArgs) =>
        {
            UiLanguage.Show(exArgs.Exception.Message, "程序异常", MessageBoxButton.OK, MessageBoxImage.Error);
            exArgs.Handled = true;
        };

        UiLanguage.Current.Restore();
        base.OnStartup(e);
        var main = new MainWindow();
        MainWindow = main;
        main.Show();
    }
}
