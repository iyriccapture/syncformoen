using System.Globalization;
using System.Text.RegularExpressions;

namespace SyncForMoen.Core;

/// <summary>
/// 表單上的快捷鍵：下次預約的「幾週後」區段，和時長的分鐘數。每台電腦自己存，同仁可以改。
/// 寫法是用逗號隔開的一行字，例如「1-4週, 4-6週, 3個月」和「15, 30, 60」。
/// </summary>
public static partial class QuickPicks
{
    public const string DefaultAfter = "1-4週, 4-6週, 3個月, 6個月";
    public const string DefaultDurations = "15, 30, 60";
    public const string DefaultNotes = "洗牙, 拆線, 看報告, 補牙, 根管治療, 回診";
    public const int MaxNoteLength = 20;
    public const int MaxCount = 12;

    private static readonly char[] Separators = [',', '，', '、', ';', '；', '\n', '\r'];

    /// <summary>「1-4週」「4～6 週」「3個月」「6月」。看不懂的回傳錯誤訊息。</summary>
    public static (IReadOnlyList<AfterInterval> Items, string? Error) ParseAfter(string? text)
    {
        var list = new List<AfterInterval>();
        foreach (var raw in Split(text))
        {
            var m = AfterPattern().Match(raw);
            if (!m.Success) return (list, $"看不懂「{raw}」，請寫成 1-4週 或 3個月");
            var unit = m.Groups["unit"].Value == "週" || m.Groups["unit"].Value == "周" ? AfterUnit.Week : AfterUnit.Month;
            var from = int.Parse(m.Groups["from"].Value, CultureInfo.InvariantCulture);
            int? to = m.Groups["to"].Success ? int.Parse(m.Groups["to"].Value, CultureInfo.InvariantCulture) : null;
            var item = new AfterInterval(from, unit, to);
            var max = AfterInterval.MaxAmount(unit);
            if (from < 1 || item.Last > max) return (list, $"「{raw}」的{item.UnitText}數要在 1 到 {max} 之間");
            if (to is { } t && t < from) return (list, $"「{raw}」後面的數字要比前面大");
            list.Add(item);
        }
        return Check(list);
    }

    /// <summary>「15」「30分」「1小時」「90 分鐘」。</summary>
    public static (IReadOnlyList<int> Items, string? Error) ParseDurations(string? text)
    {
        var list = new List<int>();
        foreach (var raw in Split(text))
        {
            var m = DurationPattern().Match(raw);
            if (!m.Success) return (list, $"看不懂「{raw}」，請寫分鐘數，例如 15, 30, 60");
            var n = int.Parse(m.Groups["n"].Value, CultureInfo.InvariantCulture);
            var minutes = m.Groups["unit"].Value.StartsWith('小') ? n * 60 : n;
            if (minutes < 1 || minutes > AppointmentNotice.MaxDurationMinutes) return (list, $"「{raw}」要在 1 分鐘到 8 小時之間");
            list.Add(minutes);
        }
        return Check(list);
    }

    /// <summary>內容快捷詞，例如「洗牙, 拆線, 看報告」。每個最多 20 字。</summary>
    public static (IReadOnlyList<string> Items, string? Error) ParseNotes(string? text)
    {
        var list = new List<string>();
        foreach (var raw in Split(text))
        {
            if (raw.Length > MaxNoteLength) return (list, $"「{raw}」太長，每個最多 {MaxNoteLength} 字");
            list.Add(raw);
        }
        return Check(list);
    }

    public static string FormatNotes(IEnumerable<string> items) => string.Join(", ", items);

    /// <summary>按內容快捷詞：還沒有就加在後面（用「、」隔開），已經有就拿掉。</summary>
    public static string ToggleNote(string? current, string phrase)
    {
        var parts = (current ?? "").Split('、', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        if (parts.Remove(phrase)) return string.Join("、", parts);
        var text = (current ?? "").Trim();
        return text.Length == 0 ? phrase : text + "、" + phrase;
    }

    public static bool HasNote(string? current, string phrase) =>
        (current ?? "").Split('、', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Contains(phrase);

    public static string FormatAfter(IEnumerable<AfterInterval> items) => string.Join(", ", items.Select(i => i.ShortText));

    public static string FormatDurations(IEnumerable<int> items) => string.Join(", ", items.Select(i => i.ToString(CultureInfo.InvariantCulture)));

    /// <summary>按鈕上的時長：「15分」「1小時」「1時30分」。</summary>
    public static string DurationButton(int minutes) => (minutes / 60, minutes % 60) switch
    {
        (0, var m) => $"{m}分",
        (var h, 0) => $"{h}小時",
        (var h, var m) => $"{h}時{m}分",
    };

    private static IEnumerable<string> Split(string? text) =>
        (text ?? "").Split(Separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static (IReadOnlyList<T>, string?) Check<T>(List<T> list) =>
        list.Count > MaxCount ? (list, $"最多 {MaxCount} 個") : (list.Distinct().ToList(), null);

    [GeneratedRegex(@"^(?<from>\d{1,3})\s*(?:[-－~～到至]\s*(?<to>\d{1,3}))?\s*(?<unit>週|周|個月|个月|月)\s*後?$")]
    private static partial Regex AfterPattern();

    [GeneratedRegex(@"^(?<n>\d{1,3})\s*(?<unit>分鐘|分|min|小時|小时)?$", RegexOptions.IgnoreCase)]
    private static partial Regex DurationPattern();
}
