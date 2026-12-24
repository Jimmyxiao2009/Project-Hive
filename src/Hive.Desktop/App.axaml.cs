using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;

namespace Hive.Desktop;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = new MainWindow();
        base.OnFrameworkInitializationCompleted();
    }

    public static void ToggleTheme()
    {
        if (Current is null) return;
        var dark = Current.RequestedThemeVariant == ThemeVariant.Dark;
        Current.RequestedThemeVariant = dark ? ThemeVariant.Light : ThemeVariant.Dark;
    }
}
