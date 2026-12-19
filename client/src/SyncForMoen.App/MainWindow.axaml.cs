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

        DeviceLabel.Text = "這台電腦：" + config.DeviceName;
        NextDate.SelectedDate = DateTime.Today.AddDays(7);
        ModeDate.IsCheckedChanged += (_, _) => ShowWhenMode();
        AfterAmount.ValueChanged += (_, _) => ShowAfterDate();
        AfterUnitBox.SelectionChanged += (_, _) => { AfterAmount.Maximum = AfterInterval.MaxAmount(SelectedUnit); ShowAfterDate(); };
        ShowAfterDate();

        HistoryDate.SelectedDate = DateTime.Today;
        HistoryDate.SelectedDateChanged += (_, _) => RefreshHistory();
        PrevDay.Click += (_, _) => ShiftHistoryDay(-1);
        NextDay.Click += (_, _) => ShiftHistoryDay(1);
        Today.Click += (_, _) => HistoryDate.SelectedDate = DateTime.Today;
        Send.Click += OnSend;
        AddPc.Click += async (_, _) => await new PairingWindow(config).ShowDialog(this);
        ShowState(ConnectionState.Connecting);
        RefreshHistory();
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

    private void ShiftHistoryDay(int days) =>
        HistoryDate.SelectedDate = (HistoryDate.SelectedDate ?? DateTime.Today).AddDays(days);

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
            HistoryDate.SelectedDate = DateTime.Today;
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
        var day = DateOnly.FromDateTime(HistoryDate.SelectedDate ?? DateTime.Today);
        var entries = _store.HistoryOn(day);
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

    public void RefreshRoster()
    {
        var patients = _roster.Patients;
        PatientName.ItemsSource = patients;
        RosterLabel.Text = patients.Count > 0
            ? $"今天名單 {patients.Count} 位（{_roster.UpdatedAt:HH:mm} 更新）"
            : "還沒收到今天的掛號名單";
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
