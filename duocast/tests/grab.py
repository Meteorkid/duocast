"""纯 stdlib(ctypes) 截图，不依赖 Pillow / Add-Type。

用法:
  python tests/grab.py                       # 全屏
  python tests/grab.py <hwnd>                # 指定窗口（PrintWindow，含遮挡内容）
"""
import ctypes
import struct
import sys
from ctypes import wintypes

user32 = ctypes.WinDLL("user32", use_last_error=True)
gdi32 = ctypes.WinDLL("gdi32", use_last_error=True)
user32.SetProcessDPIAware()


class BITMAPINFOHEADER(ctypes.Structure):
    _fields_ = [
        ("biSize", wintypes.DWORD), ("biWidth", ctypes.c_long), ("biHeight", ctypes.c_long),
        ("biPlanes", wintypes.WORD), ("biBitCount", wintypes.WORD),
        ("biCompression", wintypes.DWORD), ("biSizeImage", wintypes.DWORD),
        ("biXPelsPerMeter", ctypes.c_long), ("biYPelsPerMeter", ctypes.c_long),
        ("biClrUsed", wintypes.DWORD), ("biClrImportant", wintypes.DWORD),
    ]


class BITMAPINFO(ctypes.Structure):
    _fields_ = [("bmiHeader", BITMAPINFOHEADER), ("bmiColors", wintypes.DWORD * 3)]


class RECT(ctypes.Structure):
    _fields_ = [("left", ctypes.c_long), ("top", ctypes.c_long),
                ("right", ctypes.c_long), ("bottom", ctypes.c_long)]


def capture(hwnd, path):
    if hwnd:
        r = RECT()
        user32.GetWindowRect(hwnd, ctypes.byref(r))
        w, h = r.right - r.left, r.bottom - r.top
        src_dc = user32.GetWindowDC(hwnd)
    else:
        w = user32.GetSystemMetrics(78)
        h = user32.GetSystemMetrics(79)
        src_dc = user32.GetDC(0)

    if w <= 0 or h <= 0:
        raise SystemExit(f"尺寸无效 {w}x{h}")

    mem_dc = gdi32.CreateCompatibleDC(src_dc)
    bmp = gdi32.CreateCompatibleBitmap(src_dc, w, h)
    gdi32.SelectObject(mem_dc, bmp)

    if hwnd:
        # PW_RENDERFULLCONTENT = 2：让 WPF (DirectComposition) 内容也进得来
        ok = user32.PrintWindow(hwnd, mem_dc, 2)
        if not ok:
            gdi32.BitBlt(mem_dc, 0, 0, w, h, src_dc, 0, 0, 0x00CC0020)
    else:
        gdi32.BitBlt(mem_dc, 0, 0, w, h, src_dc, 0, 0, 0x00CC0020)

    stride = ((w * 3 + 3) // 4) * 4
    buf = ctypes.create_string_buffer(stride * h)
    bi = BITMAPINFO()
    bi.bmiHeader.biSize = ctypes.sizeof(BITMAPINFOHEADER)
    bi.bmiHeader.biWidth = w
    bi.bmiHeader.biHeight = -h          # 负高度 = top-down
    bi.bmiHeader.biPlanes = 1
    bi.bmiHeader.biBitCount = 24
    bi.bmiHeader.biCompression = 0      # BI_RGB

    got = gdi32.GetDIBits(mem_dc, bmp, 0, h, buf, ctypes.byref(bi), 0)
    if got == 0:
        raise SystemExit("GetDIBits 失败: " + str(ctypes.get_last_error()))

    data = buf.raw
    pixels = bytearray(stride * h)
    # 24bpp 是 BGR，转成 BMP 也能直接写（BMP 本来就是 BGR），但要补齐 stride
    pixels[:] = data

    file_header = b"BM" + struct.pack("<IHHI", 14 + 40 + len(pixels), 0, 0, 54)
    info_header = struct.pack("<IiiHHIIiiII", 40, w, -h, 1, 24, 0, len(pixels), 2835, 2835, 0, 0)
    with open(path, "wb") as f:
        f.write(file_header + info_header + bytes(pixels))

    gdi32.DeleteObject(bmp)
    gdi32.DeleteDC(mem_dc)
    if hwnd:
        user32.ReleaseDC(hwnd, src_dc)
    else:
        user32.ReleaseDC(0, src_dc)
    print(f"已保存 {path}  {w}x{h}")


if __name__ == "__main__":
    hwnd = int(sys.argv[1]) if len(sys.argv) > 1 else 0
    out = sys.argv[2] if len(sys.argv) > 2 else (
        r"C:\Users\ASUS\WorkBuddy\2026-11-05-11-53-07\shot-window.bmp" if hwnd
        else r"C:\Users\ASUS\WorkBuddy\2026-11-05-11-53-07\shot-screen.bmp")
    capture(hwnd, out)
