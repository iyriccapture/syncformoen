using System.Text;
using SyncForMoen.Core;

namespace SyncForMoen.Tests;

public sealed class StoreTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("sfm-").FullName;
    private string DbPath => Path.Combine(_dir, "local.db");

    public void Dispose() => Directory.Delete(_dir, true);

    private static OutboxItem Item(string payload = "{}") =>
        new(Guid.NewGuid(), "appt", "cipher", payload, DateTimeOffset.UtcNow);

    [Fact]
    public void OutboxSurvivesRestart()
    {
        var item = Item();
        using (var s = new LocalStore(DbPath)) s.Enqueue(item);
        using var reopened = new LocalStore(DbPath);
        Assert.Equal(item.Id, Assert.Single(reopened.PendingOutbox()).Id);
    }

    [Fact]
    public void PublishedItemsLeaveTheOutbox()
    {
        using var s = new LocalStore(DbPath);
        var item = Item();
        s.Enqueue(item);
        s.MarkPublished(item.Id, 7);
        Assert.Empty(s.PendingOutbox());
        var h = Assert.Single(s.RecentHistory(DateTimeOffset.UtcNow.AddMinutes(-1)));
        Assert.True(h.Outgoing);
        Assert.Equal(7, h.Seq);
        Assert.True(h.Confirmed);
    }

    [Fact]
    public void IncomingIsRecordedOnceAndAdvancesSeq()
    {
        using var s = new LocalStore(DbPath);
        var id = Guid.NewGuid();
        Assert.True(s.RecordIncoming(id, 1, "dev", "{}", DateTimeOffset.UtcNow));
        Assert.False(s.RecordIncoming(id, 1, "dev", "{}", DateTimeOffset.UtcNow));
        Assert.Equal(1, s.LastSeq);
    }

    [Fact]
    public void SeqNeverGoesBackwards()
    {
        using var s = new LocalStore(DbPath);
        s.AdvanceSeq(5);
        s.AdvanceSeq(3);
        Assert.Equal(5, s.LastSeq);
    }

    [Fact]
    public void LastSeqSurvivesRestart()
    {
        using (var s = new LocalStore(DbPath)) s.AdvanceSeq(9);
        using var reopened = new LocalStore(DbPath);
        Assert.Equal(9, reopened.LastSeq);
    }

    [Fact]
    public void HistoryOlderThanSevenDaysIsPrunedButUnsentIsKept()
    {
        using var s = new LocalStore(DbPath);
        var old = DateTimeOffset.UtcNow.AddDays(-8);
        s.RecordIncoming(Guid.NewGuid(), 1, "dev", "{}", old);
        var unsent = new OutboxItem(Guid.NewGuid(), "appt", "c", "{}", old);
        s.Enqueue(unsent);
        s.PruneHistory(DateTimeOffset.UtcNow);
        var left = Assert.Single(s.RecentHistory(old.AddMinutes(-1)));
        Assert.Equal(unsent.Id, left.Id);
    }

    [Fact]
    public void HistoryEntryParsesNotice()
    {
        using var s = new LocalStore(DbPath);
        var n = NoticeTests.Sample();
        s.RecordIncoming(Guid.NewGuid(), 1, "dev", Encoding.UTF8.GetString(n.ToJsonBytes()), DateTimeOffset.UtcNow);
        Assert.Equal(n, Assert.Single(s.RecentHistory(DateTimeOffset.UtcNow.AddMinutes(-1))).Notice);
    }
}

public class NoticeTests
{
    public static AppointmentNotice Sample() => new()
    {
        PatientName = "王小明", RecordNo = "1234567-8", NextDate = new DateOnly(2026, 12, 30), NextTime = "14:30",
        Note = "洗牙", SenderName = "櫃檯A", CreatedAt = new DateTimeOffset(2026, 12, 19, 3, 0, 0, TimeSpan.Zero),
    };

    [Fact]
    public void JsonRoundTrip() => Assert.Equal(Sample(), AppointmentNotice.FromJsonBytes(Sample().ToJsonBytes()));

    [Fact]
    public void ValidSampleHasNoError() => Assert.Null(Sample().Validate());

    [Theory]
    [InlineData("", null, null, "請填病人姓名")]
    [InlineData("王", "25:00", null, "時間格式要像 14:30")]
    [InlineData("王", "9:30", null, "時間格式要像 14:30")]
    public void ValidationMessages(string name, string? time, string? note, string expected) =>
        Assert.Equal(expected, (Sample() with { PatientName = name, NextTime = time, Note = note }).Validate());

    [Theory]
    [InlineData("14:30", "14:30")]
    [InlineData("1430", "14:30")]
    [InlineData("930", "09:30")]
    [InlineData("9:05", "09:05")]
    [InlineData("14.30", "14:30")]
    [InlineData("１４：３０", "14:30")]
    [InlineData("  ", null)]
    [InlineData("下午", "下午")]
    public void NormalizeTime(string input, string? expected) => Assert.Equal(expected, AppointmentNotice.NormalizeTime(input));

    [Fact]
    public void LongNoteIsRejected() =>
        Assert.NotNull((Sample() with { Note = new string('字', 501) }).Validate());
}

public sealed class ConfigTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("sfm-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public void SaveAndLoad()
    {
        var path = Path.Combine(_dir, "config.json");
        var c = new DeviceConfig
        {
            RelayUrl = "https://syncformoen.example.com", ClinicId = "c", DeviceId = "d", DeviceName = "櫃檯A",
            Token = "t", ClinicKey = ClinicCrypto.NewClinicKey(),
        };
        c.Save(path);
        var loaded = DeviceConfig.Load(path)!;
        Assert.Equal(c.Credential, loaded.Credential);
        Assert.Equal(c.ClinicKey, loaded.ClinicKey);
        Assert.Equal("櫃檯A", loaded.DeviceName);
        Assert.Null(DeviceConfig.Load(Path.Combine(_dir, "missing.json")));
    }

    [Theory]
    [InlineData("syncformoen.example.com", "https://syncformoen.example.com")]
    [InlineData("https://syncformoen.example.com/", "https://syncformoen.example.com")]
    [InlineData("http://127.0.0.1:8787", "http://127.0.0.1:8787")]
    public void NormalizeUrl(string input, string expected) => Assert.Equal(expected, RelayApi.NormalizeUrl(input));
}
