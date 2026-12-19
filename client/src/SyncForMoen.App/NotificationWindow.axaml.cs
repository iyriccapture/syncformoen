using System.Globalization;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using SyncForMoen.Core;

namespace SyncForMoen.App;

/// <summary>
/// 收到通知時在螢幕右下角跳出的小視窗。會一直留著，直到有人按「知道了」，
/// 避免同仁剛好不在位子上就錯過。多則會往上疊。
/// </summary>
public partial class NotificationWindow : Window
{
    private static readonly List<NotificationWindow> Open = [];

    public NotificationWindow()
    {
        InitializeComponent();
        Ok.Click += (_, _) => Close();
        Closed += (_, _) => { Open.Remove(this); Restack(); };
    }

    public NotificationWindow(AppointmentNotice n) : this()
    {
        var zh = new CultureInfo("zh-TW");
        Header.Text = $"來自 {n.SenderName}・{n.CreatedAt.ToLocalTime():HH:mm}";
        Patient.Text = n.PatientName + (n.RecordNo is null ? "" : $"（{n.RecordNo}）");
        When.Text = "下次預約 " + n.NextDate.ToString("yyyy/M/d（ddd）", zh) + (n.NextTime is null ? "" : " " + n.NextTime);
        Detail.Text = n.Note ?? "";
        Detail.IsVisible = n.Note is not null;
    }

    public static void Present(AppointmentNotice n)
    {
        var w = new NotificationWindow(n);
        Open.Add(w);
        w.Opened += (_, _) => Restack();
        w.Show();
        PlaySound();
    }

    private static void Restack()
    {
        double offset = 12;
        foreach (var w in Open.AsEnumerable().Reverse())
        {
            var screen = w.Screens.Primary;
            if (screen is null) continue;
            var area = screen.WorkingArea;
            var scale = screen.Scaling;
            var width = (int)(w.Bounds.Width * scale);
            var height = (int)(w.Bounds.Height * scale);
            offset += height + 8 * scale;
            w.Position = new PixelPoint(area.Right - width - (int)(12 * scale), area.Bottom - (int)offset);
        }
    }

    private static void PlaySound()
    {
        if (!OperatingSystem.IsWindows()) return;
        try { PlaySoundW("SystemNotification", IntPtr.Zero, 0x00010000 /*SND_ALIAS*/ | 0x0001 /*SND_ASYNC*/ | 0x0002 /*SND_NODEFAULT*/); }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
    }

    [DllImport("winmm.dll", CharSet = CharSet.Unicode, EntryPoint = "PlaySoundW")]
    private static extern bool PlaySoundW(string sound, IntPtr module, uint flags);
}
