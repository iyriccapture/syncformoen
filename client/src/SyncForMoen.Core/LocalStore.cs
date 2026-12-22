using Microsoft.Data.Sqlite;

namespace SyncForMoen.Core;

/// <summary>
/// 本機 SQLite：待送匣（送出前先存，斷電也不會丟）、最後收到的流水號、一年內的通知紀錄（可用日期查以前的）。
/// </summary>
public sealed class LocalStore : IDisposable
{
    private readonly SqliteConnection _db;
    private readonly Lock _gate = new();
    public static readonly TimeSpan HistoryRetention = TimeSpan.FromDays(365);

    public LocalStore(string path)
    {
        _db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        _db.Open();
        Exec("PRAGMA journal_mode = WAL");
        Exec("PRAGMA synchronous = FULL");
        Exec("CREATE TABLE IF NOT EXISTS kv (k TEXT PRIMARY KEY, v TEXT NOT NULL)");
        Exec("CREATE TABLE IF NOT EXISTS outbox (id TEXT PRIMARY KEY, kind TEXT NOT NULL, body TEXT NOT NULL, created_at INTEGER NOT NULL)");
        Exec("""
            CREATE TABLE IF NOT EXISTS history (
              id TEXT PRIMARY KEY, seq INTEGER, outgoing INTEGER NOT NULL, sender_device TEXT,
              payload TEXT NOT NULL, received_at INTEGER NOT NULL, confirmed INTEGER NOT NULL DEFAULT 0)
            """);
        Exec("CREATE INDEX IF NOT EXISTS history_at ON history (received_at)");
    }

    public long LastSeq
    {
        get => long.TryParse(GetKv("last_seq"), out var v) ? v : 0;
        set => SetKv("last_seq", value.ToString());
    }

    /// <summary>
    /// 這台電腦收到通知時要不要跳視窗、發聲音。關掉時通知照樣記在「收到」紀錄裡。
    /// 沒設定過（例如從 1.0.0 更新上來）就當作要跳，和舊版行為一樣。
    /// </summary>
    public bool PopupEnabled
    {
        get => GetKv("popup_enabled") != "0";
        set => SetKv("popup_enabled", value ? "1" : "0");
    }

    /// <summary>
    /// 這台是櫃檯（以收到為主）還是診間（以送出為主）。兩種都能送也能收，只是畫面重點不同。
    /// 沒設定過（從舊版更新上來）就看「這台要跳通知」：有跳的當櫃檯。
    /// </summary>
    public DeviceRole Role
    {
        get => GetKv("role") switch { "front" => DeviceRole.Front, "room" => DeviceRole.Room, _ => PopupEnabled ? DeviceRole.Front : DeviceRole.Room };
        set => SetKv("role", value == DeviceRole.Front ? "front" : "room");
    }

    /// <summary>這台電腦用「診間精簡版」（右上角小視窗）還是完整主畫面。下次開程式沿用。</summary>
    public bool CompactMode
    {
        get => GetKv("compact_mode") == "1";
        set => SetKv("compact_mode", value ? "1" : "0");
    }

    /// <summary>「幾週後」快捷鍵，例如「1-4週, 4-6週, 3個月」。沒設定過就用預設。</summary>
    public string AfterPicks
    {
        get => GetKv("after_picks") ?? QuickPicks.DefaultAfter;
        set => SetKv("after_picks", value);
    }

    /// <summary>時長快捷鍵（分鐘），例如「15, 30, 60」。沒設定過就用預設。</summary>
    public string DurationPicks
    {
        get => GetKv("duration_picks") ?? QuickPicks.DefaultDurations;
        set => SetKv("duration_picks", value);
    }

    /// <summary>內容快捷詞，例如「洗牙, 拆線, 看報告」。沒設定過就用預設。</summary>
    public string NotePicks
    {
        get => GetKv("note_picks") ?? QuickPicks.DefaultNotes;
        set => SetKv("note_picks", value);
    }

    public void Enqueue(OutboxItem item)
    {
        lock (_gate)
        {
            using var tx = _db.BeginTransaction();
            Exec("INSERT OR IGNORE INTO outbox (id, kind, body, created_at) VALUES ($id, $kind, $body, $t)",
                ("$id", item.Id.ToString()), ("$kind", item.Kind), ("$body", item.Body), ("$t", item.CreatedAt.ToUnixTimeMilliseconds()));
            Exec("INSERT OR IGNORE INTO history (id, seq, outgoing, sender_device, payload, received_at) VALUES ($id, NULL, 1, NULL, $p, $t)",
                ("$id", item.Id.ToString()), ("$p", item.PlainPayload), ("$t", item.CreatedAt.ToUnixTimeMilliseconds()));
            tx.Commit();
        }
    }

