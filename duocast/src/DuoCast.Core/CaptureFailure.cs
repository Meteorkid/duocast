using System;

namespace DuoCast;

/// <summary>
/// 采集设备打不开时的错误分类。
///
/// Windows 上「麦克风被隐私设置挡住」和「设备被别的程序独占」都会返回
/// `E_ACCESSDENIED (0x80070005)`，用户看到的原始 HRESULT 完全不可操作。
/// 这里把这一种错误识别出来，换成能照着做的提示；其它错误保持原样，
/// 免得把真正的驱动故障也说成权限问题。
/// </summary>
public static class CaptureFailure
{
    /// <summary>E_ACCESSDENIED。</summary>
    public const int AccessDeniedHResult = unchecked((int)0x80070005);

    public const string AccessDeniedHint =
        "打不开采集设备（拒绝访问 0x80070005）：可能是 Windows 麦克风隐私设置没允许桌面应用访问，"
        + "或该设备正被别的程序独占。请到「设置 → 隐私和安全性 → 麦克风」确认"
        + "「允许桌面应用访问你的麦克风」是开的，或关掉占用该设备的程序后重试。";

    /// <summary>沿 InnerException 链判断是不是权限/独占类失败。</summary>
    public static bool IsAccessDenied(Exception? error)
    {
        for (var current = error; current != null; current = current.InnerException)
        {
            if (current is UnauthorizedAccessException)
            {
                return true;
            }

            if (current.HResult == AccessDeniedHResult)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>给界面用的文案：权限类失败换成可操作提示，其它错误保留原始消息。</summary>
    public static string Describe(Exception error)
    {
        if (error == null)
        {
            throw new ArgumentNullException(nameof(error));
        }

        return IsAccessDenied(error) ? AccessDeniedHint : error.Message;
    }
}

