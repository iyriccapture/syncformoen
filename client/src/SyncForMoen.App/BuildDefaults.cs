namespace SyncForMoen.App;

/// <summary>
/// 打包時預先填好的值。中繼站網址確定後填在這裡，同仁設定時就不用自己打。
/// 也可以在打包時用 -p:DefaultRelayUrl=... 指定（見 client/README.md）。
/// </summary>
internal static class BuildDefaults
{
    public static string RelayUrl =>
        typeof(BuildDefaults).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false)
            .OfType<System.Reflection.AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "DefaultRelayUrl")?.Value ?? "";
}
