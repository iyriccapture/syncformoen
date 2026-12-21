using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SyncForMoen.Core;

public enum ConnectionState { Connecting, Connected, Offline }

public sealed record ReceivedNotice(Guid Id, long Seq, string FromDevice, AppointmentNotice Notice);

public sealed class RelayConnectionOptions
{
    public TimeSpan PingInterval { get; init; } = TimeSpan.FromSeconds(20);
    /// <summary>這麼久沒收到任何東西（含心跳回覆）就判定斷線並重連。</summary>
    public TimeSpan DeadAfter { get; init; } = TimeSpan.FromSeconds(45);
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(15);
    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// 和中繼站保持連線：斷線自動重連（1、2、4… 秒，最長 30 秒），
/// 重連後先補收漏掉的通知、再把待送匣裡的送出去。
/// 事件在背景執行緒觸發，畫面要自己切回 UI 執行緒。
/// </summary>
public sealed class RelayConnection : IAsyncDisposable
{
    private readonly DeviceConfig _config;
    private readonly LocalStore _store;
    private readonly RelayConnectionOptions _options;
    private readonly Action<string> _log;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private Task? _loop;
    private volatile ClientWebSocket? _ws;
    private volatile bool _welcomed;
    private long _lastInboundTicks;

    public RelayConnection(DeviceConfig config, LocalStore store, Action<string>? log = null, RelayConnectionOptions? options = null)
    {
        _config = config;
        _store = store;
        _log = log ?? (_ => { });
        _options = options ?? new RelayConnectionOptions();
    }

    public ConnectionState State { get; private set; } = ConnectionState.Offline;
    public event Action<ConnectionState>? StateChanged;
    public event Action<ReceivedNotice>? NoticeReceived;
    /// <summary>自己送出的通知被中繼站收下（id、流水號）。</summary>
    public event Action<Guid, long>? Published;
    public event Action<string>? Problem;
    /// <summary>同診所另一台電腦分享了它的掛號名單（裝置 id、名單）。</summary>
    public event Action<string, SharedRoster>? RosterReceived;

    private volatile string? _rosterBody;

    /// <summary>
    /// 分享這台電腦讀到的掛號名單：加密後即時送給同診所其他裝置。
    /// 斷線時只記住最新一份，重連後再送（舊版名單沒有用，不必排隊）。
    /// </summary>
    public async Task ShareRosterAsync(SharedRoster roster)
    {
        var body = ClinicCrypto.Encrypt(_config.ClinicKey, _config.ClinicId, SharedRoster.Kind, roster.ToJsonBytes());
        _rosterBody = body;
        if (_welcomed && _ws is { } ws)
        {
            try { await SendJsonAsync(ws, new JsonObject { ["t"] = "roster", ["body"] = body }); }
            catch (Exception e) when (e is WebSocketException or ObjectDisposedException or OperationCanceledException)
            {
                _log("roster send failed, will resend after reconnect");
            }
        }
    }

    public void Start() => _loop ??= Task.Run(() => RunAsync(_stop.Token));

    /// <summary>送出通知：先加密存進待送匣（斷線、關機都不會丟），連線中就立刻送。</summary>
    public async Task<Guid> SendAsync(AppointmentNotice notice)
    {
        var error = notice.Validate();
        if (error is not null) throw new ArgumentException(error, nameof(notice));
        var id = Guid.NewGuid();
        var plain = notice.ToJsonBytes();
        var body = ClinicCrypto.Encrypt(_config.ClinicKey, _config.ClinicId, AppointmentNotice.Kind, plain);
        var item = new OutboxItem(id, AppointmentNotice.Kind, body, Encoding.UTF8.GetString(plain), DateTimeOffset.UtcNow);
        _store.Enqueue(item);
        if (_welcomed && _ws is { } ws)
        {
            try { await PublishAsync(ws, item); }
            catch (Exception e) when (e is WebSocketException or ObjectDisposedException or OperationCanceledException)
            {
                _log("send failed, will retry after reconnect");
            }
        }
        return id;
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var attempt = 0;
        while (!ct.IsCancellationRequested)
        {
            SetState(ConnectionState.Connecting);
            try
            {
                await RunOnceAsync(ct, () => attempt = 0);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception e)
            {
                _log($"disconnected: {e.GetType().Name}: {e.Message}");
            }
            finally
            {
                _welcomed = false;
                _ws = null;
            }
            if (ct.IsCancellationRequested) break;
            SetState(ConnectionState.Offline);
            var delay = Backoff(attempt++);
            _log($"reconnect in {delay.TotalSeconds:0.0}s");
            try { await Task.Delay(delay, ct); } catch (OperationCanceledException) { break; }
        }
        SetState(ConnectionState.Offline);
    }

