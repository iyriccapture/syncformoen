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
    private CompactWindow? _compact;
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
            SingleInstance.ShowRequested += () => Dispatcher.UIThread.Post(ShowFront);
            _log = new FileLog(Path.Combine(DataDir, "logs"));
            _log.Write("app start " + typeof(App).Assembly.GetName().Version);

            DeviceConfig? config = null;
            try { config = DeviceConfig.Load(ConfigPath); }
            catch (Exception e) { _log.Write("config unreadable: " + e.GetType().Name); }

            if (config is null)
            {
                var setup = new SetupWindow();
                setup.Completed += (cfg, latestSeq, role) =>
                {
                    StartMain(cfg, latestSeq, role);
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

    private void StartMain(DeviceConfig config, long? joinedAtSeq, DeviceRole? role)
    {
        Directory.CreateDirectory(DataDir);
        LocalStore store = new(Path.Combine(DataDir, "local.db"));
        _store = store;
        if (joinedAtSeq is { } seq) _store.AdvanceSeq(seq);
        if (role is { } r)
        {
            // 剛設定好：櫃檯跳通知、用完整畫面；診間不跳、用精簡版。
            _store.Role = r;
            _store.PopupEnabled = r == DeviceRole.Front;
        }
        _log.Write("role " + _store.Role);
        _log.Write("popup " + (_store.PopupEnabled ? "on" : "off"));
        _store.PruneHistory(DateTimeOffset.UtcNow);

        _connection = new RelayConnection(config, _store, _log.Write);
        var cards = new CardNotices(config, store, _connection);
        _main = new MainWindow(config, _store, _connection, _roster, cards);
        _main.PopupChanged += on => _log.Write("popup " + (on ? "on" : "off"));
        _main.Closing += (_, e) =>
        {
            // 按右上角 X 只是收到右下角，程式繼續在背景收通知。
            if (_exiting) return;
            e.Cancel = true;
            _main.Hide();
        };
        _desktop.MainWindow = _main;

        // 診間精簡版：右上角的小視窗，和主畫面共用連線、名單、快捷鍵。
        var compact = new CompactWindow(config, _store, _connection, _roster, cards);
        _compact = compact;
        compact.FullRequested += () => SwitchMode(false);
        compact.Sent += _main.RefreshHistory;
        _main.CardSent += compact.RefreshCards;
        _main.CompactRequested += () => SwitchMode(true);
        _main.PicksChanged += compact.BuildPicks;
        _main.RoleChanged += r =>
        {
            // 換角色只改畫面重點和要不要跳通知；完整版／精簡版只用「縮小／放大」按鈕切換。
            store.Role = r;
            _log.Write("role " + r);
            _main.SetPopupChecked(r == DeviceRole.Front);
        };
        compact.EditPicksRequested += async () =>
        {
            // 精簡版永遠在最上層，設定視窗也要在最上層才看得到。
            if (!await new QuickPicksWindow(store) { Topmost = true }.ShowDialog<bool>(compact)) return;
            _main.RefreshPicks();
            compact.BuildPicks();
        };

        _connection.StateChanged += s => Dispatcher.UIThread.Post(() => { _main.ShowState(s); compact.ShowState(s); UpdateTray(s); });
        _connection.Published += (_, _) => Dispatcher.UIThread.Post(_main.RefreshHistory);
        _connection.Problem += msg => Dispatcher.UIThread.Post(() => { _main.ShowProblem(msg); compact.ShowProblem(msg); });
        _connection.NoticeReceived += n => Dispatcher.UIThread.Post(() =>
        {
            // 通知已經記進「收到」紀錄；只有開了「這台要跳通知」的電腦才跳視窗、發聲音。
            if (store.PopupEnabled) NotificationWindow.Present(n.Notice);
            _main.RefreshHistory();
            compact.RefreshCards();
        });

        _roster.Changed += () => Dispatcher.UIThread.Post(() => { _main.RefreshRoster(); compact.RefreshRoster(); });
        // 名單即時同步：這台讀到新名單就分享出去；其他電腦分享的併進來
        _roster.LocalChanged += () =>
        {
            if (_roster.LocalShare(config.DeviceName) is { } share) _ = _connection.ShareRosterAsync(share);
        };
        _connection.RosterReceived += (from, share) => _roster.SetRemote(from, share);
        RosterHostSetup.Ensure(_log.Write);
        _rosterServer = new RosterPipeServer(RosterPipe.PipeName(DataDir), _roster);
        _rosterServer.Start();

        // 上次用精簡版就打開精簡版（直接是表單，不是一條）。
        if (_store.CompactMode) compact.SetOpen(true);
        SetupTray();
        if (OperatingSystem.IsWindows()) StartupRegistration.EnsureRegistered();
        ShowMain();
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

    /// <summary>再開一次程式時：還在設定就叫出設定視窗，否則叫出目前用的畫面。</summary>
    private void ShowFront()
    {
        _log.Write("second launch: show window");
        if (_main is null)
        {
            if (_desktop.MainWindow is { } w) { w.Show(); w.Activate(); }
            return;
        }
        ShowMain();
    }

    /// <summary>叫出這台電腦目前用的畫面：精簡版或完整主畫面。</summary>
    private void ShowMain()
    {
        if (_main is null || _store is null) return;
        if (_store.CompactMode && _compact is not null)
        {
            _compact.Show();
            _compact.Activate();
            return;
        }
        _main.Show();
        if (_main.WindowState == WindowState.Minimized) _main.WindowState = WindowState.Normal;
        _main.Activate();
    }

    private void SwitchMode(bool compact)
    {
        if (_store is null || _main is null || _compact is null) return;
        _store.CompactMode = compact;
        _log.Write("mode " + (compact ? "compact" : "full"));
        if (compact)
        {
            _main.Hide();
            _compact.SetOpen(true);
        }
        else _compact.Hide();
        ShowMain();
    }

    private async Task ExitAsync()
    {
        _exiting = true;
        _log.Write("app exit");
        if (_rosterServer is not null) await _rosterServer.DisposeAsync();
        if (_connection is not null) await _connection.DisposeAsync();
        _compact?.CloseForExit();
        _store?.Dispose();
        _tray?.Dispose();
        _desktop.Shutdown();
    }
}
