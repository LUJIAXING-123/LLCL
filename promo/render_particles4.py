"""粒子汇聚特效 v4

修正方向：
- 粒子形态按「参考图」来：包含内部结构（导航栏、卡片、按钮、文字边缘），
  不再只是给代码窗口描一圈边框
- 轮廓整体略微外扩，避免和代码窗口边缘完全重合
- 背景保持编译窗口原样，不压暗
- 只画粒子，不放参考图
- 保留抖动
"""
import os
import math
import random
import numpy as np
from PIL import Image, ImageDraw, ImageFilter, ImageOps

W, H = 1920, 1080
FPS = 60
DURATION = 17.033333 - 14.90
TYPING_FRAMES = int(round(14.90 * FPS))   # 编译段从这一帧开始
TOTAL_FRAMES = int(round(DURATION * FPS))

# 参考图对应的界面尺寸（按真实比例 2386:1415）
REF_W, REF_H = 1420, 842
# 粒子轮廓外扩比例，避免与代码窗口边缘重合
SCALE = 1.075

WIN_W = int(REF_W * SCALE)
WIN_H = int(REF_H * SCALE)
WIN_X = (W - WIN_W) // 2
WIN_Y = (H - WIN_H) // 2 - 10

ACCENT = (88, 166, 255)
HIGHLIGHT = (235, 245, 255)
INNER = (120, 190, 255)

random.seed(20261203)
np.random.seed(20261203)


def extract_points():
    """从参考图提取边缘点：外框 + 内部结构。"""
    im = Image.open('promo/assets/main_ui.png').convert('RGB')
    im = im.resize((WIN_W, WIN_H), Image.LANCZOS)
    gray = ImageOps.grayscale(im)
    edges = gray.filter(ImageFilter.FIND_EDGES)
    arr = np.array(edges, dtype=np.uint8)

    ys, xs = np.where(arr > 60)
    total = len(xs)
    if total == 0:
        return [], []

    # 内部点：随机采样，保留结构感
    n_inner = min(1100, total)
    idx = np.random.choice(total, n_inner, replace=False)
    inner = [(WIN_X + int(xs[i]), WIN_Y + int(ys[i])) for i in idx]

    # 外框点：沿边界均匀取
    frame = []
    per = 70
    for i in range(per):
        t = i / per
        # 上下
        frame.append((WIN_X + WIN_W * t, WIN_Y))
        frame.append((WIN_X + WIN_W * t, WIN_Y + WIN_H))
        # 左右
        frame.append((WIN_X, WIN_Y + WIN_H * t))
        frame.append((WIN_X + WIN_W, WIN_Y + WIN_H * t))

    return frame, inner


class P:
    __slots__ = ('sx', 'sy', 'ex', 'ey', 't0', 'dur', 'size', 'kind',
                 'arc', 'phase', 'freq', 'white')

    def __init__(self, sx, sy, ex, ey, t0, dur, size, kind, white):
        self.sx, self.sy = sx, sy
        self.ex, self.ey = ex, ey
        self.t0 = t0
        self.dur = dur
        self.size = size
        self.kind = kind
        self.white = white
        self.arc = random.uniform(-0.20, 0.20)
        self.phase = random.uniform(0, math.tau)
        self.freq = random.uniform(26, 50)


def build():
    frame_pts, inner_pts = extract_points()
    particles = []

    def make(ex, ey, kind):
        ang = random.uniform(0, math.tau)
        radius = random.uniform(720, 1280)
        sx = W / 2 + math.cos(ang) * radius
        sy = H / 2 + math.sin(ang) * radius * 0.74

        dist = math.hypot(ex - W / 2, ey - H / 2)
        base = 0.03 if kind == 'frame' else 0.10
        t0 = base + random.random() * 0.32 + (dist / 1300) * 0.14
        # 飞行时长拉长到约 1.1~1.5 秒，让汇聚铺满整段，不急
        dur = random.uniform(1.12, 1.48) if kind == 'frame' else random.uniform(1.05, 1.42)
        size = random.uniform(1.0, 1.9) if kind == 'frame' else random.uniform(0.8, 1.5)
        white = random.random() < 0.18
        return P(sx, sy, ex, ey, t0, dur, size, kind, white)

    for ex, ey in frame_pts:
        particles.append(make(ex, ey, 'frame'))
    for ex, ey in inner_pts:
        particles.append(make(ex, ey, 'inner'))

    return particles


def ease_in_out(p):
    return 3 * p * p - 2 * p * p * p


def lerp(a, b, t):
    return a + (b - a) * t


