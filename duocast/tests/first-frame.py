"""测「从进程启动到画出第一帧」的耗时，并记录期间是否有长时间全黑。

用法:
  python tests/first-frame.py "<exe路径>" [参数...]
"""
import ctypes
import os
import struct
import subprocess
import sys
import time
from ctypes import wintypes

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from grab import capture  # noqa: E402

user32 = ctypes.WinDLL("user32", use_last_error=True)
user32.SetProcessDPIAware()

TITLE = "DuoCast · 多路音频分发器"
TMP = os.path.join(os.environ.get("TEMP", r"C:\Windows\Temp"), "ff.bmp")


class RECT(ctypes.Structure):
    _fields_ = [("left", ctypes.c_long), ("top", ctypes.c_long),
                ("right", ctypes.c_long), ("bottom", ctypes.c_long)]


def find_window():
    hits = []
    proc = ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)

    def cb(hwnd, _):
        buf = ctypes.create_unicode_buffer(512)
        user32.GetWindowTextW(hwnd, buf, 512)
        if buf.value == TITLE:
            hits.append(hwnd)
        return True

    user32.EnumWindows(proc(cb), 0)
    return hits[0] if hits else 0


def sample_content_ratio():
    """截全屏并返回 (窗口是否出现, 非黑像素比例)。"""
    hwnd = find_window()
    if not hwnd:
        return False, 0.0
    r = RECT()
    user32.GetWindowRect(hwnd, ctypes.byref(r))
    capture(0, TMP)
    d = open(TMP, "rb").read()
    off = struct.unpack_from("<I", d, 10)[0]
    w, h = struct.unpack_from("<ii", d, 18)
    h = abs(h)
    stride = ((w * 3 + 3) // 4) * 4

    x0, y0 = r.left + 8, r.top + 40
    x1, y1 = r.right - 8, r.bottom - 40
    if x1 <= x0 or y1 <= y0:
        return True, 0.0

    total = nonblack = 0
    for y in range(y0, y1, 24):
        for x in range(x0, x1, 24):
            if 0 <= x < w and 0 <= y < h:
                b = off + y * stride + x * 3
                total += 1
                if d[b] > 12 or d[b + 1] > 12 or d[b + 2] > 12:
                    nonblack += 1
    return True, nonblack / max(total, 1)


def main():
    exe = sys.argv[1]
    args = sys.argv[2:]
    t0 = time.time()
    proc = subprocess.Popen([exe] + args, cwd=os.path.dirname(exe),
                            stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)

    window_at = None
    content_at = None
    samples = []
    while time.time() - t0 < 25:
        appeared, ratio = sample_content_ratio()
        el = time.time() - t0
        if appeared and window_at is None:
            window_at = el
        if ratio > 0.02 and content_at is None:
            content_at = el
            samples.append((el, ratio))
            break
        if int(el * 1000) % 800 < 150:
            samples.append((el, ratio))
        time.sleep(0.12)

    print(f"可执行文件: {exe}")
    print(f"窗口出现 : {window_at:.2f} s" if window_at else "窗口出现 : 未出现")
    print(f"首帧内容 : {content_at:.2f} s" if content_at else "首帧内容 : 25 s 内未画出")
    print("采样轨迹（时间 s, 非黑像素比例）:")
    for el, ratio in samples[:12]:
        print(f"  {el:5.2f}s  {ratio * 100:5.1f}%")

    proc.terminate()
    try:
        proc.wait(timeout=3)
    except subprocess.TimeoutExpired:
        proc.kill()


if __name__ == "__main__":
    main()
