# -*- coding: utf-8 -*-
"""把 10 条预置脚本 + README 打��� DLL（生成 runtime_src/AbBundled.cs）。

为什么用 base64：
    脚本是 JSON、README 是 Markdown，里面有大量双引号/反斜杠/花括号/代码块。
    直接写成 C# 字符串极易踩转义坑 —— 本项目曾因 verbatim string 少写一个引号
    导致 488 个编译错误。base64 只含 [A-Za-z0-9+/=]，零转义风险。

用法：
    python mods/AgentBridge/_gen_bundled.py          # 重新生成 AbBundled.cs
    python mods/AgentBridge/_gen_bundled.py --check  # 只检查是否过期（不写文件）
"""
from __future__ import annotations

import argparse
import base64
import glob
import hashlib
import io
import os
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
SCRIPTS = os.path.join(HERE, "scripts")
README = os.path.join(HERE, "README.md")
OUT = os.path.join(HERE, "runtime_src", "AbBundled.cs")

HEADER = '''using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;

/// <summary>
/// 打进 DLL 的"随包附带文件"：scripts/ 里的预置脚本 + README 手册。
/// <para>
/// 目的：只拿到一个 .pmod 的人（没有源码目录）也能有示例脚本可抄、有完整手册可读。
/// 释放位置刻意选择：
///   · 脚本 → <c>scripts\\_templates\\</c>（桥的自动执行只扫 scripts\\ 顶层，子目录不会被自动跑，
///     否则"释放→自动跑→移进 _done→下次启动再释放"会无限循环）
///   · README → 桥目录根 <c>README-AgentBridge.md</c>
/// </para>
/// <para>
/// ⚠️ 内容用 base64 而不是原样字符串：脚本/README 里有大量双引号与反斜杠，
/// 直接写 C# 字符串极易踩转义坑（本项目曾因 verbatim string 少一个引号产生 488 个编译错误）。
/// 本文件由 <c>_gen_bundled.py</c> 生成，**不要手改**。
/// </para>
/// </summary>
internal static class AbBundled
{
\t// 生成来源的指纹（改了脚本/README 就要重新生成，校验用）
\tinternal const string BuildId = "%(build_id)s";

\t/// <summary>模板脚本释放到的子目录（相对桥目录）。</summary>
\tinternal const string TemplatesRel = "scripts/_templates";

\t/// <summary>手册释放到的文件名（桥目录根）。</summary>
\tinternal const string ReadmeName = "README-AgentBridge.md";

\t/// <summary>文件名 → base64(UTF-8 内容)。</summary>
\tprivate static readonly Dictionary<string, string> Scripts =
\t\tnew Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
\t{
%(entries)s\t};

\tprivate const string ReadmeB64 = "%(readme)s";

\t/// <summary>
\t/// 释放随包文件到桥目录。<b>只补缺、不覆盖</b> —— 用户手改过的脚本/文档不能被冲掉。
\t/// 返回统计：{written:[...], existing:[...], failed:[...]}
\t/// </summary>
\tinternal static JsonObject Release(AbFs fs)
\t{
\t\tvar written = new JsonArray();
\t\tvar existing = new JsonArray();
\t\tvar failed = new JsonArray();
\t\ttry
\t\t{
\t\t\tif (fs == null || string.IsNullOrEmpty(fs.Root))
\t\t\t{
\t\t\t\treturn null;
\t\t\t}
\t\t\tstring tplDir = Path.Combine(fs.Root, "scripts", "_templates");
\t\t\ttry { Directory.CreateDirectory(tplDir); } catch { }

\t\t\tforeach (KeyValuePair<string, string> kv in Scripts)
\t\t\t{
\t\t\t\tstring target = Path.Combine(tplDir, kv.Key);
\t\t\t\ttry
\t\t\t\t{
\t\t\t\t\tif (File.Exists(target))
\t\t\t\t\t{
\t\t\t\t\t\texisting.Add(AbJson.V("scripts/_templates/" + kv.Key));
\t\t\t\t\t\tcontinue;
\t\t\t\t\t}
\t\t\t\t\tstring text = Encoding.UTF8.GetString(Convert.FromBase64String(kv.Value));
\t\t\t\t\tFile.WriteAllText(target, text, new UTF8Encoding(false));
\t\t\t\t\twritten.Add(AbJson.V("scripts/_templates/" + kv.Key));
\t\t\t\t}
\t\t\t\tcatch (Exception ex)
\t\t\t\t{
\t\t\t\t\tfailed.Add(AbJson.V("scripts/_templates/" + kv.Key + ": " + ex.GetBaseException().Message));
\t\t\t\t}
\t\t\t}

\t\t\ttry
\t\t\t{
\t\t\t\tstring readmeTarget = Path.Combine(fs.Root, ReadmeName);
\t\t\t\tif (File.Exists(readmeTarget))
\t\t\t\t{
\t\t\t\t\texisting.Add(AbJson.V(ReadmeName));
\t\t\t\t}
\t\t\t\telse
\t\t\t\t{
\t\t\t\t\tstring text = Encoding.UTF8.GetString(Convert.FromBase64String(ReadmeB64));
\t\t\t\t\tFile.WriteAllText(readmeTarget, text, new UTF8Encoding(false));
\t\t\t\t\twritten.Add(AbJson.V(ReadmeName));
\t\t\t\t}
\t\t\t}
\t\t\tcatch (Exception ex)
\t\t\t{
\t\t\t\tfailed.Add(AbJson.V(ReadmeName + ": " + ex.GetBaseException().Message));
\t\t\t}
\t\t}
\t\tcatch (Exception ex)
\t\t{
\t\t\tfailed.Add(AbJson.V("release-error: " + ex.GetBaseException().Message));
\t\t}

\t\tvar o = new JsonObject
\t\t{
\t\t\t["buildId"] = AbJson.V(BuildId),
\t\t\t["scriptCount"] = AbJson.V(Scripts.Count),
\t\t\t["written"] = written,
\t\t\t["existing"] = existing,
\t\t\t["failed"] = failed,
\t\t};
\t\treturn o;
\t}
}
'''


def build() -> str:
    files = sorted(glob.glob(os.path.join(SCRIPTS, "*.json")))
    if not files:
        raise SystemExit("找不到脚本：" + SCRIPTS)
    entries = []
    h = hashlib.sha256()
    for path in files:
        name = os.path.basename(path)
        raw = open(path, "rb").read()
        b64 = base64.b64encode(raw).decode("ascii")
        entries.append('\t\t{ "%s", "%s" },\n' % (name, b64))
        h.update(name.encode("utf-8"))
        h.update(raw)
    readme = open(README, "rb").read()
    h.update(readme)
    readme_b64 = base64.b64encode(readme).decode("ascii")
    return HEADER % {
        "build_id": h.hexdigest()[:16],
        "entries": "".join(entries),
        "readme": readme_b64,
    }


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--check", action="store_true", help="只检查是否过期")
    a = ap.parse_args()
    want = build()
    if a.check:
        if not os.path.isfile(OUT):
            print("MISSING: " + OUT)
            return 1
        cur = io.open(OUT, encoding="utf-8").read()
        if cur == want:
            print("UP-TO-DATE")
            return 0
        print("STALE: 脚本或 README 改过，请重跑 _gen_bundled.py")
        return 1
    with io.open(OUT, "w", encoding="utf-8", newline="\n") as fh:
        fh.write(want)
    n = len(glob.glob(os.path.join(SCRIPTS, "*.json")))
    print("wrote %s (%d 条脚本 + README, %d B)" % (OUT, n, len(want)))
    return 0


if __name__ == "__main__":
    sys.exit(main())
