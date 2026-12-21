using System.Globalization;
using Avalonia.Controls;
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
    private ConnectionState _state = ConnectionState.Connecting;

    /// <summary>有人在主畫面切換「這台要跳通知」。</summary>
    public event Action<bool>? PopupChanged;

    // 設計工具用
    public MainWindow() : this(null!, null!, null!, null!) { }

    public MainWindow(DeviceConfig config, LocalStore store, RelayConnection connection, Roster roster)
    {
        InitializeComponent();
        _config = config;
        _store = store;
        _connection = connection;
        _roster = roster;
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
        ModeDate.IsCheckedChanged += (_, _) => ShowWhenMode();
        AfterAmount.ValueChanged += (_, _) => ShowAfterDate();
        AfterUnitBox.SelectionChanged += (_, _) => { AfterAmount.Maximum = AfterInterval.MaxAmount(SelectedUnit); ShowAfterDate(); };
        ShowAfterDate();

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
            if (RosterList.SelectedItem is not RosterEntry r) return;
            PatientName.Text = r.Patient.Name;
            RecordNo.Text = r.Patient.RecordNo;
            FormMessage.Text = "";
        };
        Send.Click += OnSend;
        AddPc.Click += async (_, _) => await new PairingWindow(config).ShowDialog(this);
        ShowState(ConnectionState.Connecting);
        RefreshTimeline();
    }

    private ClinicSession? _session;

    private void ShowDeviceLabel() =>
        DeviceLabel.Text = "這台電腦：" + _config.DeviceName + (_store.PopupEnabled ? "" : "（不跳通知，收到的記在下方「收到」）");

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
        StateDot.Fill = new SolidColorBrush(Color.Parse(s == ConnectionState.Connected ? "#16A34A" : s == ConnectionState.Connecting ? "#F59E0B" : "#94A3B8"));
        var pending = _store.OutboxCount;
        StateLabel.Text = StateText(s) + (pending > 0 ? $"（{pending} 則等待送出）" : "");
    }

    public void ShowProblem(string message)
    {
        FormMessage.Text = message;
        FormMessage.Foreground = Brushes.Firebrick;
    }

    private AfterUnit SelectedUnit => AfterUnitBox.SelectedIndex == 1 ? AfterUnit.Month : AfterUnit.Week;

    private AfterInterval CurrentAfter => new((int)(AfterAmount.Value ?? 1), SelectedUnit);

    private void ShowWhenMode()
    {
        var byDate = ModeDate.IsChecked == true;
        NextDate.IsVisible = byDate;
        AfterPanel.IsVisible = !byDate;
        ShowAfterDate();
    }

    private void ShowAfterDate() =>
        AfterDate.Text = "（" + CurrentAfter.From(DateOnly.FromDateTime(DateTime.Today)).ToString("yyyy/M/d ddd", new CultureInfo("zh-TW")) + "）";

    private void ShiftTimelineDay(int days) =>
        TimelineDate.SelectedDate = (TimelineDate.SelectedDate ?? DateTime.Today).AddDays(days);

    private async void OnSend(object? sender, RoutedEventArgs e)
    {
        DateOnly date;
        AfterInterval? after = null;
        if (ModeDate.IsChecked == true)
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
        }
        var notice = new AppointmentNotice
        {
            PatientName = PatientName.Text?.Trim() ?? "",
            RecordNo = Blank(RecordNo.Text),
            NextDate = date,
            After = after,
            DurationMinutes = (Duration.SelectedItem as ComboBoxItem)?.Tag is string m ? int.Parse(m, CultureInfo.InvariantCulture) : null,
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
            Duration.SelectedIndex = 0;
            RosterList.SelectedItem = null;
            if (TimelineDay != DateOnly.FromDateTime(DateTime.Today)) TimelineDate.SelectedDate = DateTime.Today;
            FormMessage.Foreground = Brushes.SeaGreen;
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

    public void RefreshHistory()
    {
        ShowState(_state);
        var day = TimelineDay;
        var entries = _store.HistoryOn(day).Where(x => InSession(x.At)).ToList();
        var sent = entries.Where(x => x.Outgoing).Select(HistoryRow.From).OfType<HistoryRow>().ToList();
        var received = entries.Where(x => !x.Outgoing).Select(HistoryRow.From).OfType<HistoryRow>().ToList();
        Sent.ItemsSource = sent;
        Received.ItemsSource = received;
        SentHeader.Text = $"送出（{sent.Count}）";
        ReceivedHeader.Text = $"收到（{received.Count}）";
        SentEmpty.IsVisible = sent.Count == 0;
        ReceivedEmpty.IsVisible = received.Count == 0;
        NextDay.IsEnabled = day < DateOnly.FromDateTime(DateTime.Today);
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
        RosterList.ItemsSource = shown;
        RosterHeader.Text = $"{(_session is { } s ? s.Text() : "今天")}名單（{shown.Count}）";
        RosterEmpty.Text = !isToday ? "掛號名單只有今天的，按「今天」回來"
            : _rosterEntries.Count == 0 ? "還沒收到今天的掛號名單。請在有開掛號系統的電腦打開名單頁。"
            : shown.Count == 0 ? "這個診次或醫師沒有人" : "";
        RosterEmpty.IsVisible = RosterEmpty.Text.Length > 0;
    }

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}

public sealed record HistoryRow(string Title, string Detail, string Status, IBrush StatusBrush)
{
    public static HistoryRow? From(HistoryEntry e)
    {
        if (e.Notice is not { } n) return null;
        var title = $"{n.PatientName}　下次 {n.WhenText("M/d（ddd）")}";
        var detail = string.Join("　", new[] { n.DurationText, n.Note, n.RecordNo is null ? null : "病編 " + n.RecordNo,
            (e.Outgoing ? "" : $"來自 {n.SenderName} ") + e.At.ToLocalTime().ToString("HH:mm") }.Where(x => x is not null));
        var (status, brush) = e.Outgoing
            ? e.Confirmed ? ("已送出", Brushes.SeaGreen) : ("等待送出", Brushes.DarkOrange)
            : ("", Brushes.SteelBlue);
        return new HistoryRow(title, detail, status, brush);
    }
}
