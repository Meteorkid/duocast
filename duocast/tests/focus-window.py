"""把指定窗口恢复到前台（纯 ctypes）。"""
import ctypes
import sys
from ctypes import wintypes

user32 = ctypes.WinDLL("user32", use_last_error=True)
hwnd = int(sys.argv[1])

SW_RESTORE = 9
HWND_TOPMOST = -1
HWND_NOTOPMOST = -2
SWP_NOSIZE = 0x0001
SWP_NOMOVE = 0x0002
SWP_SHOWWINDOW = 0x0040

if user32.IsIconic(hwnd):
    user32.ShowWindow(hwnd, SW_RESTORE)
    print("已从最小化恢复")

user32.ShowWindow(hwnd, 5)  # SW_SHOW
ok = user32.SetForegroundWindow(hwnd)
print("SetForegroundWindow:", ok, "错误码:", ctypes.get_last_error())

user32.BringWindowToTop(hwnd)

# 用 AttachThreadInput 绕过前台锁
fg = user32.GetForegroundWindow()
tid_cur = ctypes.windll.kernel32.GetCurrentThreadId()
tid_fg = user32.GetWindowThreadProcessId(fg, None)
tid_target = user32.GetWindowThreadProcessId(hwnd, None)
for t in (tid_fg, tid_target):
    user32.AttachThreadInput(tid_cur, t, True)
user32.SetForegroundWindow(hwnd)
user32.SetActiveWindow(hwnd)
user32.SetFocus(hwnd)
for t in (tid_fg, tid_target):
    user32.AttachThreadInput(tid_cur, t, False)

print("前台窗口现在是:", user32.GetForegroundWindow() == hwnd)
