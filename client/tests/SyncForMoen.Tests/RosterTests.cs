using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SyncForMoen.Core;

namespace SyncForMoen.Tests;

public class RosterTests
{
    private static readonly DateOnly Today = new(2026, 12, 19);

    private static byte[] Request(string date = "2026-12-19", int rows = 2) =>
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            v = 1, date,
            rows = Enumerable.Range(0, rows).Select(i => new { name = i == 0 ? "王小明" : $"測試{i}", no = $"123456{i}-8", birthday = "1990-01-01", doctor = "李醫師" }),
        });

    private static JsonElement ReplyOf(byte[] b) => JsonDocument.Parse(b).RootElement;

    [Fact]
    public void ParsesRowsAndDropsNamelessOnes()
    {
        var json = """{"v":1,"date":"2026-12-19","rows":[{"name":" 王小明 ","no":"1234567-8","birthday":"1990-01-01","doctor":"李醫師"},{"name":"","no":"1"},{"name":"陳美玲"}]}"""u8.ToArray();
        var (date, patients) = RosterProtocol.Parse(json, out var error)!.Value;
        Assert.Null(error);
        Assert.Equal(Today, date);
        Assert.Equal([new("王小明", "1234567-8", "1990-01-01", "李醫師"), new("陳美玲", "", "", "")], patients);
    }

    [Theory]
    [InlineData("""{"v":2,"date":"2026-12-19","rows":[{"name":"a"}]}""")]
    [InlineData("""{"v":1,"date":"2026/12/19","rows":[{"name":"a"}]}""")]
    [InlineData("""{"v":1,"date":"2026-12-19","rows":[]}""")]
    [InlineData("""{"v":1,"date":"2026-12-19","rows":["a"]}""")]
    [InlineData("""not json""")]
    [InlineData("""[]""")]
    public void RejectsMalformedLists(string json) => Assert.Null(RosterProtocol.Parse(Encoding.UTF8.GetBytes(json), out _));

    [Fact]
    public void ServerAcceptsTodaysListAndRejectsOtherDays()
    {
        var roster = new Roster(() => Today);
        var server = new RosterPipeServer("unused", roster, () => Today);
        Assert.Equal("rejected", ReplyOf(server.Handle(Request("2026-12-18"))).GetProperty("status").GetString());
        Assert.Empty(roster.Patients);
        var reply = ReplyOf(server.Handle(Request()));
        Assert.Equal("accepted", reply.GetProperty("status").GetString());
        Assert.Equal(2, reply.GetProperty("rows").GetInt32());
        Assert.DoesNotContain("王小明", reply.GetRawText());
        Assert.Equal(2, roster.Patients.Count);
    }

    [Fact]
    public void RosterExpiresAtMidnightAndOnlyFiresWhenChanged()
    {
        var today = Today;
        var roster = new Roster(() => today);
        var fired = 0;
        roster.Changed += () => fired++;
        var list = new RosterPatient[] { new("王小明", "1", "", "") };
        Assert.True(roster.Replace(Today, list));
        Assert.False(roster.Replace(Today, [.. list]));
        Assert.Equal(1, fired);
        today = Today.AddDays(1);
        Assert.Empty(roster.Patients);
    }

    [Theory]
    [InlineData("王", 1)]
    [InlineData("１２３４５６７", 1)]
    [InlineData("台北", 1)]
    [InlineData("ab", 1)]
    [InlineData("", 3)]
    [InlineData("林", 0)]
    public void SearchByNameOrRecordNo(string q, int expected)
    {
        var roster = new Roster(() => Today);
        roster.Replace(Today, [new("王小明", "1234567-8", "", ""), new("臺北人", "2", "", ""), new("Abby", "AB-1", "", "")]);
        Assert.Equal(expected, roster.Search(q).Count);
    }

    [Theory]
    [InlineData("08:00", ClinicSession.Morning)]
    [InlineData("12:59", ClinicSession.Morning)]
    [InlineData("13:00", ClinicSession.Afternoon)]
    [InlineData("17:59", ClinicSession.Afternoon)]
    [InlineData("18:00", ClinicSession.Evening)]
    [InlineData("21:30", ClinicSession.Evening)]
    public void SessionBoundaries(string time, ClinicSession expected) => Assert.Equal(expected, ClinicSessions.Of(TimeOnly.Parse(time)));

    [Fact]
    public void EntriesKeepWhenEachPatientFirstAppeared()
    {
        var now = new DateTimeOffset(new DateTime(2026, 12, 19, 9, 0, 0, DateTimeKind.Local));
        var roster = new Roster(() => Today, () => now);
        RosterPatient a = new("王小明", "1", "", "李醫師"), b = new("陳美玲", "2", "", "陳醫師");
        roster.Replace(Today, [a]);
        now = now.AddHours(6);
        roster.Replace(Today, [b, a]);
        var entries = roster.Entries;
        Assert.Equal(["王小明", "陳美玲"], entries.Select(e => e.Name));
        Assert.Equal([ClinicSession.Morning, ClinicSession.Afternoon], entries.Select(e => e.Session));
        Assert.Equal("09:00 掛號　李醫師　1", entries[0].Detail);
        // 隔天的名單重新計時。
        roster.Replace(Today.AddDays(1), [a]);
        Assert.Empty(roster.Entries);
    }

    [Fact]
    public void ScheduledTimeDecidesSessionAndOrder()
    {
        var now = new DateTimeOffset(new DateTime(2026, 12, 19, 9, 0, 0, DateTimeKind.Local));
        var roster = new Roster(() => Today, () => now);
        roster.Replace(Today, [new("晚", "3", "", "李醫師", "18:30", 30), new("午", "2", "", "李醫師", "13:30", 30), new("早", "1", "", "陳醫師", "", null)]);
        var e = roster.Entries;
        Assert.Equal(["早", "午", "晚"], e.Select(x => x.Name));
        Assert.Equal([ClinicSession.Morning, ClinicSession.Afternoon, ClinicSession.Evening], e.Select(x => x.Session));
        Assert.Equal("13:30（30 分）　李醫師　2", e[1].Detail);
    }

    [Fact]
    public void ParsesScheduledTimeAndMinutes()
    {
        var json = """{"v":1,"date":"2026-12-19","rows":[{"name":"a","time":"13:30","minutes":30},{"name":"b","time":"9點","minutes":"30"},{"name":"c"}]}"""u8.ToArray();
        var (_, p) = RosterProtocol.Parse(json, out _)!.Value;
        Assert.Equal(("13:30", (int?)30), (p[0].Time, p[0].Minutes));
        Assert.Equal(("", (int?)null), (p[1].Time, p[1].Minutes));
        Assert.Null(p[2].ScheduledAt);
    }

    [Fact]
    public async Task HostForwardsThroughThePipeToTheRunningApp()
    {
        var pipe = "SyncForMoen-Test-" + Guid.NewGuid().ToString("N")[..8];
        var roster = new Roster();
        var today = DateOnly.FromDateTime(DateTime.Now);
        await using var server = new RosterPipeServer(pipe, roster);
        server.Start();

        var reply = await RunHost(Request(today.ToString("yyyy-MM-dd"), 3), pipe);
        Assert.Equal("accepted", reply.GetProperty("status").GetString());
        Assert.Equal(3, roster.Patients.Count);
        // 第二份也收得到（伺服器會繼續等下一條連線）。
        Assert.Equal("accepted", (await RunHost(Request(today.ToString("yyyy-MM-dd"), 1), pipe)).GetProperty("status").GetString());
        Assert.Single(roster.Patients);
    }

    [Fact]
    public async Task HostSaysNotRunningWhenTheAppIsClosed()
    {
        var started = DateTime.UtcNow;
        var reply = await RunHost(Request(), "SyncForMoen-Test-none-" + Guid.NewGuid().ToString("N")[..8]);
        Assert.Equal("notRunning", reply.GetProperty("status").GetString());
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task HostRejectsAnOversizedFrame()
    {
        var stdin = new MemoryStream([0xFF, 0xFF, 0xFF, 0x7F]);
        var stdout = new MemoryStream();
        await RosterPipe.RunHostAsync(stdin, stdout, "unused", TimeSpan.FromMilliseconds(300), TimeSpan.FromSeconds(1));
        stdout.Position = 0;
        var body = await RosterProtocol.ReadFrameAsync(stdout, 4096, TestContext.Current.CancellationToken);
        Assert.Equal("rejected", ReplyOf(body!).GetProperty("status").GetString());
    }

    private static async Task<JsonElement> RunHost(byte[] request, string pipe)
    {
        var stdin = new MemoryStream();
        await RosterProtocol.WriteFrameAsync(stdin, request, CancellationToken.None);
        stdin.Position = 0;
        var stdout = new MemoryStream();
        await RosterPipe.RunHostAsync(stdin, stdout, pipe, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5));
        stdout.Position = 0;
        return ReplyOf((await RosterProtocol.ReadFrameAsync(stdout, 4096, CancellationToken.None))!);
    }
}