    public IReadOnlyList<OutboxItem> PendingOutbox()
    {
        lock (_gate)
        {
            using var cmd = Cmd("SELECT id, kind, body, created_at FROM outbox ORDER BY created_at");
            using var r = cmd.ExecuteReader();
            var list = new List<OutboxItem>();
            while (r.Read())
                list.Add(new OutboxItem(Guid.Parse(r.GetString(0)), r.GetString(1), r.GetString(2), "",
                    DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(3))));
            return list;
        }
    }

    public int OutboxCount => (int)(long)Scalar("SELECT COUNT(*) FROM outbox")!;

    /// <summary>中繼站確認收下：移出待送匣、記下流水號。</summary>
    public void MarkPublished(Guid id, long seq)
    {
        lock (_gate)
        {
            Exec("DELETE FROM outbox WHERE id = $id", ("$id", id.ToString()));
            Exec("UPDATE history SET seq = $s, confirmed = 1 WHERE id = $id", ("$s", seq), ("$id", id.ToString()));
        }
    }

    /// <summary>收到一則通知：寫紀錄並推進流水號，在同一個交易裡。重複的回 false。</summary>
    public bool RecordIncoming(Guid id, long seq, string senderDevice, string plainPayload, DateTimeOffset at)
    {
        lock (_gate)
        {
            using var tx = _db.BeginTransaction();
            var inserted = Exec("INSERT OR IGNORE INTO history (id, seq, outgoing, sender_device, payload, received_at, confirmed) VALUES ($id, $s, 0, $d, $p, $t, 1)",
                ("$id", id.ToString()), ("$s", seq), ("$d", senderDevice), ("$p", plainPayload), ("$t", at.ToUnixTimeMilliseconds())) > 0;
            SetKvInTx("last_seq", Math.Max(LastSeqUnlocked(), seq).ToString());
            tx.Commit();
            return inserted;
        }
    }

    /// <summary>只推進流水號（例如自己送出的、或解不開的通知）。</summary>
    public void AdvanceSeq(long seq)
    {
        lock (_gate) SetKvInTx("last_seq", Math.Max(LastSeqUnlocked(), seq).ToString());
    }

    public IReadOnlyList<HistoryEntry> RecentHistory(DateTimeOffset since) => HistoryBetween(since, DateTimeOffset.MaxValue);

    /// <summary>某一天（本機時間）送出和收到的紀錄。</summary>
    public IReadOnlyList<HistoryEntry> HistoryOn(DateOnly day)
    {
        var start = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Local));
        return HistoryBetween(start, new DateTimeOffset(day.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Local)));
    }

    /// <summary>[from, to) 之間的紀錄，新的在前。</summary>
    public IReadOnlyList<HistoryEntry> HistoryBetween(DateTimeOffset from, DateTimeOffset to)
    {
        lock (_gate)
        {
            using var cmd = Cmd("SELECT id, seq, outgoing, payload, received_at, confirmed FROM history WHERE received_at >= $f AND received_at < $t ORDER BY received_at DESC",
                ("$f", from.ToUnixTimeMilliseconds()), ("$t", to == DateTimeOffset.MaxValue ? long.MaxValue : to.ToUnixTimeMilliseconds()));
            using var r = cmd.ExecuteReader();
            var list = new List<HistoryEntry>();
            while (r.Read())
                list.Add(new HistoryEntry(Guid.Parse(r.GetString(0)), r.IsDBNull(1) ? null : r.GetInt64(1), r.GetInt64(2) == 1,
                    r.GetString(3), DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(4)), r.GetInt64(5) == 1));
            return list;
        }
    }

    public void PruneHistory(DateTimeOffset now)
    {
        lock (_gate) Exec("DELETE FROM history WHERE received_at < $t AND confirmed = 1", ("$t", (now - HistoryRetention).ToUnixTimeMilliseconds()));
    }

    public void Dispose() => _db.Dispose();

    private long LastSeqUnlocked() => long.TryParse(GetKvUnlocked("last_seq"), out var v) ? v : 0;

    private string? GetKv(string k) { lock (_gate) return GetKvUnlocked(k); }
    private string? GetKvUnlocked(string k) => Scalar("SELECT v FROM kv WHERE k = $k", ("$k", k)) as string;
    private void SetKv(string k, string v) { lock (_gate) SetKvInTx(k, v); }
    private void SetKvInTx(string k, string v) =>
        Exec("INSERT INTO kv (k, v) VALUES ($k, $v) ON CONFLICT(k) DO UPDATE SET v = excluded.v", ("$k", k), ("$v", v));

    private SqliteCommand Cmd(string sql, params (string, object)[] args)
    {
        var cmd = _db.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v);
        return cmd;
    }

    private int Exec(string sql, params (string, object)[] args) { using var c = Cmd(sql, args); return c.ExecuteNonQuery(); }
    private object? Scalar(string sql, params (string, object)[] args) { using var c = Cmd(sql, args); return c.ExecuteScalar(); }
}

public sealed record OutboxItem(Guid Id, string Kind, string Body, string PlainPayload, DateTimeOffset CreatedAt);

public sealed record HistoryEntry(Guid Id, long? Seq, bool Outgoing, string Payload, DateTimeOffset At, bool Confirmed)
{
    public AppointmentNotice? Notice
    {
        get
        {
            try { return AppointmentNotice.FromJsonBytes(System.Text.Encoding.UTF8.GetBytes(Payload)); }
            catch (System.Text.Json.JsonException) { return null; }
        }
    }
}

/// <summary>櫃檯：收到的通知最重要；診間：送出最重要。</summary>
public enum DeviceRole { Front, Room }
