namespace DuoCast;

/// <summary>默认热键常量；平台层只负责注册，不再把默认值散落在 AppSettings 里。</summary>
public static class HotKeyDefaults
{
    public const uint ModAlt = 0x0001;
    public const uint ModControl = 0x0002;
    public const uint ModShift = 0x0004;
    public const uint ModWin = 0x0008;
    public const uint ModNoRepeat = 0x4000;

    public const uint DefaultModifiers = ModControl | ModAlt | ModShift;
    public const uint DefaultKey = 0x44; // 'D'
    public const string DefaultLabel = "Ctrl+Alt+Shift+D";
}
