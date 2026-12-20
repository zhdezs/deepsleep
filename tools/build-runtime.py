"""打一个「运行时包」：安装包之外单独下载的 ffmpeg / Blender 等外部程序。

为什么单独打：安装包要保持几十 MB 能秒下；ffmpeg + Blender 加起来几百 MB，
只有要做剪辑合成 / 3D 建模的人才需要，塞进主包等于让所有人陪着下载。

包结构（解压后就是这一层，应用会在 data/runtime 或你指定的目录里找）：
    runtime.json          清单（版本 + 组件）
    bin/ffmpeg.exe
    bin/ffprobe.exe
    blender/blender.exe  ← 整个 Blender 目录原样搬进来
    README.txt

用法：
    # 从本机已有的安装目录收集
    python tools/build-runtime.py --ffmpeg "C:/ffmpeg/bin" \
                                  --blender "C:/Program Files/Blender Foundation/Blender 4.3" \
                                  --version 1.0.0

    # 已经把目录摆好了，只差打包
    python tools/build-runtime.py --from "D:/deepsleep-runtime" --version 1.0.0

产物：release/deepsleep-runtime-<版本>-win-x64.zip
只写本地文件，不联网、不发布。
"""
import argparse
import hashlib
import json
import os
import shutil
import sys
import zipfile
from datetime import date

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
RELEASE = os.path.join(ROOT, "release")
STAGE = os.path.join(ROOT, "worktmp", "runtime-stage")

README = """deepsleep 运行时包
==================

这个包放的是应用本体之外的大件：

  bin/ffmpeg.exe    剪辑合成、视频转码（导出成片拼接要用）
  bin/ffprobe.exe   读视频宽高
  blender/          Blender 本体（AI 建模 / 渲染 / 导出 GLB 要用）

怎么装
------
方式一（推荐）：应用里 设置 → 运行时包 → 「从 zip 安装」，选这个 zip，自动解压到
  %LOCALAPPDATA%\\Programs\\deepsleep\\data\\runtime
  然后会自动识别、并自动连上 Blender 连接器。

方式二：手动解压到 data\\runtime（或任意目录），再在 设置 → 运行时包 →
  「选择运行时包目录」指过去。

装好后设置页会显示各组件版本；导出成片时多段素材就能合成一条，
AI 那边也会多出 Blender 建模工具。

许可
----
本包里的程序都是第三方开源软件，各自保留自己的许可证：
  FFmpeg  —— LGPL/GPL（取决于具体构建，见包内 LICENSE）
  Blender —— GPL v2+（见 blender/ 目录下的 license 文件）
再分发时请一并保留这些许可证文件与来源说明。
"""


def log(msg):
    print(msg, flush=True)


def find_exe(path, names):
    """在目录里（含一层子目录）找可执行文件。"""
    if not path:
        return None
    path = path.strip().strip('"')
    if os.path.isfile(path):
        return path
    for n in names:
        p = os.path.join(path, n)
        if os.path.isfile(p):
            return p
    if os.path.isdir(path):
        for sub in sorted(os.listdir(path)):
            full = os.path.join(path, sub)
            if not os.path.isdir(full):
                continue
            for n in names:
                p = os.path.join(full, n)
                if os.path.isfile(p):
                    return p
    return None


def copy_dir(src, dst, skip=()):
    """整目录复制，返回文件数。"""
    n = 0
    for dirpath, dirnames, files in os.walk(src):
        rel = os.path.relpath(dirpath, src)
        out = dst if rel == "." else os.path.join(dst, rel)
        os.makedirs(out, exist_ok=True)
        for f in files:
            if any(s.lower() in f.lower() for s in skip):
                continue
            shutil.copy2(os.path.join(dirpath, f), os.path.join(out, f))
            n += 1
    return n


