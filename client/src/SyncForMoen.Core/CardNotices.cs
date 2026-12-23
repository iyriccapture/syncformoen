namespace SyncForMoen.Core;

/// <summary>
/// 名單上的「寫卡」：送出「可以寫卡了」，並看今天哪些病人已經通知過（自己送的、別台送來的都算）。
/// 完整版和精簡版共用一份。
/// </summary>
public sealed class CardNotices(DeviceConfig config, LocalStore store, RelayConnection connection, Func<DateTimeOffset>? now = null)
{
    /// <summary>同仁常會連點兩下；這段時間內對同一位病人只送一次。</summary>
    public static readonly TimeSpan RepeatGuard = TimeSpan.FromSeconds(5);

    private readonly Func<DateTimeOffset> _now = now ?? (() => DateTimeOffset.Now);
    private readonly Dictionary<string, DateTimeOffset> _lastSent = [];

    /// <summary>送出寫卡通知。剛剛才送過同一位（連點）就不再送，回 false。</summary>
    public async Task<bool> SendAsync(RosterPatient patient)
    {
        var at = _now();
        var key = Key(patient.Name, patient.RecordNo);
        if (_lastSent.TryGetValue(key, out var last) && at - last < RepeatGuard) return false;
        _lastSent[key] = at;
        try { await connection.SendAsync(AppointmentNotice.ForCard(patient, config.DeviceName, at)); }
        catch
        {
            _lastSent.Remove(key); // 沒送成，要能馬上再按
            throw;
        }
        return true;
    }

    /// <summary>今天已經通知過寫卡的病人。</summary>
    public Notified Today() => new(store.HistoryOn(DateOnly.FromDateTime(_now().LocalDateTime))
        .Select(e => e.Notice).OfType<AppointmentNotice>().Where(n => n.IsCard)
        .Select(n => Key(n.PatientName, n.RecordNo)).ToHashSet());

    /// <summary>有病編就認病編，沒有才認姓名。</summary>
    private static string Key(string name, string? recordNo) =>
        string.IsNullOrWhiteSpace(recordNo) ? "name:" + Roster.Fold(name) : "no:" + Roster.Fold(recordNo);

    public sealed class Notified
    {
        private readonly HashSet<string> _keys;
        internal Notified(HashSet<string> keys) => _keys = keys;
        public bool Contains(RosterPatient p) => _keys.Contains(Key(p.Name, p.RecordNo));
    }
}
