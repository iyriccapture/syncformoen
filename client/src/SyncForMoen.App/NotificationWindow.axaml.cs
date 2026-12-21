using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using SyncForMoen.Core;

namespace SyncForMoen.App;

/// <summary>
/// 收到通知時在螢幕右下角跳出的視窗。會一直留著，直到有人按「知道了」，避免同仁剛好不在位子上就錯過。
/// 所有通知都放在同一個視窗，最早的優先：最早的幾則完整顯示，之後進來的折疊成一行「還有 N 則」，點開才逐行列出，
/// 整個視窗最高只到螢幕高度的七成，再多就捲動，不會超出螢幕。
/// </summary>
public partial class NotificationWindow : Window
{
    /// <summary>完整顯示最早的幾則；之後進來的折疊。</summary>
    public const int FullCards = 3;

    private static NotificationWindow? _current;
    private readonly List<AppointmentNotice> _notices = []; // 最早的在前面
    private bool _expanded;

    public NotificationWindow()
    {
        InitializeComponent();
        AllOk.Click += (_, _) => Close();
        Closed += (_, _) => { if (_current == this) _current = null; };
        SizeChanged += (_, _) => PinBottomRight();
        Opened += (_, _) => { FitScreen(); PinBottomRight(); };
    }

    public static void Present(AppointmentNotice n)
    {
        var w = _current ??= new NotificationWindow();
        w._notices.Add(n);
        w.Render();
        if (!w.IsVisible) w.Show();
        PlaySound();
    }

    /// <summary>現在畫面上有幾則還沒按「知道了」（測試、截圖用）。</summary>
    public static int Pending => _current?._notices.Count ?? 0;

    private void Dismiss(AppointmentNotice n)
    {
        _notices.Remove(n);
        if (_notices.Count == 0) Close();
        else Render();
    }

    private void Render()
    {
        List.Children.Clear();
        Top.IsVisible = _notices.Count > 1;
        Count.Text = $"收到 {_notices.Count} 則通知";
        foreach (var n in _notices.Take(FullCards)) List.Children.Add(FullCard(n));

        var older = _notices.Skip(FullCards).ToList(); // 之後才進來的
        if (older.Count > 0)
        {
            var toggle = new Button
            {
                Content = _expanded ? $"▴ 收起後面的 {older.Count} 則" : $"▾ 後面還有 {older.Count} 則通知",
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
            };
            toggle.Click += (_, _) => { _expanded = !_expanded; Render(); };
            List.Children.Add(toggle);
            if (_expanded)
                foreach (var n in older) List.Children.Add(Row(n));
        }
        FitScreen();
    }

    private Control FullCard(AppointmentNotice n)
    {
        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(new TextBlock { Text = $"來自 {n.SenderName}・{n.CreatedAt.ToLocalTime():HH:mm}", Foreground = Brush("#2563EB"), FontWeight = FontWeight.SemiBold, FontSize = 13 });
        panel.Children.Add(new TextBlock { Text = n.PatientName + (n.RecordNo is null ? "" : $"（{n.RecordNo}）"), FontSize = 22, FontWeight = FontWeight.Bold, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(new TextBlock { Text = "下次預約 " + n.WhenText(), FontSize = 17, TextWrapping = TextWrapping.Wrap });
        var detail = string.Join("　", new[] { n.DurationText is { } d ? "時長 " + d : null, n.Note }.Where(x => x is not null));
        if (detail.Length > 0) panel.Children.Add(new TextBlock { Text = detail, Foreground = Brush("#334155"), TextWrapping = TextWrapping.Wrap });
        var ok = new Button { Content = "知道了", Classes = { "accent" }, HorizontalAlignment = HorizontalAlignment.Right, Padding = new Thickness(20, 6), Margin = new Thickness(0, 4, 0, 0) };
        ok.Click += (_, _) => Dismiss(n);
        panel.Children.Add(ok);
        return new Border { Child = panel, Background = Brush("#F8FAFC"), CornerRadius = new CornerRadius(8), Padding = new Thickness(10) };
    }

    private Control Row(AppointmentNotice n)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var text = new StackPanel();
        text.Children.Add(new TextBlock { Text = n.PatientName, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        text.Children.Add(new TextBlock { Text = $"下次 {n.WhenText("M/d（ddd）")}・{n.CreatedAt.ToLocalTime():HH:mm} {n.SenderName}", Foreground = Brush("#475569"), FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis });
        var ok = new Button { Content = "知道了", Padding = new Thickness(10, 4), VerticalAlignment = VerticalAlignment.Center };
        ok.Click += (_, _) => Dismiss(n);
        Grid.SetColumn(ok, 1);
        grid.Children.Add(text);
        grid.Children.Add(ok);
        return grid;
    }

    /// <summary>視窗最高只到工作區的七成，多的捲動。</summary>
    private void FitScreen()
    {
        var screen = Screens.Primary;
        if (screen is null) return;
        Scroll.MaxHeight = Math.Max(200, screen.WorkingArea.Height / screen.Scaling * 0.7 - 60);
    }

    private void PinBottomRight()
    {
        var screen = Screens.Primary;
        if (screen is null) return;
        var area = screen.WorkingArea;
        var scale = screen.Scaling;
        Position = new PixelPoint(area.Right - (int)(Bounds.Width * scale) - (int)(12 * scale),
            area.Bottom - (int)(Bounds.Height * scale) - (int)(12 * scale));
    }

    private static IBrush Brush(string hex) => new SolidColorBrush(Color.Parse(hex));

    private static void PlaySound()
    {
        if (!OperatingSystem.IsWindows()) return;
        try { PlaySoundW("SystemNotification", IntPtr.Zero, 0x00010000 /*SND_ALIAS*/ | 0x0001 /*SND_ASYNC*/ | 0x0002 /*SND_NODEFAULT*/); }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
    }

    [DllImport("winmm.dll", CharSet = CharSet.Unicode, EntryPoint = "PlaySoundW")]
    private static extern bool PlaySoundW(string sound, IntPtr module, uint flags);
}
