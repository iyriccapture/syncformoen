namespace SyncForMoen.Core;

/// <summary>每天一個記錄檔，只寫連線狀態與時間，不寫病人資料。保留 30 天。</summary>
public sealed class FileLog
{
    private readonly string _dir;
    private readonly Lock _gate = new();

    public FileLog(string dir)
    {
        _dir = dir;
        Directory.CreateDirectory(dir);
        foreach (var f in Directory.EnumerateFiles(dir, "*.log"))
            if (File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddDays(-30)) File.Delete(f);
    }

    public void Write(string line)
    {
        var now = DateTimeOffset.Now;
        lock (_gate)
        {
            try { File.AppendAllText(Path.Combine(_dir, $"{now:yyyy-MM-dd}.log"), $"{now:HH:mm:ss.fff} {line}{Environment.NewLine}"); }
            catch (IOException) { /* 記錄失敗不影響主要功能 */ }
        }
    }
}
