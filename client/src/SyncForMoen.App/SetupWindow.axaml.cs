using Avalonia.Controls;
using Avalonia.Interactivity;
using SyncForMoen.Core;

namespace SyncForMoen.App;

public partial class SetupWindow : Window
{
    /// <summary>設定完成：這台電腦的設定、（加入時）要從哪個流水號開始收、這台要不要跳通知。</summary>
    public event Action<DeviceConfig, long?, DeviceRole>? Completed;

    public SetupWindow()
    {
        InitializeComponent();
        RelayUrl.Text = BuildDefaults.RelayUrl;
        Advanced.IsExpanded = string.IsNullOrWhiteSpace(RelayUrl.Text); // 網址已經填好就收起來，同仁不用管
        RoleFront.IsCheckedChanged += (_, _) => ShowRoleHint();
        JoinMode.IsCheckedChanged += (_, _) => ToggleMode();
        Done.Click += OnDone;
        ToggleMode();
    }

    private void ToggleMode()
    {
        var join = JoinMode.IsChecked == true;
        JoinPanel.IsVisible = join;
        CreatePanel.IsVisible = !join;
        // 第一台（建立新診所）通常是櫃檯；後來加入的電腦預設是診間。
        RoleFront.IsChecked = !join;
        RoleRoom.IsChecked = join;
        ShowRoleHint();
    }

    private void ShowRoleHint() => RoleHint.Text = RoleFront.IsChecked == true
        ? "以收通知為主：收到會跳視窗、發聲音。之後可以在「設定」改。"
        : "以送通知為主：表單在前面，收到的只記下來、不跳視窗。之後可以在「設定」改。";

    private async void OnDone(object? sender, RoutedEventArgs e)
    {
        var name = DeviceName.Text?.Trim() ?? "";
        var url = RelayUrl.Text?.Trim() ?? "";
        if (name.Length == 0) { ShowError("請填這台電腦的名稱"); return; }
        if (url.Length == 0) { Advanced.IsExpanded = true; ShowError("請填中繼站網址"); return; }

        SetBusy(true);
        try
        {
            var api = new RelayApi();
            DeviceConfig config;
            long? startSeq = null;
            if (JoinMode.IsChecked == true)
            {
                if (Pairing.Normalize(Code.Text) is null) { ShowError("配對碼應該是 8 個英文字母或數字，例如 ABCD-EF23"); return; }
                (config, var latest) = await api.JoinAsync(url, Code.Text!, name);
                startSeq = latest;
            }
            else
            {
                if (string.IsNullOrWhiteSpace(AdminToken.Text)) { ShowError("請填管理員密碼"); return; }
                config = await api.CreateClinicAsync(url, AdminToken.Text, name);
            }
            config.Save(App.ConfigPath);
            Completed?.Invoke(config, startSeq, RoleFront.IsChecked == true ? DeviceRole.Front : DeviceRole.Room);
        }
        catch (RelayApiException ex) { ShowError(ex.Message); }
        catch (Exception ex) { ShowError("設定失敗：" + ex.Message); }
        finally { SetBusy(false); }
    }

    private void ShowError(string message)
    {
        Error.Text = message;
        Error.IsVisible = true;
    }

    private void SetBusy(bool busy)
    {
        Busy.IsVisible = busy;
        Done.IsEnabled = !busy;
        if (busy) Error.IsVisible = false;
    }
}
