using System.ComponentModel;
using Avalonia.Controls;
using SyncForMoen.Core;

namespace SyncForMoen.App;

/// <summary>名單上的一行：病人，加上「寫卡」按鈕的狀態。按過之後只改這一行，名單不會跳回最上面。</summary>
public sealed class RosterRow(RosterEntry entry, bool notified) : INotifyPropertyChanged
{
    private bool _notified = notified;

    public RosterEntry Entry { get; } = entry;
    public string Name => Entry.Name;
    public string TimeText => Entry.TimeText;
    public string SubText => Entry.SubText;

    public bool Notified
    {
        get => _notified;
        set
        {
            if (_notified == value) return;
            _notified = value;
            foreach (var p in (string[])[nameof(Notified), nameof(CardText), nameof(CardTip)])
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(p));
        }
    }

    public string CardText => Notified ? "已通知" : "寫卡";
    public string CardTip => Notified ? $"今天已經通知過可以寫 {Name} 的卡，再按一次會再通知" : $"通知櫃檯：可以寫 {Name} 的卡了";

    public event PropertyChangedEventHandler? PropertyChanged;

    public static List<RosterRow> From(IEnumerable<RosterEntry> entries, CardNotices.Notified notified) =>
        entries.Select(e => new RosterRow(e, notified.Contains(e.Patient))).ToList();

    /// <summary>通知紀錄變了：更新畫面上每一行的「寫卡／已通知」。</summary>
    public static void Refresh(ListBox list, CardNotices.Notified notified)
    {
        foreach (var r in list.Items.OfType<RosterRow>()) r.Notified = notified.Contains(r.Entry.Patient);
    }

    /// <summary>送出後要顯示的一句話。</summary>
    public string SentText(ConnectionState s) => s == ConnectionState.Connected
        ? $"已通知：可以寫 {Name} 的卡了" : $"已存下 {Name} 的寫卡通知，連線恢復後自動送出";
}
