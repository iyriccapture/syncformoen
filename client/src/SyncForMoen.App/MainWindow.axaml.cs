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
    private ConnectionState _state = ConnectionState.Connecting;

    // 設計工具用
    public MainWindow() : this(null!, null!, null!) { }

    public MainWindow(DeviceConfig config, LocalStore store, RelayConnection connection)
    {
        InitializeComponent();
        _config = config;
        _store = store;
        _connection = connection;
        if (config is null) return;

        DeviceLabel.Text = "這台電腦：" + config.DeviceName;
        NextDate.SelectedDate = DateTime.Today.AddDays(7);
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

    private async void OnSend(object? sender, RoutedEventArgs e)
    {
        if (NextDate.SelectedDate is not { } date)
        {
            ShowProblem("請選下次預約日期");
            return;
        }
        var notice = new AppointmentNotice
        {
            PatientName = PatientName.Text?.Trim() ?? "",
            RecordNo = Blank(RecordNo.Text),
            NextDate = DateOnly.FromDateTime(date),
            NextTime = AppointmentNotice.NormalizeTime(NextTime.Text),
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
            PatientName.Text = RecordNo.Text = NextTime.Text = Note.Text = "";
            NextDate.SelectedDate = DateTime.Today.AddDays(7);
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
        History.ItemsSource = _store.RecentHistory(DateTimeOffset.Now - LocalStore.HistoryRetention)
            .Select(HistoryRow.From).OfType<HistoryRow>().ToList();
    }

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}

public sealed record HistoryRow(string Title, string Detail, string Status, IBrush StatusBrush)
{
    public static HistoryRow? From(HistoryEntry e)
    {
        if (e.Notice is not { } n) return null;
        var when = n.NextDate.ToString("M/d（ddd）", new CultureInfo("zh-TW")) + (n.NextTime is null ? "" : " " + n.NextTime);
        var title = $"{n.PatientName}　下次 {when}";
        var detail = string.Join("　", new[] { n.Note, n.RecordNo is null ? null : "病編 " + n.RecordNo,
            (e.Outgoing ? "由這台送出 " : $"來自 {n.SenderName} ") + e.At.ToLocalTime().ToString("M/d HH:mm") }.Where(x => x is not null));
        var (status, brush) = e.Outgoing
            ? e.Confirmed ? ("已送出", Brushes.SeaGreen) : ("等待送出", Brushes.DarkOrange)
            : ("收到", Brushes.SteelBlue);
        return new HistoryRow(title, detail, status, brush);
    }
}