    private TimeSpan Backoff(int attempt)
    {
        var seconds = Math.Min(_options.MaxBackoff.TotalSeconds, Math.Pow(2, Math.Min(attempt, 10)));
        var jitter = 0.8 + Random.Shared.NextDouble() * 0.4;
        return TimeSpan.FromSeconds(seconds * jitter);
    }

    private async Task RunOnceAsync(CancellationToken stop, Action onWelcome)
    {
        using var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Authorization", "Bearer " + _config.Credential);
        var uri = new Uri(_config.RelayUrl.Replace("https://", "wss://").Replace("http://", "ws://") + "/ws");

        using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(stop))
        {
            connectCts.CancelAfter(_options.ConnectTimeout);
            await ws.ConnectAsync(uri, connectCts.Token);
        }
        _ws = ws;
        Touch();
        _log("connected");
        await SendJsonAsync(ws, new JsonObject { ["t"] = "hello", ["lastSeq"] = _store.LastSeq });

        using var session = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var heartbeat = HeartbeatAsync(ws, session.Token);
        try
        {
            await ReceiveLoopAsync(ws, onWelcome, session.Token);
        }
        finally
        {
            session.Cancel();
            try { await heartbeat; } catch (OperationCanceledException) { }
            if (ws.State == WebSocketState.Open)
            {
                using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", closeCts.Token); } catch { /* 盡力而為 */ }
            }
        }
    }

    private async Task HeartbeatAsync(ClientWebSocket ws, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(_options.PingInterval, ct);
            var silent = TimeSpan.FromTicks(Environment.TickCount64 * TimeSpan.TicksPerMillisecond - Interlocked.Read(ref _lastInboundTicks));
            if (silent > _options.DeadAfter)
            {
                _log($"no reply for {silent.TotalSeconds:0}s, reconnecting");
                ws.Abort();
                return;
            }
            try { await SendJsonAsync(ws, new JsonObject { ["t"] = "ping" }); }
            catch (Exception e) when (e is WebSocketException or ObjectDisposedException) { ws.Abort(); return; }
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket ws, Action onWelcome, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        while (!ct.IsCancellationRequested)
        {
            message.SetLength(0);
            WebSocketReceiveResult result;
            do
            {
                result = await ws.ReceiveAsync(buffer, ct);
                if (result.MessageType == WebSocketMessageType.Close) throw new WebSocketException($"closed by relay: {result.CloseStatus} {result.CloseStatusDescription}");
                message.Write(buffer, 0, result.Count);
                if (message.Length > 1024 * 1024) throw new WebSocketException("message too large");
            } while (!result.EndOfMessage);
            Touch();
            await HandleAsync(ws, JsonNode.Parse(message.ToArray()) as JsonObject, onWelcome);
        }
    }

    private async Task HandleAsync(ClientWebSocket ws, JsonObject? m, Action onWelcome)
    {
        switch ((string?)m?["t"])
        {
            case "welcome":
                _welcomed = true;
                onWelcome();
                SetState(ConnectionState.Connected);
                _log($"welcome latestSeq={(long?)m!["latestSeq"]} mine={_store.LastSeq} outbox={_store.OutboxCount}");
                foreach (var item in _store.PendingOutbox()) await PublishAsync(ws, item);
                if (_rosterBody is { } rb) await SendJsonAsync(ws, new JsonObject { ["t"] = "roster", ["body"] = rb });
                break;

            case "roster":
                HandleRoster(m!);
                break;

            case "msg":
                // 歡迎訊息之前推來的即時通知先不處理：補送會依序再送一次，這樣順序才不會亂。
                if (!_welcomed) break;
                await HandleMessageAsync(ws, m!);
                break;

            case "puback":
            {
                var id = Guid.Parse((string)m!["id"]!);
                var seq = (long)m["seq"]!;
                _store.MarkPublished(id, seq);
                Published?.Invoke(id, seq);
                break;
            }

            case "error":
            {
                var code = (string?)m!["code"];
                _log($"relay error {code}");
                // 被中繼站拒收的通知永遠送不出去，移出待送匣以免一直重送。
                if (Guid.TryParse((string?)m["id"], out var id) && code is "bad_body" or "bad_kind" or "bad_id")
                {
                    _store.MarkPublished(id, 0);
                    Problem?.Invoke("有一則通知被中繼站拒收（" + code + "）");
                }
                break;
            }
        }
    }

