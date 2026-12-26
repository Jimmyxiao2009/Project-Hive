using Android.App;
using Android.Runtime;
using Avalonia;
using Avalonia.Android;

namespace Hive.Android;

[Application]
public sealed class AndroidApp : AvaloniaAndroidApplication<Hive.Desktop.App>
{
    protected AndroidApp(nint javaReference, JniHandleOwnership transfer) : base(javaReference, transfer) { }

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder) => base.CustomizeAppBuilder(builder).WithInterFont();
}
