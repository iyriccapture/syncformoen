using System.Security.Cryptography;
using System.Text.Json;

namespace SyncForMoen.Core;

/// <summary>
/// 這台電腦的設定：中繼站網址、診所、這台電腦的憑證、診所金鑰。
/// 在 Windows 上，憑證與金鑰用 DPAPI 加密，只有同一個 Windows 帳號解得開。
/// </summary>
public sealed record DeviceConfig
{
    public required string RelayUrl { get; init; }
    public required string ClinicId { get; init; }
    public required string DeviceId { get; init; }
    public required string DeviceName { get; init; }
    public required string Token { get; init; }
    public required byte[] ClinicKey { get; init; }

    public string Credential => $"{ClinicId}.{DeviceId}.{Token}";

    public static string DefaultDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SyncForMoen");

    public void Save(string path)
    {
        var secret = JsonSerializer.SerializeToUtf8Bytes(new Secret(Token, Convert.ToBase64String(ClinicKey)));
        var file = new FileShape(RelayUrl, ClinicId, DeviceId, DeviceName, Convert.ToBase64String(Protect(secret)), OperatingSystem.IsWindows());
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(file, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, path, overwrite: true);
    }

    public static DeviceConfig? Load(string path)
    {
        if (!File.Exists(path)) return null;
        var file = JsonSerializer.Deserialize<FileShape>(File.ReadAllBytes(path)) ?? throw new InvalidDataException("empty config");
        var secret = JsonSerializer.Deserialize<Secret>(Unprotect(Convert.FromBase64String(file.Protected), file.Dpapi))
            ?? throw new InvalidDataException("empty secret");
        return new DeviceConfig
        {
            RelayUrl = file.RelayUrl, ClinicId = file.ClinicId, DeviceId = file.DeviceId, DeviceName = file.DeviceName,
            Token = secret.Token, ClinicKey = Convert.FromBase64String(secret.ClinicKey),
        };
    }

    private static byte[] Protect(byte[] data) =>
        OperatingSystem.IsWindows() ? ProtectedData.Protect(data, Entropy, DataProtectionScope.CurrentUser) : data;

    private static byte[] Unprotect(byte[] data, bool dpapi)
    {
        if (!dpapi) return data;
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("config was protected with DPAPI");
        return ProtectedData.Unprotect(data, Entropy, DataProtectionScope.CurrentUser);
    }

    private static readonly byte[] Entropy = "syncformoen-config-v1"u8.ToArray();

    private sealed record Secret(string Token, string ClinicKey);
    private sealed record FileShape(string RelayUrl, string ClinicId, string DeviceId, string DeviceName, string Protected, bool Dpapi);
}
