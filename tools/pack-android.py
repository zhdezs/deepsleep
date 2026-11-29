"""把 ui / web / assets 打成一个 zip 塞进安卓 APK。

为什么要打包：aapt2 处理中文文件名会炸（assets/knowledge/00-总览.md 这类），
而 zip 里的文件名是 UTF-8，安卓侧解压出来就是原样，知识库、皮肤都不用改。

用法：python tools/pack-android.py [输出路径]
构建时由 DeepSleepAndroid.csproj 自动调用；内容没变会直接跳过。
"""
import os
import sys
import zipfile

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
DIRS = ["ui", "web", "assets"]
OUT = sys.argv[1] if len(sys.argv) > 1 else os.path.join(
    ROOT, "src", "DeepSleepAndroid", "bundle", "dsbundle.zip")


def newest_mtime():
    newest = 0.0
    for d in DIRS:
        base = os.path.join(ROOT, d)
        for dirpath, _, files in os.walk(base):
            for f in files:
                try:
                    newest = max(newest, os.path.getmtime(os.path.join(dirpath, f)))
                except OSError:
                    pass
    return newest


def main():
    if os.path.exists(OUT) and os.path.getmtime(OUT) >= newest_mtime():
        print("android bundle up to date:", OUT)
        return 0

    os.makedirs(os.path.dirname(OUT), exist_ok=True)
    tmp = OUT + ".tmp"
    count = 0
    with zipfile.ZipFile(tmp, "w", zipfile.ZIP_DEFLATED, compresslevel=9) as z:
        for d in DIRS:
            base = os.path.join(ROOT, d)
            for dirpath, _, files in os.walk(base):
                for f in files:
                    full = os.path.join(dirpath, f)
                    rel = os.path.relpath(full, ROOT).replace("\\", "/")
                    z.write(full, rel)
                    count += 1
    os.replace(tmp, OUT)
    print(f"android bundle: {OUT} ({count} files, {os.path.getsize(OUT) // 1024} KB)")
    return 0


if __name__ == "__main__":
    sys.exit(main())
