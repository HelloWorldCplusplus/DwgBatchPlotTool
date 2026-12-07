# -*- coding: utf-8 -*-
"""重拍项目文档里的两张界面图（原生 WinForms 窗口，一次启动连拍两张）。

用法:
    python docs\\shoot_docs.py [真实图纸目录(可选)]

输出:
    docs\\screenshot.png                       README 首图
    src\\DwgBatchPlotTool\\ui\\help-ui.png       帮助页「界面总览」(顶部留白 + 1~6 编号)

不依赖本机有真实 DWG：不给图纸目录时，脚本会生成几份体积不同、带闭合多段线的最小 DXF
（用 .dwg 扩展名，尾部填充到接近真实图纸的大小）作为样例，只用于显示文件名 / 大小，
不出图、也不解析文件内容。给了真实图纸目录就复制前 4 份 .dwg。
依赖: Python 3 + Pillow；程序需已构建到 bin\\。

截图由 Win32 PrintWindow 完成，与窗口是否被别的程序挡住无关；脚本会把窗口移到左上角并
固定成 1600×1000，保证每次重拍布局一致。界面改版后重跑即可，编号位置按客户区尺寸计算。
"""
import ctypes
import ctypes.wintypes as wt
import json
import os
import shutil
import subprocess
import sys
import tempfile
import time
import urllib.request

from PIL import Image, ImageDraw, ImageFont

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from watermark import stamp_png   # 重拍后把隐藏声明写回 PNG 元数据

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
EXE = os.path.join(ROOT, "bin", "DwgBatchPlotTool.exe")
READY = os.path.join(ROOT, "docs", "screenshot.png")
HELP = os.path.join(ROOT, "src", "DwgBatchPlotTool", "ui", "help-ui.png")

MINI_DXF = (
    b"0\nSECTION\n2\nENTITIES\n"
    b"0\nLWPOLYLINE\n8\n0\n90\n5\n70\n1\n"
    b"10\n0\n20\n0\n10\n420\n20\n0\n10\n420\n20\n297\n10\n0\n20\n297\n10\n0\n20\n0\n"
    b"0\nENDSEC\n0\nEOF\n"
)
SAMPLES = [("住宅", "一层平面.dwg", 399 * 1024), ("住宅", "二层平面.dwg", 748 * 1024),
           ("办公", "立面图.dwg", 137 * 1024), ("办公", "总平面.dwg", 206 * 1024)]
PAD_TOP = 44          # 帮助图顶部留白，给 1 / 6 两个编号
PAD_BOTTOM = 14

user32 = ctypes.windll.user32
gdi32 = ctypes.windll.gdi32

# 截图进程也要按物理像素拿窗口坐标，否则 150% 缩放下 GetWindowRect 会被虚拟化，
# PrintWindow 只画进逻辑尺寸的位图，右边 / 下边被裁掉。
try:
    user32.SetProcessDpiAwarenessContext(ctypes.c_void_p(-4))
except Exception:
    try:
        ctypes.windll.shcore.SetProcessDpiAwareness(2)
    except Exception:
        user32.SetProcessDPIAware()


class BITMAPINFOHEADER(ctypes.Structure):
    _fields_ = [("biSize", wt.DWORD), ("biWidth", wt.LONG), ("biHeight", wt.LONG),
                ("biPlanes", wt.WORD), ("biBitCount", wt.WORD), ("biCompression", wt.DWORD),
                ("biSizeImage", wt.DWORD), ("biXPelsPerMeter", wt.LONG), ("biYPelsPerMeter", wt.LONG),
                ("biClrUsed", wt.DWORD), ("biClrImportant", wt.DWORD)]


class BITMAPINFO(ctypes.Structure):
    _fields_ = [("bmiHeader", BITMAPINFOHEADER), ("bmiColors", wt.DWORD * 3)]


def make_sample(path, size):
    with open(path, "wb") as f:
        f.write(MINI_DXF)
        if size > len(MINI_DXF):
            f.write(b"\n" + b" " * (size - len(MINI_DXF) - 1))


