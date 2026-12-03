"""粒子汇聚特效 v2

按反馈调整：
1. 编译窗口保留为背景（不再是一整片黑）
2. 粒子变小（1.3~3.0 -> 0.8~1.8）
3. 汇聚过程中加抖动（接近终点时高频微颤，像被"吸"过去）
4. 内部的线也参与汇聚：
   从主界面截图提取边缘 -> 采样成点 -> 这些点从四周飞入并组成界面
   最后与真实界面素材无缝对接
"""
import os
import math
import random
import json
import numpy as np
from PIL import Image, ImageDraw, ImageFilter, ImageOps

W, H = 1920, 1080
FPS = 60
DURATION = 17.033333 - 14.90
TOTAL_FRAMES = int(round(DURATION * FPS))

# 与真实界面尺寸一致
UI_W, UI_H = 1420, 880
UI_X = (W - UI_W) // 2
UI_Y = (H - UI_H) // 2 - 10

BG = (8, 10, 18)
ACCENT = (88, 166, 255)
HIGHLIGHT = (235, 245, 255)
EDGE_COLOR = (110, 180, 255)

random.seed(20261203)
np.random.seed(20261203)


def load_edge_points(max_points=1400):
    """从主界面截图提取边缘，返回归一化坐标的点集。"""
    im = Image.open('promo/assets/ui_fill.png').convert('RGB')
    im = im.resize((UI_W, UI_H), Image.LANCZOS)
    gray = ImageOps.grayscale(im)
    edges = gray.filter(ImageFilter.FIND_EDGES)
    arr = np.array(edges, dtype=np.uint8)

    ys, xs = np.where(arr > 55)
    if len(xs) == 0:
        return []

    idx = np.random.choice(len(xs), min(max_points, len(xs)), replace=False)

    pts = []
    for i in idx:
        # 加到屏幕坐标
        pts.append((UI_X + int(xs[i]), UI_Y + int(ys[i])))
    return pts


