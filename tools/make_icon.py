"""将透明线稿图标的各尺寸封装为 Windows ICO。"""

from pathlib import Path
import struct
import sys


ICON_IMAGES = [
    (16, "mac-icon-16.png"),
    (32, "mac-icon-32.png"),
    (64, "mac-icon-64.png"),
    (128, "mac-icon-128.png"),
    (256, "mac-icon-256.png"),
]
PNG_SIGNATURE = b"\x89PNG\r\n\x1a\n"


def png_dimensions(data: bytes) -> tuple[int, int]:
    """读取 PNG 的宽高，避免封装错误尺寸的资源。"""
    if not data.startswith(PNG_SIGNATURE) or len(data) < 24:
        raise ValueError("图标资源不是有效的 PNG 文件")

    return struct.unpack(">II", data[16:24])


def make_ico(source_dir: Path, output_path: Path) -> None:
    """使用透明 PNG 尺寸，保留蓝色本地线条与绿色服务器线条。"""
    images: list[tuple[int, bytes]] = []
    for expected_size, filename in ICON_IMAGES:
        data = (source_dir / filename).read_bytes()
        width, height = png_dimensions(data)
        if (width, height) != (expected_size, expected_size):
            raise ValueError(
                f"{filename} 尺寸为 {width}x{height}，预期 {expected_size}x{expected_size}")
        images.append((expected_size, data))

    header_size = 6 + 16 * len(images)
    entries = []
    offset = header_size
    for size, data in images:
        entries.append(
            struct.pack(
                "<BBBBHHII",
                0 if size == 256 else size,
                0 if size == 256 else size,
                0,
                0,
                1,
                32,
                len(data),
                offset,
            )
        )
        offset += len(data)

    output_path.parent.mkdir(parents=True, exist_ok=True)
    output_path.write_bytes(
        struct.pack("<HHH", 0, 1, len(images))
        + b"".join(entries)
        + b"".join(data for _, data in images)
    )
    print(f"已生成 {output_path}（含 {len(images)} 个尺寸）")


if __name__ == "__main__":
    root = Path(__file__).resolve().parent.parent
    source_dir = Path(sys.argv[1]).resolve() if len(sys.argv) > 1 else root / "tools" / "assets"
    output = root / "src" / "ServerSync.App" / "Resources" / "app.ico"

    if not source_dir.is_dir():
        raise SystemExit(f"找不到 Mac 图标资源目录：{source_dir}")

    make_ico(source_dir, output)
