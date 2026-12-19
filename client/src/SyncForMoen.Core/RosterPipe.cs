using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;

namespace SyncForMoen.Core;

/// <summary>
/// 名單的兩段本機傳輸：Cent 以 Native Messaging 叫起 SyncForMoen.exe（主機模式，<see cref="RunHostAsync"/>），
/// 主機把名單經具名管道交給執行中的連動軟體（<see cref="RosterPipeServer"/>）。管道只限同一個 Windows 帳號。
/// 這兩段不寫記錄，名單用完即丟。
/// </summary>
public static class RosterPipe
{
    public static string PipeName(string dataDir) =>
        "SyncForMoen-Roster-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(dataDir).ToUpperInvariant())))[..16];

    /// <summary>主機模式：讀瀏覽器給的一份名單，轉給主程式，把回覆交回瀏覽器。</summary>
    public static async Task<int> RunHostAsync(Stream stdin, Stream stdout, string pipeName, TimeSpan connectTimeout, TimeSpan replyTimeout)
    {
        byte[] reply;
        try
        {
            using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var request = await RosterProtocol.ReadFrameAsync(stdin, RosterProtocol.MaxRequestBytes, readCts.Token);
            if (request is null) return 0;
            reply = await ForwardAsync(request, pipeName, connectTimeout, replyTimeout);
        }
        catch (Exception e) when (e is InvalidDataException or EndOfStreamException or OperationCanceledException or IOException)
        {
            reply = RosterProtocol.Reply("rejected", 0, "名單格式不正確");
        }
        await RosterProtocol.WriteFrameAsync(stdout, reply, CancellationToken.None);
        return 0;
    }

    private static async Task<byte[]> ForwardAsync(byte[] request, string pipeName, TimeSpan connectTimeout, TimeSpan replyTimeout)
    {
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            using var connectCts = new CancellationTokenSource(connectTimeout);
            await pipe.ConnectAsync(connectCts.Token);
        }
        catch (Exception e) when (e is OperationCanceledException or TimeoutException or IOException or UnauthorizedAccessException)
        {
            return RosterProtocol.Reply("notRunning", 0, "連動軟體沒有開啟");
        }
        try
        {
            using var cts = new CancellationTokenSource(replyTimeout);
            await RosterProtocol.WriteFrameAsync(pipe, request, cts.Token);
            return await RosterProtocol.ReadFrameAsync(pipe, 4096, cts.Token) ?? RosterProtocol.Reply("notRunning", 0, "連動軟體沒有回覆");
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or InvalidDataException)
        {
            return RosterProtocol.Reply("notRunning", 0, "連動軟體沒有回覆");
        }
    }
}

/// <summary>主程式這端：一直等主機連進來，收下名單交給 <see cref="Roster"/>。</summary>
public sealed class RosterPipeServer : IAsyncDisposable
{
    private readonly string _pipeName;
    private readonly Roster _roster;
    private readonly Func<DateOnly> _today;
    private readonly CancellationTokenSource _stop = new();
    private Task? _loop;

    public RosterPipeServer(string pipeName, Roster roster, Func<DateOnly>? today = null)
    {
        _pipeName = pipeName;
        _roster = roster;
        _today = today ?? (() => DateOnly.FromDateTime(DateTime.Now));
    }

    public void Start() => _loop = Task.Run(() => LoopAsync(_stop.Token));

    private async Task LoopAsync(CancellationToken ct)
    {
        var first = true;
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream pipe;
            try
            {
                var options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None);
                pipe = new NamedPipeServerStream(_pipeName, PipeDirection.InOut, 4, PipeTransmissionMode.Byte, options);
                first = false;
            }
            catch (IOException)
            {
                // 名稱被佔用（例如前一份程式還沒完全結束），稍後再試。
                try { await Task.Delay(TimeSpan.FromSeconds(5), ct); } catch (OperationCanceledException) { return; }
                continue;
            }
            try
            {
                await pipe.WaitForConnectionAsync(ct);
                _ = HandleAsync(pipe);
            }
            catch (OperationCanceledException) { await pipe.DisposeAsync(); return; }
            catch (IOException) { await pipe.DisposeAsync(); }
        }
    }

    private async Task HandleAsync(NamedPipeServerStream pipe)
    {
        await using var _ = pipe;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var request = await RosterProtocol.ReadFrameAsync(pipe, RosterProtocol.MaxRequestBytes, cts.Token);
            if (request is null) return;
            await RosterProtocol.WriteFrameAsync(pipe, Handle(request), cts.Token);
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or InvalidDataException) { }
    }

    /// <summary>處理一份名單，回覆給主機。</summary>
    public byte[] Handle(byte[] request)
    {
        var parsed = RosterProtocol.Parse(request, out var error);
        Array.Clear(request);
        if (parsed is not { } p) return RosterProtocol.Reply("rejected", 0, error ?? "名單格式不正確");
        if (p.Date != _today()) return RosterProtocol.Reply("rejected", 0, "名單日期不是今天，請檢查電腦日期");
        _roster.Replace(p.Date, p.Patients);
        return RosterProtocol.Reply("accepted", p.Patients.Count, $"已收到 {p.Patients.Count} 位");
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        if (_loop is not null) await _loop;
        _stop.Dispose();
    }
}
