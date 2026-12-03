"""代码动画最终版：打字到点位1(14.90s)，编译到点位2(17.03s)。

时间轴
  0.00 ~ 0.53s    开场留白（光标闪烁）
  0.53 ~ 14.90s   打字（跟随真实键盘录音的 212 次敲击）
  14.90 ~ 17.03s  编译 + 终端日志展开（特效在此段开始铺，由后续合成叠加）

点位含义（来自卡点表行号）
  点位1 = 14.90s = 14s+54f
  点位2 = 17.03s = 17s+2f
"""
import os
import json
import shutil
from PIL import Image, ImageDraw, ImageFont, ImageFilter

W, H = 1920, 1080
FPS = 60

WP_TOP = (18, 20, 34)
WP_BOT = (8, 10, 18)

WIN_W, WIN_H = 1420, 880
WIN_X = (W - WIN_W) // 2
WIN_Y = (H - WIN_H) // 2 - 10
WIN_BG = (13, 17, 23)
TITLE_H = 44
TITLE_BG = (22, 27, 34)

FG = (201, 209, 217)
LINENO = (72, 79, 88)
CURSOR = (88, 166, 255)
GUTTER_BG = (17, 22, 27)
LINE_BG = (22, 27, 34)

TERM_BG = (10, 13, 18)
TERM_HEAD = (18, 22, 30)
LOG_INFO = (139, 148, 158)
LOG_OK = (63, 185, 80)
LOG_CMD = (88, 166, 255)
LOG_PATH = (121, 192, 255)

C = {
    'kw':   (255, 123, 114),
    'type': (255, 166, 87),
    'str':  (165, 214, 255),
    'num':  (121, 192, 255),
    'cmt':  (139, 148, 158),
    'func': (210, 168, 255),
    'punc': (201, 209, 217),
}

MONO = 'C:/Windows/Fonts/CascadiaCode.ttf'
CN = 'C:/Windows/Fonts/msyh.ttc'
SYM = 'C:/Windows/Fonts/seguisym.ttf'

FONT_SIZE = 25
LINE_H = 38
PAD_X = 52
GUTTER_W = 58
TERM_H = 330

KEYWORDS = {
    'using', 'namespace', 'public', 'private', 'static', 'class', 'void', 'var',
    'new', 'return', 'if', 'else', 'foreach', 'in', 'async', 'await', 'true',
    'false', 'null', 'readonly', 'internal', 'sealed', 'record', 'get', 'set',
    'this', 'base', 'try', 'catch', 'finally', 'throw', 'const', 'switch',
    'case', 'break', 'continue', 'for', 'while', 'is', 'not', 'and', 'or',
    'string', 'int', 'long', 'double', 'bool', 'out', 'ref',
}

TYPES = {
    'Task', 'List', 'Dictionary', 'FileDownloader', 'DownloadQueue',
    'ModScanner', 'ModEntry', 'Progress', 'CancellationToken', 'IProgress',
    'Process', 'Path', 'File', 'Directory', 'RoomCode', 'LauncherConfig',
    'ProcessStartInfo', 'InvalidOperationException', 'Logger', 'Paths',
}

_FONTS = {}


def font(path, size):
    key = (path, size)
    if key not in _FONTS:
        _FONTS[key] = ImageFont.truetype(path, size)
    return _FONTS[key]


def is_cjk(ch):
    return ('\u4e00' <= ch <= '\u9fff' or '\u3000' <= ch <= '\u303f'
            or '\uff00' <= ch <= '\uffef')


def is_symbol(ch):
    return ch in '✓✔●○▶◀→←↑↓★☆·⚠'


def char_font(ch, size=FONT_SIZE):
    if is_cjk(ch):
        return font(CN, size)
    if is_symbol(ch):
        return font(SYM, size)
    return font(MONO, size)


def draw_mixed(d, x, y, text, color, size=FONT_SIZE):
    for ch in text:
        f = char_font(ch, size)
        d.text((x, y), ch, font=f, fill=color)
        x += f.getlength(ch)
    return x


def tokenize(line):
    stripped = line.lstrip()
    if stripped.startswith('//'):
        indent = len(line) - len(stripped)
        parts = []
        if indent:
            parts.append((' ' * indent, FG))
        parts.append((stripped, C['cmt']))
        return parts

    out = []
    i, n, buf = 0, len(line), ''

    def flush():
        nonlocal buf
        if buf:
            out.append((buf, FG))
            buf = ''

    while i < n:
        ch = line[i]
        if line.startswith('//', i):
            flush()
            out.append((line[i:], C['cmt']))
            break

        if ch in ('"', "'"):
            flush()
            quote = ch
            j = i + 1
            while j < n:
                if line[j] == '\\':
                    j += 2
                    continue
                if line[j] == quote:
                    j += 1
                    break
                j += 1
            out.append((line[i:j], C['str']))
            i = j
            continue

        if ch.isalpha() or ch == '_':
            j = i
            while j < n and (line[j].isalnum() or line[j] == '_'):
                j += 1
            word = line[i:j]
            flush()
            if word in KEYWORDS:
                out.append((word, C['kw']))
            elif word in TYPES:
                out.append((word, C['type']))
            elif j < n and line[j] == '(':
                out.append((word, C['func']))
            else:
                out.append((word, FG))
            i = j
            continue

        if ch.isdigit():
            j = i
            while j < n and (line[j].isdigit() or line[j] in '.xXabcdefABCDEF_'):
                j += 1
            flush()
            out.append((line[i:j], C['num']))
            i = j
            continue

        buf += ch
        i += 1

    flush()
    return out


