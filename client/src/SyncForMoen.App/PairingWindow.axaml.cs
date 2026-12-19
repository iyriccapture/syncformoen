using Avalonia.Controls;
using SyncForMoen.Core;

namespace SyncForMoen.App;

public partial class PairingWindow : Window
{
    public PairingWindow() : this(null!) { }

    public PairingWindow(DeviceConfig config)
    {
        InitializeComponent();
        CloseButton.Click += (_, _) => Close();
        if (config is not null) Opened += async (_, _) => await GenerateAsync(config);
    }

    private async Task GenerateAsync(DeviceConfig config)
    {
        try
        {
            CodeText.Text = await new RelayApi().CreatePairingCodeAsync(config);
        }
        catch (RelayApiException e)
        {
            CodeText.Text = "—";
            Error.Text = e.Message;
            Error.IsVisible = true;
        }
    }
}
