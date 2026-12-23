using Avalonia;
using Avalonia.Media;
using SyncForMoen.Core;

namespace SyncForMoen.App;

/// <summary>程式碼裡要用的顏色，實際的值都在 App.axaml。</summary>
internal static class Palette
{
    public static IBrush Ok => Get("Ok");
    public static IBrush Wait => Get("Wait");
    public static IBrush Bad => Get("Bad");

    /// <summary>連線狀態圓點：綠＝已連線、橘＝連線中、灰＝離線。</summary>
    public static IBrush Dot(ConnectionState s) => new SolidColorBrush(Color.Parse(
        s == ConnectionState.Connected ? "#16A34A" : s == ConnectionState.Connecting ? "#F59E0B" : "#94A3B8"));

    public static IBrush Get(string key) =>
        Application.Current!.Resources.TryGetResource(key, null, out var v) && v is IBrush b ? b : Brushes.Black;
}
