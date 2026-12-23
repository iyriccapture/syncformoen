using System.Text;
using System.Text.Json;
using SyncForMoen.Core;

namespace SyncForMoen.Tests;

/// <summary>名單上的「寫卡」通知。</summary>
public sealed class CardTests : IAsyncLifetime
{
    private static readonly RosterPatient Wang = new("王小明", "0012345", "1990-05-01", "陳醫師", "13:30", 30);
    private readonly string _dir = Directory.CreateTempSubdirectory("sfm-card-").FullName;
    private readonly LocalStore _store;
    private readonly RelayConnection _conn;
    private readonly CardNotices _cards;
    private DateTimeOffset _now = DateTimeOffset.Now;

    public CardTests()
    {
        var config = new DeviceConfig
        {
            RelayUrl = "http://127.0.0.1:1", ClinicId = Guid.NewGuid().ToString(), DeviceId = Guid.NewGuid().ToString(),
            DeviceName = "一診", Token = "t", ClinicKey = ClinicCrypto.NewClinicKey(),
        };
        _store = new LocalStore(Path.Combine(_dir, "local.db"));
        _conn = new RelayConnection(config, _store); // 不連線：只看待送匣和紀錄
        _cards = new CardNotices(config, _store, _conn, () => _now);
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await _conn.DisposeAsync();
        _store.Dispose();
        Directory.Delete(_dir, true);
    }

    [Fact]
    public void CardNoticeSaysCardCanBeWritten()
    {
        var n = AppointmentNotice.FromJsonBytes(AppointmentNotice.ForCard(Wang, "一診", _now).ToJsonBytes());
        Assert.True(n.IsCard);
        Assert.Null(n.Validate());
        Assert.Equal("可以寫卡了", n.WhenText());
        Assert.Null(n.ExtraNote);
        Assert.Equal(("王小明", "0012345", "一診"), (n.PatientName, n.RecordNo, n.SenderName));
    }

    [Fact]
    public void OlderVersionsStillGetAReadableNotice()
    {
        // 1.3.0 以前必填：姓名、日期、送出的電腦、時間；內容會照樣顯示出來。
        using var json = JsonDocument.Parse(AppointmentNotice.ForCard(Wang, "一診", _now).ToJsonBytes());
        var root = json.RootElement;
        Assert.Equal("王小明", root.GetProperty("patientName").GetString());
        Assert.Equal(_now.ToString("yyyy-MM-dd"), root.GetProperty("nextDate").GetString());
        Assert.Equal("可以寫卡了", root.GetProperty("note").GetString());
        Assert.Equal("一診", root.GetProperty("senderName").GetString());
        Assert.True(root.TryGetProperty("createdAt", out _));
    }

    [Fact]
    public void AppointmentNoticesAreUnchanged()
    {
        var plain = Encoding.UTF8.GetString(NoticeTests.Sample().ToJsonBytes());
        Assert.DoesNotContain("\"type\"", plain);
        Assert.DoesNotContain("isCard", plain);
        Assert.DoesNotContain("extraNote", plain);
        Assert.False(NoticeTests.Sample().IsCard);
    }

    [Fact]
    public async Task PressingMarksOnlyThatPatientAndDoubleClickSendsOnce()
    {
        var other = Wang with { Name = "王小明", RecordNo = "0099999" }; // 同名不同人
        Assert.False(_cards.Today().Contains(Wang));

        Assert.True(await _cards.SendAsync(Wang));
        Assert.False(await _cards.SendAsync(Wang));
        Assert.Equal(1, _store.OutboxCount);
        Assert.True(_cards.Today().Contains(Wang));
        Assert.False(_cards.Today().Contains(other));

        _now += CardNotices.RepeatGuard; // 真的要再提醒一次還是可以
        Assert.True(await _cards.SendAsync(Wang));
        Assert.Equal(2, _store.OutboxCount);
    }

    [Fact]
    public void NoticeFromAnotherPcAlsoMarksThePatient()
    {
        var json = Encoding.UTF8.GetString(AppointmentNotice.ForCard(Wang, "二診", _now).ToJsonBytes());
        _store.RecordIncoming(Guid.NewGuid(), 1, "x", json, _now);
        Assert.True(_cards.Today().Contains(Wang));
    }

    [Fact]
    public async Task AppointmentNoticeOrYesterdaysCardDoesNotMark()
    {
        await _conn.SendAsync(NoticeTests.Sample() with { PatientName = Wang.Name, RecordNo = Wang.RecordNo });
        var json = Encoding.UTF8.GetString(AppointmentNotice.ForCard(Wang, "二診", _now).ToJsonBytes());
        _store.RecordIncoming(Guid.NewGuid(), 1, "x", json, _now.AddDays(-1));
        Assert.False(_cards.Today().Contains(Wang));
    }
}
