using Avalonia;

namespace SyncForMoen.App;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // 同一個 Windows 帳號只開一份，避免兩份程式搶同一個待送匣。
        using var single = new Mutex(true, @"Local\SyncForMoen", out var first);
        if (!first) return 0;
        // 日期、星期一律用台灣格式，不受電腦語系設定影響。
        System.Globalization.CultureInfo.DefaultThreadCurrentCulture = new System.Globalization.CultureInfo("zh-TW");
        System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = new System.Globalization.CultureInfo("zh-TW");
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace();
}