CODE = [
    '// LLCL.Core/Link/EasyTierCore.cs',
    '',
    'namespace LLCL.Core.Link;',
    '',
    'public static class EasyTierCore',
    '{',
    '    /// <summary>按延迟选路，解决中继永远优先的问题。</summary>',
    '    public static async Task<bool> StartAsync(RoomCode code,',
    '        string displayName, CancellationToken ct)',
    '    {',
    '        var version = await EnsureInstalledAsync(null, ct);',
    '',
    '        var args = new List<string>',
    '        {',
    '            "--network-name", code.NetworkName,',
    '            "--network-secret", code.NetworkSecret,',
    '            "--hostname", displayName,',
    '            "--latency-first",',
    '        };',
    '',
    '        if (!LauncherConfig.Current.LinkLatencyFirst)',
    '            args.Remove("--latency-first");',
    '',
    '        _process = Process.Start(new ProcessStartInfo',
    '        {',
    '            FileName = _corePath,',
    '            Arguments = string.Join(" ", args),',
    '            UseShellExecute = false,',
    '            CreateNoWindow = true,',
    '        });',
    '',
    '        if (_process is null)',
    '            throw new InvalidOperationException("内核启动失败");',
    '',
    '        // 内核就绪后清理上一轮残留的转发规则',
    '        Logger.Info($"EasyTier 内核已启动 {version}");',
    '        return await WaitForReadyAsync(ct);',
    '    }',
    '}',
]

TOTAL_CHARS = sum(len(l) + 1 for l in CODE)

# 日志在 2.13 秒内放完，节奏压缩
LOG_SCRIPT = [
    (0.36, '> dotnet build LLCL.sln -c Release', LOG_CMD),
    (0.52, '  正在确定要还原的项目…', LOG_INFO),
    (0.68, '  所有项目均是最新的，无法还原。', LOG_INFO),
    (0.84, '  LLCL.Core -> bin\Release\net10.0\LLCL.Core.dll', LOG_PATH),
    (0.99, '  LLCL.App  -> bin\Release\net10.0\LLCL.App.dll', LOG_PATH),
    (1.14, '', LOG_INFO),
    (1.24, '已成功生成。', LOG_OK),
    (1.36, '    0 个警告', LOG_OK),
    (1.48, '    0 个错误', LOG_OK),
    (1.60, '', LOG_INFO),
    (1.70, '已用时间 00:00:04.27', LOG_INFO),
]


def build_base():
    img = Image.new('RGB', (W, H), WP_TOP)
    d = ImageDraw.Draw(img)

    for y in range(H):
        t = y / H
        r = int(WP_TOP[0] + (WP_BOT[0] - WP_TOP[0]) * t)
        g = int(WP_TOP[1] + (WP_BOT[1] - WP_TOP[1]) * t)
        b = int(WP_TOP[2] + (WP_BOT[2] - WP_TOP[2]) * t)
        d.line([(0, y), (W, y)], fill=(r, g, b))

    glow = Image.new('RGBA', (W, H), (0, 0, 0, 0))
    gd = ImageDraw.Draw(glow)
    gd.ellipse([WIN_X - 260, WIN_Y - 200, WIN_X + WIN_W + 260, WIN_Y + WIN_H + 200],
               fill=(60, 90, 160, 26))
    glow = glow.filter(ImageFilter.GaussianBlur(120))
    img = Image.alpha_composite(img.convert('RGBA'), glow).convert('RGB')

    shadow = Image.new('RGBA', (W, H), (0, 0, 0, 0))
    sd = ImageDraw.Draw(shadow)
    sd.rounded_rectangle([WIN_X - 6, WIN_Y + 16, WIN_X + WIN_W + 6, WIN_Y + WIN_H + 34],
                         radius=18, fill=(0, 0, 0, 190))
    shadow = shadow.filter(ImageFilter.GaussianBlur(26))
    img = Image.alpha_composite(img.convert('RGBA'), shadow).convert('RGB')

    d = ImageDraw.Draw(img)
    d.rounded_rectangle([WIN_X, WIN_Y, WIN_X + WIN_W, WIN_Y + WIN_H], radius=12, fill=WIN_BG)
    d.rounded_rectangle([WIN_X, WIN_Y, WIN_X + WIN_W, WIN_Y + TITLE_H], radius=12, fill=TITLE_BG)
    d.rectangle([WIN_X, WIN_Y + TITLE_H - 14, WIN_X + WIN_W, WIN_Y + TITLE_H], fill=TITLE_BG)

    for idx, color in enumerate([(255, 95, 86), (255, 189, 46), (39, 201, 63)]):
        cx = WIN_X + 20 + idx * 22
        d.ellipse([cx, WIN_Y + 15, cx + 13, WIN_Y + 28], fill=color)

    tx = WIN_X + 20 + 3 * 22 + 18
    tx = draw_mixed(d, tx, WIN_Y + 11, 'LLCL', (139, 148, 158), 17)
    draw_mixed(d, tx + 12, WIN_Y + 11, '—  EasyTierCore.cs', (90, 98, 108), 17)

    d.rectangle([WIN_X, WIN_Y + TITLE_H, WIN_X + GUTTER_W + PAD_X - 12, WIN_Y + WIN_H],
                fill=GUTTER_BG)
    return img