def rounded_rect_points(count):
    """窗口外框上的采样点。"""
    x0, y0 = UI_X, UI_Y
    x1, y1 = UI_X + UI_W, UI_Y + UI_H
    r = 12
    pts = []

    # 上/下边
    for i in range(count // 4):
        t = i / max(1, count // 4)
        pts.append((x0 + r + (x1 - x0 - 2 * r) * t, y0))
        pts.append((x0 + r + (x1 - x0 - 2 * r) * t, y1))
    # 左/右边
    for i in range(count // 8):
        t = i / max(1, count // 8)
        pts.append((x0, y0 + r + (y1 - y0 - 2 * r) * t))
        pts.append((x1, y0 + r + (y1 - y0 - 2 * r) * t))

    return pts


class P:
    __slots__ = ('sx', 'sy', 'ex', 'ey', 't0', 'dur', 'size',
                 'kind', 'arc', 'phase', 'freq', 'white')

    def __init__(self, sx, sy, ex, ey, t0, dur, size, kind, white):
        self.sx, self.sy = sx, sy
        self.ex, self.ey = ex, ey
        self.t0 = t0
        self.dur = dur
        self.size = size
        self.kind = kind          # 'frame' 或 'edge'
        self.white = white
        self.arc = random.uniform(-0.30, 0.30)
        self.phase = random.uniform(0, math.tau)
        self.freq = random.uniform(28, 55)


def build():
    frame_pts = rounded_rect_points(260)
    edge_pts = load_edge_points(1300)

    particles = []

    def make(ex, ey, kind):
        ang = random.uniform(0, math.tau)
        radius = random.uniform(760, 1350)
        sx = W / 2 + math.cos(ang) * radius
        sy = H / 2 + math.sin(ang) * radius * 0.72

        dist = math.hypot(ex - W / 2, ey - H / 2)
        base = 0.04 if kind == 'frame' else 0.16
        t0 = base + random.random() * 0.50 + (dist / 1300) * 0.22

        # 线点飞得快一点，让内部先成形
        dur = random.uniform(0.62, 0.92) if kind == 'edge' else random.uniform(0.70, 0.98)

        # 粒子明显变小
        size = random.uniform(0.9, 1.8) if kind == 'edge' else random.uniform(1.1, 2.0)

        white = random.random() < 0.18
        return P(sx, sy, ex, ey, t0, dur, size, kind, white)

    for ex, ey in frame_pts:
        particles.append(make(ex, ey, 'frame'))
    for ex, ey in edge_pts:
        particles.append(make(ex, ey, 'edge'))

    return particles


def ease_in_out(p):
    return 3 * p * p - 2 * p * p * p


def lerp(a, b, t):
    return a + (b - a) * t


def render(particles, frame, bg_img):
    t = frame / FPS
    img = bg_img.copy()
    d = ImageDraw.Draw(img, 'RGBA')

    # 增强背景的暗度，让粒子更突出
    dark = Image.new('RGBA', (W, H), (0, 0, 0, 0))
    dd = ImageDraw.Draw(dark)
    progress = min(1.0, t / DURATION)
    # 开始时压暗得多，随粒子汇聚逐渐恢复
    alpha = int(150 * (1.0 - progress) + 40)
    dd.rectangle([0, 0, W, H], fill=(4, 6, 12, alpha))
    img = Image.alpha_composite(img.convert('RGBA'), dark).convert('RGB')
    d = ImageDraw.Draw(img, 'RGBA')

    landed_frame = 0
    landed_edge = 0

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
        offset = math.sin(prog * math.pi) * length * 0.12 * p.arc
        x += nx * offset
        y += ny * offset

        # 抖动：越接近终点越明显，营造被吸住的张力
        if prog > 0.25 and prog < 1.0:
            jitter_amt = (prog - 0.25) / 0.75
            jitter_amt = jitter_amt * jitter_amt
            amp = 5.5 * jitter_amt
            x += math.sin(t * p.freq + p.phase) * amp
            y += math.cos(t * p.freq * 1.27 + p.phase * 1.7) * amp

        if prog >= 1.0:
            if p.kind == 'frame':
                landed_frame += 1
            else:
                landed_edge += 1

        # 拖尾
        if prog < 0.99 and p.kind == 'frame':
            for k in range(1, 4):
                tp = max(0.0, prog - k * 0.04)
                te = ease_in_out(tp)
                tx = lerp(p.sx, p.ex, te) + nx * math.sin(tp * math.pi) * length * 0.12 * p.arc
                ty = lerp(p.sy, p.ey, te) + ny * math.sin(tp * math.pi) * length * 0.12 * p.arc
                a = int(90 * (1 - k / 4))
                r = max(0.5, p.size * (1 - k * 0.2))
                d.ellipse([tx - r, ty - r, tx + r, ty + r],
                          fill=(ACCENT[0], ACCENT[1], ACCENT[2], a))

        # 主体
        if p.white:
            col = HIGHLIGHT
        elif p.kind == 'edge':
            col = EDGE_COLOR
        else:
            col = ACCENT

        a = 235 if prog >= 1.0 else int(150 + 85 * prog)
        r = p.size

        d.ellipse([x - r, y - r, x + r, y + r], fill=(col[0], col[1], col[2], a))

        # 抵达后轻微辉光
        if prog >= 1.0:
            r2 = r * 2.2
            d.ellipse([x - r2, y - r2, x + r2, y + r2],
                      fill=(col[0], col[1], col[2], 34))

    # ---- 边缘逐渐"连成线"：用已落地的点画细线组 ----
    edge_ratio = landed_edge / max(1, sum(1 for p in particles if p.kind == 'edge'))
    frame_ratio = landed_frame / max(1, sum(1 for p in particles if p.kind == 'frame'))

    # 外框发亮
    if frame_ratio > 0.55:
        la = min(1.0, (frame_ratio - 0.55) / 0.4)
        glow = Image.new('RGBA', (W, H), (0, 0, 0, 0))
        gd = ImageDraw.Draw(glow)
        for i in range(3):
            gd.rounded_rectangle(
                [UI_X - i * 2, UI_Y - i * 2, UI_X + UI_W + i * 2, UI_Y + UI_H + i * 2],
                radius=12 + i * 2,
                outline=(ACCENT[0], ACCENT[1], ACCENT[2], int(60 * la / (i + 1))),
                width=1 + i * 2)
        glow = glow.filter(ImageFilter.GaussianBlur(4))
        img = Image.alpha_composite(img.convert('RGBA'), glow).convert('RGB')
        d = ImageDraw.Draw(img, 'RGBA')

    # ---- 最后：真实界面淡入 ----
    # 关键：淡入前必须先铺一层实底盖住背后的代码窗口，
    # 否则代码与界面会叠在一起，画面脏。
    reveal = max(0.0, (t - 1.82) / 0.30)
    if reveal > 0:
        p = min(1.0, reveal)
        # 底：从透明渐变到完全不透明，遮住编译窗口
        mask = Image.new('L', (UI_W, UI_H), int(255 * p))
        ui = Image.open('promo/assets/ui_fill.png').convert('RGB')

        layer = Image.new('RGBA', (W, H), (0, 0, 0, 0))
        # 先用窗口底色盖住整个区域（含编译窗口的终端残留），再贴界面
        ld = ImageDraw.Draw(layer)
        ld.rectangle([UI_X, UI_Y, UI_X + UI_W, UI_Y + UI_H],
                     fill=(13, 17, 23, int(255 * p)))
        layer.paste(ui, (UI_X, UI_Y), mask)
        img = Image.alpha_composite(img.convert('RGBA'), layer).convert('RGB')

    img.save('promo/frames/fx2/f%05d.png' % frame, 'PNG')
    return frame_ratio, edge_ratio


def build_bg():
    """背景：编译窗口的最后一帧，压暗处理。"""
    src = 'promo/frames/real/f00894.png'
    if os.path.exists(src):
        img = Image.open(src).convert('RGB')
        # 压暗
        arr = np.array(img, dtype=np.float32) * 0.30
        img = Image.fromarray(arr.clip(0, 255).astype(np.uint8))
        return img
    return Image.new('RGB', (W, H), BG)


def main():
    os.makedirs('promo/frames/fx2', exist_ok=True)
    for f in os.listdir('promo/frames/fx2'):
        if f.endswith('.png'):
            os.remove(os.path.join('promo/frames/fx2', f))

    particles = build()
    bg = build_bg()

    nf = sum(1 for p in particles if p.kind == 'frame')
    ne = sum(1 for p in particles if p.kind == 'edge')
    print('粒子 %d 条（外框 %d + 内部线条 %d）  帧数 %d' % (len(particles), nf, ne, TOTAL_FRAMES))

    for f in range(TOTAL_FRAMES):
        fr, er = render(particles, f, bg)
        if f % 24 == 0:
            print('  %d/%d  t=%.2fs  外框 %.0f%%  线条 %.0f%%'
                  % (f, TOTAL_FRAMES, f / FPS, fr * 100, er * 100))

    print('完成')


if __name__ == '__main__':
    main()