/// <summary>擴充功能的靜態檢查：權限、不上網不存檔、只讀白名單屬性、ID 和程式一致。</summary>
public class ExtensionTests
{
    private static readonly string Dir = FindExtensionDir();

    private static string FindExtensionDir()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            var candidate = Path.Combine(d.FullName, "extension", "syncformoen-roster");
            if (Directory.Exists(candidate)) return candidate;
        }
        throw new DirectoryNotFoundException("extension/syncformoen-roster");
    }

    private static string Read(string name) => File.ReadAllText(Path.Combine(Dir, name));

    [Fact]
    public void IdFromManifestKeyMatchesTheApp()
    {
        using var manifest = JsonDocument.Parse(Read("manifest.json"));
        var key = Convert.FromBase64String(manifest.RootElement.GetProperty("key").GetString()!);
        var id = new string(SHA256.HashData(key)[..16].SelectMany(b => new[] { (char)('a' + (b >> 4)), (char)('a' + (b & 15)) }).ToArray());
        Assert.Equal(id, Read("EXTENSION_ID.txt").Trim());
        Assert.Equal(RosterProtocol.ExtensionId, id);
    }

    [Fact]
    public void ManifestAsksOnlyForNativeMessagingAndStaysOnTheClinicNetwork()
    {
        using var manifest = JsonDocument.Parse(Read("manifest.json"));
        var root = manifest.RootElement;
        Assert.Equal(2, root.GetProperty("manifest_version").GetInt32());
        Assert.Equal(["nativeMessaging"], root.GetProperty("permissions").EnumerateArray().Select(e => e.GetString()));
        // 每間診所的樂晴 IP 不同，所以比對所有 http(s) 網頁，但內容腳本和背景頁都只接受內網位址。
        Assert.Equal(["http://*/*", "https://*/*"], root.GetProperty("content_scripts")[0].GetProperty("matches").EnumerateArray().Select(e => e.GetString()));
        Assert.Contains("if (!SyncForMoenRoster.isPrivateHost(location.hostname)) return;", Read("content.js"));
        Assert.Contains("if (!SyncForMoenRoster.isPrivateHost(host)) return;", Read("background.js"));
        Assert.False(root.TryGetProperty("host_permissions", out _));
        Assert.False(root.TryGetProperty("update_url", out _));
    }

    [Fact]
    public void ScriptsNeverGoOnlineOrStoreAnything()
    {
        foreach (var f in Directory.GetFiles(Dir, "*.js"))
        {
            var js = File.ReadAllText(f);
            foreach (var banned in new[] { "fetch(", "XMLHttpRequest", "WebSocket", "chrome.storage", "localStorage", "sessionStorage", "indexedDB", "innerHTML", "dataset", "?.", "??" })
                Assert.False(js.Contains(banned, StringComparison.Ordinal), $"{Path.GetFileName(f)} contains {banned}");
        }
        Assert.DoesNotContain("sendNativeMessage", Read("content.js"));
        Assert.Contains($"var HOST = '{RosterProtocol.HostName}';", Read("background.js"));
    }

    [Fact]
    public void ContentScriptReadsOnlyWhitelistedAttributes()
    {
        var allowed = new[] { "data-cusname", "data-cusno", "data-cusbirthday", "data-doctor", "data-ddate", "data-name" };
        var found = Regex.Matches(Read("content.js"), @"data-[a-z]+").Select(m => m.Value).Distinct();
        Assert.All(found, a => Assert.Contains(a, allowed));
        // data-name 只用來找看診時間那一格。
        Assert.Equal(["td[data-name=\"sch_time\"]"], Regex.Matches(Read("content.js"), @"td\[data-name=[^\]]+\]").Select(m => m.Value).Distinct());
    }
}

