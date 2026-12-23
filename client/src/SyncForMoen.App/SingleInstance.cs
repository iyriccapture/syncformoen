namespace SyncForMoen.App;

/// <summary>
/// 程式已經在背景跑時，再開一次只會「叫出已開的那份」。
/// 用具名事件傳話：第二份把事件設起來就結束，第一份收到就把視窗顯示到最前面。
/// </summary>
internal static class SingleInstance
{
    private const string EventName = @"Local\SyncForMoen.Show";
    private static EventWaitHandle? _event;

    /// <summary>有人想再開一次程式（第一份收到，在背景執行緒上）。</summary>
    public static event Action? ShowRequested;

    public static void Listen()
    {
        if (!OperatingSystem.IsWindows()) return;
        _event = new EventWaitHandle(false, EventResetMode.AutoReset, EventName);
        new Thread(() =>
        {
            while (_event.WaitOne()) ShowRequested?.Invoke();
        }) { IsBackground = true, Name = "single-instance" }.Start();
    }

    public static void SignalRunningCopy()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            using var e = EventWaitHandle.OpenExisting(EventName);
            e.Set();
        }
        catch (Exception x) when (x is WaitHandleCannotBeOpenedException or UnauthorizedAccessException) { }
    }
}