    private async Task HandleMessageAsync(ClientWebSocket ws, JsonObject m)
    {
        var seq = (long)m["seq"]!;
        var last = _store.LastSeq;
        if (seq <= last)
        {
            await SendJsonAsync(ws, new JsonObject { ["t"] = "ack", ["seq"] = last });
            return;
        }
        if (seq > last + 1)
        {
            // 中間缺號：重連讓中繼站從缺的地方補送。
            throw new InvalidOperationException($"gap: have {last}, got {seq}");
        }

        var id = Guid.Parse((string)m["id"]!);
        var from = (string)m["from"]!;
        var kind = (string)m["kind"]!;
        if (from == _config.DeviceId)
        {
            _store.MarkPublished(id, seq);
            _store.AdvanceSeq(seq);
        }
        else if (kind == AppointmentNotice.Kind)
        {
            try
            {
                var plain = ClinicCrypto.Decrypt(_config.ClinicKey, _config.ClinicId, kind, (string)m["body"]!);
                var notice = AppointmentNotice.FromJsonBytes(plain);
                var at = DateTimeOffset.FromUnixTimeMilliseconds((long)m["ts"]!);
                if (_store.RecordIncoming(id, seq, from, Encoding.UTF8.GetString(plain), at))
                    NoticeReceived?.Invoke(new ReceivedNotice(id, seq, from, notice));
            }
            catch (Exception e) when (e is CryptographicException or JsonException or FormatException)
            {
                _log($"could not read message {seq}: {e.GetType().Name}");
                _store.AdvanceSeq(seq);
                Problem?.Invoke("收到一則無法解開的通知，可能是診所金鑰不一致");
            }
        }
        else
        {
            _store.AdvanceSeq(seq);
        }
        await SendJsonAsync(ws, new JsonObject { ["t"] = "ack", ["seq"] = seq });
    }

    private void HandleRoster(JsonObject m)
    {
        var from = (string?)m["from"];
        if (from is null || from == _config.DeviceId) return;
        try
        {
            var plain = ClinicCrypto.Decrypt(_config.ClinicKey, _config.ClinicId, SharedRoster.Kind, (string)m["body"]!);
            if (SharedRoster.FromJsonBytes(plain) is { } roster) RosterReceived?.Invoke(from, roster);
            else _log("roster from " + from + " unreadable");
        }
        catch (Exception e) when (e is CryptographicException or JsonException or FormatException or InvalidOperationException)
        {
            _log($"could not read roster from {from}: {e.GetType().Name}");
        }
    }

    private Task PublishAsync(ClientWebSocket ws, OutboxItem item) =>
        SendJsonAsync(ws, new JsonObject { ["t"] = "pub", ["id"] = item.Id.ToString(), ["kind"] = item.Kind, ["body"] = item.Body });

    private async Task SendJsonAsync(ClientWebSocket ws, JsonObject payload)
    {
        var bytes = Encoding.UTF8.GetBytes(payload.ToJsonString());
        await _sendLock.WaitAsync();
        try { await ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None); }
        finally { _sendLock.Release(); }
    }

    private void Touch() => Interlocked.Exchange(ref _lastInboundTicks, Environment.TickCount64 * TimeSpan.TicksPerMillisecond);

    private void SetState(ConnectionState s)
    {
        if (State == s) return;
        State = s;
        _log("state " + s);
        StateChanged?.Invoke(s);
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _ws?.Abort();
        if (_loop is not null) { try { await _loop; } catch (OperationCanceledException) { } }
        _stop.Dispose();
        _sendLock.Dispose();
    }
}
