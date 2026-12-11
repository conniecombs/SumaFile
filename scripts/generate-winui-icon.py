from __future__ import annotations

from pathlib import Path

from PIL import Image, ImageChops, ImageDraw, ImageFilter


ROOT = Path(__file__).resolve().parents[1]
BASE_ICON = ROOT / "base_icon.png"
WINUI_ICON = ROOT / "packaging" / "winui" / "icon.ico"
SIZE = 1024
GRID = 128.0
SCALE = 32  # 128 * 32 = 4096x4096 supersampled canvas
CANVAS = int(GRID * SCALE)


def rgba(hex_color: str, alpha: int = 255) -> tuple[int, int, int, int]:
    value = hex_color.lstrip("#")
    return (
        int(value[0:2], 16),
        int(value[2:4], 16),
        int(value[4:6], 16),
        alpha,
    )


def sc(value: float) -> int:
    return int(round(value * SCALE))


def linear_gradient(
    size: tuple[int, int],
    p0: tuple[float, float],
    p1: tuple[float, float],
    stops: list[tuple[float, tuple[int, int, int, int]]],
) -> Image.Image:
    """Render a smooth diagonal linear gradient across `size`."""
    w, h = size
    dx = p1[0] - p0[0]
    dy = p1[1] - p0[1]
    denom = max(1e-6, dx * dx + dy * dy)

    # Compute at 1/8th resolution and bicubic-upscale for fast, band-free gradients.
    gw = max(2, w // 8)
    gh = max(2, h // 8)
    small = Image.new("RGBA", (gw, gh))
    px = small.load()
    sx = w / gw
    sy = h / gh

    for y in range(gh):
        cy = (y + 0.5) * sy
        for x in range(gw):
            cx = (x + 0.5) * sx
            t = ((cx - p0[0]) * dx + (cy - p0[1]) * dy) / denom
            t = max(0.0, min(1.0, t))
            color = stops[-1][1]
            for idx in range(len(stops) - 1):
                t0, c0 = stops[idx]
                t1, c1 = stops[idx + 1]
                if t <= t1:
                    local = 0.0 if t1 <= t0 else (t - t0) / (t1 - t0)
                    color = tuple(
                        int(round(c0[ch] * (1.0 - local) + c1[ch] * local))
                        for ch in range(4)
                    )
                    break
            px[x, y] = color

    return small.resize((w, h), Image.Resampling.BICUBIC)


def build_upper_pane_mask() -> Image.Image:
    """Upper interlocking S-pane on the 128x128 design grid."""
    mask = Image.new("L", (CANVAS, CANVAS), 0)
    draw = ImageDraw.Draw(mask)

    # Outer silhouette: top-left R=24 curve (14,16..60), top bar (14..108, 16..50)
    draw.pieslice((sc(14), sc(16), sc(62), sc(64)), 180, 270, fill=255)
    draw.rounded_rectangle((sc(30), sc(16), sc(108), sc(50)), radius=sc(13), fill=255)
    draw.rounded_rectangle((sc(14), sc(34), sc(38), sc(60)), radius=sc(8), fill=255)
    draw.rectangle((sc(14), sc(38), sc(46), sc(50)), fill=255)

    # Smooth concave inner fillet around (38, 50) with radius 8:
    # Fill corner wedge (38..46, 50..58) then punch circle at (46, 58) r=8.
    wedge = Image.new("L", (CANVAS, CANVAS), 0)
    wdraw = ImageDraw.Draw(wedge)
    wdraw.rectangle((sc(38), sc(50), sc(46), sc(58)), fill=255)
    wdraw.ellipse((sc(38), sc(50), sc(54), sc(66)), fill=0)
    mask = ImageChops.lighter(mask, wedge)
    return mask


def rotate_180(mask: Image.Image) -> Image.Image:
    return mask.transpose(Image.Transpose.ROTATE_180)


def build_copper_bar_mask() -> Image.Image:
    mask = Image.new("L", (CANVAS, CANVAS), 0)
    draw = ImageDraw.Draw(mask)
    draw.rounded_rectangle((sc(34), sc(56), sc(94), sc(72)), radius=sc(8), fill=255)
    return mask


def composite_shape(
    canvas: Image.Image,
    mask: Image.Image,
    p0: tuple[float, float],
    p1: tuple[float, float],
    stops: list[tuple[float, tuple[int, int, int, int]]],
    shadow_offset: float = 3.5,
    shadow_blur: float = 4.2,
    shadow_alpha: int = 72,
) -> None:
    # Unclipped soft drop shadow on full-size padded canvas.
    shadow_alpha_mask = mask.point(lambda a: (a * shadow_alpha) // 255)
    blurred = shadow_alpha_mask.filter(ImageFilter.GaussianBlur(sc(shadow_blur)))
    shadow_layer = Image.new("RGBA", (CANVAS, CANVAS), (8, 12, 22, 255))
    shadow_layer.putalpha(blurred)
    shifted = Image.new("RGBA", (CANVAS, CANVAS), (0, 0, 0, 0))
    shifted.paste(shadow_layer, (0, sc(shadow_offset)))
    canvas.alpha_composite(shifted)

    # Main gradient fill.
    grad = linear_gradient(
        (CANVAS, CANVAS),
        (sc(p0[0]), sc(p0[1])),
        (sc(p1[0]), sc(p1[1])),
        stops,
    )
    grad.putalpha(mask)
    canvas.alpha_composite(grad)


def draw_icon() -> Image.Image:
    canvas = Image.new("RGBA", (CANVAS, CANVAS), (0, 0, 0, 0))

    upper_mask = build_upper_pane_mask()
    lower_mask = rotate_180(upper_mask)
    bar_mask = build_copper_bar_mask()

    # Upper S-pane: luminous WinUI sky -> rich cobalt blue
    composite_shape(
        canvas,
        upper_mask,
        (16.0, 16.0),
        (104.0, 62.0),
        [
            (0.0, rgba("#93C5FD")),
            (0.45, rgba("#3B82F6")),
            (1.0, rgba("#1D4ED8")),
        ],
    )

    # Lower S-pane: electric blue -> deep midnight sapphire
    composite_shape(
        canvas,
        lower_mask,
        (24.0, 66.0),
        (112.0, 112.0),
        [
            (0.0, rgba("#60A5FA")),
            (0.5, rgba("#2563EB")),
            (1.0, rgba("#172554")),
        ],
    )

    # Interlocking Rust copper transfer bar
    composite_shape(
        canvas,
        bar_mask,
        (34.0, 56.0),
        (94.0, 72.0),
        [
            (0.0, rgba("#FDBA74")),
            (0.48, rgba("#F97316")),
            (1.0, rgba("#C2410C")),
        ],
        shadow_offset=2.6,
        shadow_blur=3.2,
        shadow_alpha=92,
    )

    return canvas.resize((SIZE, SIZE), Image.Resampling.LANCZOS)


def main() -> None:
    icon = draw_icon()
    BASE_ICON.parent.mkdir(parents=True, exist_ok=True)
    WINUI_ICON.parent.mkdir(parents=True, exist_ok=True)
    icon.save(BASE_ICON)
    icon.save(
        WINUI_ICON,
        format="ICO",
        sizes=[(256, 256), (128, 128), (64, 64), (48, 48), (32, 32), (24, 24), (16, 16)],
    )
    print(f"Wrote {BASE_ICON}")
    print(f"Wrote {WINUI_ICON}")


if __name__ == "__main__":
    main()
