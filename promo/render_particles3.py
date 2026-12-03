"""粒子汇聚特效 v3

按最终反馈调整：
1. 背景不压暗 —— 保持编译界面的原样，粒子直接叠加在上面
2. 不使用主界面截图 —— 那张图只是参考，不放进来
3. 粒子汇聚成窗口轮廓，抖动保持
4. 结尾：轮廓成形后定格，等后续接素材
"""
import os
import math
import random
import numpy as np
from PIL import Image, ImageDraw, ImageFilter

W, H = 1920, 1080
FPS = 60
DURATION = 17.033333 - 14.90
TOTAL_FRAMES = int(round(DURATION * FPS))

# 窗口轮廓（与编译窗口完全一致）
WIN_W, WIN_H = 1420, 880
WIN_X = (W - WIN_W) // 2
WIN_Y = (H - WIN_H) // 2 - 10

ACCENT = (88, 166, 255)
HIGHLIGHT = (235, 245, 255)

random.seed(20261203)


def outline_points(count):
    """圆角矩形边框上的采样点。"""
    x0, y0 = WIN_X, WIN_Y
    x1, y1 = WIN_X + WIN_W, WIN_Y + WIN_H
    r = 12
    pts = []

    # 上下边（长边，多给点）
    n_h = count // 3
    for i in range(n_h):
        t = i / n_h
        pts.append((x0 + r + (x1 - x0 - 2 * r) * t, y0))
        pts.append((x0 + r + (x1 - x0 - 2 * r) * t, y1))

    # 左右边
    n_v = count // 8
    for i in range(n_v):
        t = i / n_v
        pts.append((x0, y0 + r + (y1 - y0 - 2 * r) * t))
        pts.append((x1, y0 + r + (y1 - y0 - 2 * r) * t))

    # 四角圆弧
    corners = [
        (x0 + r, y0 + r, 180, 270),
        (x1 - r, y0 + r, 270, 360),
        (x1 - r, y1 - r, 0, 90),
        (x0 + r, y1 - r, 90, 180),
    ]
    n_c = max(3, count // 40)
    for cx, cy, a0, a1 in corners:
        for i in range(n_c):
            ang = math.radians(a0 + (a1 - a0) * i / n_c)
            pts.append((cx + r * math.cos(ang), cy + r * math.sin(ang)))

    return pts


class P:
    __slots__ = ('sx', 'sy', 'ex', 'ey', 't0', 'dur', 'size', 'white',
                 'arc', 'phase', 'freq', 'jphase')

    def __init__(self, sx, sy, ex, ey, t0, dur, size, white):
        self.sx, self.sy = sx, sy
        self.ex, self.ey = ex, ey
        self.t0 = t0
        self.dur = dur
        self.size = size
        self.white = white
        self.arc = random.uniform(-0.22, 0.22)
        self.phase = random.uniform(0, math.tau)
        self.freq = random.uniform(26, 52)
        self.jphase = random.uniform(0, math.tau)


def build():
    pts = outline_points(560)
    particles = []

    for ex, ey in pts:
        ang = random.uniform(0, math.tau)
        radius = random.uniform(700, 1250)
        sx = W / 2 + math.cos(ang) * radius
        sy = H / 2 + math.sin(ang) * radius * 0.74

        dist = math.hypot(ex - W / 2, ey - H / 2)
        t0 = 0.06 + random.random() * 0.52 + (dist / 1300) * 0.20
        dur = random.uniform(0.68, 0.95)
        size = random.uniform(0.9, 1.7)
        white = random.random() < 0.20

        particles.append(P(sx, sy, ex, ey, t0, dur, size, white))

    return particles


def ease_in_out(p):
    return 3 * p * p - 2 * p * p * p


def lerp(a, b, t):
    return a + (b - a) * t


def render(particles, frame, bg_img):
    t = frame / FPS
    img = bg_img.copy()
    d = ImageDraw.Draw(img, 'RGBA')

    landed = 0

    for p in particles:
        local = t - p.t0
        if local < 0:
            continue

        prog = min(1.0, local / p.dur)
        e = ease_in_out(prog)

        x = lerp(p.sx, p.ex, e)
        y = lerp(p.sy, p.ey, e)

        # 弧线
        dx, dy = p.ex - p.sx, p.ey - p.sy
        length = math.hypot(dx, dy) or 1
        nx, ny = -dy / length, dx / length
        arc_off = math.sin(prog * math.pi) * length * 0.10 * p.arc
        x += nx * arc_off
        y += ny * arc_off

        # 抖动：越接近终点越强，模拟被吸住的颤动
        if prog > 0.20:
            k = (prog - 0.20) / 0.80
            k = k * k
            amp = 7.0 * k
            x += math.sin(t * p.freq + p.phase) * amp
            y += math.cos(t * p.freq * 1.31 + p.phase * 1.7) * amp

        if prog >= 1.0:
            landed += 1

        # 拖尾
        if prog < 0.99:
            for k in range(1, 4):
                tp = max(0.0, prog - k * 0.045)
                te = ease_in_out(tp)
                tx = lerp(p.sx, p.ex, te) + nx * math.sin(tp * math.pi) * length * 0.10 * p.arc
                ty = lerp(p.sy, p.ey, te) + ny * math.sin(tp * math.pi) * length * 0.10 * p.arc
                a = int(80 * (1 - k / 4))
                r = max(0.5, p.size * (1 - k * 0.22))
                d.ellipse([tx - r, ty - r, tx + r, ty + r],
                          fill=(ACCENT[0], ACCENT[1], ACCENT[2], a))

        col = HIGHLIGHT if p.white else ACCENT
        a = 240 if prog >= 1.0 else int(140 + 95 * prog)
        r = p.size

        d.ellipse([x - r, y - r, x + r, y + r], fill=(col[0], col[1], col[2], a))

        if prog >= 1.0:
            r2 = r * 2.4
            d.ellipse([x - r2, y - r2, x + r2, y + r2],
                      fill=(col[0], col[1], col[2], 38))

    # 轮廓成形：全部落地后画一圈辉光
    ratio = landed / max(1, len(particles))
    if ratio > 0.60:
        la = min(1.0, (ratio - 0.60) / 0.35)
        glow = Image.new('RGBA', (W, H), (0, 0, 0, 0))
        gd = ImageDraw.Draw(glow)
        for i in range(3):
            gd.rounded_rectangle(
                [WIN_X - i * 2, WIN_Y - i * 2, WIN_X + WIN_W + i * 2, WIN_Y + WIN_H + i * 2],
                radius=12 + i * 2,
                outline=(ACCENT[0], ACCENT[1], ACCENT[2], int(65 * la / (i + 1))),
                width=1 + i * 2)
        glow = glow.filter(ImageFilter.GaussianBlur(4))
        img = Image.alpha_composite(img.convert('RGBA'), glow).convert('RGB')

    img.save('promo/frames/fx3/f%05d.png' % frame, 'PNG')
    return ratio


def main():
    os.makedirs('promo/frames/fx3', exist_ok=True)
    for f in os.listdir('promo/frames/fx3'):
        if f.endswith('.png'):
            os.remove(os.path.join('promo/frames/fx3', f))

    # 背景 = 编译窗口最后一帧，不做任何压暗
    src = 'promo/frames/real/f00894.png'
    if not os.path.exists(src):
        print('缺少编译窗口末帧，请先运行 render_seg.py')
        return
    bg = Image.open(src).convert('RGB')

    particles = build()
    print('粒子 %d 条  帧数 %d  时长 %.2fs  背景不压暗'
          % (len(particles), TOTAL_FRAMES, DURATION))

    for f in range(TOTAL_FRAMES):
        r = render(particles, f, bg)
        if f % 24 == 0:
            print('  %d/%d  t=%.2fs  落地 %.0f%%' % (f, TOTAL_FRAMES, f / FPS, r * 100))

    print('完成')


if __name__ == '__main__':
    main()