def render_typing(base, chars, close_on, out_path):
    img = base.copy()
    d = ImageDraw.Draw(img)

    editor_top = WIN_Y + TITLE_H + 10
    editor_bottom = WIN_Y + WIN_H - 10
    view_lines = max(3, (editor_bottom - editor_top) // LINE_H)

    remaining = chars
    cursor_line = 0
    for i, line in enumerate(CODE):
        need = len(line) + 1
        if remaining < need:
            cursor_line = i
            break
        remaining -= need
        cursor_line = i + 1

    total_lines = len(CODE)
    max_scroll = max(0, total_lines - view_lines)
    scroll = max(0, min(cursor_line - view_lines // 2, max_scroll))

    skip = sum(len(CODE[i]) + 1 for i in range(scroll))
    remaining = chars - skip

    y = editor_top + 6
    mono = font(MONO, FONT_SIZE)
    ascent, _ = mono.getmetrics()

    for i in range(scroll, min(total_lines, scroll + view_lines)):
        line = CODE[i]
        d.text((WIN_X + PAD_X, y), str(i + 1),
               font=font(MONO, FONT_SIZE - 2), fill=LINENO)

        if remaining <= 0:
            y += LINE_H
            continue

        if remaining < len(line) + 1:
            d.rounded_rectangle([WIN_X + GUTTER_W + PAD_X - 18, y - 5,
                                 WIN_X + WIN_W - 24, y + LINE_H - 11],
                                radius=5, fill=LINE_BG)

        x = WIN_X + GUTTER_W + PAD_X
        budget = min(len(line), remaining)

        for text, color in tokenize(line):
            if budget <= 0:
                break
            part = text[:budget]
            if part:
                x = draw_mixed(d, x, y, part, color)
            budget -= len(part)

        if remaining <= len(line) + 1 and close_on:
            cw = max(3, mono.getlength('M') * 0.13)
            d.rectangle([x + 1, y + ascent - FONT_SIZE + 3, x + 1 + cw, y + ascent + 5],
                        fill=CURSOR)

        remaining -= len(line) + 1
        y += LINE_H

    if max_scroll > 0:
        th = editor_bottom - editor_top
        thumb = max(36, th * view_lines // total_lines)
        ty = editor_top + (th - thumb) * scroll // max_scroll
        d.rounded_rectangle([WIN_X + WIN_W - 11, editor_top, WIN_X + WIN_W - 5, editor_bottom],
                            radius=3, fill=(28, 34, 42))
        d.rounded_rectangle([WIN_X + WIN_W - 11, ty, WIN_X + WIN_W - 5, ty + thumb],
                            radius=3, fill=(66, 74, 86))

    img.save(out_path, 'PNG')


def render_compiling(compiled_img, elapsed, spin_idx, out_path):
    """编译阶段：贴预渲染底图 + 画终端。"""
    img = compiled_img.copy()
    d = ImageDraw.Draw(img)

    # 终端展开（0.35 秒内完成）
    grow = 0.35
    if elapsed < grow:
        p = elapsed / grow
        p = 1 - (1 - p) ** 3
        console_h = max(4, int(TERM_H * p))
    else:
        console_h = TERM_H

    ty0 = WIN_Y + WIN_H - console_h
    d.rectangle([WIN_X, ty0, WIN_X + WIN_W, WIN_Y + WIN_H], fill=TERM_BG)
    d.rectangle([WIN_X, ty0, WIN_X + WIN_W, ty0 + 34], fill=TERM_HEAD)
    d.text((WIN_X + PAD_X, ty0 + 6), '输出', font=font(CN, 15), fill=(139, 148, 158))
    d.line([(WIN_X, ty0 + 34), (WIN_X + WIN_W, ty0 + 34)], fill=(38, 44, 54))

    visible = [item for item in LOG_SCRIPT if item[0] <= elapsed]
    line_h = 24
    max_log = max(1, (console_h - 46) // line_h)
    start = max(0, len(visible) - max_log)

    ly = ty0 + 42
    bottom_limit = WIN_Y + WIN_H - 10   # 窗口内底边界，超出就不画
    for i in range(start, len(visible)):
        if ly + line_h > bottom_limit:
            break
        _, text, color = visible[i]
        if text:
            draw_mixed(d, WIN_X + PAD_X, ly, text, color, 18)
        ly += line_h

    if elapsed < 1.70:
        sp = ['|', '/', '-', '\\'][spin_idx % 4]
        d.text((WIN_X + WIN_W - PAD_X - 22, ty0 + 6), sp,
               font=font(MONO, 15), fill=CURSOR)
    else:
        d.text((WIN_X + WIN_W - PAD_X - 22, ty0 + 6), '✓',
               font=font(SYM, 14), fill=LOG_OK)

    img.save(out_path, 'PNG')


def main():
    p1 = 14 + 54 / 60      # 14.9000
    p2 = 17 + 2 / 60       # 17.0333
    lead = 0.53

    hits_all = json.load(open('promo/analysis/typing_hits.json', encoding='utf-8'))['hits']
    audio_end = p1 - lead
    hits = [h for h in hits_all if h <= audio_end]
    chars_per_hit = TOTAL_CHARS / len(hits)

    total_frames = int(round(p2 * FPS))
    typing_frames = int(round(p1 * FPS))

    out_dir = 'promo/frames/real'
    if os.path.isdir(out_dir):
        shutil.rmtree(out_dir)
    os.makedirs(out_dir, exist_ok=True)

    base = build_base()

    # 预渲染「代码写完」的底图
    full = base.copy()
    df = ImageDraw.Draw(full)
    editor_top = WIN_Y + TITLE_H + 10
    editor_bottom = WIN_Y + WIN_H - TERM_H - 6
    view_lines = max(3, (editor_bottom - editor_top) // LINE_H)
    scroll = max(0, len(CODE) - view_lines)
    y = editor_top + 6
    for i in range(scroll, len(CODE)):
        d_line = CODE[i]
        df.text((WIN_X + PAD_X, y), str(i + 1),
                font=font(MONO, FONT_SIZE - 2), fill=LINENO)
        x = WIN_X + GUTTER_W + PAD_X
        for text, color in tokenize(d_line):
            if text:
                x = draw_mixed(df, x, y, text, color)
        y += LINE_H
    # 滚动条到底
    th = editor_bottom - editor_top
    thumb = max(36, th * view_lines // len(CODE))
    df.rounded_rectangle([WIN_X + WIN_W - 11, editor_top, WIN_X + WIN_W - 5, editor_bottom],
                         radius=3, fill=(28, 34, 42))
    df.rounded_rectangle([WIN_X + WIN_W - 11, editor_bottom - thumb,
                          WIN_X + WIN_W - 5, editor_bottom], radius=3, fill=(66, 74, 86))

    print('点位1 %.2fs  点位2 %.2fs  共 %d 帧' % (p1, p2, total_frames))
    print('打字 %d 帧 | 敲击 %d 次 | 每击 %.2f 字符' % (typing_frames, len(hits), chars_per_hit))

    for f in range(typing_frames):
        t = f / FPS
        if t < lead:
            chars = 0
        else:
            n = sum(1 for h in hits if h <= (t - lead))
            chars = min(TOTAL_CHARS, int(round(n * chars_per_hit)))

        render_typing(base, chars, (f // 30) % 2 == 0,
                      os.path.join(out_dir, 'f%05d.png' % f))

        if f % 300 == 0:
            print('  打字 %.2fs  %d/%d 字符' % (t, chars, TOTAL_CHARS))

    for f in range(typing_frames, total_frames):
        elapsed = f / FPS - p1
        render_compiling(full, elapsed, f // 5,
                         os.path.join(out_dir, 'f%05d.png' % f))

    meta = {
        'p1_typing_end': round(p1, 4),
        'p2_ui_start': round(p2, 4),
        'lead': lead,
        'audio_end': round(audio_end, 3),
        'typing_frames': typing_frames,
        'total_frames': total_frames,
        'fps': FPS,
        'hits_used': len(hits),
        'chars_per_hit': round(chars_per_hit, 3),
    }
    with open('promo/analysis/seg_meta.json', 'w', encoding='utf-8') as fp:
        json.dump(meta, fp, indent=2)

    print('完成 %d 帧' % total_frames)


if __name__ == '__main__':
    main()

