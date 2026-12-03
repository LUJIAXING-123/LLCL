"""生成编译成功的提示音（两段上行音 + 轻微混响）。"""
import struct, math, os

RATE = 48000

def write_wav(path, samples):
    n = len(samples)
    with open(path, 'wb') as f:
        f.write(b'RIFF'); f.write(struct.pack('<I', 36 + n*2))
        f.write(b'WAVEfmt '); f.write(struct.pack('<IHHIIHH', 16, 1, 1, RATE, RATE*2, 2, 16))
        f.write(b'data'); f.write(struct.pack('<I', n*2))
        for s in samples:
            v = int(max(-1.0, min(1.0, s)) * 32767)
            f.write(struct.pack('<h', v))

def bell(freq, dur, amp, decay):
    """钟琴音色：基频 + 二次谐波 + 三次谐波，指数衰减。"""
    n = int(RATE * dur)
    out = [0.0] * n
    for i in range(n):
        t = i / RATE
        env = math.exp(-t * decay)
        # 起音极快，避免咔哒
        attack = min(1.0, t / 0.004)
        s = (math.sin(2*math.pi*freq*t) * 1.00
             + math.sin(2*math.pi*freq*2*t) * 0.28
             + math.sin(2*math.pi*freq*3*t) * 0.10)
        out[i] = s * env * attack * amp
    return out

def mix(buf, clip, at, gain=1.0):
    for i, v in enumerate(clip):
        j = at + i
        if 0 <= j < len(buf):
            buf[j] += v * gain

# "ding-ding"：两个上行音，像 IDE 的构建成功提示
total = int(RATE * 1.6)
buf = [0.0] * total

# 第一声 880Hz (A5)
mix(buf, bell(880, 0.55, 0.55, 6.5), 0)
# 第二声 1318.5Hz (E6)，稍晚一点，形成"上行"
mix(buf, bell(1318.5, 0.75, 0.48, 5.0), int(0.10 * RATE))

# 轻微房间混响（短延迟叠加）
delay = int(0.055 * RATE)
wet = buf[:]
for i in range(total):
    if i >= delay:
        wet[i] += buf[i-delay] * 0.22
for i in range(total):
    if i >= delay*2:
        wet[i] += buf[i-delay*2] * 0.09

# 归一化到 -3dBFS
peak = max(abs(v) for v in wet) or 1.0
scale = 0.71 / peak
out = [v * scale for v in wet]

# 尾部淡出
fade = int(0.12 * RATE)
for i in range(fade):
    out[len(out)-1-i] *= i / fade

write_wav('promo/audio/ding.wav', out)
print('已生成 ding.wav  %.0f ms  %.1f KB' % (total/RATE*1000, os.path.getsize('promo/audio/ding.wav')/1024))
