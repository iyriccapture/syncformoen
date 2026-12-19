using System.Text.Json;
using System.Text.Json.Serialization;

namespace SyncForMoen.Core;

/// <summary>A 電腦輸入的「下次預約」通知。整份加密後才離開電腦。</summary>
public sealed record AppointmentNotice
{
    public required string PatientName { get; init; }
    public string? RecordNo { get; init; }
    public required DateOnly NextDate { get; init; }
    /// <summary>"HH:mm"，可空白。</summary>
    public string? NextTime { get; init; }
    public string? Note { get; init; }
    public required string SenderName { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }

    public const string Kind = "appt";
    public const int MaxNameLength = 50;
    public const int MaxNoteLength = 500;

    /// <summary>回傳錯誤訊息（中文），沒問題回 null。</summary>
    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(PatientName)) return "請填病人姓名";
        if (PatientName.Trim().Length > MaxNameLength) return $"姓名最多 {MaxNameLength} 字";
        if (RecordNo is { Length: > 20 }) return "病編最多 20 字";
        if (NextTime is { Length: > 0 } t && !TimeOnly.TryParseExact(t, "HH:mm", out _)) return "時間格式要像 14:30";
        if (Note is { Length: > MaxNoteLength }) return $"內容最多 {MaxNoteLength} 字";
        return null;
    }

    /// <summary>接受 1430、14.30、14：30、9:05 這類寫法，整理成 HH:mm；看不懂的原樣回傳讓 Validate 擋下。</summary>
    public static string? NormalizeTime(string? s)
    {
        s = string.IsNullOrWhiteSpace(s) ? null : s.Trim().Normalize(System.Text.NormalizationForm.FormKC).Replace('.', ':');
        if (s is null) return null;
        if (s.Length is 3 or 4 && s.All(char.IsAsciiDigit)) s = s[..^2] + ":" + s[^2..];
        return TimeOnly.TryParseExact(s, ["H:mm", "HH:mm"], System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var t) ? t.ToString("HH:mm") : s;
    }

    public byte[] ToJsonBytes() => JsonSerializer.SerializeToUtf8Bytes(this, JsonOptions.Default);

    public static AppointmentNotice FromJsonBytes(byte[] json) =>
        JsonSerializer.Deserialize<AppointmentNotice>(json, JsonOptions.Default) ?? throw new JsonException("empty notice");
}

internal static class JsonOptions
{
    public static readonly JsonSerializerOptions Default = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}
