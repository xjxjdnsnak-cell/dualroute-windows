from pathlib import Path

from PIL import Image, ImageDraw


image = Image.new("RGBA", (256, 256))
draw = ImageDraw.Draw(image)
draw.rounded_rectangle((12, 12, 244, 244), radius=59, fill="#1d3b3b", outline="#4c8980", width=6)
for points, accent in [
    ([(59, 92), (197, 92), (165, 60)], "#65e3c9"),
    ([(197, 161), (59, 161), (91, 193)], "#beaaff"),
]:
    tip = points[1]
    feather = (points[2][0], 2 * tip[1] - points[2][1])
    draw.line(points, fill=accent, width=14, joint="curve")
    draw.line([tip, feather], fill=accent, width=14)
    for x, y in [*points, feather]:
        draw.ellipse((x - 7, y - 7, x + 7, y + 7), fill=accent)

image.save(Path(__file__).with_name("DualRoute.ico"), sizes=[(16, 16), (24, 24), (32, 32), (48, 48), (64, 64), (128, 128), (256, 256)])
