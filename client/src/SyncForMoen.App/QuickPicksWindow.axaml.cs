using Avalonia.Controls;
using SyncForMoen.Core;

namespace SyncForMoen.App;

/// <summary>改「幾週後」、「時長」和「內容」快捷鍵。存在這台電腦，關掉時回傳有沒有存。</summary>
public partial class QuickPicksWindow : Window
{
    // 設計工具用
    public QuickPicksWindow() => InitializeComponent();

    public QuickPicksWindow(LocalStore store) : this()
    {
        AfterText.Text = store.AfterPicks;
        DurationText.Text = store.DurationPicks;
        NoteText.Text = store.NotePicks;
        Reset.Click += (_, _) =>
        {
            AfterText.Text = QuickPicks.DefaultAfter;
            DurationText.Text = QuickPicks.DefaultDurations;
            NoteText.Text = QuickPicks.DefaultNotes;
            Error.IsVisible = false;
        };
        Cancel.Click += (_, _) => Close(false);
        Save.Click += (_, _) =>
        {
            var after = QuickPicks.ParseAfter(AfterText.Text);
            var durations = QuickPicks.ParseDurations(DurationText.Text);
            var notes = QuickPicks.ParseNotes(NoteText.Text);
            if ((after.Error ?? durations.Error ?? notes.Error) is { } error)
            {
                Error.Text = error;
                Error.IsVisible = true;
                return;
            }
            // 存成整理過的寫法，下次打開比較好讀。
            store.AfterPicks = QuickPicks.FormatAfter(after.Items);
            store.DurationPicks = QuickPicks.FormatDurations(durations.Items);
            store.NotePicks = QuickPicks.FormatNotes(notes.Items);
            Close(true);
        };
    }
}
