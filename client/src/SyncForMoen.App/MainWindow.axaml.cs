using System.Globalization;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using SyncForMoen.Core;

namespace SyncForMoen.App;

public partial class MainWindow : Window
{
    private readonly DeviceConfig _config;
    private readonly LocalStore _store;
    private readonly RelayConnection _connection;
    private readonly Roster _roster;
    private readonly CardNotices _cards;
    private ConnectionState _state = ConnectionState.Connecting;

    /// <summary>有人在主畫面切換「這台要跳通知」。</summary>
    public event Action<bool>? PopupChanged;
    /// <summary>有人在主畫面換「這台是 櫃檯／診間」。</summary>
    public event Action<DeviceRole>? RoleChanged;
    /// <summary>按「診間精簡版」。</summary>
    public event Action? CompactRequested;
    /// <summary>快捷鍵改過了（精簡版也要跟著換）。</summary>
    public event Action? PicksChanged;
    /// <summary>在名單上按了「寫卡」（精簡版的名單也要標「已通知」）。</summary>
    public event Action? CardSent;

    // 設計工具用
    public MainWindow() : this(null!, null!, null!, null!, null!) { }

    public MainWindow(DeviceConfig config, LocalStore store, RelayConnection connection, Roster roster, CardNotices cards)
    {
        InitializeComponent();
        _config = config;
        _store = store;
        _connection = connection;
        _roster = roster;
        _cards = cards;
        if (config is null) return;

        PatientName.ItemFilter = (query, item) => item is RosterPatient p &&
            (Roster.Fold(p.Name).Contains(Roster.Fold(query), StringComparison.Ordinal) ||
             Roster.Fold(p.RecordNo).Contains(Roster.Fold(query), StringComparison.Ordinal));
        PatientName.SelectionChanged += (_, _) =>
        {
            // 從名單挑人時順便帶入病編。
            if (PatientName.SelectedItem is RosterPatient p && p.RecordNo.Length > 0) RecordNo.Text = p.RecordNo;
        };
        RefreshRoster();

        PopupToggle.IsChecked = store.PopupEnabled;
        ShowDeviceLabel();
        PopupToggle.IsCheckedChanged += (_, _) =>
        {
            var on = PopupToggle.IsChecked == true;
            if (on == _store.PopupEnabled) return;
            _store.PopupEnabled = on;
            ShowDeviceLabel();
            PopupChanged?.Invoke(on);
        };
        NextDate.SelectedDate = DateTime.Today.AddDays(7);
        ModeDate.IsCheckedChanged += (_, _) => { if (ModeDate.IsChecked == true) SetWhen(WhenMode.Date); };
        ModeCustom.IsCheckedChanged += (_, _) => { if (ModeCustom.IsChecked == true) SetWhen(WhenMode.Custom); };
        AfterAmount.ValueChanged += (_, _) => ShowAfterDate();
        AfterAmountTo.ValueChanged += (_, _) => ShowAfterDate();
        AfterUnitBox.SelectionChanged += (_, _) =>
        {
            AfterAmount.Maximum = AfterAmountTo.Maximum = AfterInterval.MaxAmount(SelectedUnit);
            ShowAfterDate();
        };
        Duration.ValueChanged += (_, _) => MarkPicks();
        Note.TextChanged += (_, _) => MarkPicks();
        ShowAfterDate();
        BuildPicks();
        EditPicks.Click += (_, _) => EditQuickPicks();
        MenuPicks.Click += (_, _) => { SettingsButton.Flyout?.Hide(); EditQuickPicks(); };
        CopyExtPath.Click += OnCopyExtensionPath;
        CompactMode.Click += (_, _) => CompactRequested?.Invoke();
        FormToggle.Click += (_, _) => ShowForm(!FormBody.IsVisible);
        RoleFront.Click += (_, _) => PickRole(DeviceRole.Front);
        RoleRoom.Click += (_, _) => PickRole(DeviceRole.Room);
        ApplyRole(store.Role);
        ToolTip.SetTip(CopyExtPath, "複製這台電腦的 Cent 擴充功能資料夾：\n" + ExtensionPathText +
            "\n在 Cent 的擴充功能頁按「載入未封裝項目」，貼上這個路徑。");

        // 時間線：日期＋診次。名單和紀錄都跟著它。
        TimelineDate.SelectedDate = DateTime.Today;
        TimelineDate.SelectedDateChanged += (_, _) => RefreshTimeline();
        PrevDay.Click += (_, _) => ShiftTimelineDay(-1);
        NextDay.Click += (_, _) => ShiftTimelineDay(1);
        Today.Click += (_, _) => { SelectSession(ClinicSessions.Of(DateTimeOffset.Now)); TimelineDate.SelectedDate = DateTime.Today; };
        SessionAll.Click += (_, _) => SelectSession(null);
        SessionMorning.Click += (_, _) => SelectSession(ClinicSession.Morning);
        SessionAfternoon.Click += (_, _) => SelectSession(ClinicSession.Afternoon);
        SessionEvening.Click += (_, _) => SelectSession(ClinicSession.Evening);
        _session = ClinicSessions.Of(DateTimeOffset.Now);
        ShowSessionButtons();

        DoctorFilter.SelectionChanged += (_, _) => ShowRosterList();
        RosterSearch.TextChanged += (_, _) => ShowRosterList();
        RosterList.SelectionChanged += (_, _) =>
        {
            // 點名單上的人，直接帶入姓名和病編。
            if (RosterList.SelectedItem is not RosterRow { Entry.Patient: var p }) return;
            PatientName.Text = p.Name;
            RecordNo.Text = p.RecordNo;
            FormMessage.Text = "";
        };
        Send.Click += OnSend;
        AddPc.Click += async (_, _) =>
        {
            SettingsButton.Flyout?.Hide();
            await new PairingWindow(config).ShowDialog(this);
        };
        ShowState(ConnectionState.Connecting);
        RefreshTimeline();
    }

