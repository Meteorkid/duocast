using System;
using System.Threading.Tasks;
using System.Windows;
using DuoCast.Licensing;

namespace DuoCast;

/// <summary>
/// 激活入口：到期锁定后仍可打开；激活/解绑都走 Meteor Store 授权 API（MSL1 签名租约），
/// 成功后回调主窗口刷新门状态。解绑必须联网由服务端确认，离线不会伪造成功。
/// </summary>
public partial class LicenseWindow : Window
{
    private readonly LicenseSession _session;
    private readonly Action _onChanged;

    public LicenseWindow(LicenseSession session, Action onChanged)
    {
        InitializeComponent();
        _session = session;
        _onChanged = onChanged;
        var status = session.Status;
        StatusText.Text = status.Message;
        BtnActivate.IsEnabled = status.Enforcement;
        BtnDeactivate.IsEnabled = status.CanDeactivate;
    }

    private async void BtnActivate_Click(object sender, RoutedEventArgs e)
    {
        var code = CodeBox.Text.Trim();
        if (code.Length == 0)
        {
            StatusText.Text = "请先输入激活码。";
            return;
        }

        await RunAsync(
            () => _session.ActivateAsync(code),
            result => "激活成功，本机已绑定（最多 3 台，可随时解绑换机）。\n" + result.Status.Message);
    }

    private async void BtnDeactivate_Click(object sender, RoutedEventArgs e)
    {
        var answer = MessageBox.Show(this,
            "解绑本机会释放一个设备名额，解绑后本机需要重新输入激活码才能继续使用。\n\n确定解绑？",
            "解绑本机", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (answer != MessageBoxResult.OK)
        {
            return;
        }

        await RunAsync(
            () => _session.DeactivateAsync(),
            result => result.Message);
    }

    private async Task RunAsync(Func<Task<LicenseActionResult>> call, Func<LicenseActionResult, string> describe)
    {
        BtnActivate.IsEnabled = false;
        BtnDeactivate.IsEnabled = false;
        StatusText.Text = "正在联系授权服务器…";

        LicenseActionResult? result = null;
        try
        {
            result = await call();
        }
        catch (Exception ex)
        {
            StatusText.Text = "操作失败：" + ex.Message;
        }
        finally
        {
            var status = _session.RefreshStatus();
            BtnActivate.IsEnabled = status.Enforcement;
            BtnDeactivate.IsEnabled = status.CanDeactivate;
        }

        if (result == null)
        {
            return;
        }

        StatusText.Text = result.Ok ? describe(result) : result.Message;
        _onChanged();
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();
}