using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using SyncForMoen.Core;

namespace SyncForMoen.App;

/// <summary>
/// 診間用的精簡版：釘在螢幕右上角、永遠在最上層。平常縮成一條，點一下打開，
/// 只有「病人、下次預約、時長、內容、送出」；按「完整版」換回主畫面。
/// </summary>
public partial class CompactWindow : Window
{
    private readonly DeviceConfig _config = null!;
    private readonly LocalStore _store = null!;
    private readonly RelayConnection _connection = null!;
    private readonly Roster _roster = null!;
    private readonly CardNotices _cards = null!;
    private ConnectionState _state = ConnectionState.Connecting;
    private AfterInterval? _after;
    /// <summary>右上角釘住的位置（右邊界 x、上邊界 y，實際像素）。拖過之後改記拖到的地方，縮放時右上角不動。</summary>
    private PixelPoint? _anchor;

    /// <summary>按「完整版」。</summary>
    public event Action? FullRequested;
    /// <summary>按「⚙ 快捷鍵」。</summary>
    public event Action? EditPicksRequested;
    /// <summary>送出一則通知後（讓主畫面更新紀錄）。</summary>
    public event Action? Sent;

    // 設計工具用
    public CompactWindow() => InitializeComponent();

    public CompactWindow(DeviceConfig config, LocalStore store, RelayConnection connection, Roster roster, CardNotices cards) : this()
    {
        _config = config;
        _store = store;
        _connection = connection;
        _roster = roster;
        _cards = cards;

        PatientName.ItemFilter = (query, item) => item is RosterPatient p &&
            (Roster.Fold(p.Name).Contains(Roster.Fold(query), StringComparison.Ordinal) ||
             Roster.Fold(p.RecordNo).Contains(Roster.Fold(query), StringComparison.Ordinal));
        SessionFilter.SelectedIndex = (int)ClinicSessions.Of(DateTimeOffset.Now) + 1;
        SessionFilter.SelectionChanged += (_, _) => ShowRosterList();
        RosterSearch.TextChanged += (_, _) => ShowRosterList();
        RosterList.SelectionChanged += (_, _) =>
        {
            // 點名單上的人，直接帶入姓名（病編送出時一起帶）。
            if (RosterList.SelectedItem is not RosterRow { Entry.Patient: var p }) return;
            _picked = p;
            PatientName.Text = p.Name;
            Message.Text = "";
        };
        RefreshRoster();
        BuildPicks();
        NextDate.SelectedDateChanged += (_, _) =>
        {
            if (NextDate.SelectedDate is not null) { _after = null; MarkPicks(); }
        };

        Toggle.Click += (_, _) => SetOpen(!Panel.IsVisible);
        Full.Click += (_, _) => FullRequested?.Invoke();
        EditPicks.Click += (_, _) => EditPicksRequested?.Invoke();
        Duration.ValueChanged += (_, _) => MarkPicks();
        Note.TextChanged += (_, _) => MarkPicks();
        HideButton.Click += (_, _) => Hide();
        Send.Click += OnSend;
        // 拖那一條只會移動視窗，不會打開或收起（之前按下去就切換，拖動時會一直縮放閃爍）。
        // 打開／收起只用「▾ 打開」「▴ 收成一條」按鈕。
        Bar.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            _dragging = true;
            try { BeginMoveDrag(e); }
            finally { _dragging = false; }
            RememberAnchor();
        };
        Bar.PointerReleased += (_, _) => { _dragging = false; RememberAnchor(); };
        // Windows 拖過視窗後，Avalonia 會把「依內容調整大小」關掉，之後就縮不回一條。
        // 所以內容真的變大變小時才重新打開它，並讓右上角留在原地；拖動中、大小沒變都不動位置。
        SizeChanged += (_, e) =>
        {
            if (_dragging) return;
            if (Math.Abs(e.NewSize.Width - e.PreviousSize.Width) < 1 && Math.Abs(e.NewSize.Height - e.PreviousSize.Height) < 1) return;
            KeepAnchor();
        };
        // 不是程式自己擺的位置（同仁拖過去的），就記成新的右上角。
        PositionChanged += (_, _) => { if (!_placing && IsVisible) RememberAnchor(); };
        Opened += (_, _) => { SizeToContent = SizeToContent.WidthAndHeight; KeepAnchor(); };
        Closing += (_, e) =>
        {
            // 和主畫面一樣，X 只是收起來。
            if (_allowClose) return;
            e.Cancel = true;
            Hide();
        };
    }

    private bool _allowClose;

    public void CloseForExit()
    {
        _allowClose = true;
        Close();
    }

    private bool _placing;
    private bool _dragging;

    public void SetOpen(bool open)
    {
        SizeToContent = SizeToContent.WidthAndHeight;
        Panel.IsVisible = open;
        Full.IsVisible = EditPicks.IsVisible = open; // 縮成一條時只留「打開」，不顯示「完整版」
        Toggle.Content = open ? "▴ 收成一條" : "▾ 打開";
        if (open) PatientName.Focus();
    }

    private double Scale => (Screens.ScreenFromWindow(this) ?? Screens.Primary)?.Scaling ?? 1;

    /// <summary>記下現在右上角的位置（拖動之後）。</summary>
    private void RememberAnchor() =>
        _anchor = new PixelPoint(Position.X + (int)(Bounds.Width * Scale), Position.Y);

    /// <summary>讓右上角留在記下的位置；沒拖過就貼主螢幕工作區右上角。不會跑出螢幕外。</summary>
    public void KeepAnchor()
    {
        SizeToContent = SizeToContent.WidthAndHeight;
        var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        if (screen is null) return;
        var area = screen.WorkingArea;
        var scale = screen.Scaling;
        var width = (int)(Bounds.Width * scale);
        var height = (int)(Bounds.Height * scale);
        var anchor = _anchor ?? new PixelPoint(area.Right - (int)(8 * scale), area.Y + (int)(8 * scale));
        var x = Math.Clamp(anchor.X - width, area.X, Math.Max(area.X, area.Right - width));
        var y = Math.Clamp(anchor.Y, area.Y, Math.Max(area.Y, area.Bottom - height));
        _placing = true;
        try { Position = new PixelPoint(x, y); }
        finally { _placing = false; }
    }

    public void ShowState(ConnectionState s)
    {
        _state = s;
        StateDot.Fill = Palette.Dot(s);
        ToolTip.SetTip(StateDot, MainWindow.StateText(s));
    }

    public void ShowProblem(string message) => Say(message, Palette.Bad);

    private RosterPatient? _picked;

    public void RefreshRoster()
    {
        PatientName.ItemsSource = _roster.Patients;
        ShowRosterList();
    }

    private void ShowRosterList()
    {
        ClinicSession? session = SessionFilter.SelectedIndex is >= 1 and <= 3 ? (ClinicSession)(SessionFilter.SelectedIndex - 1) : null;
        var q = Roster.Fold(RosterSearch.Text);
        var all = _roster.Entries;
        var shown = all
            .Where(e => session is not { } s || e.Session == s)
            .Where(e => q.Length == 0 || Roster.Fold(e.Patient.Name).Contains(q, StringComparison.Ordinal) || Roster.Fold(e.Patient.RecordNo).Contains(q, StringComparison.Ordinal))
            .ToList();
        RosterList.ItemsSource = RosterRow.From(shown, _cards.Today());
        RosterHeader.Text = $"{(session is { } x ? x.Text() : "今天")}名單 {shown.Count}";
        RosterEmpty.Text = all.Count == 0 ? "還沒收到今天的掛號名單" : shown.Count == 0 ? "這個診次沒有人" : "";
        RosterEmpty.IsVisible = RosterEmpty.Text.Length > 0;
    }

    /// <summary>別的地方送了或收到寫卡通知：更新名單上的「已通知」。</summary>
    public void RefreshCards() => RosterRow.Refresh(RosterList, _cards.Today());

    /// <summary>名單上的「寫卡」：直接送出，櫃檯會跳「可以寫卡了」。</summary>
    private async void OnCard(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not RosterRow row) return;
        try
        {
            if (!await _cards.SendAsync(row.Entry.Patient)) return;
            Say(row.SentText(_state), Palette.Ok);
            RefreshCards();
            Sent?.Invoke();
        }
        catch (Exception ex)
        {
            ShowProblem("寫卡通知送出失敗：" + ex.Message);
        }
    }

    /// <summary>快捷鍵和完整版共用同一份設定。</summary>
    public void BuildPicks()
    {
        AfterPicks.Children.Clear();
        foreach (var a in QuickPicks.ParseAfter(_store.AfterPicks).Items)
        {
            var b = new Button { Content = a.ShortText, Tag = a, Classes = { "pick" } };
            b.Click += (_, _) => { _after = a; NextDate.SelectedDate = null; MarkPicks(); };
            AfterPicks.Children.Add(b);
        }
        DurationPicks.Children.Clear();
        foreach (var m in QuickPicks.ParseDurations(_store.DurationPicks).Items)
        {
            var b = new Button { Content = QuickPicks.DurationButton(m), Tag = m, Classes = { "pick" } };
            b.Click += (_, _) => Duration.Value = Duration.Value == m ? null : m;
            DurationPicks.Children.Add(b);
        }
        NotePicks.Children.Clear();
        foreach (var phrase in QuickPicks.ParseNotes(_store.NotePicks).Items)
        {
            var b = new Button { Content = phrase, Tag = phrase, Classes = { "pick" } };
            b.Click += (_, _) => Note.Text = QuickPicks.ToggleNote(Note.Text, phrase);
            NotePicks.Children.Add(b);
        }
        if (_after is not null && !AfterPicks.Children.Any(c => Equals(c.Tag, _after))) _after = null;
        MarkPicks();
    }

    private int? CurrentDuration => Duration.Value is { } v && v >= 1 ? (int)v : null;

    private void MarkPicks()
    {
        foreach (var b in AfterPicks.Children.OfType<Button>()) b.Classes.Set("on", Equals(b.Tag, _after));
        var d = CurrentDuration;
        foreach (var b in DurationPicks.Children.OfType<Button>()) b.Classes.Set("on", b.Tag is int m && m == d);
        foreach (var b in NotePicks.Children.OfType<Button>()) b.Classes.Set("on", b.Tag is string p && QuickPicks.HasNote(Note.Text, p));
    }

    private async void OnSend(object? sender, RoutedEventArgs e)
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        DateOnly date;
        DateOnly? dateTo = null;
        if (_after is { } a)
        {
            date = a.From(today);
            dateTo = a.IsRange ? a.LastDate(today) : null;
        }
        else if (NextDate.SelectedDate is { } picked) date = DateOnly.FromDateTime(picked);
        else
        {
            ShowProblem("請按「幾週後」或選日期");
            return;
        }
        var patient = PatientName.SelectedItem as RosterPatient ?? _picked;
        var notice = new AppointmentNotice
        {
            PatientName = PatientName.Text?.Trim() ?? "",
            RecordNo = patient is { RecordNo.Length: > 0 } && patient.Name == PatientName.Text?.Trim() ? patient.RecordNo : null,
            NextDate = date,
            NextDateTo = dateTo,
            After = _after,
            DurationMinutes = CurrentDuration,
            Note = string.IsNullOrWhiteSpace(Note.Text) ? null : Note.Text.Trim(),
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
            PatientName.Text = Note.Text = "";
            PatientName.SelectedItem = null;
            _picked = null;
            RosterList.SelectedItem = null;
            NextDate.SelectedDate = null;
            _after = null;
            Duration.Value = null;
            MarkPicks();
            Say(_state == ConnectionState.Connected ? $"已送出 {notice.PatientName}" : $"已存下 {notice.PatientName}，連線恢復後自動送出", Palette.Ok);
            Sent?.Invoke();
            PatientName.Focus();
        }
        catch (Exception ex)
        {
            ShowProblem("送出失敗：" + ex.Message);
        }
        finally
        {
            Send.IsEnabled = true;
        }
    }

    private void Say(string text, IBrush brush)
    {
        Message.Text = text;
        Message.Foreground = brush;
    }
}
