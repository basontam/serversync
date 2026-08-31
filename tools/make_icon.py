"""生成 ServerSync 应用图标（32x32 + 16x16，PNG 内嵌式 ICO）。

图形：双向同步箭头（上蓝下绿），配色与方案一致（#185FA5 推送 / #1D9E75 拉取）。
纯标准库实现：手工画像素 → zlib 压缩 PNG → 封装 ICO 容器。
"""
import struct
import zlib


def make_png(size):
    """画 size×size 的双向箭头，返回 PNG 字节。"""
    px = [[(0, 0, 0, 0)] * size for _ in range(size)]  # RGBA 透明底

    blue = (24, 95, 165, 255)    # #185FA5
    green = (29, 158, 117, 255)  # #1D9E75
    white = (255, 255, 255, 255)

    def rect(x0, y0, x1, y1, color):
        for y in range(max(0, y0), min(size, y1 + 1)):
            for x in range(max(0, x0), min(size, x1 + 1)):
                px[y][x] = color

    def arrow(cx, tip_y, tail_y, half_w, color, pointing_up):
        """垂直箭头：杆 + 三角头。"""
        # 杆
        lo, hi = min(tail_y, tip_y), max(tail_y, tip_y)
        # 三角头（占 40% 长度）
        head_h = max(2, abs(tail_y - tip_y) * 2 // 5)
        for i in range(head_h):
            # 从头往尾宽度递增
            w = max(1, half_w * (i + 1) // head_h + 1)
            y = tip_y + i if pointing_up else tip_y - i
            if 0 <= y < size:
                rect(cx - w, y, cx + w, y, color)
        # 杆（头部之后到尾部）
        for y in range(min(lo + head_h, hi), max(lo + head_h, hi) + 1):
            if 0 <= y < size:
                rect(cx - max(1, half_w // 2 + 1), y,
                     cx + max(1, half_w // 2 + 1), y, color)

    if size == 32:
        # 上箭头（蓝，推送）：居左偏中
        arrow(11, 5, 14, 4, blue, pointing_up=True)
        # 下箭头（绿，拉取）：居右偏中
        arrow(20, 26, 17, 4, green, pointing_up=False)
        # 中间连接点
        rect(9, 15, 22, 16, white)
    else:  # 16
        arrow(5, 2, 7, 2, blue, pointing_up=True)
        arrow(10, 13, 8, 2, green, pointing_up=False)
        rect(4, 8, 11, 8, white)

    # ---- 编码 PNG ----
    raw = b""
    for row in px:
        raw += b"\x00"  # filter: none
        for r, g, b, a in row:
            raw += bytes((r, g, b, a))

    def chunk(tag, data):
        c = tag + data
        return struct.pack(">I", len(data)) + c + struct.pack(">I", zlib.crc32(c))

    ihdr = struct.pack(">IIBBBBB", size, size, 8, 6, 0, 0, 0)  # 8bit RGBA
    return (b"\x89PNG\r\n\x1a\n"
            + chunk(b"IHDR", ihdr)
            + chunk(b"IDAT", zlib.compress(raw, 9))
            + chunk(b"IEND", b""))


def make_ico(path):
    sizes = [(16, 16), (32, 32)]
    pngs = [make_png(s) for s, _ in sizes]

    # ICONDIR
    out = struct.pack("<HHH", 0, 1, len(sizes))

    # ICONDIRENTRY × n
    offset = 6 + 16 * len(sizes)
    entries = b""
    for (w, h), png in zip(sizes, pngs):
        entries += struct.pack(
            "<BBBBHHII",
            w % 256, h % 256,      # 宽高（0 表示 256）
            0,                     # 调色板数
            0,                     # 保留
            1,                     # 色彩平面
            32,                    # 位深
            len(png),              # 数据大小
            offset)                # 数据偏移
        offset += len(png)

    with open(path, "wb") as f:
        f.write(out + entries + b"".join(pngs))

    print(f"已生成 {path}（{offset} 字节，含 {len(sizes)} 个尺寸）")


if __name__ == "__main__":
    import os
    root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
    make_ico(os.path.join(root, "src", "ServerSync.App", "Resources", "app.ico"))