def render(particles, frame, bg_img=None):
    t = frame / FPS
    # 关键：每帧都取「同一时刻」的编译帧作背景，
    # 这样日志逐行出现的效果会保留，粒子只是叠在上面。
    # 之前用一张固定的末帧，等于把逐行效果抹掉了。
    real_idx = TYPING_FRAMES + frame
    path = 'promo/frames/real/f%05d.png' % real_idx
    if os.path.exists(path):
        img = Image.open(path).convert('RGB')
    else:
        img = bg_img.copy() if bg_img is not None else Image.new('RGB', (W, H), (8, 10, 18))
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

        dx, dy = p.ex - p.sx, p.ey - p.sy
        length = math.hypot(dx, dy) or 1
        nx, ny = -dy / length, dx / length
        arc = math.sin(prog * math.pi) * length * 0.10 * p.arc
        x += nx * arc
        y += ny * arc

        # 抖动
        if prog > 0.45:
            k = (prog - 0.45) / 0.55
            k = k * k
            amp = 6.0 * k
            x += math.sin(t * p.freq + p.phase) * amp
            y += math.cos(t * p.freq * 1.31 + p.phase * 1.7) * amp

        if prog >= 1.0:
            landed += 1

        # 拖尾（只给边框点，内部点太密会糊）
        if prog < 0.99 and p.kind == 'frame':
            for k in range(1, 4):
                tp = max(0.0, prog - k * 0.055)
                te = ease_in_out(tp)
                tx = lerp(p.sx, p.ex, te) + nx * math.sin(tp * math.pi) * length * 0.10 * p.arc
                ty = lerp(p.sy, p.ey, te) + ny * math.sin(tp * math.pi) * length * 0.10 * p.arc
                a = int(75 * (1 - k / 4))
                r = max(0.5, p.size * (1 - k * 0.22))
                d.ellipse([tx - r, ty - r, tx + r, ty + r],
                          fill=(ACCENT[0], ACCENT[1], ACCENT[2], a))

        if p.white:
            col = HIGHLIGHT
        elif p.kind == 'inner':
            col = INNER
        else:
            col = ACCENT

        a = 235 if prog >= 1.0 else int(130 + 100 * prog)
        r = p.size
        d.ellipse([x - r, y - r, x + r, y + r], fill=(col[0], col[1], col[2], a))

        if prog >= 1.0:
            r2 = r * 2.2
            d.ellipse([x - r2, y - r2, x + r2, y + r2],
                      fill=(col[0], col[1], col[2], 32))

    # 边框辉光
    ratio = landed / max(1, len(particles))
    if ratio > 0.50:
        la = min(1.0, (ratio - 0.50) / 0.40)
        glow = Image.new('RGBA', (W, H), (0, 0, 0, 0))
        gd = ImageDraw.Draw(glow)
        for i in range(3):
            gd.rounded_rectangle(
                [WIN_X - i * 2, WIN_Y - i * 2, WIN_X + WIN_W + i * 2, WIN_Y + WIN_H + i * 2],
                radius=14 + i * 2,
                outline=(ACCENT[0], ACCENT[1], ACCENT[2], int(58 * la / (i + 1))),
                width=1 + i * 2)
        glow = glow.filter(ImageFilter.GaussianBlur(5))
        img = Image.alpha_composite(img.convert('RGBA'), glow).convert('RGB')

    img.save('promo/frames/fx4/f%05d.png' % frame, 'PNG')
    return ratio


def main():
    os.makedirs('promo/frames/fx4', exist_ok=True)
    for f in os.listdir('promo/frames/fx4'):
        if f.endswith('.png'):
            os.remove(os.path.join('promo/frames/fx4', f))

    # 用编译段「最后一帧」作背景：此时日志已全部输出完
    # 之前用的是第一帧 f00894，那一刻 elapsed=0，日志还没开始，所以画面空白
    # 背景改为逐帧读取，这里只做存在性校验
    first = 'promo/frames/real/f%05d.png' % TYPING_FRAMES
    if not os.path.exists(first):
        print('缺少编译段帧，请先运行 render_seg.py')
        return

    particles = build()
    nf = sum(1 for p in particles if p.kind == 'frame')
    ni = sum(1 for p in particles if p.kind == 'inner')
    print('粒子 %d 条（外框 %d + 内部 %d）' % (len(particles), nf, ni))
    print('粒子轮廓 %dx%d（参考图 %dx%d，外扩 %.1f%%）'
          % (WIN_W, WIN_H, REF_W, REF_H, (SCALE - 1) * 100))

    for f in range(TOTAL_FRAMES):
        r = render(particles, f)
        if f % 24 == 0:
            print('  %d/%d  t=%.2fs  落地 %.0f%%' % (f, TOTAL_FRAMES, f / FPS, r * 100))

    print('完成')


if __name__ == '__main__':
    main()



