using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using SyncForMoen.Core;

namespace SyncForMoen.App;

public partial class App : Application
{
    private IClassicDesktopStyleApplicationLifetime _desktop = null!;
    private FileLog _log = null!;
    private LocalStore? _store;
    private RelayConnection? _connection;
    private readonly Roster _roster = new();
    private RosterPipeServer? _rosterServer;
    private MainWindow? _main;
    private TrayIcon? _tray;
    private bool _exiting;

    public static string DataDir => DeviceConfig.DefaultDirectory;
    public static string ConfigPath => Path.Combine(DataDir, "config.json");

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            _desktop = desktop;
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            _log = new FileLog(Path.Combine(DataDir, "logs"));
            _log.Write("app start " + typeof(App).Assembly.GetName().Version);

            DeviceConfig? config = null;
            try { config = DeviceConfig.Load(ConfigPath); }
            catch (Exception e) { _log.Write("config unreadable: " + e.GetType().Name); }

            if (config is null)
            {
                var setup = new SetupWindow();
                setup.Completed += (cfg, latestSeq, popup) =>
                {
                    StartMain(cfg, latestSeq, popup);
                    setup.Close();
                };
                setup.Closed += (_, _) => { if (_main is null) desktop.Shutdown(); };
                desktop.MainWindow = setup;
                setup.Show();
            }
            else
            {
                StartMain(config, null, null);
            }
        }
        base.OnFrameworkInitializationCompleted();
    }

    private void StartMain(DeviceConfig config, long? joinedAtSeq, bool? popup)
    {
        Directory.CreateDirectory(DataDir);
        LocalStore store = new(Path.Combine(DataDir, "local.db"));
        _store = store;
        if (joinedAtSeq is { } seq) _store.AdvanceSeq(seq);
        if (popup is { } p) _store.PopupEnabled = p;
        _log.Write("popup " + (_store.PopupEnabled ? "on" : "off"));
        _store.PruneHistory(DateTimeOffset.UtcNow);

        _connection = new RelayConnection(config, _store, _log.Write);
        _main = new MainWindow(config, _store, _connection, _roster);
        _main.PopupChanged += on => _log.Write("popup " + (on ? "on" : "off"));
        _main.Closing += (_, e) =>
        {
            // 按右上角 X 只是收到右下角，程式繼續在背景收通知。
            if (_exiting) return;
            e.Cancel = true;
            _main.Hide();
        };
        _desktop.MainWindow = _main;

        _connection.StateChanged += s => Dispatcher.UIThread.Post(() => { _main.ShowState(s); UpdateTray(s); });
        _connection.Published += (_, _) => Dispatcher.UIThread.Post(_main.RefreshHistory);
        _connection.Problem += msg => Dispatcher.UIThread.Post(() => _main.ShowProblem(msg));
        _connection.NoticeReceived += n => Dispatcher.UIThread.Post(() =>
        {
            // 通知已經記進「收到」紀錄；只有開了「這台要跳通知」的電腦才跳視窗、發聲音。
            if (store.PopupEnabled) NotificationWindow.Present(n.Notice);
            _main.RefreshHistory();
        });

        _roster.Changed += () => Dispatcher.UIThread.Post(_main.RefreshRoster);
        // 名單即時同步：這台讀到新名單就分享出去；其他電腦分享的併進來
        _roster.LocalChanged += () =>
        {
            if (_roster.LocalShare(config.DeviceName) is { } share) _ = _connection.ShareRosterAsync(share);
        };
        _connection.RosterReceived += (from, share) => _roster.SetRemote(from, share);
        RosterHostSetup.Ensure(_log.Write);
        _rosterServer = new RosterPipeServer(RosterPipe.PipeName(DataDir), _roster);
        _rosterServer.Start();

        SetupTray();
        if (OperatingSystem.IsWindows()) StartupRegistration.EnsureRegistered();
        _main.Show();
        _connection.Start();
    }

    private void SetupTray()
    {
        var menu = new NativeMenu();
        var open = new NativeMenuItem("開啟連動軟體");
        open.Click += (_, _) => ShowMain();
        var exit = new NativeMenuItem("結束（不再收通知）");
        exit.Click += async (_, _) => await ExitAsync();
        menu.Items.Add(open);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(exit);

        _tray = new TrayIcon { Menu = menu, ToolTipText = "連動軟體：連線中", Icon = TrayImage(false) };
        _tray.Clicked += (_, _) => ShowMain();
        TrayIcon.SetIcons(this, [_tray]);
    }

    private void UpdateTray(ConnectionState s)
    {
        if (_tray is null) return;
        _tray.Icon = TrayImage(s == ConnectionState.Connected);
        _tray.ToolTipText = "連動軟體：" + MainWindow.StateText(s);
    }

    private static WindowIcon TrayImage(bool on) =>
        new(new Bitmap(AssetLoader.Open(new Uri($"avares://SyncForMoen/Assets/{(on ? "tray-on" : "tray-off")}.png"))));

    private void ShowMain()
    {
        if (_main is null) return;
        _main.Show();
        if (_main.WindowState == WindowState.Minimized) _main.WindowState = WindowState.Normal;
        _main.Activate();
    }

    private async Task ExitAsync()
    {
        _exiting = true;
        _log.Write("app exit");
        if (_rosterServer is not null) await _rosterServer.DisposeAsync();
        if (_connection is not null) await _connection.DisposeAsync();
        _store?.Dispose();
        _tray?.Dispose();
        _desktop.Shutdown();
    }
}
