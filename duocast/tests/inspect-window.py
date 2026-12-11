"""用纯 stdlib(ctypes) 查 DuoCast 主窗口的真实状态，不依赖 Add-Type/Pillow。

用法: python tests/inspect-window.py
"""
import ctypes
from ctypes import wintypes


class RECT(ctypes.Structure):
    _fields_ = [("left", ctypes.c_long), ("top", ctypes.c_long),
                ("right", ctypes.c_long), ("bottom", ctypes.c_long)]


user32 = ctypes.WinDLL("user32", use_last_error=True)
user32.SetProcessDPIAware()

EnumWindows = user32.EnumWindows
EnumWindowsProc = ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)

STYLE = {}
for name, bit in [
    ("WS_VISIBLE", 0x10000000), ("WS_MINIMIZE", 0x20000000),
    ("WS_MAXIMIZE", 0x01000000), ("WS_DISABLED", 0x08000000),
    ("WS_POPUP", 0x80000000), ("WS_CHILD", 0x40000000),
]:
    STYLE[name] = bit

found = []


def gw(hwnd):
    pid = wintypes.DWORD()
    user32.GetWindowThreadProcessId(hwnd, ctypes.byref(pid))
    return pid.value


def describe(hwnd):
    buf = ctypes.create_unicode_buffer(512)
    length = user32.GetWindowTextW(hwnd, buf, 512)
    cls = ctypes.create_unicode_buffer(256)
    user32.GetClassNameW(hwnd, cls, 256)

    r = RECT()
    user32.GetWindowRect(hwnd, ctypes.byref(r))
    style = user32.GetWindowLongW(hwnd, -16) & 0xFFFFFFFF
    ex = user32.GetWindowLongW(hwnd, -20) & 0xFFFFFFFF

    visible = bool(style & 0x10000000)
    minimized = bool(style & 0x20000000)
    iconic = bool(user32.IsIconic(hwnd))
    cloaked = ctypes.c_int(0)
    # DWMWA_CLOAKED = 14
    try:
        ctypes.WinDLL("dwmapi").DwmGetWindowAttribute(wintypes.HWND(hwnd), ctypes.c_int(14),
                                                    ctypes.byref(cloaked), ctypes.sizeof(cloaked))
    except Exception:
        pass

    return dict(hwnd=hwnd, pid=gw(hwnd), title=buf.value, cls=cls.value,
                rect=(r.left, r.top, r.right - r.left, r.bottom - r.top),
                visible=visible, minimized=minimized, iconic=iconic,
                cloaked=cloaked.value, style=hex(style), exstyle=hex(ex))


def cb(hwnd, _):
    info = describe(hwnd)
    if info["title"] and "DuoCast" in info["title"]:
        found.append(info)
    return True


EnumWindows(EnumWindowsProc(cb), 0)

if not found:
    print("没有找到标题含 DuoCast 的顶层窗口")

user32.GetCursorPos  # 占位
pt = wintypes.POINT()
user32.GetCursorPos(ctypes.byref(pt))

SM = {k: user32.GetSystemMetrics(i) for k, i in
      [("X", 76), ("Y", 77), ("CX", 78), ("CY", 79)]}
print(f"虚拟屏幕: 起点({SM['X']},{SM['Y']}) 尺寸 {SM['CX']}x{SM['CY']}   光标 ({pt.x},{pt.y})")
print()

for f in found:
    print(f"窗口句柄 {f['hwnd']}  PID {f['pid']}  类 {f['cls']}")
    print(f"  标题     : {f['title']}")
    print(f"  位置尺寸 : 左上({f['rect'][0]},{f['rect'][1]})  {f['rect'][2]}x{f['rect'][3]}")
    print(f"  可见={f['visible']} 最小化={f['minimized']} Iconic={f['iconic']} DWM隐藏={f['cloaked']}")
    print(f"  样式     : {f['style']}  扩展 {f['exstyle']}")

    # 判断是否在屏幕外
    x, y, w, h = f["rect"]
    off = (x + w <= SM["X"]) or (y + h <= SM["Y"]) or (x >= SM["X"] + SM["CX"]) or (y >= SM["Y"] + SM["CY"])
    print(f"  完全在屏幕外: {off}")
    print()

    # 子进程里有没有模态对话框（#32770）
    dialogs = []

    def cb2(h2, _):
        d = describe(h2)
        if d["pid"] == f["pid"] and d["cls"] == "#32770":
            dialogs.append(d)
        return True

    EnumWindows(EnumWindowsProc(cb2), 0)
    print(f"  该进程的模态对话框数: {len(dialogs)}")
    for d in dialogs:
        print(f"    - '{d['title']}' 可见={d['visible']} 尺寸 {d['rect'][2]}x{d['rect'][3]}")
