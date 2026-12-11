using System.ComponentModel;

namespace DuoCast.ViewModels;

/// <summary>
/// 底部状态栏的最小 ViewModel。只承载“给用户看的一句话”，
/// 让状态文本脱离 WPF 控件，后续可以继续把设备列表/通道卡片往上抽。
/// </summary>
public sealed class AppStatusViewModel : INotifyPropertyChanged
{
    private string _text = "就绪";

    public string Text
    {
        get => _text;
        set
        {
            if (value == _text)
            {
                return;
            }

            _text = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Text)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
