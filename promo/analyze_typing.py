"""分析用户录制的键盘声，提取每次敲击的时刻。

有了真实敲击时刻，就能让画面里的打字动画跟着你的节奏走，
而不是我随便定一个匀速速度。
"""
import struct
import math
import json

RATE = 8000
WIN = 40      # 5ms
HOP = 20      # 2.5ms


def load(path):
    with open(path, 'rb') as f:
        data = f.read()
    n = len(data) // 2
    return struct.unpack('<%dh' % n, data[:n * 2]), n


def envelope(samples):
    env, i, n = [], 0, len(samples)
    while i + WIN <= n:
        acc = 0
        for j in range(i, i + WIN):
            v = samples[j]
            acc += v * v
        env.append(math.sqrt(acc / WIN))
        i += HOP
    return env


def detect_hits(env, min_gap_s=0.035):
    """检测敲击：能量突然上升的点。

    键盘敲击是极短的冲击，所以用「正向差值」再加绝对阈值，
    比单纯包络峰值更准。
    """
    n = len(env)
    onset = [0.0] * n
    for i in range(1, n):
        d = env[i] - env[i - 1]
        onset[i] = d if d > 0 else 0.0

    # 自适应阈值：留出底噪
    s = sorted(onset)
    p95 = s[int(len(s) * 0.95)]
    p50 = s[int(len(s) * 0.50)]
    thresh = max(p50 * 3.0, p95 * 0.12)

    min_gap = int(min_gap_s * RATE / HOP)
    hits, last = [], -10**9

    for i in range(1, n - 1):
        if onset[i] < thresh:
            continue
        if onset[i] >= onset[i - 1] and onset[i] >= onset[i + 1]:
            if i - last < min_gap:
                if hits and onset[i] > onset[hits[-1]]:
                    hits[-1] = i
                    last = i
                continue
            hits.append(i)
            last = i

    return [(h * HOP / RATE, onset[h]) for h in hits], thresh


def main():
    samples, n = load('promo/analysis/typing.raw')
    duration = n / RATE
    env = envelope(samples)
    hits, thresh = detect_hits(env)

    print('时长 %.2fs  检测到敲击 %d 次  阈值 %.1f' % (duration, len(hits), thresh))

    if not hits:
        print('未检测到敲击')
        return

    times = [round(t, 3) for t, _ in hits]
    strengths = [s for _, s in hits]

    # 间隔统计
    gaps = []
    for i in range(1, len(times)):
        g = times[i] - times[i - 1]
        if 0.02 <= g <= 1.0:
            gaps.append(g)

    if gaps:
        gaps_sorted = sorted(gaps)
        median = gaps_sorted[len(gaps_sorted) // 2]
        print('按键间隔：中位数 %.0f ms  最快 %.0f ms  最慢 %.0f ms'
              % (median * 1000, min(gaps) * 1000, max(gaps) * 1000))
        print('平均 %.1f 键/秒' % (1.0 / (sum(gaps) / len(gaps))))

    print('\n前 30 次敲击时刻：')
    for i, t in enumerate(times[:30]):
        print('  %6.3fs' % t, end='')
        if (i + 1) % 6 == 0:
            print()

    # 找长停顿（>0.5s），判断是不是分段敲
    pauses = []
    for i in range(1, len(times)):
        g = times[i] - times[i - 1]
        if g > 0.5:
            pauses.append((round(times[i - 1], 3), round(times[i], 3), round(g, 2)))

    if pauses:
        print('\n长停顿（>0.5s）：')
        for a, b, g in pauses:
            print('  %.2fs → %.2fs  停 %.2fs' % (a, b, g))

    out = {
        'duration': round(duration, 3),
        'hit_count': len(times),
        'hits': times,
        'strengths': [round(s, 1) for s in strengths],
        'pauses': pauses,
    }
    with open('promo/analysis/typing_hits.json', 'w', encoding='utf-8') as fp:
        json.dump(out, fp, indent=2)
    print('\n已写入 promo/analysis/typing_hits.json')


if __name__ == '__main__':
    main()
