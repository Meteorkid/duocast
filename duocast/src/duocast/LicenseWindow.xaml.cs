using System;
using System.Threading.Tasks;
using System.Windows;
using DuoCast.Licensing;

namespace DuoCast;

/// <summary>激活入口：到期锁定后仍可打开；激活/解绑都走授权 API，成功后回调主窗口刷新门状态。</summary>
public partial class LicenseWindow : Window
{
    private readonly LicenseState _state;
    private readonly SoftwareLicenseClient _client;
    private readonly Action _onChanged;

    public LicenseWindow(LicenseState state, SoftwareLicenseClient client, LicenseDecision decision, Action onChanged)
    {
        InitializeComponent();
        _state = state;
        _client = client;
        _onChanged = onChanged;
        StatusText.Text = decision.Message;
        BtnDeactivate.IsEnabled = !string.IsNullOrEmpty(_state.DeviceToken);
    }

    private static string DeviceName => Environment.MachineName;

    private async void BtnActivate_Click(object sender, RoutedEventArgs e)
    {
        var code = CodeBox.Text.Trim();
        if (code.Length == 0)
        {
            StatusText.Text = "请先输入激活码。";
            return;
        }

        await RunAsync(() => _client.ActivateAsync(_state.DeviceId, DeviceName, code), result =>
        {
            _state.Lease = result.Lease;
            _state.DeviceToken = result.DeviceToken ?? _state.DeviceToken;
            _state.LastRefreshAt = DateTimeOffset.UtcNow;
            LicenseStore.Save(_state);
            return "激活成功，本机已绑定（最多 3 台，可随时解绑换机）。";
        });
    }

    private async void BtnDeactivate_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_state.DeviceToken))
        {
            StatusText.Text = "本机还没有绑定记录，无需解绑。";
            return;
        }

        await RunAsync(
            () => _client.DeactivateAsync(_state.DeviceId, DeviceName, _state.DeviceToken!),
            _ =>
            {
                _state.Lease = null;
                _state.DeviceToken = null;
                LicenseStore.Save(_state);
                return "本机已解绑，名额已释放。设置与数据都保留，重新激活即可恢复。";
            });
    }

    private async Task RunAsync(Func<Task<LicenseCallResult>> call, Func<LicenseCallResult, string> apply)
    {
        BtnActivate.IsEnabled = false;
        BtnDeactivate.IsEnabled = false;
        StatusText.Text = "正在联系授权服务器…";
        try
        {
            var result = await call();
            StatusText.Text = result.Ok ? apply(result) : result.Message;
            if (result.Ok)
            {
                _onChanged();
            }
        }
        finally
        {
            BtnActivate.IsEnabled = true;
            BtnDeactivate.IsEnabled = !string.IsNullOrEmpty(_state.DeviceToken);
        }
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();
}
