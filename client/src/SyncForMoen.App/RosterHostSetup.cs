using System.Reflection;
using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.Win32;
using SyncForMoen.Core;

namespace SyncForMoen.App;

/// <summary>
/// 每次啟動都確認一次：Cent 擴充功能的檔案解在固定資料夾、原生主機宣告指向目前的 exe、
/// HKCU 的兩把 NativeMessagingHosts 機碼（Chrome 與 Chromium，Cent 讀其中一把）都在。只動目前這個 Windows 帳號。
/// </summary>
internal static class RosterHostSetup
{
    public static string ExtensionDir => Path.Combine(App.DataDir, "cent-extension");
    private static string ManifestPath => Path.Combine(App.DataDir, "roster-host.json");
    private static readonly string[] RegistryRoots =
    [
        @"Software\Google\Chrome\NativeMessagingHosts\" + RosterProtocol.HostName,
        @"Software\Chromium\NativeMessagingHosts\" + RosterProtocol.HostName,
    ];

    public static void Ensure(Action<string> log)
    {
        try
        {
            ExtractExtension();
            if (!OperatingSystem.IsWindows() || Environment.ProcessPath is not { } exe) return;
            WriteIfChanged(ManifestPath, JsonSerializer.SerializeToUtf8Bytes(new
            {
                name = RosterProtocol.HostName,
                description = "連動軟體 病人名單",
                path = exe,
                type = "stdio",
                allowed_origins = new[] { RosterProtocol.ExtensionOrigin },
            }, new JsonSerializerOptions { WriteIndented = true }));
            Register();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log("roster host setup failed: " + e.GetType().Name);
        }
    }

    private static void ExtractExtension()
    {
        Directory.CreateDirectory(ExtensionDir);
        var asm = Assembly.GetExecutingAssembly();
        foreach (var name in asm.GetManifestResourceNames().Where(n => n.StartsWith("cent-extension/", StringComparison.Ordinal)))
        {
            using var s = asm.GetManifestResourceStream(name)!;
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            WriteIfChanged(Path.Combine(ExtensionDir, name["cent-extension/".Length..]), ms.ToArray());
        }
    }

    private static void WriteIfChanged(string path, byte[] bytes)
    {
        if (File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes)) return;
        File.WriteAllBytes(path, bytes);
    }

    [SupportedOSPlatform("windows")]
    private static void Register()
    {
        foreach (var root in RegistryRoots)
        {
            using var key = Registry.CurrentUser.CreateSubKey(root);
            if (!string.Equals(key.GetValue(null) as string, ManifestPath, StringComparison.OrdinalIgnoreCase))
                key.SetValue(null, ManifestPath);
        }
    }
}
