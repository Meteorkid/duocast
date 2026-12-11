"""一键判定：找 DuoCast 窗口 → 前置 → 截全屏 → 统计客户区像素。

用法: python tests/shot-app.py [输出bmp路径]
返回码 0 表示窗口找到并已截图。
"""
import ctypes
import struct
import sys
import time
from collections import Counter
from ctypes import wintypes

import os
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from grab import capture  # noqa: E402

user32 = ctypes.WinDLL("user32", use_last_error=True)
user32.SetProcessDPIAware()

EnumWindowsProc = ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)
TITLE = "DuoCast · 多路音频分发器"


class RECT(ctypes.Structure):
    _fields_ = [("left", ctypes.c_long), ("top", ctypes.c_long),
                ("right", ctypes.c_long), ("bottom", ctypes.c_long)]


hits = []


def cb(hwnd, _):
    buf = ctypes.create_unicode_buffer(512)
    user32.GetWindowTextW(hwnd, buf, 512)
    if buf.value == TITLE:
        hits.append(hwnd)
    return True


user32.EnumWindows(EnumWindowsProc(cb), 0)
if not hits:
    print("未找到 DuoCast 窗口（进程可能已退出）")
    raise SystemExit(1)

hwnd = hits[0]
r = RECT()
user32.GetWindowRect(hwnd, ctypes.byref(r))
style = user32.GetWindowLongW(hwnd, -16) & 0xFFFFFFFF
print(f"窗口 {hwnd} rect=({r.left},{r.top}) {r.right - r.left}x{r.bottom - r.top} "
      f"visible={bool(style & 0x10000000)} iconic={bool(user32.IsIconic(hwnd))}")

# 前置（含 AttachThreadInput 绕过前台锁）
fg = user32.GetForegroundWindow()
tid_cur = ctypes.windll.kernel32.GetCurrentThreadId()
tid_fg = user32.GetWindowThreadProcessId(fg, None)
tid_target = user32.GetWindowThreadProcessId(hwnd, None)
for t in (tid_fg, tid_target):
    user32.AttachThreadInput(tid_cur, t, True)
user32.ShowWindow(hwnd, 9)
user32.BringWindowToTop(hwnd)
user32.SetForegroundWindow(hwnd)
for t in (tid_fg, tid_target):
    user32.AttachThreadInput(tid_cur, t, False)

time.sleep(1.2)
print("前台是否为本窗口:", user32.GetForegroundWindow() == hwnd)

out = sys.argv[1] if len(sys.argv) > 1 else r"C:\Users\ASUS\WorkBuddy\2026-11-05-11-53-07\shot-app.bmp"
capture(0, out)

# 统计客户区（去掉标题栏 32px 和边框）
d = open(out, "rb").read()
off = struct.unpack_from("<I", d, 10)[0]
w, h = struct.unpack_from("<ii", d, 18)
h = abs(h)
stride = ((w * 3 + 3) // 4) * 4


def px(x, y):
    b = off + y * stride + x * 3
    return d[b + 2], d[b + 1], d[b]


x0, y0 = r.left + 8, r.top + 40
x1, y1 = r.right - 8, r.bottom - 40
c = Counter()
total = 0
for y in range(y0, y1, 12):
    for x in range(x0, x1, 12):
        if 0 <= x < w and 0 <= y < h:
            c[px(x, y)] += 1
            total += 1

black = sum(n for col, n in c.items() if col[0] < 12 and col[1] < 12 and col[2] < 12)
print(f"客户区采样 {total} 点 · 纯黑 {black} ({black * 100.0 / max(total, 1):.1f}%) · 不同颜色 {len(c)}")
for col, n in c.most_common(5):
    print(f"  #{col[0]:02X}{col[1]:02X}{col[2]:02X}  {n}")
print("判定:", "黑屏（未渲染）" if black > total * 0.9 else "有内容")
