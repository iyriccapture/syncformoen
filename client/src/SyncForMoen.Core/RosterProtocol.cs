using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace SyncForMoen.Core;

/// <summary>
/// 擴充功能 → 連動軟體的名單格式，和 Chromium Native Messaging 一樣的訊框：
/// 4 位元組 little-endian 長度 + UTF-8 JSON。請求：{"v":1,"date":"yyyy-MM-dd","rows":[{"name","no","birthday","doctor","time","minutes"}]}
/// （time 是看診時間 "13:30"、minutes 是分鐘數，舊版擴充功能沒有這兩個）；
/// 回覆：{"status":"accepted|notRunning|rejected","rows":n,"message":"..."}，回覆不含姓名或病編。
/// </summary>
public static class RosterProtocol
{
    public const string HostName = "tw.syncformoen.roster";
    /// <summary>擴充功能 ID 由 manifest.json 的 key 固定；改 key 要一起改這裡（有測試把關）。</summary>
    public const string ExtensionId = "hjlkdfgmmjgmkofjjeocglalcdojimfa";
    public const string ExtensionOrigin = "chrome-extension://" + ExtensionId + "/";
    public const int MaxRequestBytes = 256 * 1024;
    public const int MaxRows = 500;
    public const int MaxFieldLength = 100;

    public static async Task<byte[]?> ReadFrameAsync(Stream s, int maxBytes, CancellationToken ct)
    {
        var header = new byte[4];
        if (!await ReadExactlyOrEofAsync(s, header, ct)) return null;
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length < 0 || length > maxBytes) throw new InvalidDataException("frame too large");
        var body = new byte[length];
        if (!await ReadExactlyOrEofAsync(s, body, ct)) throw new EndOfStreamException();
        return body;
    }

    public static async Task WriteFrameAsync(Stream s, byte[] body, CancellationToken ct)
    {
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, body.Length);
        await s.WriteAsync(header, ct);
        await s.WriteAsync(body, ct);
        await s.FlushAsync(ct);
    }

    private static async Task<bool> ReadExactlyOrEofAsync(Stream s, byte[] buffer, CancellationToken ct)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await s.ReadAsync(buffer.AsMemory(read), ct);
            if (n == 0) return read == 0 ? false : throw new EndOfStreamException();
            read += n;
        }
        return true;
    }

    /// <summary>解析名單。格式不對回 null 和原因。</summary>
    public static (DateOnly Date, IReadOnlyList<RosterPatient> Patients)? Parse(byte[] json, out string? error)
    {
        error = null;
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 4 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("v", out var v) || v.ValueKind != JsonValueKind.Number || v.GetInt32() != 1)
                return Fail("版本不對", out error);
            if (!root.TryGetProperty("date", out var d) || d.ValueKind != JsonValueKind.String ||
                !DateOnly.TryParseExact(d.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                return Fail("日期格式不對", out error);
            if (!root.TryGetProperty("rows", out var rows) || rows.ValueKind != JsonValueKind.Array) return Fail("沒有名單", out error);
            if (rows.GetArrayLength() is 0 or > MaxRows) return Fail($"名單要有 1 到 {MaxRows} 位", out error);
            var list = new List<RosterPatient>(rows.GetArrayLength());
            foreach (var r in rows.EnumerateArray())
            {
                if (r.ValueKind != JsonValueKind.Object) return Fail("名單格式不對", out error);
                var name = Field(r, "name");
                if (name.Length == 0) continue;
                var time = Field(r, "time");
                list.Add(new RosterPatient(name, Field(r, "no"), Field(r, "birthday"), Field(r, "doctor"),
                    TimeOnly.TryParseExact(time, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ? time : "",
                    r.TryGetProperty("minutes", out var m) && m.ValueKind == JsonValueKind.Number && m.TryGetInt32(out var mi) && mi is > 0 and <= 600 ? mi : null));
            }
            return (date, list);
        }
        catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException)
        {
            return Fail("名單格式不對", out error);
        }
    }

    private static string Field(JsonElement row, string name)
    {
        if (!row.TryGetProperty(name, out var e) || e.ValueKind != JsonValueKind.String) return "";
        var s = e.GetString()!.Trim();
        if (s.Length > MaxFieldLength || s.Any(char.IsControl)) return "";
        return s;
    }

    private static (DateOnly, IReadOnlyList<RosterPatient>)? Fail(string message, out string? error)
    {
        error = message;
        return null;
    }

    public static byte[] Reply(string status, int rows, string message) =>
        JsonSerializer.SerializeToUtf8Bytes(new { status, rows, message });
}
