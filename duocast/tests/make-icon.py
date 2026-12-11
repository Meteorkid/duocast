"""生成 DuoCast 图标（无第三方依赖：纯 stdlib 写 PNG，再组装成 ICO）。

视觉与托盘图标一致：深棕黑圆角底板 + 两根金色电平柱 + 右侧两道声波。
每个尺寸先按 4 倍超采样绘制再盒式降采样，边缘因此是抗锯齿的。
"""

import os
import struct
import zlib

GOLD = (232, 194, 104, 255)
WAVE = (242, 242, 242, 255)
BG_TOP = (32, 29, 25, 255)
BG_BOTTOM = (18, 16, 13, 255)
SIZES = (16, 24, 32, 48, 64, 128, 256)
SS = 4  # 超采样倍数


def blend(dst, src, coverage):
    """按覆盖率把 src 叠到 dst 上（都带 alpha）。"""
    if coverage <= 0:
        return dst
    a = src[3] * coverage / 255.0
    da = dst[3] / 255.0
    out_a = a + da * (1 - a)
    if out_a <= 0:
        return (0, 0, 0, 0)
    out = []
    for i in range(3):
        out.append(int(round((src[i] * a + dst[i] * da * (1 - a)) / out_a)))
    return (out[0], out[1], out[2], int(round(out_a * 255)))


def render(size):
    n = size * SS
    px = [(0, 0, 0, 0)] * (n * n)

    radius = n * 0.22
    bar_w = n * 0.14
    left = (n * 0.20, n * 0.46, bar_w, n * 0.34)
    right = (n * 0.42, n * 0.28, bar_w, n * 0.52)
    wave_w = max(1.0, n * 0.055)
    wave_x1, wave_y1, wave_y2 = n * 0.68, n * 0.44, n * 0.64
    wave_x2, wave_y3, wave_y4 = n * 0.80, n * 0.34, n * 0.74

    def in_round_rect(x, y, x0, y0, w, h, r):
        cx = min(max(x, x0 + r), x0 + w - r)
        cy = min(max(y, y0 + r), y0 + h - r)
        return (x - cx) ** 2 + (y - cy) ** 2 <= r * r or (
            x0 + r <= x <= x0 + w - r and y0 <= y <= y0 + h
        ) or (y0 + r <= y <= y0 + h - r and x0 <= x <= x0 + w)

    def in_rect(x, y, box):
        x0, y0, w, h = box
        return x0 <= x < x0 + w and y0 <= y < y0 + h

    def in_capsule(x, y, cx, y1, y2, r):
        return (x - cx) ** 2 + (y - min(max(y, y1), y2)) ** 2 <= r * r

    for j in range(n):
        y = j + 0.5
        for i in range(n):
            x = i + 0.5
            color = (0, 0, 0, 0)

            if in_round_rect(x, y, 0, 0, n, n, radius):
                t = y / n
                color = blend(color, tuple(
                    int(round(BG_TOP[k] * (1 - t) + BG_BOTTOM[k] * t)) for k in range(3)
                ) + (255,), 1.0)
            else:
                px[j * n + i] = color
                continue

            if in_rect(x, y, left) or in_rect(x, y, right):
                color = blend(color, GOLD, 1.0)
            elif size >= 24 and (
                in_capsule(x, y, wave_x1, wave_y1, wave_y2, wave_w / 2)
                or in_capsule(x, y, wave_x2, wave_y3, wave_y4, wave_w / 2)
            ):
                color = blend(color, WAVE, 1.0)

            px[j * n + i] = color

    # 盒式降采样
    out = bytearray()
    out.append(0)  # PNG filter type 0
    rows = []
    for y in range(size):
        row = bytearray()
        row.append(0)
        for x in range(size):
            r = g = b = a = 0
            for dy in range(SS):
                base = (y * SS + dy) * n + x * SS
                for dx in range(SS):
                    p = px[base + dx]
                    r += p[0] * p[3]
                    g += p[1] * p[3]
                    b += p[2] * p[3]
                    a += p[3]
            count = SS * SS
            if a == 0:
                row += bytes((0, 0, 0, 0))
            else:
                row += bytes((r // a, g // a, b // a, a // count))
        rows.append(bytes(row))

    raw = b"".join(rows)
    return png_encode(size, size, raw)


def png_encode(width, height, raw):
    def chunk(tag, data):
        return (
            struct.pack(">I", len(data))
            + tag
            + data
            + struct.pack(">I", zlib.crc32(tag + data) & 0xFFFFFFFF)
        )

    ihdr = struct.pack(">IIBBBBB", width, height, 8, 6, 0, 0, 0)
    return (
        b"\x89PNG\r\n\x1a\n"
        + chunk(b"IHDR", ihdr)
        + chunk(b"IDAT", zlib.compress(raw, 9))
        + chunk(b"IEND", b"")
    )


def main():
    out_dir = os.path.join(
        os.path.dirname(os.path.abspath(__file__)),
        "DuoCast-Windows-Dev-2026-11-05",
        "duocast",
        "Assets",
    )
    os.makedirs(out_dir, exist_ok=True)

    blobs = [(s, render(s)) for s in SIZES]

    header = struct.pack("<HHH", 0, 1, len(blobs))
    entries = b""
    offset = 6 + 16 * len(blobs)
    for size, data in blobs:
        dim = 0 if size >= 256 else size
        entries += struct.pack("<BBBBHHII", dim, dim, 0, 0, 1, 32, len(data), offset)
        offset += len(data)

    ico_path = os.path.join(out_dir, "duocast.ico")
    with open(ico_path, "wb") as handle:
        handle.write(header + entries + b"".join(data for _, data in blobs))

    print("生成 %s（%.1f KB，%s）" % (ico_path, os.path.getsize(ico_path) / 1024.0, "/".join(map(str, SIZES))))

    # 顺手留一张 256 预览，方便肉眼检查
    with open(os.path.join(out_dir, "duocast-256.png"), "wb") as handle:
        handle.write(blobs[-1][1])


if __name__ == "__main__":
    main()