    private ClinicSession? _session;

    private async void EditQuickPicks()
    {
        if (!await new QuickPicksWindow(_store).ShowDialog<bool>(this)) return;
        BuildPicks();
        PicksChanged?.Invoke();
    }

    private void PickRole(DeviceRole role)
    {
        var changed = role != _store.Role;
        ApplyRole(role);
        if (changed) RoleChanged?.Invoke(role);
    }

    /// <summary>
    /// 依角色排畫面。櫃檯：「收到」放左邊、放大，送通知的表單預設收起。
    /// 診間：表單打開，「送出」在前、「收到」放後面。兩種都能送也能收。
    /// </summary>
    public void ApplyRole(DeviceRole role)
    {
        RoleFront.IsChecked = role == DeviceRole.Front;
        RoleRoom.IsChecked = role == DeviceRole.Room;
        var front = role == DeviceRole.Front;
        HistoryGrid.ColumnDefinitions = new ColumnDefinitions(front ? "2*,16,*" : "*,16,*");
        Grid.SetColumn(ReceivedCard, front ? 0 : 2);
        Grid.SetColumn(SentCard, front ? 2 : 0);
        ShowForm(!front);
    }

    /// <summary>櫃檯模式切到時、或有人在表單上要送的時候，可以手動打開／收起表單。</summary>
    private void ShowForm(bool open)
    {
        FormBody.IsVisible = open;
        FormToggle.Classes.Set("accent", !open);
        FormToggle.Content = open ? "收起表單" : "＋ 送通知";
    }

    /// <summary>主畫面的「這台要跳通知」跟著角色換（App 換角色時呼叫）。</summary>
    public void SetPopupChecked(bool on) => PopupToggle.IsChecked = on;

    private void ShowDeviceLabel() =>
        DeviceLabel.Text = _config.DeviceName + (_store.PopupEnabled ? "" : "（不跳通知）");

    private DateOnly TimelineDay => DateOnly.FromDateTime(TimelineDate.SelectedDate ?? DateTime.Today);

    private bool InSession(DateTimeOffset at) => _session is not { } s || ClinicSessions.Of(at) == s;

    private void SelectSession(ClinicSession? s)
    {
        _session = s;
        ShowSessionButtons();
        RefreshTimeline();
    }

    private void ShowSessionButtons()
    {
        SessionAll.IsChecked = _session is null;
        SessionMorning.IsChecked = _session == ClinicSession.Morning;
        SessionAfternoon.IsChecked = _session == ClinicSession.Afternoon;
        SessionEvening.IsChecked = _session == ClinicSession.Evening;
    }

    private void RefreshTimeline()
    {
        RefreshHistory();
        RefreshRoster();
    }

    public static string StateText(ConnectionState s) => s switch
    {
        ConnectionState.Connected => "已連線",
        ConnectionState.Connecting => "連線中…",
        _ => "離線，網路恢復後會自動重連",
    };

