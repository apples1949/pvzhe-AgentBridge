#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""bridge.py —— 外部 AI/脚本驱动「AI 调试桥」的命令行小工具。

它只做两件事：
  1) 往桥目录的 inbox\\ 写一条命令 JSON（原子写入）
  2) 轮询 outbox\\ 里的同名结果并打印

桥目录默认 %APPDATA%\\Godot\\app_userdata\\植物大战僵尸杂交版\\Mods\\AgentBridge，
可用 --dir 覆盖（对应 Mod 配置里的「命令目录」）。

用法示例：
    python bridge.py status
    python bridge.py scene MainMenu
    python bridge.py shot menu
    python bridge.py click 960 540
    python bridge.py clickButton --label 冒险
    python bridge.py plant 1 3 2            # 第 1 张卡 → 第 3 行第 2 列
    python bridge.py shovel 3 2
    python bridge.py glove 3 2 4 5
    python bridge.py level ../../levels/example-wave.json
    python bridge.py seq '[{"op":"scene","name":"LevelChoose"},{"op":"shot","name":"lc"}]'
    python bridge.py raw '{"op":"dump","what":"buttons"}'
    python bridge.py raw --file cmd.json --timeout 20

约定：
  · 命令文件名 = 时间戳+序号，结果文件名 = <同名>.result.json
  · 退出码 0 = 桥报 ok=true；1 = 桥报失败；2 = 等结果超时；3 = 找不到桥目录
  · 游戏必须先启用「AI 调试桥」Mod 并重启过一次