def prepare(work, real_dwg_dir=None):
    stage = os.path.join(work, "图纸")
    real = []
    if real_dwg_dir and os.path.isdir(real_dwg_dir):
        real = [os.path.join(real_dwg_dir, f) for f in os.listdir(real_dwg_dir)
                if f.lower().endswith(".dwg")][:len(SAMPLES)]
    for i, (sub, name, size) in enumerate(SAMPLES):
        d = os.path.join(stage, sub)
        os.makedirs(d, exist_ok=True)
        dst = os.path.join(d, name)
        if i < len(real):
            shutil.copy(real[i], dst)
        else:
            make_sample(dst, size)
    # 统一深色，和帮助页的配色一致；设置文件放临时目录，不动用户的 settings.ini
    with open(os.path.join(work, "settings.ini"), "w", encoding="utf-8") as f:
        f.write("theme=dark\n")
    print("样例图纸:", len(SAMPLES), "份;", "真实" if real else "合成")
    return stage


def start(work):
    env = dict(os.environ, DWGBP_SETTINGS=os.path.join(work, "settings.ini"))
    # 大小写重复的代理变量会让 .NET 抛异常, 启动前一律清掉
    for k in list(env):
        if k.lower() in ("http_proxy", "https_proxy", "all_proxy", "no_proxy"):
            env.pop(k, None)
    log = open(os.path.join(work, "out.txt"), "w+", encoding="utf-8", errors="replace")
    # --print-url: 原生界面也把本机地址打出来，脚本靠它塞样例图纸
    proc = subprocess.Popen([EXE, "--print-url"], stdout=log, stderr=subprocess.STDOUT,
                            env=env, cwd=os.path.dirname(EXE))
    url = None
    for _ in range(120):
        time.sleep(0.3)
        log.flush()
        log.seek(0)
        for line in log.read().splitlines():
            if line.startswith("URL: "):
                url = line[5:].strip()
        if url:
            break
    if not url:
        proc.terminate()
        log.close()
        raise SystemExit("没拿到界面 URL, 看 " + log.name)
    return proc, log, url


def post(base, action, body):
    req = urllib.request.Request(base + "api/" + action, data=json.dumps(body).encode(),
                                 headers={"Content-Type": "application/json"})
    return urllib.request.urlopen(req, timeout=30).read().decode()


def find_window(pid):
    found = []

    @ctypes.WINFUNCTYPE(wt.BOOL, wt.HWND, wt.LPARAM)
    def cb(hwnd, lparam):
        p = wt.DWORD()
        user32.GetWindowThreadProcessId(hwnd, ctypes.byref(p))
        if p.value != pid:
            return True
        buf = ctypes.create_unicode_buffer(256)
        user32.GetWindowTextW(hwnd, buf, 256)
        if buf.value.startswith("DWG/DXF 批量转 PDF"):
            found.append(hwnd)
            return False
        return True

    user32.EnumWindows(cb, 0)
    return found[0] if found else None


def child_buttons(hwnd):
    """控件文字 -> 屏幕坐标矩形（1 / 6 两个编号跟着按钮走）。"""
    result = {}

    @ctypes.WINFUNCTYPE(wt.BOOL, wt.HWND, wt.LPARAM)
    def cb(child, lparam):
        buf = ctypes.create_unicode_buffer(128)
        user32.GetWindowTextW(child, buf, 128)
        if buf.value:
            r = wt.RECT()
            user32.GetWindowRect(child, ctypes.byref(r))
            result[buf.value] = (r.left, r.top, r.right, r.bottom)
        return True

    user32.EnumChildWindows(hwnd, cb, 0)
    return result


def capture(hwnd):
    user32.ShowWindow(hwnd, 9)                                   # SW_RESTORE
    user32.SetWindowPos(hwnd, 0, 0, 0, 1600, 1000, 0x0040)       # SWP_SHOWWINDOW
    user32.SetForegroundWindow(hwnd)
    time.sleep(0.6)

    wr = wt.RECT()
    user32.GetWindowRect(hwnd, ctypes.byref(wr))
    w, h = wr.right - wr.left, wr.bottom - wr.top
    hdc = user32.GetWindowDC(hwnd)
    mem = gdi32.CreateCompatibleDC(hdc)
    bmp = gdi32.CreateCompatibleBitmap(hdc, w, h)
    gdi32.SelectObject(mem, bmp)
    if not user32.PrintWindow(hwnd, mem, 2):                     # PW_RENDERFULLCONTENT
        raise SystemExit("PrintWindow 失败")

    bi = BITMAPINFO()
    bi.bmiHeader.biSize = ctypes.sizeof(BITMAPINFOHEADER)
    bi.bmiHeader.biWidth = w
    bi.bmiHeader.biHeight = -h
    bi.bmiHeader.biPlanes = 1
    bi.bmiHeader.biBitCount = 32
    bi.bmiHeader.biCompression = 0
    buf = ctypes.create_string_buffer(w * h * 4)
    gdi32.GetDIBits(mem, bmp, 0, h, buf, ctypes.byref(bi), 0)
    img = Image.frombuffer("RGBA", (w, h), buf, "raw", "BGRA", 0, 1).convert("RGB")

    # 裁掉标题栏 / 边框，只留客户区
    pt = wt.POINT(0, 0)
    user32.ClientToScreen(hwnd, ctypes.byref(pt))
    cl = wt.RECT()
    user32.GetClientRect(hwnd, ctypes.byref(cl))
    img = img.crop((pt.x - wr.left, pt.y - wr.top,
                    pt.x - wr.left + cl.right, pt.y - wr.top + cl.bottom))

    gdi32.DeleteObject(bmp)
    gdi32.DeleteDC(mem)
    user32.ReleaseDC(hwnd, hdc)
    return img, (pt.x, pt.y, cl.right, cl.bottom), (wr.left, wr.top)


