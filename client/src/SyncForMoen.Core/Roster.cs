using System.Globalization;
using System.Text;

namespace SyncForMoen.Core;

/// <summary>掛號系統名單上的一位病人。</summary>
public sealed record RosterPatient(string Name, string RecordNo, string Birthday, string Doctor)
{
    /// <summary>選單第二行：病編、生日、醫師。</summary>
    public string Detail => string.Join("　", new[] { RecordNo, BirthdayText, Doctor }.Where(s => s.Length > 0));

    public string BirthdayText =>
        DateOnly.TryParseExact(Birthday, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            ? d.ToString("yyyy/M/d", CultureInfo.InvariantCulture) : "";

    public override string ToString() => Name;
}

/// <summary>
/// 今天的掛號名單（只放記憶體，不存檔）。Cent 擴充功能大約每分鐘送一次；
/// 日期一過或程式重開就清空，等下一份。
/// </summary>
public sealed class Roster
{
    private readonly Lock _gate = new();
    private readonly Func<DateOnly> _today;
    private DateOnly _date;
    private IReadOnlyList<RosterPatient> _patients = [];

    public Roster(Func<DateOnly>? today = null) => _today = today ?? (() => DateOnly.FromDateTime(DateTime.Now));

    public event Action? Changed;

    public DateTimeOffset? UpdatedAt { get; private set; }

    public IReadOnlyList<RosterPatient> Patients
    {
        get { lock (_gate) return _date == _today() ? _patients : []; }
    }

    /// <summary>換上新名單；內容和上一份一樣時回 false（不觸發 Changed）。</summary>
    public bool Replace(DateOnly date, IReadOnlyList<RosterPatient> patients)
    {
        bool changed;
        lock (_gate)
        {
            changed = date != _date || !patients.SequenceEqual(_patients);
            _date = date;
            _patients = patients;
            UpdatedAt = DateTimeOffset.Now;
        }
        if (changed) Changed?.Invoke();
        return changed;
    }

    /// <summary>用姓名或病編找（不分全形半形），最多回 limit 筆。</summary>
    public IReadOnlyList<RosterPatient> Search(string? query, int limit = 20)
    {
        var all = Patients;
        var q = Fold(query);
        if (q.Length == 0) return all.Take(limit).ToList();
        return all.Where(p => Fold(p.Name).Contains(q, StringComparison.Ordinal) || Fold(p.RecordNo).Contains(q, StringComparison.Ordinal))
            .Take(limit).ToList();
    }

    public static string Fold(string? s) =>
        string.IsNullOrWhiteSpace(s) ? "" : s.Trim().Normalize(NormalizationForm.FormKC).Replace('臺', '台').ToUpperInvariant();
}
