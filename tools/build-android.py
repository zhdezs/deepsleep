r"""出安卓安装包：python tools/build-android.py [arm64|x64|all]

真机用 arm64，模拟器 / x86 平板用 x64。产物直接落到 release\ 下，
文件名带版本号和构建号，跟 Windows 包一个规矩。

第一次构建要还原 + 生成 AOT 元数据，三五分钟；之后改代码增量构建一分钟内。
SDK / JDK 路径写在 src\DeepSleepAndroid\DeepSleepAndroid.csproj 里，这台机器目录不同就改那里。
"""
import os
import re
import shutil
import subprocess
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
PROJ_DIR = os.path.join(ROOT, "src", "DeepSleepAndroid")
PROJ = os.path.join(PROJ_DIR, "DeepSleepAndroid.csproj")
RELEASE = os.path.join(ROOT, "release")


def read_version():
    props = open(os.path.join(ROOT, "src", "Directory.Build.props"), encoding="utf-8-sig").read()
    ver = re.search(r"<Version>([^<]+)</Version>", props)
    build = re.search(r"<FileVersion>([^<]+)</FileVersion>", props)
    return (ver.group(1) if ver else "0.0.0", build.group(1) if build else "")


def version_code(ver, build):
    """APK 的 versionCode：安卓只认这个整数，版本号一样、构建号涨了也必须跟着涨，
    否则 OTA 把新包交给系统安装器会被当成「同版本/降级」直接拒绝（应用未安装）。
    4.0.0 + 构建 5 → 4_000_005；4.0.1 + 构建 0 → 4_010_000。"""
    nums = [int(x) for x in re.findall(r"\d+", ver)] + [0, 0, 0]
    bnums = [int(x) for x in re.findall(r"\d+", build or "")]
    build_no = bnums[3] if len(bnums) > 3 else 0
    return nums[0] * 1_000_000 + nums[1] * 10_000 + nums[2] * 100 + build_no


def build(abi):
    print(f"==> 构建 android-{abi}")
    ver, build_no = read_version()
    code = version_code(ver, build_no)
    print(f"    versionCode={code}（{ver} · build {build_no}）")
    # 必须先 clean：.NET Android 增量构建不会重写 libxamarin-app.so 里的 JNI typemap，
    # 改了 Activity / Application 结构后直接 publish，装上去会报
    # 「No implementation found for ... n_onCreate」然后闪退（踩过两次）。
    subprocess.run(["dotnet", "clean", PROJ, "-c", "Release", "-f", "net10.0-android",
                    f"-p:RuntimeIdentifier=android-{abi}", f"-p:ApplicationVersion={code}"],
                   cwd=PROJ_DIR, capture_output=True)
    cmd = ["dotnet", "publish", PROJ, "-c", "Release", "-f", "net10.0-android",
           f"-p:RuntimeIdentifier=android-{abi}", f"-p:ApplicationVersion={code}"]
    r = subprocess.run(cmd, cwd=PROJ_DIR)
    if r.returncode != 0:
        print("构建失败：", " ".join(cmd))
        return None

    src = os.path.join(PROJ_DIR, "bin", "Release", "net10.0-android",
                       f"android-{abi}", "site.liziserver.deepsleep-Signed.apk")
    if not os.path.exists(src):
        print("没找到签名后的 APK：", src)
        return None

    ver, build_no = read_version()
    os.makedirs(RELEASE, exist_ok=True)
    dst = os.path.join(RELEASE, f"deepsleep-{ver}-android-{abi}.apk")
    shutil.copy2(src, dst)
    size = os.path.getsize(dst) / 1024 / 1024
    print(f"    -> {dst}  ({size:.1f} MB, build {build_no})")
    return dst


def main():
    want = (sys.argv[1] if len(sys.argv) > 1 else "all").lower()
    abis = ["arm64", "x64"] if want in ("all", "") else [want]
    if any(a not in ("arm64", "x64") for a in abis):
        print("只支持 arm64 / x64 / all")
        return 2

    out = [p for p in (build(a) for a in abis) if p]
    print(f"\n完成 {len(out)} 个包")
    return 0 if len(out) == len(abis) else 1


if __name__ == "__main__":
    sys.exit(main())