    public void ShowState(ConnectionState s)
    {
        _state = s;
        StateDot.Fill = Palette.Dot(s);
        var pending = _store.OutboxCount;
        StateLabel.Text = StateText(s) + (pending > 0 ? $"（{pending} 則等待送出）" : "");
    }

    public void ShowProblem(string message)
    {
        FormMessage.Text = message;
        FormMessage.Foreground = Palette.Bad;
    }

    private AfterUnit SelectedUnit => AfterUnitBox.SelectedIndex == 1 ? AfterUnit.Month : AfterUnit.Week;

    private AfterInterval CurrentAfter => new((int)(AfterAmount.Value ?? 1), SelectedUnit,
        AfterAmountTo.Value is { } to && (int)to > (int)(AfterAmount.Value ?? 1) ? (int)to : null);

    private int? CurrentDuration => Duration.Value is { } d && d >= 1 ? (int)d : null;

    /// <summary>下次預約怎麼填：指定日期、按了某個快捷鍵、或自己填幾週後。</summary>
    private enum WhenMode { Date, Pick, Custom }
    private WhenMode _when = WhenMode.Date;

    /// <summary>快捷鍵在別的地方（精簡版）改過了，重排一次。</summary>
    public void RefreshPicks() => BuildPicks();

    /// <summary>依這台電腦存的設定，排出「幾週後」和「時長」的快捷按鈕。</summary>
    private void BuildPicks()
    {
        AfterPicksBar.Children.Clear();
        foreach (var a in QuickPicks.ParseAfter(_store.AfterPicks).Items)
        {
            var b = new Button { Content = a.ShortText, Tag = a, Classes = { "pick" } };
            b.Click += (_, _) => UseAfter(a);
            AfterPicksBar.Children.Add(b);
        }
        DurationPicksBar.Children.Clear();
        foreach (var m in QuickPicks.ParseDurations(_store.DurationPicks).Items)
        {
            var b = new Button { Content = QuickPicks.DurationButton(m), Tag = m, Classes = { "pick" } };
            b.Click += (_, _) => Duration.Value = m;
            DurationPicksBar.Children.Add(b);
        }
        var clear = new Button { Content = "不指定", Classes = { "pick" } };
        clear.Click += (_, _) => Duration.Value = null;
        DurationPicksBar.Children.Add(clear);
        NotePicksBar.Children.Clear();
        foreach (var phrase in QuickPicks.ParseNotes(_store.NotePicks).Items)
        {
            var b = new Button { Content = phrase, Tag = phrase, Classes = { "pick" } };
            b.Click += (_, _) => Note.Text = QuickPicks.ToggleNote(Note.Text, phrase);
            NotePicksBar.Children.Add(b);
        }
        NotePicksBar.IsVisible = NotePicksBar.Children.Count > 0;
        MarkPicks();
    }

    private void UseAfter(AfterInterval a)
    {
        SetWhen(WhenMode.Pick);
        AfterUnitBox.SelectedIndex = a.Unit == AfterUnit.Month ? 1 : 0;
        AfterAmount.Maximum = AfterAmountTo.Maximum = AfterInterval.MaxAmount(a.Unit);
        AfterAmount.Value = a.Amount;
        AfterAmountTo.Value = a.IsRange ? a.Last : null;
        ShowAfterDate();
    }

    /// <summary>目前選的值剛好是某個快捷鍵時，把那顆按鈕標起來。</summary>
    private void MarkPicks()
    {
        var after = _when == WhenMode.Pick ? CurrentAfter : null;
        foreach (var b in AfterPicksBar.Children.OfType<Button>())
            b.Classes.Set("on", after is not null && b.Tag is AfterInterval a && a.Amount == after.Amount && a.Last == after.Last && a.Unit == after.Unit);
        foreach (var b in NotePicksBar.Children.OfType<Button>())
            b.Classes.Set("on", b.Tag is string phrase && QuickPicks.HasNote(Note.Text, phrase));
        var d = CurrentDuration;
        foreach (var b in DurationPicksBar.Children.OfType<Button>())
            b.Classes.Set("on", b.Tag is int m ? m == d : d is null);
    }

    /// <summary>這個 Windows 帳號的擴充功能資料夾，例如 C:\Users\CASH09\AppData\Local\SyncForMoen\cent-extension\。</summary>
    private static string ExtensionPathText => RosterHostSetup.ExtensionDir.TrimEnd('\\', '/') + Path.DirectorySeparatorChar;

