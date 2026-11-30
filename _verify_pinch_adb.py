"""在安卓真机上验证 pinch（需要 27x15 + enableBattleZoom 的地图）。

用法：
  python mods/AgentBridge/_verify_pinch_adb.py

做的事：
  1. 把 levels/superbig-pinch.json 推到手机桥目录
  2. 逐条发 seq：开自制关 → 读 gridNum（应为 27x15）→ pinch 放大 → 读 zoom → pinch 缩小 → 读 zoom
  3. 打印 zoom 变化；判定 pinch 是否真的驱动了镜头

关卡来源：由 unpack 里 Survival_Level_Entertainment10_1.json（FrontlawnSuperBig）改造，
地图配置 FrontlawnMapFrontlawnSuperBig.tres 里 enableBattleZoom = true。
"""
import base64
import json
import os
import subprocess
import sys
import time

ADB = r"C:\Users\apples1949\Desktop\gnirehtet-rust-win64\adb.exe"
SERIAL = "192.168.1.124:5555"
PKG = "xvwugame.PlantsVsZombies"
ROOT = "files/Mods/AgentBridge"

HERE = os.path.dirname(os.path.abspath(__file__))
LEVEL = os.path.join(HERE, "levels", "superbig-pinch.json")


def sh(cmd, stdin=None):
    args = [ADB, "-s", SERIAL, "shell", cmd]
    if stdin is None:
        p = subprocess.run(args, capture_output=True, text=True,
                           encoding="utf-8", errors="replace")
        return p.returncode, p.stdout or "", p.stderr or ""
    p = subprocess.run(args, input=stdin, capture_output=True)
    return p.returncode, (p.stdout or b"").decode("utf-8", "replace"), \
        (p.stderr or b"").decode("utf-8", "replace")


def push_file(local, remote_rel):
    """run-as + 两步 base64（先 cat>b64，再单独解码+mv）。"""
    data = open(local, "rb").read()
    b64 = base64.b64encode(data).decode()
    tmp = ROOT + "/.up.b64"
    sh("run-as %s mkdir -p %s" % (PKG, ROOT))
    inner = "run-as %s sh -c 'cat > %s'" % (PKG, tmp)
    rc, out, err = sh(inner, stdin=b64.encode())
    if rc != 0:
        raise SystemExit("上传失败: %s %s" % (out, err))
    target = "%s/%s" % (ROOT, remote_rel)
    rc, out, err = sh("run-as %s sh -c 'base64 -d %s > %s.tmp && mv %s.tmp %s && rm -f %s'"
                      % (PKG, tmp, target, target, target, tmp))
    if rc != 0:
        raise SystemExit("解码失败: %s %s" % (out, err))
    return target


def send_ops(ops, stem, timeout=180.0):
    doc = json.dumps({"id": stem, "ops": ops}, ensure_ascii=False, indent=1)
    b64 = base64.b64encode(doc.encode()).decode()
    tmp = ROOT + "/.cmd.b64"
    sh("run-as %s mkdir -p %s/inbox %s/outbox" % (PKG, ROOT, ROOT))
    rc, out, err = sh("run-as %s sh -c 'cat > %s'" % (PKG, tmp), stdin=b64.encode())
    if rc != 0:
        raise SystemExit("写命令失败: %s %s" % (out, err))
    tgt = "%s/inbox/%s.json" % (ROOT, stem)
    rc, out, err = sh("run-as %s sh -c 'base64 -d %s > %s.tmp && mv %s.tmp %s && rm -f %s'"
                      % (PKG, tmp, tgt, tgt, tgt, tmp))
    if rc != 0:
        raise SystemExit("落盘失败: %s %s" % (out, err))

    res = "%s/outbox/%s.result.json" % (ROOT, stem)
    deadline = time.time() + timeout
    while time.time() < deadline:
        rc, out, err = sh("run-as %s cat %s 2>/dev/null" % (PKG, res))
        if rc == 0 and out.strip():
            try:
                return json.loads(out)
            except Exception:
                pass
        time.sleep(0.5)
    return None


def zoom_of(step):
    nd = (step.get("data") or {}).get("node") or {}
    return nd.get("value")


def main():
    rc, out, _ = sh("echo ok")
    if rc != 0:
        print("设备不可用：", out or "no device")
        return 2
    if not os.path.isfile(LEVEL):
        print("找不到关卡文件：", LEVEL)
        return 2

    remote = "superbig-pinch.json"
    push_file(LEVEL, remote)
    print("关卡已推送 ->", remote)

    # ⚠️ level op 要**绝对路径**（游戏进程自己的视角），不是相对桥目录的路径
    abs_remote = "/data/data/%s/files/Mods/AgentBridge/%s" % (PKG, remote)

    ops = [
        {"op": "scene", "name": "MainMenu"},
        {"op": "wait", "scene": "MainMenu"},
        {"op": "wait", "ms": 600},
        {"op": "level", "file": abs_remote, "timeoutMs": 60000},
        {"op": "wait", "battle": True, "timeoutMs": 45000},
        {"op": "wait", "ms": 2500},
        {"op": "dialog", "name": "close", "optional": True},
        {"op": "pause", "on": False},
        {"op": "wait", "ms": 600},
        {"op": "dump", "what": "grid"},
        {"op": "node", "name": "Camera2D", "property": "zoom"},
        {"op": "pinch", "center": [1136, 540], "from": 300, "to": 700, "steps": 8},
        {"op": "wait", "ms": 700},
        {"op": "node", "name": "Camera2D", "property": "zoom"},
        {"op": "pinch", "center": [1136, 540], "from": 700, "to": 300, "steps": 8},
        {"op": "wait", "ms": 700},
        {"op": "node", "name": "Camera2D", "property": "zoom"},
        {"op": "shot", "name": "phone-superbig"},
    ]
    stem = time.strftime("%Y%m%d-%H%M%S-pinch")
    d = send_ops(ops, stem)
    if d is None:
        print("超时：没拿到结果")
        return 1

    print("命令 ok =", d.get("ok"), "err =", (d.get("error") or "")[:100])
    grid = None
    zooms = []
    for i, s in enumerate(d.get("steps") or [], 1):
        dat = s.get("data") or {}
        if "gridNum" in dat:
            grid = dat["gridNum"]
            print("  gridNum =", grid)
        z = zoom_of(s)
        if z is not None:
            zooms.append(z)
            print("  zoom    =", z)
    if grid and grid != [27, 15]:
        print("!! 不是 27x15 地图，pinch 无意义（得到 %s）" % (grid,))
    ok = len(zooms) >= 3 and zooms[1] != zooms[0]
    # 控制台可能是 GBK，别用 emoji（会 UnicodeEncodeError）
    print("\n结论：", "pinch 驱动了镜头缩放 [PASS]" if ok else "pinch 未改变 zoom [FAIL]")
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
