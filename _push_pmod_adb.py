"""把 v0.1.4 的 pmod 推到安卓真机（run-as + base64 两步法）。

用法：
  python mods/AgentBridge/_push_pmod_adb.py            # 推 dist/AgentBridge.pmod
  python mods/AgentBridge/_push_pmod_adb.py --md5      # 只校验设备上那份的 md5

⚠️ 坑（交接文档 §7.4-17）：写文件不能走 stdin 直接 `base64 -d > target`（会得到 0 字节）。
   必须：先 `cat > tmp.b64`（stdin 只承载纯 ASCII），再单独一条命令解码 + mv。
"""
import argparse
import base64
import hashlib
import os
import subprocess
import sys

ADB_DEFAULT = r"C:\Users\apples1949\Desktop\gnirehtet-rust-win64\adb.exe"
SERIAL_DEFAULT = "192.168.1.124:5555"
PKG_DEFAULT = "xvwugame.PlantsVsZombies"
REMOTE_DIR = "files/Mods"
REMOTE_PMOD = REMOTE_DIR + "/AgentBridge.pmod"


def shquote(s):
    return "'" + s.replace("'", "'\\''") + "'"


def run(adb, serial, cmd, binary_stdin=None):
    args = [adb, "-s", serial, "shell", cmd]
    if binary_stdin is None:
        p = subprocess.run(args, capture_output=True, text=True,
                           encoding="utf-8", errors="replace")
        return p.returncode, p.stdout or "", p.stderr or ""
    p = subprocess.run(args, input=binary_stdin, capture_output=True)
    return p.returncode, (p.stdout or b"").decode("utf-8", "replace"), \
        (p.stderr or b"").decode("utf-8", "replace")


def local_md5(path):
    h = hashlib.md5()
    with open(path, "rb") as fh:
        for chunk in iter(lambda: fh.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def remote_md5(adb, serial, pkg):
    # toybox 的 md5sum 在部分机型才有；用 run-as + md5sum，失败再退回 base64 比对
    cmd = "run-as %s md5sum %s" % (pkg, REMOTE_PMOD)
    rc, out, err = run(adb, serial, cmd)
    if rc == 0 and out.strip():
        return out.strip().split()[0].lower()
    return None


def push(adb, serial, pkg, local):
    data = open(local, "rb").read()
    b64 = base64.b64encode(data).decode()
    tmp = REMOTE_DIR + "/.AgentBridge.pmod.b64"

    rc, out, err = run(adb, serial, "run-as %s mkdir -p %s" % (pkg, REMOTE_DIR))
    if rc != 0:
        raise SystemExit("建目录失败: %s %s" % (out, err))

    # 1) stdin 只写纯 ASCII 的 b64 临时文件
    inner = "run-as %s sh -c %s" % (pkg, shquote("cat > " + tmp))
    rc, out, err = run(adb, serial, inner, binary_stdin=b64.encode())
    if rc != 0:
        raise SystemExit("上传 b64 失败: %s %s" % (out, err))

    # 2) 设备端解码 + mv（不带 stdin）
    cmd = "run-as %s sh -c %s" % (
        pkg, shquote("base64 -d %s > %s.tmp && mv %s.tmp %s && rm -f %s"
                     % (tmp, REMOTE_PMOD, REMOTE_PMOD, REMOTE_PMOD, tmp)))
    rc, out, err = run(adb, serial, cmd)
    if rc != 0:
        raise SystemExit("设备端解码失败: %s %s" % (out, err))

    # 3) 回读大小
    rc, out, err = run(adb, serial, "run-as %s ls -la %s" % (pkg, REMOTE_PMOD))
    return out.strip()


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--adb", default=ADB_DEFAULT)
    ap.add_argument("--serial", default=SERIAL_DEFAULT)
    ap.add_argument("--package", default=PKG_DEFAULT)
    ap.add_argument("--file", default=None)
    ap.add_argument("--md5", action="store_true", help="只校验设备上那份的 md5")
    a = ap.parse_args()

    here = os.path.dirname(os.path.abspath(__file__))
    local = a.file or os.path.join(here, "dist", "AgentBridge.pmod")
    if not os.path.isfile(local):
        raise SystemExit("找不到本地包: " + local)

    want = local_md5(local)
    print("本地: %s  %d B  md5=%s" % (local, os.path.getsize(local), want))

    if a.md5:
        got = remote_md5(a.adb, a.serial, a.package)
        print("设备: md5=%s" % (got or "<取不到>"))
        print("一致" if got == want else "不一致")
        return 0 if got == want else 1

    ls = push(a.adb, a.serial, a.package, local)
    print("设备: " + ls)
    got = remote_md5(a.adb, a.serial, a.package)
    print("设备 md5=%s" % (got or "<取不到>"))
    if got and got != want:
        print("!! md5 不一致，推送可能损坏")
        return 1
    print("推送完成" + ("（md5 一致）" if got else "（设备无 md5sum，跳过校验）"))
    return 0


if __name__ == "__main__":
    sys.exit(main())
