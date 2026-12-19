using System.Runtime.Versioning;
using Microsoft.Win32;

namespace SyncForMoen.App;

/// <summary>登記開機（登入 Windows）時自動啟動，只影響目前這個 Windows 帳號。</summary>
[SupportedOSPlatform("windows")]
internal static class StartupRegistration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Name = "SyncForMoen";

    public static void EnsureRegistered()
    {
        var exe = Environment.ProcessPath;
        if (exe is null) return;
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            var value = $"\"{exe}\"";
            if (!string.Equals(key.GetValue(Name) as string, value, StringComparison.OrdinalIgnoreCase))
                key.SetValue(Name, value);
        }
        catch (UnauthorizedAccessException) { /* 公司電腦可能鎖住，略過 */ }
    }
}
