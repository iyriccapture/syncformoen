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
    public void PopupIsOnUntilTurnedOff()
    {
        // 從 1.0.0 更新上來的電腦沒有這個設定，要和舊版一樣照常跳通知。
        using var s = new LocalStore(DbPath);
        Assert.True(s.PopupEnabled);
    }

    [Fact]
    public void PopupSettingSurvivesRestart()
    {
        using (var s = new LocalStore(DbPath)) s.PopupEnabled = false;
        using (var reopened = new LocalStore(DbPath))
        {
            Assert.False(reopened.PopupEnabled);
            reopened.PopupEnabled = true;
        }
        using var again = new LocalStore(DbPath);
        Assert.True(again.PopupEnabled);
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
    public void HistoryOlderThanAYearIsPrunedButUnsentIsKept()
    {
        using var s = new LocalStore(DbPath);
        var old = DateTimeOffset.UtcNow.AddDays(-366);
        s.RecordIncoming(Guid.NewGuid(), 1, "dev", "{}", old);
        var unsent = new OutboxItem(Guid.NewGuid(), "appt", "c", "{}", old);
        s.Enqueue(unsent);
        s.PruneHistory(DateTimeOffset.UtcNow);
        var left = Assert.Single(s.RecentHistory(old.AddMinutes(-1)));
        Assert.Equal(unsent.Id, left.Id);
    }

    [Fact]
    public void HistoryFromLastMonthIsKept()
    {
        using var s = new LocalStore(DbPath);
        s.RecordIncoming(Guid.NewGuid(), 1, "dev", "{}", DateTimeOffset.UtcNow.AddDays(-40));
        s.PruneHistory(DateTimeOffset.UtcNow);
        Assert.Single(s.RecentHistory(DateTimeOffset.UtcNow.AddDays(-41)));
    }

    [Fact]
    public void HistoryOnReturnsOnlyThatLocalDay()
    {
        using var s = new LocalStore(DbPath);
        var day = new DateOnly(2026, 12, 10);
        DateTimeOffset At(DateOnly d, int h) => new(d.ToDateTime(new TimeOnly(h, 0), DateTimeKind.Local));
        s.RecordIncoming(Guid.NewGuid(), 1, "dev", "{}", At(day, 0));
        s.RecordIncoming(Guid.NewGuid(), 2, "dev", "{}", At(day, 23));
        s.RecordIncoming(Guid.NewGuid(), 3, "dev", "{}", At(day.AddDays(1), 0));
        s.RecordIncoming(Guid.NewGuid(), 4, "dev", "{}", At(day.AddDays(-1), 23));
        var item = Item() with { CreatedAt = At(day, 12) };
        s.Enqueue(item);
        var got = s.HistoryOn(day);
        Assert.Equal(3, got.Count);
        Assert.Equal(1, got.Count(x => x.Outgoing));
        Assert.Equal(new long?[] { 2, null, 1 }, got.Select(x => x.Seq));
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
        PatientName = "王小明", RecordNo = "1234567-8", NextDate = new DateOnly(2026, 12, 30), DurationMinutes = 30,
        Note = "洗牙", SenderName = "櫃檯A", CreatedAt = new DateTimeOffset(2026, 12, 19, 3, 0, 0, TimeSpan.Zero),
    };

    [Fact]
    public void JsonRoundTrip() => Assert.Equal(Sample(), AppointmentNotice.FromJsonBytes(Sample().ToJsonBytes()));

    [Fact]
    public void ValidSampleHasNoError() => Assert.Null(Sample().Validate());

    [Fact]
    public void ValidationMessages()
    {
        Assert.Equal("請填病人姓名", (Sample() with { PatientName = " " }).Validate());
        Assert.Equal("時長要在 1 分鐘到 8 小時之間", (Sample() with { DurationMinutes = 0 }).Validate());
        Assert.Equal("月數要在 1 到 36 之間", (Sample() with { After = new(37, AfterUnit.Month) }).Validate());
        Assert.Equal("週數要在 1 到 104 之間", (Sample() with { After = new(0, AfterUnit.Week) }).Validate());
        Assert.Null((Sample() with { After = new(104, AfterUnit.Week), DurationMinutes = null }).Validate());
    }

    [Fact]
    public void RelativeAppointmentRoundTripsAndShowsBoth()
    {
        var after = new AfterInterval(3, AfterUnit.Month);
        var n = Sample() with { After = after, NextDate = after.From(new DateOnly(2026, 12, 19)) };
        Assert.Equal(n, AppointmentNotice.FromJsonBytes(n.ToJsonBytes()));
        Assert.Contains("\"unit\":\"month\"", System.Text.Encoding.UTF8.GetString(n.ToJsonBytes()));
        Assert.Equal("3 個月後・2027/3/19（週五）", n.WhenText());
        Assert.Equal("2026/12/30（週三）", Sample().WhenText());
    }

    [Theory]
    [InlineData(1, AfterUnit.Week, "2026-12-26")]
    [InlineData(2, AfterUnit.Week, "2027-01-02")]
    [InlineData(1, AfterUnit.Month, "2027-01-19")]
    [InlineData(6, AfterUnit.Month, "2027-06-19")]
    public void AfterIntervalCountsFromToday(int amount, AfterUnit unit, string expected) =>
        Assert.Equal(DateOnly.Parse(expected), new AfterInterval(amount, unit).From(new DateOnly(2026, 12, 19)));

    [Fact]
    public void MonthEndClampsToShorterMonth() =>
        Assert.Equal(new DateOnly(2027, 2, 28), new AfterInterval(1, AfterUnit.Month).From(new DateOnly(2027, 1, 31)));

    [Theory]
    [InlineData(15, "15 分鐘")]
    [InlineData(60, "1 小時")]
    [InlineData(90, "1 小時 30 分")]
    [InlineData(180, "3 小時")]
    public void DurationText(int minutes, string expected) => Assert.Equal(expected, AppointmentNotice.FormatDuration(minutes));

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

public class RangeAndQuickPickTests
{
    [Fact]
    public void RangeShowsBothEndsAndRoundTrips()
    {
        var sent = new DateOnly(2026, 12, 21);
        var after = new AfterInterval(4, AfterUnit.Week, 6);
        var n = NoticeTests.Sample() with { After = after, NextDate = after.From(sent), NextDateTo = after.LastDate(sent) };
        Assert.Null(n.Validate());
        Assert.Equal(n, AppointmentNotice.FromJsonBytes(n.ToJsonBytes()));
        Assert.Equal("4-6 週後・2027/1/18（週一）～2027/2/1（週一）", n.WhenText());
        Assert.Equal("4-6週", after.ShortText);
    }

    [Fact]
    public void SingleValueIsNotARange()
    {
        var a = new AfterInterval(3, AfterUnit.Month, 3);
        Assert.False(a.IsRange);
        Assert.Equal("3 個月後", a.ToString());
        Assert.DoesNotContain("amountTo", System.Text.Encoding.UTF8.GetString((NoticeTests.Sample() with { After = new(3, AfterUnit.Month) }).ToJsonBytes()));
    }

    [Fact]
    public void RangeEndMustBeWithinLimit() =>
        Assert.Equal("週數要在 1 到 104 之間", (NoticeTests.Sample() with { After = new(100, AfterUnit.Week, 105) }).Validate());

    [Fact]
    public void ParsesAfterPicksInManyWritings()
    {
        var (items, error) = QuickPicks.ParseAfter("1-4週， 4～6 周、3個月,6月後");
        Assert.Null(error);
        Assert.Equal([new(1, AfterUnit.Week, 4), new(4, AfterUnit.Week, 6), new(3, AfterUnit.Month), new(6, AfterUnit.Month)], items);
        Assert.Equal("1-4週, 4-6週, 3個月, 6個月", QuickPicks.FormatAfter(items));
        Assert.Equal(4, QuickPicks.ParseAfter(QuickPicks.DefaultAfter).Items.Count);
    }

    [Theory]
    [InlineData("四週", "看不懂「四週」，請寫成 1-4週 或 3個月")]
    [InlineData("6-4週", "「6-4週」後面的數字要比前面大")]
    [InlineData("40個月", "「40個月」的月數要在 1 到 36 之間")]
    public void RejectsBadAfterPicks(string text, string error) => Assert.Equal(error, QuickPicks.ParseAfter(text).Error);

    [Fact]
    public void ParsesDurationPicks()
    {
        var (items, error) = QuickPicks.ParseDurations("15, 30分, 1小時, 90 分鐘, 30");
        Assert.Null(error);
        Assert.Equal([15, 30, 60, 90], items);
        Assert.Equal("看不懂「半小時」，請寫分鐘數，例如 15, 30, 60", QuickPicks.ParseDurations("半小時").Error);
        Assert.Equal("「500」要在 1 分鐘到 8 小時之間", QuickPicks.ParseDurations("500").Error);
        Assert.Equal(["15分", "1小時", "1時30分"], new[] { 15, 60, 90 }.Select(QuickPicks.DurationButton));
    }

    [Fact]
    public void StoreKeepsPicksPerComputer()
    {
        var path = Path.Combine(Path.GetTempPath(), $"picks-{Guid.NewGuid():N}.db");
        using (var s = new LocalStore(path))
        {
            Assert.Equal(QuickPicks.DefaultAfter, s.AfterPicks);
            Assert.Equal(QuickPicks.DefaultDurations, s.DurationPicks);
            Assert.False(s.CompactMode);
            s.CompactMode = true;
            s.AfterPicks = "2-3週";
            s.DurationPicks = "20, 40";
        }
        using var again = new LocalStore(path);
        Assert.Equal("2-3週", again.AfterPicks);
        Assert.Equal("20, 40", again.DurationPicks);
        Assert.True(again.CompactMode);
    }
}

public class NotePickTests
{
    [Fact]
    public void ParsesAndTogglesNotePhrases()
    {
        var (items, error) = QuickPicks.ParseNotes("洗牙， 拆線、看報告,洗牙");
        Assert.Null(error);
        Assert.Equal(["洗牙", "拆線", "看報告"], items);
        Assert.Equal("「這是一個超過二十個字的非常非常非常長的快捷詞」太長，每個最多 20 字", QuickPicks.ParseNotes("這是一個超過二十個字的非常非常非常長的快捷詞").Error);
        Assert.Equal("洗牙", QuickPicks.ToggleNote("", "洗牙"));
        Assert.Equal("洗牙、拆線", QuickPicks.ToggleNote("洗牙", "拆線"));
        Assert.Equal("拆線", QuickPicks.ToggleNote("洗牙、拆線", "洗牙"));
        Assert.True(QuickPicks.HasNote("洗牙、拆線", "拆線"));
        Assert.False(QuickPicks.HasNote("洗牙拆線", "拆線"));
    }

    [Fact]
    public void StoreKeepsNotePicks()
    {
        var path = Path.Combine(Path.GetTempPath(), $"notes-{Guid.NewGuid():N}.db");
        using (var s = new LocalStore(path))
        {
            Assert.Equal(QuickPicks.DefaultNotes, s.NotePicks);
            s.NotePicks = "洗牙, 拆線";
        }
        using var again = new LocalStore(path);
        Assert.Equal("洗牙, 拆線", again.NotePicks);
    }
}

public class RoleTests
{
    [Fact]
    public void RoleFollowsPopupUntilChosen()
    {
        var path = Path.Combine(Path.GetTempPath(), $"role-{Guid.NewGuid():N}.db");
        using (var s = new LocalStore(path))
        {
            Assert.Equal(DeviceRole.Front, s.Role); // 舊版預設會跳通知 → 櫃檯
            s.PopupEnabled = false;
            Assert.Equal(DeviceRole.Room, s.Role);
            s.Role = DeviceRole.Front;
        }
        using var again = new LocalStore(path);
        Assert.Equal(DeviceRole.Front, again.Role);
    }
}
