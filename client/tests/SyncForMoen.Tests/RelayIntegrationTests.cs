using System.Collections.Concurrent;
using System.Diagnostics;
using SyncForMoen.Core;

namespace SyncForMoen.Tests;

/// <summary>
/// 對真的中繼站做端對端測試。需要設定 RELAY_URL 和 ADMIN_TOKEN，例如先在 relay/ 跑 npm run dev，再：
///   RELAY_URL=http://127.0.0.1:8787 ADMIN_TOKEN=dev-admin-token dotnet test
/// 沒設定時自動略過。
/// </summary>
public sealed class RelayIntegrationTests : IAsyncLifetime
{
    private static readonly string? Url = Environment.GetEnvironmentVariable("RELAY_URL");
    private static readonly string? Admin = Environment.GetEnvironmentVariable("ADMIN_TOKEN");
    private static readonly RelayConnectionOptions Fast = new()
    {
        PingInterval = TimeSpan.FromSeconds(1), DeadAfter = TimeSpan.FromSeconds(5), MaxBackoff = TimeSpan.FromSeconds(1),
    };

    private readonly string _dir = Directory.CreateTempSubdirectory("sfm-it-").FullName;
    private readonly List<IAsyncDisposable> _cleanup = [];

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        foreach (var d in _cleanup) await d.DisposeAsync();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private sealed class Pc : IAsyncDisposable
    {
        public required LocalStore Store;
        public required RelayConnection Conn;
        public readonly BlockingCollection<ReceivedNotice> Inbox = new();
        public readonly BlockingCollection<long> Acks = new();
        public async ValueTask DisposeAsync() { await Conn.DisposeAsync(); Store.Dispose(); }
    }

    private Pc Open(DeviceConfig config, string name, bool start = true)
    {
        var store = new LocalStore(Path.Combine(_dir, name + ".db"));
        var conn = new RelayConnection(config, store, null, Fast);
        var pc = new Pc { Store = store, Conn = conn };
        conn.NoticeReceived += n => pc.Inbox.Add(n);
        conn.Published += (_, seq) => pc.Acks.Add(seq);
        if (start) conn.Start();
        _cleanup.Add(pc);
        return pc;
    }

    private static async Task WaitConnected(Pc pc)
    {
        var sw = Stopwatch.StartNew();
        while (pc.Conn.State != ConnectionState.Connected)
        {
            if (sw.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException("not connected");
            await Task.Delay(50);
        }
    }

    private static ReceivedNotice Take(Pc pc) =>
        pc.Inbox.TryTake(out var n, TimeSpan.FromSeconds(10)) ? n : throw new TimeoutException("no notice");

    private static AppointmentNotice Notice(string name) => NoticeTests.Sample() with { PatientName = name };

    [Fact]
    public async Task TwoPcsExchangeNoticesThroughTheRelay()
    {
        Assert.SkipWhen(string.IsNullOrEmpty(Url) || string.IsNullOrEmpty(Admin), "RELAY_URL / ADMIN_TOKEN not set");
        var api = new RelayApi();

        // A 建立診所，產生配對碼；B 用配對碼加入，拿到同一把診所金鑰
        var configA = await api.CreateClinicAsync(Url!, Admin!, "櫃檯A");
        var code = await api.CreatePairingCodeAsync(configA);
        var (configB, latestSeq) = await api.JoinAsync(Url!, code.ToLowerInvariant(), "診間B");
        Assert.Equal(configA.ClinicKey, configB.ClinicKey);
        var reused = await Assert.ThrowsAsync<RelayApiException>(() => api.JoinAsync(Url!, code, "C"));
        Assert.Equal("code_not_found", reused.Code);

        var a = Open(configA, "a");
        var b = Open(configB, "b");
        b.Store.AdvanceSeq(latestSeq);
        await WaitConnected(a);
        await WaitConnected(b);

        // 即時送達
        var sw = Stopwatch.StartNew();
        await a.Conn.SendAsync(Notice("王小明"));
        var got = Take(b);
        Console.WriteLine($"送達 {sw.ElapsedMilliseconds} ms");
        Assert.Equal("王小明", got.Notice.PatientName);
        Assert.Equal(configA.DeviceId, got.FromDevice);
        Assert.True(a.Acks.TryTake(out _, TimeSpan.FromSeconds(5)));
        Assert.Equal(0, a.Store.OutboxCount);

        // B 關機期間 A 送了兩則；B 重開後依序補到
        await b.DisposeAsync();
        _cleanup.Remove(b);
        await a.Conn.SendAsync(Notice("陳一"));
        await a.Conn.SendAsync(Notice("林二"));
        var b2 = Open(configB, "b");
        Assert.Equal("陳一", Take(b2).Notice.PatientName);
        Assert.Equal("林二", Take(b2).Notice.PatientName);

        // A 在沒連線時送出：先存在待送匣，連上後自動送出
        await a.DisposeAsync();
        _cleanup.Remove(a);
        var aOffline = Open(configA, "a", start: false);
        await aOffline.Conn.SendAsync(Notice("張三"));
        Assert.Equal(1, aOffline.Store.OutboxCount);
        aOffline.Conn.Start();
        Assert.Equal("張三", Take(b2).Notice.PatientName);
        Assert.False(b2.Inbox.TryTake(out _, TimeSpan.FromSeconds(1)), "收到重複的通知");

        // B 的紀錄裡有 4 則，各一次
        Assert.Equal(4, b2.Store.RecentHistory(DateTimeOffset.UtcNow.AddMinutes(-5)).Count);
    }
}
