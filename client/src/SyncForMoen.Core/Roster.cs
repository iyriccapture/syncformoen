using System.Globalization;
using System.Text;
using System.Text.Json;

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

    /// <summary>名單左邊那一欄的時間。</summary>
    public string TimeText => SortTime.ToString("HH:mm");
    /// <summary>名單第二行：幾分鐘、醫師、病編；讀不到看診時間的人標「掛號」（左邊是第一次看到的時間）。</summary>
    public string SubText => string.Join("・", new[]
    {
        Patient.ScheduledAt is null ? "掛號" : Patient.Minutes is { } m ? $"{m} 分" : "",
        Patient.Doctor, Patient.RecordNo,
    }.Where(s => s.Length > 0));

    public string Detail => string.Join("　", new[]
    {
        Patient.ScheduledAt is { } t ? t.ToString("HH:mm") + (Patient.Minutes is { } m ? $"（{m} 分）" : "")
            : FirstSeen.ToLocalTime().ToString("HH:mm") + " 掛號",
        Patient.Doctor, Patient.RecordNo,
    }.Where(s => s.Length > 0));
}

/// <summary>
/// 今天的掛號名單（只放記憶體，不存檔）。兩個來源合在一起：
/// 這台電腦的 Cent 擴充功能（大約每分鐘送一次），和同診所其他電腦即時分享過來的名單。
/// 日期一過或程式重開就清空，等下一份。同一位病人（病編相同，沒病編就姓名＋生日相同）只列一次。
/// </summary>
public sealed class Roster
{
    private readonly Lock _gate = new();
    private readonly Func<DateOnly> _today;
    private DateOnly _date;
    private readonly Func<DateTimeOffset> _now;
    private IReadOnlyList<RosterPatient> _patients = [];
    private readonly Dictionary<RosterPatient, DateTimeOffset> _firstSeen = [];
    private readonly Dictionary<string, SharedRoster> _remote = [];

    public Roster(Func<DateOnly>? today = null, Func<DateTimeOffset>? now = null)
    {
        _now = now ?? (() => DateTimeOffset.Now);
        _today = today ?? (() => DateOnly.FromDateTime(_now().LocalDateTime));
    }

    /// <summary>合併後的名單變了（畫面要更新）。</summary>
    public event Action? Changed;

    /// <summary>這台電腦自己讀到的名單變了（要分享給同診所其他裝置）。</summary>
    public event Action? LocalChanged;

    public DateTimeOffset? UpdatedAt { get; private set; }

    /// <summary>今天所有來源合併後的病人。</summary>
    public IReadOnlyList<RosterPatient> Patients
    {
        get { lock (_gate) return Merged().Select(x => x.Patient).ToList(); }
    }

    /// <summary>這台電腦自己讀到的今天名單。</summary>
    public IReadOnlyList<RosterPatient> LocalPatients
    {
        get { lock (_gate) return _date == _today() ? _patients : []; }
    }

    /// <summary>換上這台電腦讀到的新名單；內容和上一份一樣時回 false（不觸發事件）。</summary>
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
        if (changed)
        {
            LocalChanged?.Invoke();
            Changed?.Invoke();
        }
        return changed;
    }

    /// <summary>這台自己的名單，準備加密分享出去。今天沒有名單時回 null。</summary>
    public SharedRoster? LocalShare(string senderName)
    {
        lock (_gate)
        {
            if (_date != _today() || _patients.Count == 0) return null;
            return new SharedRoster(_date, senderName, UpdatedAt ?? _now(),
                _patients.Select(p => new SharedPatient(p, _firstSeen[p])).ToList());
        }
    }

    /// <summary>收到另一台電腦分享的名單（蓋掉它上一份）。</summary>
    public void SetRemote(string deviceId, SharedRoster share)
    {
        lock (_gate)
        {
            if (_remote.TryGetValue(deviceId, out var old) && old.SameAs(share)) return;
            _remote[deviceId] = share;
            UpdatedAt = DateTimeOffset.Now;
        }
        Changed?.Invoke();
    }

    /// <summary>今天名單，依看診時間排（沒有看診時間的用第一次看到的時間）。</summary>
    public IReadOnlyList<RosterEntry> Entries
    {
        get
        {
            lock (_gate)
            {
                return Merged().Select((e, i) => (e, i)).OrderBy(x => x.e.SortTime).ThenBy(x => x.i).Select(x => x.e).ToList();
            }
        }
    }

    /// <summary>自己的在前，其他電腦的依更新時間由新到舊；同一位病人只留第一次出現的。呼叫時要拿著鎖。</summary>
    private List<RosterEntry> Merged()
    {
        var today = _today();
        var seen = new HashSet<string>();
        var list = new List<RosterEntry>();
        if (_date == today)
            foreach (var p in _patients)
                if (seen.Add(Key(p))) list.Add(new RosterEntry(p, _firstSeen[p]));
        foreach (var share in _remote.Values.Where(r => r.Date == today).OrderByDescending(r => r.UpdatedAt))
            foreach (var sp in share.Patients)
                if (seen.Add(Key(sp.Patient))) list.Add(new RosterEntry(sp.Patient, sp.FirstSeen));
        return list;
    }

    private static string Key(RosterPatient p) =>
        p.RecordNo.Length > 0 ? "no:" + Fold(p.RecordNo) : "nb:" + Fold(p.Name) + "|" + p.Birthday;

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