    private async void OnCopyExtensionPath(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (Clipboard is not { } clipboard) throw new InvalidOperationException("找不到剪貼簿");
            await clipboard.SetTextAsync(ExtensionPathText);
            FormMessage.Foreground = Palette.Ok;
            FormMessage.Text = "已複製擴充功能路徑：" + ExtensionPathText;
            CopyExtPath.Content = "已複製 ✓";
            await Task.Delay(2000);
            CopyExtPath.Content = "複製擴充功能路徑";
        }
        catch (Exception ex)
        {
            ShowProblem("複製失敗：" + ex.Message + "。路徑是 " + ExtensionPathText);
        }
    }

    private void SetWhen(WhenMode mode)
    {
        _when = mode;
        ModeDate.IsChecked = mode == WhenMode.Date;
        ModeCustom.IsChecked = mode == WhenMode.Custom;
        NextDate.IsVisible = mode == WhenMode.Date;
        AfterPanel.IsVisible = mode != WhenMode.Date;
        CustomPanel.IsVisible = mode == WhenMode.Custom; // 按快捷鍵時只要看到算出來的日期就好
        ShowAfterDate();
    }

    private void ShowAfterDate()
    {
        var a = CurrentAfter;
        var today = DateOnly.FromDateTime(DateTime.Today);
        var zh = new CultureInfo("zh-TW");
        AfterDate.Text = a.From(today).ToString("yyyy/M/d（ddd）", zh) +
            (a.IsRange ? " ～ " + a.LastDate(today).ToString("yyyy/M/d（ddd）", zh) : "");
        MarkPicks();
    }

    private void ShiftTimelineDay(int days) =>
        TimelineDate.SelectedDate = (TimelineDate.SelectedDate ?? DateTime.Today).AddDays(days);

    private async void OnSend(object? sender, RoutedEventArgs e)
    {
        DateOnly date;
        AfterInterval? after = null;
        DateOnly? dateTo = null;
        if (_when == WhenMode.Date)
        {
            if (NextDate.SelectedDate is not { } picked)
            {
                ShowProblem("請選下次預約日期");
                return;
            }
            date = DateOnly.FromDateTime(picked);
        }
        else
        {
            after = CurrentAfter;
            date = after.From(DateOnly.FromDateTime(DateTime.Today));
            dateTo = after.IsRange ? after.LastDate(DateOnly.FromDateTime(DateTime.Today)) : null;
        }
        var notice = new AppointmentNotice
        {
            PatientName = PatientName.Text?.Trim() ?? "",
            RecordNo = Blank(RecordNo.Text),
            NextDate = date,
            NextDateTo = dateTo,
            After = after,
            DurationMinutes = CurrentDuration,
            Note = Blank(Note.Text),
            SenderName = _config.DeviceName,
            CreatedAt = DateTimeOffset.Now,
        };
        if (notice.Validate() is { } error)
        {
            ShowProblem(error);
            return;
        }

        Send.IsEnabled = false;
        try
        {
            await _connection.SendAsync(notice);
            PatientName.Text = RecordNo.Text = Note.Text = "";
            NextDate.SelectedDate = DateTime.Today.AddDays(7);
            Duration.Value = null;
            RosterList.SelectedItem = null;
            if (TimelineDay != DateOnly.FromDateTime(DateTime.Today)) TimelineDate.SelectedDate = DateTime.Today;
            FormMessage.Foreground = Palette.Ok;
            FormMessage.Text = _state == ConnectionState.Connected
                ? $"已送出 {notice.PatientName} 的通知"
                : $"已存下 {notice.PatientName} 的通知，連線恢復後自動送出";
            PatientName.Focus();
        }
        catch (Exception ex)
        {
            ShowProblem("送出失敗：" + ex.Message);
        }
        finally
        {
            Send.IsEnabled = true;
            RefreshHistory();
        }
    }

    /// <summary>名單上的「寫卡」：直接送出，櫃檯會跳「可以寫卡了」。</summary>
    private async void OnCard(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not RosterRow row) return;
        try
        {
            if (!await _cards.SendAsync(row.Entry.Patient)) return;
            FormMessage.Foreground = Palette.Ok;
            FormMessage.Text = row.SentText(_state);
            RefreshHistory();
            CardSent?.Invoke();
        }
        catch (Exception ex)
        {
            ShowProblem("寫卡通知送出失敗：" + ex.Message);
        }
    }

    public void RefreshHistory()
    {
        ShowState(_state);
        RosterRow.Refresh(RosterList, _cards.Today());
        var day = TimelineDay;
        var entries = _store.HistoryOn(day).Where(x => InSession(x.At)).ToList();
        var sent = entries.Where(x => x.Outgoing).Select(HistoryRow.From).OfType<HistoryRow>().ToList();
        var received = entries.Where(x => !x.Outgoing).Select(HistoryRow.From).OfType<HistoryRow>().ToList();
        Sent.ItemsSource = sent;
        Received.ItemsSource = received;
        SentHeader.Text = $"送出 {sent.Count}";
        ReceivedHeader.Text = $"收到 {received.Count}";
        SentEmpty.IsVisible = sent.Count == 0;
        ReceivedEmpty.IsVisible = received.Count == 0;
        NextDay.IsEnabled = Today.IsVisible = day < DateOnly.FromDateTime(DateTime.Today); // 已經是今天就不用「今天」按鈕
    }

    private IReadOnlyList<RosterEntry> _rosterEntries = [];
    private const string AllDoctors = "全部醫師";

    public void RefreshRoster()
    {
        PatientName.ItemsSource = _roster.Patients;
        _rosterEntries = _roster.Entries;
        RosterUpdated.Text = _rosterEntries.Count > 0 ? $"{_roster.UpdatedAt:HH:mm} 更新" : "";

        // 醫師選單：保留目前選的醫師。
        var current = DoctorFilter.SelectedItem as string;
        var doctors = new List<string> { AllDoctors };
        doctors.AddRange(_rosterEntries.Select(e => e.Patient.Doctor).Where(d => d.Length > 0).Distinct().Order(StringComparer.Ordinal));
        if (!doctors.SequenceEqual(DoctorFilter.Items.OfType<string>()))
        {
            DoctorFilter.ItemsSource = doctors;
            DoctorFilter.SelectedItem = current is not null && doctors.Contains(current) ? current : AllDoctors;
        }
        ShowRosterList();
    }

    private void ShowRosterList()
    {
        var isToday = TimelineDay == DateOnly.FromDateTime(DateTime.Today);
        var doctor = DoctorFilter.SelectedItem as string;
        var q = Roster.Fold(RosterSearch.Text);
        var shown = !isToday ? [] : _rosterEntries
            .Where(e => _session is not { } s || e.Session == s)
            .Where(e => doctor is null or AllDoctors || e.Patient.Doctor == doctor)
            .Where(e => q.Length == 0 || Roster.Fold(e.Patient.Name).Contains(q, StringComparison.Ordinal) || Roster.Fold(e.Patient.RecordNo).Contains(q, StringComparison.Ordinal))
            .ToList();
        RosterList.ItemsSource = RosterRow.From(shown, _cards.Today());
        RosterHeader.Text = $"{(_session is { } s ? s.Text() : "今天")}名單 {shown.Count}";
        RosterEmpty.Text = !isToday ? "掛號名單只有今天的，按「今天」回來"
            : _rosterEntries.Count == 0 ? "還沒收到今天的掛號名單。請在有開掛號系統的電腦打開名單頁。"
            : shown.Count == 0 ? "這個診次或醫師沒有人" : "";
        RosterEmpty.IsVisible = RosterEmpty.Text.Length > 0;
    }

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}

public sealed record HistoryRow(string Time, string Name, string When, string Detail, string Status, IBrush StatusBrush)
{
    public bool HasDetail => Detail.Length > 0;

    public static HistoryRow? From(HistoryEntry e)
    {
        if (e.Notice is not { } n) return null;
        var detail = string.Join("・", new[] { e.Outgoing ? null : "來自 " + n.SenderName, n.DurationText, n.ExtraNote,
            n.RecordNo is null ? null : "病編 " + n.RecordNo }.Where(x => x is not null));
        var (status, brush) = !e.Outgoing ? ("", Brushes.Transparent)
            : e.Confirmed ? ("已送出", Palette.Ok) : ("等待送出", Palette.Wait);
        return new HistoryRow(e.At.ToLocalTime().ToString("HH:mm"), n.PatientName, n.WhenText("M/d（ddd）"), detail, status, brush);
    }
}
