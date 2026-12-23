using Avalonia;
using SyncForMoen.Core;

namespace SyncForMoen.App;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // Cent 的擴充功能透過 Native Messaging 叫起本程式送名單：轉給執行中的那份後就結束，不開視窗。
        if (args.Length > 0 && args[0].StartsWith("chrome-extension://", StringComparison.Ordinal))
            return RunRosterHost(args[0]);

        // 同一個 Windows 帳號只開一份，避免兩份程式搶同一個待送匣。
        // 已經在背景執行（按 X 只是收起來）時，再點一次捷徑要把那份的視窗叫出來，不能默默結束。
        using var single = new Mutex(true, @"Local\SyncForMoen", out var first);
        if (!first)
        {
            SingleInstance.SignalRunningCopy();
            return 0;
        }
        SingleInstance.Listen();
        // 日期、星期一律用台灣格式，不受電腦語系設定影響。
        System.Globalization.CultureInfo.DefaultThreadCurrentCulture = new System.Globalization.CultureInfo("zh-TW");
        System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = new System.Globalization.CultureInfo("zh-TW");
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    private static int RunRosterHost(string origin)
    {
        using var stdin = Console.OpenStandardInput();
        using var stdout = Console.OpenStandardOutput();
        if (origin != RosterProtocol.ExtensionOrigin)
        {
            RosterProtocol.WriteFrameAsync(stdout, RosterProtocol.Reply("rejected", 0, "不認得這個擴充功能"), CancellationToken.None).GetAwaiter().GetResult();
            return 1;
        }
        return RosterPipe.RunHostAsync(stdin, stdout, RosterPipe.PipeName(App.DataDir), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10))
            .GetAwaiter().GetResult();
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace();
}