def collect(args):
    """把 ffmpeg / Blender 收进 STAGE。"""
    if os.path.isdir(STAGE):
        shutil.rmtree(STAGE, ignore_errors=True)
    os.makedirs(os.path.join(STAGE, "bin"), exist_ok=True)
    comps = []

    if args.ffmpeg:
        ff = find_exe(args.ffmpeg, ["ffmpeg.exe", "ffmpeg"])
        fp = find_exe(args.ffmpeg, ["ffprobe.exe", "ffprobe"])
        if not ff:
            log("✗ 在 %s 里没找到 ffmpeg" % args.ffmpeg)
            return None
        shutil.copy2(ff, os.path.join(STAGE, "bin", os.path.basename(ff)))
        log("+ ffmpeg  %s" % ff)
        comps.append({"id": "ffmpeg"})
        if fp:
            shutil.copy2(fp, os.path.join(STAGE, "bin", os.path.basename(fp)))
            log("+ ffprobe %s" % fp)
            comps.append({"id": "ffprobe"})
        else:
            log("! 没找到 ffprobe（不影响剪辑，只影响读分辨率时的精度）")

    if args.blender:
        bl = find_exe(args.blender, ["blender.exe", "blender", "Blender"])
        if not bl:
            log("✗ 在 %s 里没找到 blender" % args.blender)
            return None
        # blender 必须整个目录一起搬：它靠同级的 dll / datafiles 活着
        # .pdb / .lib 是调试符号和导入库，运行用不到，几百 MB 纯浪费
        src_dir = os.path.dirname(bl)
        dst = os.path.join(STAGE, "blender")
        n = copy_dir(src_dir, dst, skip=(".pdb", ".lib"))
        log("+ blender %s（%d 个文件）" % (bl, n))
        comps.append({"id": "blender"})

    return comps


def manifest(version, comps):
    obj = {
        "name": "deepsleep-runtime",
        "version": version,
        "built": date.today().isoformat(),
        "platform": "win-x64",
        "components": comps,
    }
    with open(os.path.join(STAGE, "runtime.json"), "w", encoding="utf-8") as f:
        json.dump(obj, f, ensure_ascii=False, indent=2)
    with open(os.path.join(STAGE, "README.txt"), "w", encoding="utf-8") as f:
        f.write(README)


def zipdir(out):
    total = 0
    with zipfile.ZipFile(out, "w", zipfile.ZIP_DEFLATED, compresslevel=6) as z:
        for dirpath, _, files in os.walk(STAGE):
            for f in files:
                full = os.path.join(dirpath, f)
                rel = os.path.relpath(full, STAGE).replace("\\", "/")
                z.write(full, rel)
                total += os.path.getsize(full)
    return total


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--ffmpeg", help="ffmpeg 所在目录或 ffmpeg.exe 路径")
    ap.add_argument("--blender", help="Blender 安装目录或 blender.exe 路径")
    ap.add_argument("--from", dest="src", help="已经摆好的目录，直接打包")
    ap.add_argument("--version", default="1.0.0", help="运行时包版本（默认 1.0.0）")
    ap.add_argument("--out", default=RELEASE, help="输出目录（默认 release/）")
    args = ap.parse_args()

    if args.src:
        src = args.src.strip().strip('"')
        if not os.path.isdir(src):
            log("✗ 目录不存在：%s" % src)
            return 1
        if os.path.isdir(STAGE):
            shutil.rmtree(STAGE, ignore_errors=True)
        shutil.copytree(src, STAGE)
        mf = os.path.join(STAGE, "runtime.json")
        if os.path.exists(mf):
            try:
                with open(mf, encoding="utf-8") as f:
                    ver = json.load(f).get("version") or args.version
            except Exception:
                ver = args.version
        else:
            ver = args.version
            comps = []
            for cid, rels in (
                ("ffmpeg", ["bin/ffmpeg.exe", "ffmpeg/ffmpeg.exe"]),
                ("ffprobe", ["bin/ffprobe.exe", "ffmpeg/ffprobe.exe"]),
                ("blender", ["blender/blender.exe", "bin/blender/blender.exe"]),
            ):
                if any(os.path.isfile(os.path.join(STAGE, r)) for r in rels):
                    comps.append({"id": cid})
            manifest(ver, comps)
        version = ver
    else:
        if not args.ffmpeg and not args.blender:
            log("至少给一个 --ffmpeg 或 --blender（或用 --from 指定现成目录）")
            return 2
        comps = collect(args)
        if comps is None:
            return 1
        manifest(args.version, comps)
        version = args.version

    os.makedirs(args.out, exist_ok=True)
    out = os.path.join(args.out, "deepsleep-runtime-%s-win-x64.zip" % version)
    raw = zipdir(out)
    size = os.path.getsize(out)
    sha = hashlib.sha256(open(out, "rb").read()).hexdigest()
    log("")
    log("✓ %s" % out)
    log("  原始 %0.1f MB → 压缩 %0.1f MB" % (raw / 1048576, size / 1048576))
    log("  sha256 %s" % sha)
    log("  本地产物，未上传")
    return 0


if __name__ == "__main__":
    sys.exit(main())
