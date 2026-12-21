using Avalonia.Controls;
using SyncForMoen.Core;

namespace SyncForMoen.App;

/// <summary>改「幾週後」和「時長」快捷鍵。存在這台電腦，關掉時回傳有沒有存。</summary>
public partial class QuickPicksWindow : Window
{
    // 設計工具用
    public QuickPicksWindow() => InitializeComponent();

    public QuickPicksWindow(LocalStore store) : this()
    {
        AfterText.Text = store.AfterPicks;
        DurationText.Text = store.DurationPicks;
        Reset.Click += (_, _) =>
        {
            AfterText.Text = QuickPicks.DefaultAfter;
            DurationText.Text = QuickPicks.DefaultDurations;
            Error.IsVisible = false;
        };
        Cancel.Click += (_, _) => Close(false);
        Save.Click += (_, _) =>
        {
            var after = QuickPicks.ParseAfter(AfterText.Text);
            var durations = QuickPicks.ParseDurations(DurationText.Text);
            if ((after.Error ?? durations.Error) is { } error)
            {
                Error.Text = error;
                Error.IsVisible = true;
                return;
            }
            // 存成整理過的寫法，下次打開比較好讀。
            store.AfterPicks = QuickPicks.FormatAfter(after.Items);
            store.DurationPicks = QuickPicks.FormatDurations(durations.Items);
            Close(true);
        };
    }
}
