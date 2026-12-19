using System.Globalization;
using System.Text;

namespace SyncForMoen.Core;

/// <summary>掛號系統名單上的一位病人。</summary>
public sealed record RosterPatient(string Name, string RecordNo, string Birthday, string Doctor, string Time = "", int? Minutes = null)
{
    /// <summary>掛號系統上的看診時間（"13:30"），讀不到時為 null。</summary>
    public TimeOnly? ScheduledAt =>
        TimeOnly.TryParseExact(Time, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? t : null;

    /// <summary>選單第二行：病編、生日、醫師。</summary>
    public string Detail => string.Join("　", new[] { RecordNo, BirthdayText, Doctor }.Where(s => s.Length > 0));

    public string BirthdayText =>
        DateOnly.TryParseExact(Birthday, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            ? d.ToString("yyyy/M/d", CultureInfo.InvariantCulture) : "";

    public override string ToString() => Name;
}

/// <summary>
/// 名單上的一位病人。診次看掛號系統的看診時間；讀不到時，改用這台電腦第一次在名單上看到他的時間。
/// </summary>
public sealed record RosterEntry(RosterPatient Patient, DateTimeOffset FirstSeen)
{
    public TimeOnly SortTime => Patient.ScheduledAt ?? TimeOnly.FromDateTime(FirstSeen.ToLocalTime().DateTime);
    public ClinicSession Session => ClinicSessions.Of(SortTime);
    public string Name => Patient.Name;

    public string Detail => string.Join("　", new[]
    {
        Patient.ScheduledAt is { } t ? t.ToString("HH:mm") + (Patient.Minutes is { } m ? $"（{m} 分）" : "")
            : FirstSeen.ToLocalTime().ToString("HH:mm") + " 掛號",
        Patient.Doctor, Patient.RecordNo,
    }.Where(s => s.Length > 0));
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
    private readonly Func<DateTimeOffset> _now;
    private IReadOnlyList<RosterPatient> _patients = [];
    private readonly Dictionary<RosterPatient, DateTimeOffset> _firstSeen = [];

    public Roster(Func<DateOnly>? today = null, Func<DateTimeOffset>? now = null)
    {
        _now = now ?? (() => DateTimeOffset.Now);
        _today = today ?? (() => DateOnly.FromDateTime(_now().LocalDateTime));
    }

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
            if (date != _date) _firstSeen.Clear();
            var now = _now();
            foreach (var p in patients) _firstSeen.TryAdd(p, now);
            _date = date;
            _patients = patients;
            UpdatedAt = DateTimeOffset.Now;
        }
        if (changed) Changed?.Invoke();
        return changed;
    }

    /// <summary>今天名單，依看診時間排（沒有看診時間的用第一次看到的時間）。</summary>
    public IReadOnlyList<RosterEntry> Entries
    {
        get
        {
            lock (_gate)
            {
                if (_date != _today()) return [];
                return _patients.Select((p, i) => (e: new RosterEntry(p, _firstSeen[p]), i))
                    .OrderBy(x => x.e.SortTime).ThenBy(x => x.i).Select(x => x.e).ToList();
            }
        }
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
