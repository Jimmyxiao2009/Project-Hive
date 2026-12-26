using Android.App;
using Android.Content.PM;
using Avalonia.Android;

namespace Hive.Android;

[Activity(Label = "Project Hive", Theme = "@style/MyTheme.NoActionBar", Icon = "@drawable/icon",
    MainLauncher = true, ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode)]
public class MainActivity : AvaloniaMainActivity
{
}
