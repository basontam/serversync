"""把线稿图标整理为真正透明的 Mac/Windows 应用图标资源。"""

from __future__ import annotations

import colorsys
from pathlib import Path
import sys

from PIL import Image


# 使用高对比度颜色，避免透明线稿在浅色桌面上显得发灰。
BLUE = (23, 105, 176)
GREEN = (8, 127, 91)
SIZES = (16, 32, 64, 128, 256)


def _line_color(red: int, green: int, blue: int) -> tuple[tuple[int, int, int], float] | None:
    """识别蓝/绿线条，并返回标准色与颜色覆盖率。"""
    hue, saturation, value = colorsys.rgb_to_hsv(red / 255, green / 255, blue / 255)
    if saturation < 0.035 or value < 0.18:
        return None

    if 0.50 <= hue <= 0.70:
        color = BLUE
    elif 0.33 <= hue <= 0.50:
        color = GREEN
    else:
        return None

    # 图像生成器有时会把透明区预览成棋盘格，利用颜色饱和度恢复抗锯齿透明度。
    coverage = min(1.0, max(0.0, (saturation - 0.02) / 0.52))
    return color, coverage


def make_transparent(source: Path) -> Image.Image:
    """移除棋盘格/浅色底，只保留蓝绿线稿并保留抗锯齿。"""
    source_image = Image.open(source).convert("RGBA")
    pixels: list[tuple[int, int, int, int]] = []

    for red, green, blue, alpha in source_image.getdata():
        match = _line_color(red, green, blue)
        if match is None:
            pixels.append((0, 0, 0, 0))
            continue

        color, coverage = match
        pixels.append((*color, round(alpha * coverage)))

    result = Image.new("RGBA", source_image.size)
    result.putdata(pixels)

    # 去掉透明外边缘的无效空间，让小尺寸图标里的线条更清晰。
    bbox = result.getchannel("A").getbbox()
    if bbox is None:
        raise ValueError("图标中没有识别到蓝色或绿色线条")

    left, top, right, bottom = bbox
    margin = max(12, round(max(right - left, bottom - top) * 0.06))
    left = max(0, left - margin)
    top = max(0, top - margin)
    right = min(result.width, right + margin)
    bottom = min(result.height, bottom + margin)
    cropped = result.crop((left, top, right, bottom))

    canvas_size = max(cropped.size)
    canvas = Image.new("RGBA", (canvas_size, canvas_size), (0, 0, 0, 0))
    offset = ((canvas_size - cropped.width) // 2, (canvas_size - cropped.height) // 2)
    canvas.alpha_composite(cropped, offset)
    return canvas.resize((1024, 1024), Image.Resampling.LANCZOS)


def write_assets(master: Image.Image, asset_dir: Path) -> None:
    """写入 Mac 原图、各 Windows 尺寸 PNG，以及后续封装所需的目录。"""
    asset_dir.mkdir(parents=True, exist_ok=True)
    master.save(asset_dir / "mac-app-icon.png", format="PNG", optimize=True)
    for size in SIZES:
        resized = master.resize((size, size), Image.Resampling.LANCZOS)
        resized.save(asset_dir / f"mac-icon-{size}.png", format="PNG", optimize=True)


def main() -> None:
    root = Path(__file__).resolve().parent.parent
    source = Path(sys.argv[1]).resolve() if len(sys.argv) > 1 else None
    if source is None or not source.is_file():
        raise SystemExit("用法：python tools/prepare_icon.py <图像生成器输出的 PNG>")

    write_assets(make_transparent(source), root / "tools" / "assets")
    print("已生成透明图标资源")


if __name__ == "__main__":
    main()