def marked(image, client, win, buttons):
    """帮助页总览图：顶部留白，画 1~6 编号。"""
    bg = image.getpixel((0, 0))
    canvas = Image.new("RGB", (image.width, image.height + PAD_TOP + PAD_BOTTOM), bg)
    canvas.paste(image, (0, PAD_TOP))
    d = ImageDraw.Draw(canvas)
    try:
        font = ImageFont.truetype("C:/Windows/Fonts/arialbd.ttf", 26)
    except OSError:
        font = ImageFont.load_default()

    cx, cy, cw, ch = client
    wx, wy = win

    def to_img(x, y):
        return x - cx, y - cy + PAD_TOP

    marks = []
    for num, text in ((1, "开始转换"), (6, "帮助")):
        r = buttons.get(text)
        if r:
            x, y = to_img((r[0] + r[2]) / 2, r[1] - 20)
            marks.append((num, x, y))
    marks += [
        (2, cw - 426, 46 + PAD_TOP),       # 文件列表右上
        (3, cw - 26, 46 + PAD_TOP),        # 参数区右上
        (4, cw - 430, ch - 268 + PAD_TOP), # 运行日志右上
        (5, cw - 26, ch - 18 + PAD_TOP),   # 状态栏右下
    ]

    r = 19
    for num, x, y in marks:
        x = max(r + 2, min(canvas.width - r - 2, x))
        y = max(r + 2, min(canvas.height - r - 2, y))
        d.ellipse([x - r, y - r, x + r, y + r],
                  fill=(45, 128, 214, 255), outline=(255, 255, 255, 220), width=2)
        w = d.textlength(str(num), font=font)
        d.text((x - w / 2, y - 17), str(num), font=font, fill="white")
    return canvas


def imsize(path):
    with Image.open(path) as im:
        return im.size


def main():
    for k in list(os.environ):
        if k.lower() in ("http_proxy", "https_proxy", "all_proxy", "no_proxy"):
            os.environ.pop(k, None)
    real_dwg_dir = sys.argv[1] if len(sys.argv) > 1 else None
    work = tempfile.mkdtemp(prefix="dwgbp_docs_")
    stage = prepare(work, real_dwg_dir)
    proc = log = None
    try:
        proc, log, url = start(work)
        base = url.rsplit("index.html", 1)[0]
        post(base, "add", {"dir": stage})
        time.sleep(3.0)                       # 等列表轮询、参数回填稳定

        hwnd = find_window(proc.pid)
        if not hwnd:
            raise SystemExit("没找到程序窗口")
        img, client, win = capture(hwnd)
        img.save(READY, optimize=True)

        buttons = child_buttons(hwnd)
        marked(img, client, win, buttons).save(HELP, optimize=True)

        # 所有裁剪 / 画编号都做完再盖水印，否则 PIL 另存会把 tEXt 丢掉
        stamp_png(READY)
        stamp_png(HELP)
        print("README :", os.path.relpath(READY, ROOT), imsize(READY))
        print("HELP   :", os.path.relpath(HELP, ROOT), imsize(HELP))

        user32.PostMessageW(hwnd, 0x0010, 0, 0)   # WM_CLOSE
        time.sleep(1.0)
    finally:
        if proc:
            try:
                proc.wait(timeout=5)
            except Exception:
                proc.terminate()
        if log:
            log.close()
        shutil.rmtree(work, ignore_errors=True)


if __name__ == "__main__":
    main()

# 本程序开源免费使用，严禁转卖，否则生儿子没屁眼。
