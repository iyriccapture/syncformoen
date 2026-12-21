using System.Text.Json;
using System.Text.Json.Serialization;

namespace SyncForMoen.Core;

/// <summary>A 電腦輸入的「下次預約」通知。整份加密後才離開電腦。</summary>
public sealed record AppointmentNotice
{
    public required string PatientName { get; init; }
    public string? RecordNo { get; init; }
    /// <summary>下次預約日。選「幾週／幾個月後」時是送出當天算出來的日子。</summary>
    public required DateOnly NextDate { get; init; }
    /// <summary>選「幾週／幾個月後」時的寫法，例如 3 個月後；指定日期時為 null。</summary>
    public AfterInterval? After { get; init; }
    /// <summary>選區段（例如 4-6 週後）時，區段最晚的那天；NextDate 是最早的那天。其他情況為 null。</summary>
    public DateOnly? NextDateTo { get; init; }
    /// <summary>預約時長（分鐘），可空白。</summary>
    public int? DurationMinutes { get; init; }
    public string? Note { get; init; }
    public required string SenderName { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }

    public const string Kind = "appt";
    public const int MaxNameLength = 50;
    public const int MaxNoteLength = 500;
    public const int MaxDurationMinutes = 480;

    /// <summary>回傳錯誤訊息（中文），沒問題回 null。</summary>
    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(PatientName)) return "請填病人姓名";
        if (PatientName.Trim().Length > MaxNameLength) return $"姓名最多 {MaxNameLength} 字";
        if (RecordNo is { Length: > 20 }) return "病編最多 20 字";
        if (After is { } a && (a.Amount < 1 || a.Last > AfterInterval.MaxAmount(a.Unit)))
            return $"{a.UnitText}數要在 1 到 {AfterInterval.MaxAmount(a.Unit)} 之間";
        if (After is { AmountTo: { } to } r && to < r.Amount) return "區段後面的數字要比前面大，例如 4-6 週";
        if (DurationMinutes is { } d && (d < 1 || d > MaxDurationMinutes)) return "時長要在 1 分鐘到 8 小時之間";
        if (Note is { Length: > MaxNoteLength }) return $"內容最多 {MaxNoteLength} 字";
        return null;
    }

    /// <summary>「2027/3/19（五）」、「3 個月後・2027/3/19（五）」或區段「4-6 週後・2027/1/18（一）～2027/2/1（一）」。</summary>
    public string WhenText(string dateFormat = "yyyy/M/d（ddd）")
    {
        var date = NextDate.ToString(dateFormat, Zh);
        if (After is not { } a) return date;
        return NextDateTo is { } to && to > NextDate ? $"{a}・{date}～{to.ToString(dateFormat, Zh)}" : $"{a}・{date}";
    }

    public string? DurationText => DurationMinutes is { } m ? FormatDuration(m) : null;

    public static string FormatDuration(int minutes) => (minutes / 60, minutes % 60) switch
    {
        (0, var m) => $"{m} 分鐘",
        (var h, 0) => $"{h} 小時",
        (var h, var m) => $"{h} 小時 {m} 分",
    };

    private static readonly System.Globalization.CultureInfo Zh = new("zh-TW");

    public byte[] ToJsonBytes() => JsonSerializer.SerializeToUtf8Bytes(this, JsonOptions.Default);

    public static AppointmentNotice FromJsonBytes(byte[] json) =>
        JsonSerializer.Deserialize<AppointmentNotice>(json, JsonOptions.Default) ?? throw new JsonException("empty notice");
}

public enum AfterUnit { Week, Month }

/// <summary>「幾週後」「幾個月後」，或區段「1-4 週後」（AmountTo 有值且比 Amount 大）。</summary>
public sealed record AfterInterval(int Amount, AfterUnit Unit, int? AmountTo = null)
{
    public static int MaxAmount(AfterUnit u) => u == AfterUnit.Week ? 104 : 36;
    public string UnitText => Unit == AfterUnit.Week ? "週" : "月";
    public bool IsRange => AmountTo is { } to && to > Amount;
    /// <summary>區段的後段；不是區段就等於 Amount。</summary>
    public int Last => IsRange ? AmountTo!.Value : Amount;
    /// <summary>最早的那天（區段的開頭）。</summary>
    public DateOnly From(DateOnly start) => Add(start, Amount);
    /// <summary>最晚的那天（區段的結尾）；不是區段就和 From 一樣。</summary>
    public DateOnly LastDate(DateOnly start) => Add(start, Last);
    private DateOnly Add(DateOnly start, int n) => Unit == AfterUnit.Week ? start.AddDays(7 * n) : start.AddMonths(n);
    /// <summary>「4 週後」「1-4 週後」「3-6 個月後」。</summary>
    public override string ToString() => $"{Span} {(Unit == AfterUnit.Week ? "週" : "個月")}後";
    /// <summary>按鈕上的短寫法：「4週」「1-4週」「3個月」。</summary>
    public string ShortText => $"{Span}{(Unit == AfterUnit.Week ? "週" : "個月")}";
    private string Span => IsRange ? $"{Amount}-{Last}" : $"{Amount}";
}

internal static class JsonOptions
{
    public static readonly JsonSerializerOptions Default = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };
}