public sealed record SharedPatient(RosterPatient Patient, DateTimeOffset FirstSeen);

/// <summary>
/// 分享給同診所其他裝置的名單。整份加密（種類 "roster"）後經中繼站即時轉送，
/// 中繼站每台電腦只留最新一份、最多一天。JSON：
/// {"v":1,"date":"yyyy-MM-dd","sender":"櫃檯電腦","updatedAt":毫秒,"rows":[{"name","no","birthday","doctor","time","minutes","firstSeen":毫秒}]}
/// </summary>
public sealed record SharedRoster(DateOnly Date, string SenderName, DateTimeOffset UpdatedAt, IReadOnlyList<SharedPatient> Patients)
{
    public const string Kind = "roster";

    public bool SameAs(SharedRoster o) => Date == o.Date && SenderName == o.SenderName && Patients.SequenceEqual(o.Patients);

    public byte[] ToJsonBytes() => JsonSerializer.SerializeToUtf8Bytes(new
    {
        v = 1,
        date = Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        sender = SenderName,
        updatedAt = UpdatedAt.ToUnixTimeMilliseconds(),
        rows = Patients.Select(sp => new
        {
            name = sp.Patient.Name, no = sp.Patient.RecordNo, birthday = sp.Patient.Birthday, doctor = sp.Patient.Doctor,
            time = sp.Patient.Time, minutes = sp.Patient.Minutes, firstSeen = sp.FirstSeen.ToUnixTimeMilliseconds(),
        }),
    });

    /// <summary>讀另一台送來的名單；欄位和擴充功能的名單用同一套檢查。格式不對回 null。</summary>
    public static SharedRoster? FromJsonBytes(byte[] json)
    {
        var parsed = RosterProtocol.Parse(json, out _);
        if (parsed is not { } p) return null;
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var sender = root.TryGetProperty("sender", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString()!.Trim() : "";
        var updated = root.TryGetProperty("updatedAt", out var u) && u.TryGetInt64(out var ums) ? DateTimeOffset.FromUnixTimeMilliseconds(ums) : DateTimeOffset.Now;
        // RosterProtocol.Parse 會略過沒有姓名的列，所以照同樣規則對回 firstSeen
        var firstSeen = new List<DateTimeOffset>();
        foreach (var r in root.GetProperty("rows").EnumerateArray())
        {
            if (!r.TryGetProperty("name", out var n) || n.ValueKind != JsonValueKind.String) continue;
            var name = n.GetString()!.Trim();
            if (name.Length == 0 || name.Length > RosterProtocol.MaxFieldLength || name.Any(char.IsControl)) continue;
            firstSeen.Add(r.TryGetProperty("firstSeen", out var f) && f.TryGetInt64(out var fms) ? DateTimeOffset.FromUnixTimeMilliseconds(fms) : updated);
        }
        if (firstSeen.Count != p.Patients.Count) return null;
        return new SharedRoster(p.Date, sender.Length is > 0 and <= 40 ? sender : "其他電腦", updated,
            p.Patients.Select((pt, i) => new SharedPatient(pt, firstSeen[i])).ToList());
    }
}
