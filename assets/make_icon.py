# -*- coding: utf-8 -*-
"""生成 CodexQuotaAutopilot 应用图标（多尺寸 ICO），仅依赖 Pillow。"""
from pathlib import Path
from PIL import Image, ImageDraw

OUT = Path(__file__).resolve().parent / "CodexQuotaAutopilot.ico"
S = 1024  # 4 倍超采样

img = Image.new("RGBA", (S, S), (0, 0, 0, 0))
d = ImageDraw.Draw(img)

# 深色圆角底板
d.rounded_rectangle((24, 24, S - 24, S - 24), radius=220, fill=(18, 24, 38, 255), outline=(48, 60, 84, 255), width=20)

# 额度环形表盘：橙色主弧 + 暗色缺口
box = (150, 150, S - 150, S - 150)
d.arc(box, start=135, end=405, fill=(253, 139, 78, 255), width=86)
d.arc(box, start=45, end=135, fill=(52, 64, 88, 255), width=86)

# 环内三条额度柱（5 小时 / 每周 / 今日）
bar_x = [340, 470, 600]
bar_top = [430, 360, 490]
bar_color = [(86, 211, 102, 255), (253, 186, 116, 255), (86, 211, 102, 255)]
for x, top, color in zip(bar_x, bar_top, bar_color):
    d.rounded_rectangle((x, top, x + 84, 700), radius=34, fill=color)

# 底部基线
d.rounded_rectangle((320, 726, 704, 758), radius=16, fill=(148, 163, 190, 255))

sizes = [(256, 256), (128, 128), (64, 64), (48, 48), (32, 32), (16, 16)]
resized = []
for size in sizes:
    layer = img.resize(size, Image.Resampling.LANCZOS)
    resized.append(layer)

resized[0].save(OUT, format="ICO", sizes=sizes)
# ICO 中 Pillow 会按需重新缩放，逐帧写入以保证各尺寸清晰
png_preview = Path(__file__).resolve().parent / "icon_preview.png"
resized[0].save(png_preview)
print("Generated:", OUT, "and preview:", png_preview)