public class SharedRosterTests
{
    private static readonly DateOnly Today = new(2026, 12, 21);
    private static readonly DateTimeOffset T = new(2026, 12, 21, 9, 0, 0, TimeSpan.FromHours(8));

    [Fact]
    public void RoundTripsThroughJson()
    {
        var share = new SharedRoster(Today, "櫃檯電腦", T, [
            new(new RosterPatient("王小明", "1234567-8", "1990-01-01", "李醫師", "13:30", 30), T),
            new(new RosterPatient("陳美玲", "", "", ""), T.AddMinutes(5)),
        ]);
        var back = SharedRoster.FromJsonBytes(share.ToJsonBytes());
        Assert.NotNull(back);
        Assert.True(share.SameAs(back!));
        Assert.Equal(T.AddMinutes(5), back!.Patients[1].FirstSeen);
        Assert.Equal("櫃檯電腦", back.SenderName);
    }

    [Fact]
    public void RejectsGarbage()
    {
        Assert.Null(SharedRoster.FromJsonBytes("""{"v":1,"date":"2026-12-21","rows":[]}"""u8.ToArray()));
        Assert.Null(SharedRoster.FromJsonBytes("nope"u8.ToArray()));
    }

    [Fact]
    public void MergesOtherComputersWithoutDuplicatesAndOnlySharesOwnList()
    {
        var roster = new Roster(() => Today, () => T);
        int local = 0, any = 0;
        roster.LocalChanged += () => local++;
        roster.Changed += () => any++;
        roster.Replace(Today, [new("王小明", "1", "", "", "09:30")]);
        roster.SetRemote("pcB", new SharedRoster(Today, "診間B", T, [
            new(new RosterPatient("王小明", "1", "", ""), T),            // 同病編：不重複
            new(new RosterPatient("林大華", "2", "", "", "08:30"), T),
        ]));
        roster.SetRemote("pcC", new SharedRoster(Today.AddDays(-1), "昨天", T, [new(new RosterPatient("舊名單", "9", "", ""), T)]));
        Assert.Equal(["林大華", "王小明"], roster.Entries.Select(e => e.Name));
        Assert.Equal(2, roster.Search("").Count);
        Assert.Equal(1, local);
        Assert.Equal(3, any);
        // 分享出去的只有自己讀到的
        Assert.Equal(["王小明"], roster.LocalShare("櫃檯")!.Patients.Select(p => p.Patient.Name));
        // 同一份再收到一次不觸發
        roster.SetRemote("pcB", new SharedRoster(Today, "診間B", T.AddMinutes(1), [
            new(new RosterPatient("王小明", "1", "", ""), T), new(new RosterPatient("林大華", "2", "", "", "08:30"), T)]));
        Assert.Equal(3, any);
    }

    [Fact]
    public void NoShareWithoutTodaysList()
    {
        var roster = new Roster(() => Today, () => T);
        Assert.Null(roster.LocalShare("x"));
    }
}