"""
from __future__ import annotations

import argparse
import base64
import json
import os
import random
import string
import shutil
import sys
import time

try:
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    sys.stderr.reconfigure(encoding="utf-8", errors="replace")
except Exception:
    pass


def _shquote(text: str) -> str:
    """给远端 shell 用单引号包住（内部单引号转义成 '\''）。"""
    return "'" + text.replace("'", "'\\''") + "'"


class AdbBackend:
    """通过 adb run-as 读写应用私有目录里的桥目录。"""

    def __init__(self, adb: str, serial: str, package: str, root: str = "files/Mods/AgentBridge"):
        self.adb = adb
        self.serial = serial
        self.package = package
        self.root = root

    # ---- 基础
    def _run(self, remote_cmd: str, stdin_b64: str | None = None) -> tuple[int, str, str]:
        """把整条远端命令作为**单个参数**交给 adb shell，避免它把 sh -c 的命令拆词。"""
        import subprocess
        inner = "run-as %s sh -c %s" % (self.package, _shquote(remote_cmd))
        args = [self.adb, "-s", self.serial, "shell", inner]
        p = subprocess.run(args, input=(stdin_b64 or ""), capture_output=True, text=True,
                           encoding="utf-8", errors="replace")
        return p.returncode, p.stdout, p.stderr

    def exists(self) -> bool:
        rc, out, _ = self._run("ls %s >/dev/null 2>&1 && echo YES || echo NO" % self.root)
        return "YES" in out

    # ---- 写命令：base64 送过去再解码落地（避免二进制/换行问题）
    def write_command(self, doc: dict, stem: str) -> str:
        """⭐ 先把 base64 落到设备上的临时文件，再解码 mov 到 inbox。

        直接 `base64 -d > target` 在 adb shell 的 stdin 上不可靠（实测会写进 0 字节，
        桥读到"文件为空"）。分两步：`exec-out` 拿不到写通道，所以用 `adb shell` 的 stdin
        只写一个纯文本临时文件，再在设备端解码——两次调用都短且幂等。
        """
        import json as _json
        import subprocess
        text = _json.dumps(doc, ensure_ascii=False, indent=1) + "\n"
        b64 = base64.b64encode(text.encode("utf-8")).decode()
        tmp = "%s/.upload-%s.b64" % (self.root, stem)
        target = "%s/inbox/%s.json" % (self.root, stem)

        # 1) 建目录
        rc, out, err = self._run("mkdir -p %s/inbox %s/outbox" % (self.root, self.root))
        if rc != 0:
            raise RuntimeError("adb 建目录失败: %s %s" % (out.strip(), err.strip()))

        # 2) 写临时 b64 文件（stdin 只承载纯 ASCII，不经过 shell 解析）
        inner = "run-as %s sh -c %s" % (self.package, _shquote("cat > " + tmp))
        p = subprocess.run([self.adb, "-s", self.serial, "shell", inner],
                           input=b64, capture_output=True, text=True,
                           encoding="utf-8", errors="replace")
        if p.returncode != 0:
            raise RuntimeError("adb 上传命令失败: %s %s" % (p.stdout.strip(), p.stderr.strip()))

        # 3) 设备端解码 + 移动（这两步不带 stdin，最稳）
        rc, out, err = self._run(
            "sh -c 'base64 -d %s > %s.tmp && mv %s.tmp %s && rm -f %s'"
            % (tmp, target, target, target, tmp))
        if rc != 0:
            raise RuntimeError("adb 落盘命令失败: %s %s" % (out.strip(), err.strip()))
        return target

    # ---- 读结果
    def wait_result(self, stem: str, timeout: float) -> dict | None:
        import json as _json
        import time as _time
        target = "%s/outbox/%s.result.json" % (self.root, stem)
        deadline = _time.time() + timeout
        while _time.time() < deadline:
            rc, out, _ = self._run("cat %s 2>/dev/null" % target)
            if rc == 0 and out.strip():
                try:
                    return _json.loads(out)
                except Exception:
                    pass
            _time.sleep(0.4)
        return None

    # ---- 拉取截图
    # ⚠️ 二进制不能直接走 adb shell 管道（实测 2.2MB 只到 57 字节）；
    #    必须 base64 文本，并且用单参数 exec-out 取，避免被当成远端命令解析。
    def fetch(self, remote_rel: str, local_path: str) -> bool:
        import os
        import re
        import subprocess
        inner = "run-as %s base64 %s/%s" % (self.package, self.root, remote_rel)
        p = subprocess.run([self.adb, "-s", self.serial, "exec-out", inner],
                           capture_output=True, text=True, encoding="utf-8", errors="replace")
        text = p.stdout or ""
        if "iVBORw0KGgo" not in text:      # PNG base64 头部，确认拿到真数据
            return False
        b = re.sub(rb"[^A-Za-z0-9+/=]", b"", text.encode("ascii", "ignore"))
        os.makedirs(os.path.dirname(local_path) or ".", exist_ok=True)
        with open(local_path, "wb") as fh:
            fh.write(base64.b64decode(b))
        return True

    # ---- 拉取截图（= shot 的 name，自动找最新的同名文件）
    def pull_shot(self, name: str, local_path: str) -> bool:
        files = [f for f in self.listdir("shots") if f.startswith(name + "_") and f.endswith(".png")]
        if not files:
            return False
        files.sort()
        return self.fetch("shots/" + files[-1], local_path)

    # ---- 列目录 / 删除
    def listdir(self, remote_rel: str) -> list[str]:
        rc, out, _ = self._run("ls %s/%s 2>/dev/null" % (self.root, remote_rel))
        return [x.strip() for x in out.splitlines() if x.strip()] if rc == 0 else []

    def read_active(self) -> str:
        """读 active.json（桥执行命令时自己写的"当前正在跑哪条"）。"""
        rc, out, _ = self._run("cat %s/active.json 2>/dev/null" % self.root)
        if rc != 0 or not out.strip():
            return ""
        try:
            return (json.loads(out).get("file") or "")
        except Exception:
            return ""

    def cancel(self) -> bool:
        rc, _, _ = self._run("mkdir -p %s && : > %s/_cancel" % (self.root, self.root))
        return rc == 0

    def remove(self, remote_rel: str) -> bool:
        rc, _, _ = self._run("rm -f %s/%s" % (self.root, remote_rel))
        return rc == 0

    def write_result(self, name: str, body: dict) -> bool:
        """往设备上的 outbox 写一条结果（drop 撤回时用来"提前结账"）。"""
        import subprocess
        text = json.dumps(body, ensure_ascii=False, indent=1) + "\n"
        b64 = base64.b64encode(text.encode("utf-8")).decode()
        tmp = "%s/.result-%s.b64" % (self.root, name.replace("/", "_"))
        target = "%s/outbox/%s" % (self.root, name)
        inner = "run-as %s sh -c %s" % (self.package, _shquote("cat > " + tmp))
        p = subprocess.run([self.adb, "-s", self.serial, "shell", inner], input=b64,
                           capture_output=True, text=True, encoding="utf-8", errors="replace")
        if p.returncode != 0:
            return False
        rc, _, _ = self._run("sh -c 'base64 -d %s > %s.tmp && mv %s.tmp %s && rm -f %s'"
                             % (tmp, target, target, target, tmp))
        return rc == 0


def default_dir() -> str:
    appdata = os.environ.get("APPDATA")
    if not appdata:
        return ""
    return os.path.join(appdata, "Godot", "app_userdata", "植物大战僵尸杂交版", "Mods", "AgentBridge")


def resolve_dir(arg: str | None) -> str:
    path = arg or default_dir()
    if not path:
        return ""
    return os.path.abspath(os.path.expanduser(path))


def write_command(root: str, doc: dict) -> tuple[str, str]:
    inbox = os.path.join(root, "inbox")
    os.makedirs(inbox, exist_ok=True)
    stem = time.strftime("%Y%m%d-%H%M%S") + "-" + "".join(
        random.choice(string.ascii_lowercase + string.digits) for _ in range(4))
    path = os.path.join(inbox, stem + ".json")
    tmp = path + ".tmp"
    with open(tmp, "w", encoding="utf-8", newline="\n") as fh:
        json.dump(doc, fh, ensure_ascii=False, indent=1)
        fh.write("\n")
    os.replace(tmp, path)
    return path, stem


def _read_active_file(root: str, backend) -> str:
    """读"当前正在执行哪条命令"：安卓读设备上的 active.json，PC 读桥目录同名文件。"""
    if backend is not None:
        try:
            return backend.read_active()
        except Exception:
            return ""
    p = os.path.join(root, "active.json")
    try:
        with open(p, encoding="utf-8-sig") as fh:
            return (json.load(fh).get("file") or "")
    except Exception:
        return ""


def _local_remove(path: str) -> bool:
    """删本地一个文件（drop 撤回用）；不存在也算成功。"""
    try:
        os.remove(path)
        return True
    except FileNotFoundError:
        return True
    except Exception:
        return False


def wait_result(root: str, stem: str, timeout: float) -> dict | None:
    target = os.path.join(root, "outbox", stem + ".result.json")
    deadline = time.time() + timeout
    while time.time() < deadline:
        if os.path.isfile(target):
            try:
                with open(target, encoding="utf-8-sig") as fh:
                    return json.load(fh)
            except Exception:
                pass
        time.sleep(0.2)
    return None


def main() -> int:
    ap = argparse.ArgumentParser(description="驱动 PVZHE「AI 调试桥」")
    ap.add_argument("--dir", help="桥目录（默认 %%APPDATA%%\\...\\Mods\\AgentBridge）")
    ap.add_argument("--adb", nargs="?", const="adb", help="用 adb 驱动安卓真机（可给 adb 路径）")
    ap.add_argument("--serial", help="adb 设备序列号（--adb 时必填）")
    ap.add_argument("--package", default="xvwugame.PlantsVsZombies", help="安卓包名")
    ap.add_argument("--timeout", type=float, default=90.0, help="等结果秒数（默认 90；开战/选卡类脚本需要）")
    ap.add_argument("--no-wait", action="store_true", help="只写命令，不等结果")
    ap.add_argument("--pretty", action="store_true", help="打印结果里的 steps 摘要")
    ap.add_argument("--pull", metavar="LOCAL_PATH", help="（--adb 时）把本次结果里最后一个截图拉到本地")
    sub = ap.add_subparsers(dest="cmd", required=True)

    sub.add_parser("status", help="场景/战斗/窗口尺寸等状态")
    p = sub.add_parser("scene", help="直达场景")
    p.add_argument("name", help="MainMenu / LevelChoose / TowerDefense / ZenGarden / Sandbox / AwardSettlement / LevelEditorStage")
    p = sub.add_parser("dialog", help="开弹窗（Shop / Almanac / close）")
    p.add_argument("name")
    p = sub.add_parser("shot", help="截图")
    p.add_argument("name", nargs="?", default="shot")
    p.add_argument("--scale", type=float, default=1.0)
    p.add_argument("--clip", nargs=4, type=float, metavar=("X", "Y", "W", "H"))
    p.add_argument("--baseline", help="与基准图比对（名字）")
    p.add_argument("--max-diff-ratio", type=float, default=0.01)
    p.add_argument("--stable-tolerance", type=float, default=None,
                   help="画面稳定判定的容差（比例，默认 0.003=0.3%%；0=要求逐帧完全一致）")
    p.add_argument("--no-stable", action="store_true", help="跳过画面稳定等待，立刻截")
    p.add_argument("--ignore-rects", metavar="X,Y,W,H;X,Y,W,H", default=None,
                   help="【v0.1.4】基线比对时忽略的区域（整屏窗口像素，分号分隔多块）")
    p.add_argument("--rebaseline", action="store_true",
                   help="【v0.1.4】先删旧基准再重建（让带基线的脚本可重复执行）")
    p.add_argument("--pull", metavar="LOCAL_PATH", help="（--adb 时）把截图拉到本地这个路径")
    p = sub.add_parser("click", help="按窗口像素快速点击")
    p.add_argument("x", type=float)
    p.add_argument("y", type=float)
    p.add_argument("--button", default="left", choices=["left", "right", "middle"])
    p.add_argument("--hold-ms", type=float, default=70)
    p.add_argument("--count", type=int, default=1)
    p.add_argument("--warp", action="store_true", help="同时把真实光标挪过去（用完复原）")
    p = sub.add_parser("clickButton", help="按文字/名字点可见按钮")
    p.add_argument("--label")
    p.add_argument("--name")
    p.add_argument("--path")
    p.add_argument("--mode", default="mouse", choices=["mouse", "signal"])
    p = sub.add_parser("key", help="注入按键/文本")
    p.add_argument("key", nargs="?", help="Godot Key 名，如 Escape / Space / Enter")
    p.add_argument("--text", help="整串文本（ASCII 逐字符注入；含中文会自动走 input 直填）")
    p = sub.add_parser("input", help="直接给输入框赋值（中文/emoji 可靠）")
    p.add_argument("text", help="要写入的文本")
    p.add_argument("--path", help="输入框绝对路径（默认：当前有焦点的控件）")
    p.add_argument("--name", help="按节点名/类名找输入框")
    p.add_argument("--append", action="store_true", help="追加到原文本后面（默认覆盖）")
    p.add_argument("--submit", action="store_true", help="额外触发 text_submitted（相当于按回车）")
    p = sub.add_parser("touch", help="单点触摸（action=tap/down/up/move）")
    p.add_argument("x", type=float)
    p.add_argument("y", type=float)
    p.add_argument("--action", default="tap", choices=["tap", "down", "up", "move"])
    p.add_argument("--index", type=int, default=0, help="手指编号（多点手势第二根=1）")
    p.add_argument("--hold-ms", type=float, default=80)
    p.add_argument("--to", nargs=2, type=float, metavar=("X", "Y"),
                   help="拖动到哪（窗口像素），给了就走 move 手势")
    p.add_argument("--steps", type=int, default=6)
    p = sub.add_parser("pinch", help="双指缩放/旋转手势")
    p.add_argument("cx", type=float, help="手势中心 X（窗口像素）")
    p.add_argument("cy", type=float, help="手势中心 Y（窗口像素）")
    p.add_argument("--from", dest="from_dist", type=float, default=120, help="两指起始间距（像素）")
    p.add_argument("--to", dest="to_dist", type=float, default=260, help="两指结束间距（像素）")
    p.add_argument("--angle", type=float, default=0, help="旋转角度（度，正=顺时针）")
    p.add_argument("--steps", type=int, default=10)
    p.add_argument("--hold-ms", type=float, default=0, help="末态保持多久再抬手")
    p = sub.add_parser("move", help="移动真实光标")
    p.add_argument("x", type=float)
    p.add_argument("y", type=float)
    p.add_argument("--restore", action="store_true")
    p = sub.add_parser("plant", help="第 slot 张卡种到 (row,col)；或用 --items 批量")
    p.add_argument("slot", type=int, nargs="?", default=None)
    p.add_argument("row", type=int, nargs="?", default=None)
    p.add_argument("col", type=int, nargs="?", default=None)
    p.add_argument("--free", action="store_true", help="不扣阳光不进冷却")
    p.add_argument("--no-sun", action="store_true", help="用卡但不扣阳光")
    p.add_argument("--items", metavar="S,R,C;S,R,C", default=None,
                   help="【v0.1.4】批量种植：slot,row,col 用分号分隔多组")
    p.add_argument("--batch-optional", action="store_true",
                   help="【v0.1.4】某格失败不中断整条命令")
    p = sub.add_parser("shovel", help="铲掉某格；或用 --items 批量")
    p.add_argument("row", type=int, nargs="?", default=None)
    p.add_argument("col", type=int, nargs="?", default=None)
    p.add_argument("--percentage", type=float, default=0.5)
    p.add_argument("--items", metavar="R,C;R,C", default=None,
                   help="【v0.1.4】批量铲除：row,col 用分号分隔多组（可加第三项 percentage）")
    p.add_argument("--batch-optional", action="store_true",
                   help="【v0.1.4】某格失败不中断整条命令")
    p = sub.add_parser("glove", help="手套搬运")
    p.add_argument("from_row", type=int)
    p.add_argument("from_col", type=int)
    p.add_argument("to_row", type=int)
    p.add_argument("to_col", type=int)
    p = sub.add_parser("level", help="用关卡 JSON 直接开战")
    p.add_argument("file")
    p.add_argument("--mode", default="Sandbox")
    p = sub.add_parser("console", help="转发宿主控制台命令")
    p.add_argument("text")
    p = sub.add_parser("dump", help="探针")
    p.add_argument("what", nargs="?", default="status",
                   choices=["status", "tree", "buttons", "dialogs", "cards", "grid", "input", "all"])
    p.add_argument("--depth", type=int, default=4, help="tree 的深度（默认 4）")
    p = sub.add_parser("backgrounder", help="打开/关闭失焦自动暂停")
    p.add_argument("state", nargs="?", default="on", choices=["on", "off"])
    p = sub.add_parser("wait", help="等待")
    p.add_argument("--ms", type=float, default=0)
    p.add_argument("--scene")
    p.add_argument("--battle", action="store_true")
    p.add_argument("--dialog")
    p.add_argument("--node")
    p.add_argument("--gone", action="store_true")
    p = sub.add_parser("pause", help="暂停/恢复、时间倍率")
    p.add_argument("state", nargs="?", default="on", choices=["on", "off"])
    p.add_argument("--time-scale", type=float, default=0)
    p = sub.add_parser("slot", help="按槽位选卡（走宿主原生 Pressed）")
    p.add_argument("slot", type=int)
    p.add_argument("--off", action="store_true")
    p.add_argument("--force", action="store_true")
    p = sub.add_parser("drag", help="拖拽手势")
    p.add_argument("x1", type=float); p.add_argument("y1", type=float)
    p.add_argument("x2", type=float); p.add_argument("y2", type=float)
    p.add_argument("--steps", type=int, default=8)
    p = sub.add_parser("drop", help="撤回排队中的命令（当前正在执行的那条不动）")
    p.add_argument("--match", help="只撤文件名里含这段文字的")
    p.add_argument("--ids", nargs="+", help="按文件名/命令 id 精确撤")
    p.add_argument("--scripts", action="store_true", help="额外撤 scripts\\ 里还没跑的预设脚本")
    p.add_argument("--keep", type=int, default=0, help="保留最靠前的 N 条（默认 0=全撤）")
    p.add_argument("--dry-run", action="store_true", help="只列出会被撤的，不真删")
    p = sub.add_parser("queue", help="列出排队中的命令与预设脚本（= drop --dry-run --scripts）")
    p = sub.add_parser("adventure", help="按章节/关卡号直达原版关卡")
    p.add_argument("chapter", type=int); p.add_argument("level", type=int)
    p.add_argument("--difficulty")
    p.add_argument("--mode-key", default="Adventure")
    p = sub.add_parser("script", help="管理预设脚本（scripts\\*.json，启动自动执行）")
    p.add_argument("name", nargs="?")
    p.add_argument("--body", help="脚本内容（ops 数组或 {ops:[...]}）")
    p.add_argument("--file", help="从文件读脚本内容")
    p.add_argument("--list", action="store_true", help="列出已有脚本")
    p.add_argument("--install", help="把 Mod 自带的预置脚本装到桥目录（名字或 all）")
    p = sub.add_parser("cancel", help="中断当前正在执行的命令（写 _cancel 哨兵）")
    p = sub.add_parser("keys", help="列出可用植物/僵尸键")
    p.add_argument("--kind", default="plant", choices=["plant", "zombie"])
    p.add_argument("--limit", type=int, default=400)
    p = sub.add_parser("node", help="节点详情（类名/矩形/文本/属性）")
    p.add_argument("--path")
    p.add_argument("--name")
    p.add_argument("--props", action="store_true")
    p.add_argument("--property", metavar="A/B/C", default=None,
                   help="【v0.1.4】按点路径取任意字段，如 position/x、config/name、get_children()")
    p = sub.add_parser("scroll", help="滚轮")
    p.add_argument("x", type=float)
    p.add_argument("y", type=float)
    p.add_argument("--notches", type=int, default=-1)
    p = sub.add_parser("waitSlot", help="等某槽位的卡可用（冷却结束/阳光够）")
    p.add_argument("slot", type=int)
    p.add_argument("--timeout-ms", type=int, default=60000)
    p = sub.add_parser("levellist", help="列出关卡大类/章节/关卡")
    p.add_argument("--mode-key", default="Adventure")
    p.add_argument("--chapter", type=int, default=0)
    p.add_argument("--level", type=int, default=0)
    p = sub.add_parser("audio", help="当前音量与正在播放的流")
    p = sub.add_parser("readlog", help="读 godot.log 尾部")
    p.add_argument("--lines", type=int, default=80)
    p.add_argument("--filter")
    p = sub.add_parser("modsetting", help="读写任意 Mod 的配置项")
    p.add_argument("mod")
    p.add_argument("key", nargs="?")
    p.add_argument("--set", help="要写入的 JSON 值，例如 --set '\"tr\"' 或 --set 20")
    p = sub.add_parser("longpress", help="长按")
    p.add_argument("x", type=float)
    p.add_argument("y", type=float)
    p.add_argument("--hold-ms", type=float, default=800)
    p = sub.add_parser("pixel", help="取某点颜色")
    p.add_argument("x", type=float)
    p.add_argument("y", type=float)
    p = sub.add_parser("compare", help="比两张截图")
    p.add_argument("a")
    p.add_argument("b")
    p.add_argument("--stride", type=int, default=1)
    p = sub.add_parser("choose", help="在选卡界面按名字选卡并开打")
    p.add_argument("cards", help="逗号分隔的卡名，例如 PlantSunflowerPea,PlantFirenut")
    p.add_argument("--no-start", action="store_true", help="只选卡，不点开始")
    p = sub.add_parser("gloveFeature", help="给原版关补挂手套 Feature（没装手套 Mod 时才需要）")
    p = sub.add_parser("report", help="读脚本级汇总报告（report.json）")
    p.add_argument("--raw", action="store_true", help="打印原始 JSON")
    p = sub.add_parser("call", help="在命令里展开另一个脚本（复用）")
    p.add_argument("script")
    p = sub.add_parser("assert", help="断言：场景/战斗/节点/文字/按钮/槽位/数量/取色")
    p.add_argument("--scene")
    p.add_argument("--battle", choices=["true", "false"])
    p.add_argument("--node")
    p.add_argument("--path")
    p.add_argument("--visible", choices=["true", "false"], default="true")
    p.add_argument("--text")
    p.add_argument("--button-name", help="按钮节点名（图片按钮没有文字，用它）")
    p.add_argument("--button-label", help="按钮文字")
    p.add_argument("--enabled", choices=["true", "false"], default="true")
    p.add_argument("--slot-key", type=int, help="槽位号（1 开始），配 --key 断言是哪张卡")
    p.add_argument("--key", help="期望的卡片 saveKey 或名称（可子串匹配）")
    p.add_argument("--count-name", help="按类名/节点名统计数量")
    p.add_argument("--count", type=int, default=1)
    p.add_argument("--count-visible", choices=["true", "false"], default="true")
    p.add_argument("--no-contains", action="store_true")
    p.add_argument("--slot", type=int)
    p.add_argument("--ready", choices=["true", "false"], default="true")
    p.add_argument("--pixel", nargs=3, metavar=("X", "Y", "HEX"))
    p.add_argument("--region", nargs=5, metavar=("X", "Y", "W", "H", "HEX"))
    p.add_argument("--tolerance", type=float, default=24)
    p = sub.add_parser("clean", help="清理桥目录")
    p.add_argument("what", nargs="?", default="all", choices=["all", "shots", "done", "outbox"])
    p.add_argument("--keep-files", type=int, default=0)
    p = sub.add_parser("record", help="把一段 ops JSON 存成可回访的用例")
    p.add_argument("name")
    p.add_argument("json")
    p = sub.add_parser("replay", help="执行用例文件（--repeat 可反复跑做回归）")
    p.add_argument("name")
    p.add_argument("--repeat", type=int, default=1)
    p = sub.add_parser("seq", help="多步命令（JSON 数组字符串）")
    p.add_argument("json")
    p = sub.add_parser("raw", help="直接发一段 JSON（对象=单步，或 {\"ops\":[...]}）")
    p.add_argument("json", nargs="?")
    p.add_argument("--file")

    args = ap.parse_args()
    backend = None
    root = None
    if args.adb:
        if not args.serial:
            print("--adb 需要同时给 --serial（adb devices 里看到的序列号）")
            return 3
        backend = AdbBackend(args.adb, args.serial, args.package)
        if not backend.exists():
            print("设备上找不到桥目录 %s —— 先启动一次游戏让 Mod 建目录" % backend.root)
            return 3
    else:
        root = resolve_dir(args.dir)
        if not root or not os.path.isdir(root):
            print("找不到桥目录：" + (root or "<空>"))
            print("请先启用「AI 调试桥」Mod 并重启游戏（Mod 会在 user://Mods/AgentBridge 建目录）。")
            return 3

    if args.cmd == "report":
        path = os.path.join(root, "report.json")
        if not os.path.isfile(path):
            print("还没有报告（先跑过至少一条命令）。")
            return 3
        with open(path, encoding="utf-8-sig") as fh:
            doc = json.load(fh)
        if args.raw:
            print(json.dumps(doc, ensure_ascii=False, indent=1))
            return 0
        print("报告时间 %s ｜ 共 %d 个 id / %d 次运行 / 通过 %d 次 ｜ 真失败 %d 个 ｜ 预期失败 %d 个"
              % (doc.get("generatedAt"), doc.get("totalIds"), doc.get("totalRuns"),
                 doc.get("totalPasses"), doc.get("lastRunFailed"),
                 doc.get("lastRunExpectedFailed", 0)))
        for r in doc.get("runs", []):
            if r.get("lastOk"):
                flag = "PASS"
            elif r.get("expectFail"):
                flag = "XFAIL"
            else:
                flag = "FAIL"
            line = "  [%s] %-28s runs=%s passes=%s" % (
                flag, r.get("id"), r.get("runs"), r.get("passes"))
            if not r.get("lastOk"):
                line += "  failedStep=%s err=%s" % (
                    r.get("lastFailedStep") or "-", (r.get("lastError") or "")[:60])
                if r.get("lastFailureShot"):
                    line += "\n        shot: " + r["lastFailureShot"]
            print(line)
        return 0

    if args.cmd == "script":
        sdir = os.path.join(root, "scripts")
        os.makedirs(sdir, exist_ok=True)
        if args.list:
            for f in sorted(os.listdir(sdir)):
                if f.endswith(".json"):
                    print(f)
            return 0
        if getattr(args, "install", None):
            here = os.path.dirname(os.path.abspath(__file__))
            src_dir = os.path.join(here, "scripts")
            want = args.install
            names = ([want] if want != "all" else sorted(os.listdir(src_dir)))
            copied = []
            for nm in names:
                fn = nm if nm.endswith(".json") else nm + ".json"
                src = os.path.join(src_dir, fn)
                if not os.path.isfile(src):
                    print("没有预置脚本：" + src)
                    continue
                dst = os.path.join(sdir, fn)
                shutil.copyfile(src, dst)
                copied.append(fn)
            print("installed: " + (", ".join(copied) if copied else "无"))
            return 0 if copied else 1
        if not args.body:
            print("需要 --body '<ops JSON>' 或 --file path")
            return 1
        body = args.body
        if args.file:
            with open(args.file, encoding="utf-8-sig") as fh:
                body = fh.read()
        name = args.name or ("script-%s.json" % time.strftime("%H%M%S"))
        if not name.endswith(".json"):
            name += ".json"
        doc = json.loads(body)
        if "ops" not in doc:
            doc = {"ops": doc if isinstance(doc, list) else [doc]}
        doc.setdefault("id", os.path.splitext(name)[0])
        path = os.path.join(sdir, name)
        with open(path, "w", encoding="utf-8", newline="\n") as fh:
            json.dump(doc, fh, ensure_ascii=False, indent=1)
            fh.write("\n")
        print("saved script: " + path)
        print("游戏启动后会自动执行（也可随时跑一次）；执行完移到 scripts\\_done\\")
        return 0

    if args.cmd == "record":
        cases = os.path.join(root, "cases")
        os.makedirs(cases, exist_ok=True)
        name = args.name if args.name.endswith(".json") else args.name + ".json"
        path = os.path.join(cases, name)
        with open(path, "w", encoding="utf-8", newline="\n") as fh:
            json.dump({"ops": json.loads(args.json)}, fh, ensure_ascii=False, indent=1)
            fh.write("\n")
        print("saved case: " + path)
        return 0

    if args.cmd == "replay":
        path = os.path.expanduser(args.name)
        if not os.path.isabs(path) and os.sep not in path and "/" not in path:
            path = os.path.join(root, "cases", path)
        if not os.path.isfile(path) and not path.endswith(".json"):
            path = path + ".json"
        if not os.path.isfile(path):
            print("找不到用例文件：" + path)
            return 3
        with open(path, encoding="utf-8-sig") as fh:
            doc = json.load(fh)
        rc = 0
        body_ops = doc.get("ops", doc)
        steps = len(body_ops) if isinstance(body_ops, list) else 1
        budget = max(args.timeout, min(600.0, 20.0 * steps))
        for i in range(max(1, args.repeat)):
            body = {"ops": doc.get("ops", doc), "id": "{}-{}".format(args.name, i + 1)}
            _p, stem = write_command(root, body)
            res = wait_result(root, stem, budget)
            ok = bool(res and res.get("ok"))
            print("[{}/{}] {}".format(i + 1, args.repeat, "PASS" if ok else "FAIL"))
            if not ok:
                rc = 1
                if res:
                    print(json.dumps(res.get("steps"), ensure_ascii=False, indent=1)[:1200])
        return rc

    if args.cmd == "cancel":
        if backend is not None:
            print("cancel sent: " + ("ok" if backend.cancel() else "失败"))
            return 0
        sentinel = os.path.join(root, "_cancel")
        with open(sentinel, "w", encoding="ascii") as fh:
            fh.write("1")
        print("cancel sentinel written: " + sentinel)
        return 0

    if args.cmd in ("drop", "queue"):
        # ⭐ 撤回**必须在本地/主机侧删文件**，不能再发一条命令进 inbox：
        #    那样它只会排到队尾，前面的命令照跑（等于没用）。
        #    正在执行的那条命令的 inbox 文件还在（执行完才归档），这里按"最靠前的 1 条"保护它。
        #    ⚠️ 代价：如果队列原先是空的、游戏正在执行 preset 脚本，那头一条可能被误删；
        #       需要精确控制时用 --ids 指定。
        dry = args.cmd == "queue" or getattr(args, "dry_run", False)
        match = getattr(args, "match", None)
        ids = getattr(args, "ids", None) or []
        keep = max(0, getattr(args, "keep", 0))
        want_scripts = True if args.cmd == "queue" else getattr(args, "scripts", False)
        # 只有**显式**给了 --ids 才按 id 过滤（否则"任何子串都不匹配"会把所有命令都撤掉）
        ids_explicit = bool(ids)

        # 先问游戏"正在跑哪条"（status 里的 activeFile）。问不到（游戏没开/超时）就退回
        # "保护文件名最靠前的 1 条"这种保守策略 —— 那条最可能正在执行。
        # 先看桥目录根下的 active.json（游戏执行命令时自己写的），**不用发命令问**——
        # status 自己也得排队，排在长命令后面就永远读不到"当前这条"。
        active = ""
        try:
            active = _read_active_file(root, backend)
        except Exception:
            active = ""

        listing = backend.listdir("inbox") if backend is not None else (
            sorted(os.listdir(os.path.join(root, "inbox")))
            if os.path.isdir(os.path.join(root, "inbox")) else [])
        cmds = sorted([f for f in listing if f.endswith(".json")])
        if not active and not dry and len(cmds) > 1:
            # 读不到 active.json（旧版本 Mod / 游戏没跑）时保守保护最靠前的一条
            active = cmds[0]
        shots = []
        skipped = []
        for i, fn in enumerate(cmds):
            stem = fn[:-5]
            if active and fn == active:
                skipped.append((fn, "active"))
                continue
            if keep and i < keep:
                skipped.append((fn, "keep"))
                continue
            if match and match.lower() not in fn.lower():
                continue
            if ids_explicit and not any(w.lower() in stem.lower() or w.lower() in fn.lower() for w in ids):
                continue
            shots.append(("inbox", fn))

        if want_scripts:
            slist = backend.listdir("scripts") if backend is not None else (
                sorted(os.listdir(os.path.join(root, "scripts")))
                if os.path.isdir(os.path.join(root, "scripts")) else [])
            for fn in sorted([f for f in slist if f.endswith(".json")]):
                if match and match.lower() not in fn.lower():
                    continue
                if ids_explicit and not any(w.lower() in fn.lower() for w in ids):
                    continue
                shots.append(("scripts", fn))

        if not shots:
            print("队列里没有被撤的命令（inbox %d 条%s）"
                  % (len(cmds), "，scripts 未查" if not want_scripts else "，scripts 已查"))
            for fn, why in skipped:
                print("  (跳过 %s：%s)" % (fn, "正在执行" if why == "active" else "按 --keep 保留"))
            return 0
        print(("将撤回" if dry else "撤回") + " %d 条：" % len(shots))
        for fn, why in skipped:
            print("  (跳过 %s：%s)" % (fn, "正在执行" if why == "active" else "按 --keep 保留"))
        for folder, fn in shots:
            print("  - %s/%s" % (folder, fn))
            if dry:
                continue
            ok = backend.remove(folder + "/" + fn) if backend is not None else _local_remove(
                os.path.join(root, folder, fn))
            # 补一条"已撤回"结果，免得外部等待方一直等到超时
            if ok:
                body = {"id": fn[:-5] if fn.endswith(".json") else fn, "ok": False,
                        "dropped": True, "error": "命令已被 drop 撤回（未执行）",
                        "time": time.strftime("%Y-%m-%dT%H:%M:%S")}
                if backend is not None:
                    backend.write_result(fn[:-5] + ".result.json", body)
                else:
                    p = os.path.join(root, "outbox", fn[:-5] + ".result.json")
                    os.makedirs(os.path.dirname(p), exist_ok=True)
                    with open(p, "w", encoding="utf-8", newline="\n") as fh:
                        json.dump(body, fh, ensure_ascii=False, indent=1)
            print("    %s" % ("ok" if ok else "失败"))
        return 0

    ops = build_ops(args)
    if ops is None:
        return 1
    doc = ops if "ops" in ops else {"ops": [ops]}
    doc.setdefault("id", time.strftime("%H%M%S"))

    if backend is not None:
        stem = time.strftime("%Y%m%d-%H%M%S") + "-" + "".join(
            random.choice(string.ascii_lowercase + string.digits) for _ in range(4))
        path = backend.write_command(doc, stem)
    else:
        path, stem = write_command(root, doc)
    if args.no_wait:
        print("queued " + str(path))
        return 0

    result = backend.wait_result(stem, args.timeout) if backend is not None else wait_result(root, stem, args.timeout)
    if result is None:
        print("超时：" + str(args.timeout) + "s 内没有结果（游戏没开？Mod 没启用？看 logs/godot.log）")
        return 2

    if backend is not None and getattr(args, "pull", None):
        # 支持：直接 shot、seq/raw（取结果里最后一个 shot 的 name）、以及带 clip 的 shot
        shot_name = None
        if args.cmd == "shot":
            shot_name = getattr(args, "name", None) or "shot"
        elif result:
            for st in reversed(result.get("steps", [])):
                if st.get("op") == "shot" and st.get("ok"):
                    data = st.get("data") or {}
                    path = data.get("path") or ""
                    base = os.path.basename(path)
                    shot_name = base.rsplit("_", 1)[0] if "_" in base else None
                    break
        if shot_name:
            ok_pull = backend.pull_shot(shot_name, args.pull)
            print(("已拉取截图 -> " if ok_pull else "拉取截图失败 -> ") + args.pull)
        else:
            print("结果里没有成功的 shot，未拉取")

    print(json.dumps(result, ensure_ascii=False, indent=1))
    if args.pretty:
        for step in result.get("steps", []):
            print("  - {op} ok={ok} {note}".format(
                op=step.get("op"), ok=step.get("ok"), note=step.get("note", "")))
    return 0 if result.get("ok") else 1


def parse_ignore_rects(spec):
    """把 "X,Y,W,H;X,Y,W,H" 解析成 [[x,y,w,h], ...]（v0.1.4 shot.ignoreRects）。"""
    if not spec:
        return None
    out = []
    for chunk in str(spec).replace("|", ";").split(";"):
        chunk = chunk.strip()
        if not chunk:
            continue
        parts = [p.strip() for p in chunk.split(",") if p.strip() != ""]
        if len(parts) != 4:
            raise SystemExit("--ignore-rects 每组要 4 个数字 X,Y,W,H，收到：" + chunk)
        try:
            out.append([int(float(v)) for v in parts])
        except ValueError:
            raise SystemExit("--ignore-rects 有非数字：" + chunk)
    return out or None


def parse_plant_items(spec):
    """把 "S,R,C;S,R,C" 解析成 [[slot,row,col], ...]（v0.1.4 plant.items）。"""
    if not spec:
        return None
    out = []
    for chunk in str(spec).replace("|", ";").split(";"):
        chunk = chunk.strip()
        if not chunk:
            continue
        parts = [p.strip() for p in chunk.split(",") if p.strip() != ""]
        if len(parts) != 3:
            raise SystemExit("--items（plant）每组要 3 个数字 slot,row,col，收到：" + chunk)
        try:
            out.append([int(float(v)) for v in parts])
        except ValueError:
            raise SystemExit("--items 有非数字：" + chunk)
    return out or None


def parse_shovel_items(spec):
    """把 "R,C;R,C"（第三项可选 percentage）解析成 [[row,col], ...]（v0.1.4 shovel.items）。"""
    if not spec:
        return None
    out = []
    for chunk in str(spec).replace("|", ";").split(";"):
        chunk = chunk.strip()
        if not chunk:
            continue
        parts = [p.strip() for p in chunk.split(",") if p.strip() != ""]
        if len(parts) not in (2, 3):
            raise SystemExit("--items（shovel）每组要 row,col（可加 percentage），收到：" + chunk)
        try:
            nums = [float(v) for v in parts]
        except ValueError:
            raise SystemExit("--items 有非数字：" + chunk)
        row, col = int(nums[0]), int(nums[1])
        if len(nums) == 3:
            out.append([row, col, nums[2]])
        else:
            out.append([row, col])
    return out or None


def build_ops(args) -> dict | None:
    c = args.cmd
    if c == "status":
        return {"op": "status"}
    if c == "scene":
        return {"op": "scene", "name": args.name}
    if c == "dialog":
        return {"op": "dialog", "name": args.name}
    if c == "shot":
        out = {"op": "shot", "name": args.name, "scale": args.scale}
        if args.clip:
            out["clip"] = [float(v) for v in args.clip]
        if args.baseline:
            out["baseline"] = args.baseline
            out["maxDiffRatio"] = args.max_diff_ratio
        if getattr(args, "stable_tolerance", None) is not None:
            out["stableTolerance"] = args.stable_tolerance
        if getattr(args, "no_stable", False):
            out["stable"] = False
        rects = parse_ignore_rects(getattr(args, "ignore_rects", None))
        if rects:
            out["ignoreRects"] = rects
        if getattr(args, "rebaseline", False):
            out["rebaseline"] = True
        return out
    if c == "click":
        return {"op": "click", "x": args.x, "y": args.y, "button": args.button,
                "holdMs": args.hold_ms, "count": args.count, "warp": args.warp}
    if c == "clickButton":
        return {"op": "clickButton", "label": args.label, "name": args.name,
                "path": args.path, "mode": args.mode}
    if c == "key":
        if getattr(args, "text", None):
            return {"op": "key", "text": args.text}
        return {"op": "key", "key": args.key}
    if c == "input":
        out = {"op": "input", "text": args.text,
               "mode": "append" if args.append else "replace", "submit": args.submit}
        if args.path:
            out["path"] = args.path
        if args.name:
            out["name"] = args.name
        return out
    if c == "touch":
        out = {"op": "touch", "x": args.x, "y": args.y, "action": args.action,
               "index": args.index, "holdMs": args.hold_ms, "steps": args.steps}
        if args.to:
            out["to"] = [float(args.to[0]), float(args.to[1])]
            if args.action == "tap":
                out["action"] = "move"
        return out
    if c == "pinch":
        return {"op": "pinch", "center": [args.cx, args.cy],
                "from": args.from_dist, "to": args.to_dist,
                "angleDeg": args.angle, "steps": args.steps, "holdMs": args.hold_ms}
    if c == "drop":
        out = {"op": "drop", "scripts": args.scripts, "keep": args.keep, "dryRun": args.dry_run}
        if args.match:
            out["match"] = args.match
        if args.ids:
            out["ids"] = args.ids
        return out
    if c == "queue":
        return {"op": "drop", "scripts": True, "dryRun": True}
    if c == "move":
        return {"op": "move", "x": args.x, "y": args.y, "restore": args.restore}
    if c == "plant":
        # 【v0.1.4】--items "1,3,3;2,3,4"（slot,row,col 分号分隔）= 批量
        if getattr(args, "items", None):
            return {"op": "plant", "items": parse_plant_items(args.items),
                    "free": args.free, "useSun": not (args.free or args.no_sun),
                    "batchOptional": bool(getattr(args, "batch_optional", False))}
        return {"op": "plant", "slot": args.slot, "row": args.row, "col": args.col,
                "free": args.free, "useSun": not (args.free or args.no_sun)}
    if c == "shovel":
        # 【v0.1.4】--items "3,3;3,4"（row,col 分号分隔）= 批量
        if getattr(args, "items", None):
            return {"op": "shovel", "items": parse_shovel_items(args.items),
                    "batchOptional": bool(getattr(args, "batch_optional", False))}
        return {"op": "shovel", "row": args.row, "col": args.col, "percentage": args.percentage}
    if c == "glove":
        return {"op": "glove", "fromRow": args.from_row, "fromCol": args.from_col,
                "toRow": args.to_row, "toCol": args.to_col}
    if c == "level":
        return {"op": "level", "file": os.path.abspath(args.file), "mode": args.mode}
    if c == "console":
        return {"op": "console", "text": args.text}
    if c == "dump":
        out = {"op": "dump", "what": args.what}
        if getattr(args, "depth", None):
            out["depth"] = args.depth
        return out
    if c == "backgrounder":
        return {"op": "backgrounder", "on": args.state == "on"}
    if c == "wait":
        return {"op": "wait", "ms": args.ms, "scene": args.scene, "battle": args.battle,
                "dialog": args.dialog, "node": args.node, "gone": args.gone}
    if c == "pause":
        return {"op": "pause", "on": args.state == "on", "timeScale": args.time_scale}
    if c == "slot":
        return {"op": "slot", "slot": args.slot, "on": not args.off, "force": args.force}
    if c == "drag":
        return {"op": "drag", "from": [args.x1, args.y1], "to": [args.x2, args.y2],
                "steps": args.steps}
    if c == "adventure":
        return {"op": "adventure", "chapter": args.chapter, "level": args.level,
                "difficulty": args.difficulty, "modeKey": args.mode_key}
    if c == "keys":
        return {"op": "keys", "kind": args.kind, "limit": args.limit}
    if c == "node":
        out = {"op": "node", "path": args.path, "name": args.name, "props": args.props}
        prop = getattr(args, "property", None)
        if prop:
            out["property"] = prop
        return out
    if c == "scroll":
        return {"op": "scroll", "x": args.x, "y": args.y, "notches": args.notches}
    if c == "waitSlot":
        return {"op": "waitSlot", "slot": args.slot, "timeoutMs": args.timeout_ms}
    if c == "levellist":
        return {"op": "levellist", "modeKey": args.mode_key, "chapter": args.chapter, "level": args.level}
    if c == "audio":
        return {"op": "audio"}
    if c == "readlog":
        return {"op": "readlog", "lines": args.lines, "filter": args.filter}
    if c == "modsetting":
        out = {"op": "modsetting", "mod": args.mod, "key": args.key}
        if args.set is not None:
            out["set"] = json.loads(args.set)
        return out
    if c == "longpress":
        return {"op": "longpress", "x": args.x, "y": args.y, "holdMs": args.hold_ms}
    if c == "pixel":
        return {"op": "pixel", "x": args.x, "y": args.y}
    if c == "compare":
        return {"op": "compare", "a": args.a, "b": args.b, "stride": args.stride}
    if c == "clean":
        return {"op": "clean", "what": args.what, "keepFiles": args.keep_files}
    if c == "choose":
        return {"op": "choose", "cards": args.cards, "start": not args.no_start}
    if c == "gloveFeature":
        return {"op": "gloveFeature"}
    if c == "report":
        return {"op": "report"}
    if c == "call":
        return {"op": "call", "script": args.script}
    if c == "assert":
        out = {"op": "assert", "tolerance": args.tolerance, "visible": args.visible == "true",
               "ready": args.ready == "true", "contains": not args.no_contains}
        if args.scene: out["scene"] = args.scene
        if args.battle is not None: out["battle"] = args.battle == "true"
        if args.node: out["node"] = args.node
        if args.path: out["path"] = args.path
        if args.text: out["text"] = args.text
        if args.button_name: out["buttonName"] = args.button_name
        if args.button_label: out["buttonLabel"] = args.button_label
        if args.button_name or args.button_label: out["enabled"] = args.enabled == "true"
        if args.slot: out["slot"] = args.slot
        if args.slot_key and args.key:
            out["slotKey"] = args.slot_key
            out["key"] = args.key
        if args.count_name:
            out["countName"] = args.count_name
            out["count"] = args.count
            out["countVisible"] = args.count_visible == "true"
        if args.pixel:
            out["pixel"] = [float(args.pixel[0]), float(args.pixel[1]), args.pixel[2]]
        if args.region:
            out["region"] = [float(args.region[0]), float(args.region[1]),
                             float(args.region[2]), float(args.region[3]), args.region[4]]
        return out
    if c == "seq":
        return {"ops": json.loads(args.json)}
    if c == "raw":
        if args.file:
            with open(args.file, encoding="utf-8-sig") as fh:
                doc = json.load(fh)
        elif args.json:
            doc = json.loads(args.json)
        else:
            print("raw 需要一段 JSON 或 --file")
            return None
        # 顶层直接给数组时按"多步命令"处理（否则会被当成单步、报"步骤不是 JSON 对象"）
        if isinstance(doc, list):
            return {"ops": doc}
        return doc
    print("未知子命令")
    return None


if __name__ == "__main__":
    sys.exit(main())
