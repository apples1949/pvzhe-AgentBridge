using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using Godot;

/// <summary>场景直达 / 弹窗 / 等待 / 状态 / 探针 / 控制台转发。</summary>
internal static class AbOpsScene
{
	// ───────────────────────────────────────────────────────── scene
	internal static AbStatus Scene(AbCtx ctx, AbStep st, ulong now)
	{
		string name = AbJson.Str(st.Args, "name");
		if (string.IsNullOrEmpty(name))
		{
			return Fail(st, "缺少 name（可用：" + string.Join("/", AbCore.SceneRootName.Keys) + "）");
		}
		if (!AbCore.IsKnownScene(name))
		{
			// 白名单前置校验：SceneManager 对未知名字会静默失败，且旧场景已被 Disabled ⇒ 画面卡死
			return Fail(st, "未知场景名 '" + name + "'，只允许：" + string.Join("/", AbCore.SceneRootName.Keys));
		}

		if (st.Phase == 0)
		{
			if (AbCore.IsAtScene(ctx, name))
			{
				st.Note = "already-there";
				return AbStatus.Done;
			}
			if (AbCore.SceneLoading())
			{
				return AbStatus.Wait;   // 上一次切换还没落地，等它
			}
			try
			{
				SceneManager sm = SceneManager.Instance;
				if (sm == null || !GodotObject.IsInstanceValid(sm))
				{
					return Fail(st, "SceneManager 不可用");
				}
				sm.ChangeScene(name);
			}
			catch (Exception ex)
			{
				return Fail(st, "ChangeScene 异常：" + ex.GetBaseException().Message);
			}
			st.Advance(now);
			return AbStatus.Wait;
		}

		if (AbCore.IsAtScene(ctx, name))
		{
			st.Note = "arrived";
			return AbStatus.Done;
		}
		if (st.Phase == 1 && AbCore.SceneLoading())
		{
			return AbStatus.Wait;
		}
		return now > st.DeadlineMs
			? Fail(st, "等待到达 " + name + " 超时（当前=" + AbCore.CurrentSceneKey(ctx) + "）")
			: AbStatus.Wait;
	}

	// ───────────────────────────────────────────────────────── dialog
	internal static AbStatus Dialog(AbCtx ctx, AbStep st, ulong now)
	{
		string name = AbJson.Str(st.Args, "name");
		if (string.IsNullOrEmpty(name))
		{
			return Fail(st, "缺少 name（常用：Shop / Almanac）");
		}

		if (st.Phase == 0)
		{
			try
			{
				DialogManager dm = DialogManager.Instance;
				if (dm == null || !GodotObject.IsInstanceValid(dm))
				{
					return Fail(st, "DialogManager 不可用");
				}
				if (name.Equals("close", StringComparison.OrdinalIgnoreCase)
				    || name.Equals("none", StringComparison.OrdinalIgnoreCase))
				{
					dm.Clear(SceneManager.CurrentScene ?? "");
					st.Note = "closed-all";
					return AbStatus.Done;
				}
				dm.DialogCreate(name);
			}
			catch (Exception ex)
			{
				return Fail(st, "DialogCreate 异常：" + ex.GetBaseException().Message);
			}
			st.Advance(now);
			return AbStatus.Wait;
		}

		// 等弹窗真的出现在树里（DialogCreate 内部有 await，不是同步的），
		// 并且等「加载中…」遮罩消失（商店 _Ready 会异步建花园会话，遮罩会晚一步出现）
		Node found = AbCore.FindByClassName(ctx.Tree?.Root, name);
		if (found != null && GodotObject.IsInstanceValid(found) && !AbCore.SceneLoading())
		{
			st.Data["dialog"] = AbJson.V(name);
			st.Note = "opened";
			return AbStatus.Done;
		}
		return now > st.DeadlineMs ? Fail(st, "弹窗 " + name + " 未出现（未解锁或该场景无此弹窗）") : AbStatus.Wait;
	}

	// ───────────────────────────────────────────────────────── wait
	internal static AbStatus Wait(AbCtx ctx, AbStep st, ulong now)
	{
		double ms = AbJson.Num(st.Args, "ms", -1);
		string scene = AbJson.Str(st.Args, "scene");
		bool battle = AbJson.Bool(st.Args, "battle", false);
		bool notPaused = AbJson.Bool(st.Args, "notPaused", false);
		string dialog = AbJson.Str(st.Args, "dialog");
		string node = AbJson.Str(st.Args, "node");          // 节点路径（/root/...）或类名
		bool gone = AbJson.Bool(st.Args, "gone", false);     // true = 等它消失

		if (st.Phase == 0)
		{
			st.Advance(now);
		}

		bool ok = true;
		if (!string.IsNullOrEmpty(scene))
		{
			ok &= AbCore.IsAtScene(ctx, scene);
		}
		if (battle)
		{
			ok &= AbCore.BattleReady();
		}
		if (notPaused)
		{
			ok &= ctx.Tree != null && !ctx.Tree.Paused;
		}
		if (!string.IsNullOrEmpty(dialog))
		{
			Node found = AbCore.FindByClassName(ctx.Tree?.Root, dialog);
			bool exists = found != null && GodotObject.IsInstanceValid(found)
				&& (!(found is CanvasItem ci) || ci.IsVisibleInTree());
			ok &= gone ? !exists : exists;
		}
		if (!string.IsNullOrEmpty(node))
		{
			Node found = null;
			try
			{
				if (node.StartsWith("/"))
				{
					found = ctx.Tree?.Root?.GetNodeOrNull(node);
				}
				else
				{
					found = AbCore.FindByClassName(ctx.Tree?.Root, node)
						?? ctx.Tree?.Root?.FindChild(node, true, false);
				}
			}
			catch { }
			bool exists = found != null && GodotObject.IsInstanceValid(found);
			ok &= gone ? !exists : exists;
		}
		if (ms > 0 && now - st.PhaseMs < (ulong)ms)
		{
			ok = false;
		}
		if (ok)
		{
			st.Note = "condition-met";
			return AbStatus.Done;
		}
		return now > st.DeadlineMs ? Fail(st, "等待条件超时") : AbStatus.Wait;
	}

	// ───────────────────────────────────────────────────────── status
	internal static AbStatus Status(AbCtx ctx, AbStep st, ulong now)
	{
		JsonObject snap = AbCore.Snapshot(ctx);
		foreach (KeyValuePair<string, JsonNode> kv in snap)
		{
			st.Data[kv.Key] = kv.Value?.DeepClone();
		}
		return AbStatus.Done;
	}

	// ───────────────────────────────────────────────────────── dump
	internal static AbStatus Dump(AbCtx ctx, AbStep st, ulong now)
	{
		string what = (AbJson.Str(st.Args, "what") ?? "status").Trim().ToLowerInvariant();
		switch (what)
		{
			case "tree":
				{
					int depth = AbJson.Int(st.Args, "depth", 4);
					int cap = AbJson.Int(st.Args, "cap", 4000);
					var meta = new JsonObject();
					meta["_cap"] = AbJson.V(cap);
					st.Data["tree"] = DumpTree(ctx, depth, meta);
					// 结果不完整时必须让调用方知道（否则会误判"节点不存在"）
					foreach (KeyValuePair<string, JsonNode> kv in meta)
					{
						if (kv.Key != "_cap") { st.Data[kv.Key] = kv.Value?.DeepClone(); }
					}
					st.Data["depth"] = AbJson.V(depth);
					st.Data["cap"] = AbJson.V(cap);
					if (!st.Data.ContainsKey("truncated"))
					{
						st.Data["truncated"] = AbJson.V(false);
					}
					if (AbJson.Bool(meta, "truncated", false))
					{
						st.Note = "truncated（到 cap 上限，用 depth/cap 收窄或调大 cap）";
					}
					return AbStatus.Done;
				}
			case "buttons":
				{
					// v0.1.4：按钮清单以前没有上限也没有标记；加上 cap 与 truncated，
					// 与 tree/keys 一个口径（外部才不会把"没列出来"当成"没有这个按钮"）。
					int bcap = Math.Max(1, AbJson.Int(st.Args, "cap", 300));
					var bmeta = new JsonObject();
					bmeta["_cap"] = AbJson.V(bcap);
					st.Data["buttons"] = DumpButtons(ctx, bmeta);
					st.Data["count"] = bmeta["count"]?.DeepClone() ?? AbJson.V(0);
					st.Data["cap"] = AbJson.V(bcap);
					st.Data["truncated"] = AbJson.V(AbJson.Bool(bmeta, "truncated", false));
					if (AbJson.Bool(bmeta, "truncated", false))
					{
						st.Note = "truncated（按钮数到 cap 上限，调大 cap 或按类名 dump）";
					}
					return AbStatus.Done;
				}
			case "dialogs":
				st.Data["dialogs"] = DumpDialogs(ctx);
				return AbStatus.Done;
			case "cards":
				return AbOpsBattle.DumpCards(ctx, st);
			case "grid":
				return AbOpsBattle.DumpGrid(ctx, st);
			case "all":
				st.Data["status"] = AbCore.Snapshot(ctx);
				st.Data["buttons"] = DumpButtons(ctx);
				st.Data["dialogs"] = DumpDialogs(ctx);
				return AbStatus.Done;
			case "input":
				st.Data["input"] = DumpInput(ctx);
				return AbStatus.Done;
			default:
				foreach (KeyValuePair<string, JsonNode> kv in AbCore.Snapshot(ctx))
				{
					st.Data[kv.Key] = kv.Value?.DeepClone();
				}
				return AbStatus.Done;
		}
	}

		/// <summary>
	/// 输入状态探针：用来判断"合成触摸/鼠标到底有没有被引擎收下"。
	/// 关键看 <c>emulateMouseFromTouch</c>——开启时屏幕触摸会被引擎额外转成鼠标事件；
	/// <c>mousePressed</c> 在按住触摸期间为真，说明事件确实进了引擎。
	/// </summary>
	private static JsonObject DumpInput(AbCtx ctx)
	{
		var o = new JsonObject();
		try
		{
			o["emulateMouseFromTouch"] = AbJson.V(ProjectBool("input_devices/pointing/emulate_mouse_from_touch", true));
			o["emulateTouchFromMouse"] = AbJson.V(ProjectBool("input_devices/pointing/emulate_touch_from_mouse", false));
			try { o["touchscreen"] = AbJson.V(DisplayServer.IsTouchscreenAvailable()); } catch { }
			try { o["mouseLeft"] = AbJson.V(Input.IsMouseButtonPressed(MouseButton.Left)); } catch { }
			try { o["mouseRight"] = AbJson.V(Input.IsMouseButtonPressed(MouseButton.Right)); } catch { }
			try
			{
				Vector2 mp = ctx.Tree.Root.GetMousePosition();
				o["mousePos"] = AbJson.Numbers(new double[] { mp.X, mp.Y });
			}
			catch { }
			try
			{
				Control focus = ctx.Tree.Root.GuiGetFocusOwner();
				o["focus"] = AbJson.V(focus == null ? "" : focus.GetPath().ToString());
				o["focusType"] = AbJson.V(focus == null ? "" : focus.GetType().Name);
			}
			catch { }
			try { o["hasFocusWindow"] = AbJson.V(DisplayServer.WindowIsFocused()); } catch { }
			// 所有输入框的当前内容（验证 input / key text 到底写进去了没有）
			var editors = new JsonArray();
			try
			{
				WalkEditors(ctx.Tree?.Root, editors, 0);
			}
			catch { }
			o["editors"] = editors;
		}
		catch (Exception ex)
		{
			o["error"] = AbJson.V(ex.GetBaseException().Message);
		}
		return o;
	}

		/// <summary>收集树里所有 LineEdit / TextEdit 的当前文本（最深 40000 节点）。</summary>
	private static void WalkEditors(Node node, JsonArray outArr, int guard)
	{
		if (node == null || guard > 40000) { return; }
		try
		{
			string text = null;
			string type = null;
			if (node is LineEdit le) { text = le.Text; type = "LineEdit"; }
			else if (node is TextEdit te) { text = te.Text; type = "TextEdit"; }
			if (type != null)
			{
				var o = new JsonObject
				{
					["path"] = AbJson.V(node.GetPath().ToString()),
					["type"] = AbJson.V(type),
					["text"] = AbJson.V(text ?? ""),
					["visible"] = AbJson.V(((Control)node).IsVisibleInTree()),
				};
				try { o["hasFocus"] = AbJson.V(((Control)node).HasFocus()); } catch { }
				outArr.Add(o);
			}
		}
		catch { }
		try
		{
			foreach (Node child in node.GetChildren())
			{
				WalkEditors(child, outArr, guard + 1);
			}
		}
		catch { }
	}

	private static bool ProjectBool(string key, bool fallback)
	{
		try
		{
			Variant v = ProjectSettings.GetSetting(key, fallback);
			return v.VariantType == Variant.Type.Nil ? fallback : v.AsBool();
		}
		catch
		{
			return fallback;
		}
	}

	private static JsonArray DumpTree(AbCtx ctx, int depth, JsonObject meta)
	{
		var arr = new JsonArray();
		Node root = ctx.Tree?.Root;
		if (root == null)
		{
			return arr;
		}
		WalkTree(root, 0, Math.Max(1, depth), arr, meta);
		return arr;
	}

	private static void WalkTree(Node node, int level, int maxDepth, JsonArray sink, JsonObject meta)
	{
		if (node == null || level > maxDepth)
		{
			return;
		}
		int cap = AbJson.Int(meta, "_cap", 4000);
		if (sink.Count >= cap)
		{
			// ⚠️ 以前这里是静默 return：树太大时后半截直接消失，外部会误以为"节点不存在"。
			//    现在把截断状态写进 meta，调用方必须知道结果是不完整的。
			if (meta != null)
			{
				meta["truncated"] = AbJson.V(true);
				meta["truncatedAtLevel"] = AbJson.V(level);
			}
			return;
		}
		var o = new JsonObject
		{
			["name"] = AbJson.V(node.Name.ToString()),
			["type"] = AbJson.V(node.GetType().Name),
			["level"] = AbJson.V(level),
		};
		try
		{
			if (node is CanvasItem ci)
			{
				o["visible"] = AbJson.V(ci.IsVisibleInTree());
			}
		}
		catch { }
		sink.Add(o);
		if (meta != null)
		{
			meta["count"] = AbJson.V(sink.Count);
		}
		foreach (Node child in node.GetChildren())
		{
			WalkTree(child, level + 1, maxDepth, sink, meta);
		}
	}

	internal static JsonArray DumpButtons(AbCtx ctx)
	{
		return DumpButtons(ctx, null);
	}

	/// <summary>
	/// 收集可见按钮。<paramref name="meta"/> 非空时写入 <c>count</c> 与
	/// <c>truncated</c>/<c>truncatedAt</c>（v0.1.4：与 dump tree 统一口径）。
	/// </summary>
	internal static JsonArray DumpButtons(AbCtx ctx, JsonObject meta)
	{
		var arr = new JsonArray();
		int cap = meta != null ? Math.Max(1, AbJson.Int(meta, "_cap", 300)) : int.MaxValue;
		CollectButtons(ctx.Tree?.Root, arr, 0, cap, meta);
		if (meta != null)
		{
			meta["count"] = AbJson.V(arr.Count);
		}
		return arr;
	}

	private static void CollectButtons(Node node, JsonArray sink, int guard, int cap, JsonObject meta)
	{
		if (node == null || guard > 40000)
		{
			return;
		}
		if (meta != null && AbJson.Bool(meta, "truncated", false))
		{
			return;
		}
		try
		{
			if (node is BaseButton btn && GodotObject.IsInstanceValid(btn) && btn.IsVisibleInTree())
			{
				Rect2 wr = AbCore.WindowRect(btn as Control);
				if (wr.Size.X > 1 && wr.Size.Y > 1)
				{
					if (sink.Count >= cap)
					{
						if (meta != null)
						{
							meta["truncated"] = AbJson.V(true);
							meta["truncatedAt"] = AbJson.V(cap);
						}
						return;
					}
					sink.Add(new JsonObject
					{
						["path"] = AbJson.V(btn.GetPath().ToString()),
						["name"] = AbJson.V(btn.Name.ToString()),
						["type"] = AbJson.V(btn.GetType().Name),
						["label"] = AbJson.V(AbCore.ControlLabel(btn)),
						["rect"] = AbJson.Numbers(new[]
						{
							(double)wr.Position.X, (double)wr.Position.Y,
							(double)wr.Size.X, (double)wr.Size.Y,
						}),
						["center"] = AbJson.Numbers(new[]
						{
							(double)(wr.Position.X + wr.Size.X / 2f),
							(double)(wr.Position.Y + wr.Size.Y / 2f),
						}),
						["disabled"] = AbJson.V(btn.Disabled),
					});
				}
			}
		}
		catch { }
		foreach (Node child in node.GetChildren())
		{
			CollectButtons(child, sink, guard + 1, cap, meta);
		}
	}

	internal static JsonArray DumpDialogs(AbCtx ctx)
	{
		var arr = new JsonArray();
		try
		{
			DialogManager dm = DialogManager.Instance;
			Node layer = dm?.GetNodeOrNull("%DialogLayer");
			if (layer == null)
			{
				return arr;
			}
			foreach (Node child in layer.GetChildren())
			{
				if (child == null || !GodotObject.IsInstanceValid(child))
				{
					continue;
				}
				arr.Add(new JsonObject
				{
					["name"] = AbJson.V(child.Name.ToString()),
					["type"] = AbJson.V(child.GetType().Name),
					["visible"] = AbJson.V(child is CanvasItem ci && ci.IsVisibleInTree()),
				});
			}
		}
		catch (Exception ex)
		{
			arr.Add(new JsonObject { ["error"] = AbJson.V(ex.GetBaseException().Message) });
		}
		return arr;
	}

	// ───────────────────────────────────────────────────────── console
	/// <summary>
	/// 打开/关闭宿主控制台（`CommandConsole.Open/Close`）。
	/// 调试用途：把命令真正"从输入框提交"一遍，用来对照 `console` op 的直调路径。
	/// 参数：on（默认 true）。
	/// </summary>
	internal static AbStatus ConsoleToggle(AbCtx ctx, AbStep st, ulong now)
	{
		bool on = AbJson.Bool(st.Args, "on", true);
		try
		{
			CommandConsole c = CommandConsole.Instance;
			if (c == null || !GodotObject.IsInstanceValid(c))
			{
				return Fail(st, "CommandConsole 不可用");
			}
			if (on) { c.Open(); } else { c.Close(); }
			st.Data["open"] = AbJson.V(c.IsOpen());
			st.Note = on ? "console-opened" : "console-closed";
			return AbStatus.Done;
		}
		catch (Exception ex)
		{
			return Fail(st, "切换控制台异常：" + ex.GetBaseException().Message);
		}
	}

	internal static AbStatus Console(AbCtx ctx, AbStep st, ulong now)
	{
		string text = AbJson.Str(st.Args, "text") ?? AbJson.Str(st.Args, "cmd");
		if (string.IsNullOrWhiteSpace(text))
		{
			return Fail(st, "缺少 text（例如 \"/win\"）");
		}
		text = text.Trim();
		if (!text.StartsWith("/"))
		{
			text = "/" + text;
		}
		var lines = new List<string>();
		// ⚠️ 宿主有两条输出路径：
		//   ① `ExecuteCommand(input, outputCallback)` 的回调（少数命令走这条）
		//   ② `CommandConsole.PrintLine/PrintInfo/...` 直接往 RichTextLabel 里追加（`/debuglist` 就是这条）
		// 只收 ① 会把 ② 的命令误报成 "no-output"（实测 /debuglist）。
		// 这里在执行前后各读一次控制台日志的字符数，取新增的那段作为输出。
		string beforeLog = null;
		try { beforeLog = ConsoleLogText(ctx); } catch { }
		try
		{
			// 宿主签名：ExecuteCommand(string input, Callable outputCallback)
			// outputCallback 必须收得下 1 个字符串，否则参数错误分支会抛。
			CommandRegistry.ExecuteCommand(text, Callable.From(new Action<string>(s => lines.Add(s ?? ""))));
		}
		catch (Exception ex)
		{
			return Fail(st, "执行控制台命令异常：" + ex.GetBaseException().Message);
		}
		// 补收 PrintLine 那一路
		try
		{
			string after = ConsoleLogText(ctx);
			if (!string.IsNullOrEmpty(after))
			{
				string delta = null;
				if (!string.IsNullOrEmpty(beforeLog) && after.Length > beforeLog.Length
					&& after.StartsWith(beforeLog, StringComparison.Ordinal))
				{
					delta = after.Substring(beforeLog.Length);
				}
				else if (string.IsNullOrEmpty(beforeLog) && after.Length > 0)
				{
					delta = after;
				}
				else if (after.Length == beforeLog.Length)
				{
					// ⚠️ 日志长度没变 = 这条命令**没往控制台写任何东西**（例如 /debuglist 在
					//    宿主里静默返回）。早先这里会把整段旧日志当增量，导致"复读"出不存在的输出。
					delta = null;
				}
				else
				{
					// 长度变短（宿主 ClearLog / 轮转）⇒ 只能全量当增量
					delta = after;
				}
				if (delta != null)
				{
					foreach (string raw in delta.Split('\n'))
					{
						string line = StripBbcode(raw);
						if (!string.IsNullOrWhiteSpace(line)) { lines.Add(line); }
					}
				}
			}
		}
		catch { }
		var arr = new JsonArray();
		foreach (string line in lines)
		{
			arr.Add(AbJson.V(line));
		}
		st.Data["output"] = arr;
		st.Data["count"] = AbJson.V(lines.Count);
		st.Data["consoleOpen"] = AbJson.V(ConsoleIsOpen());
		st.Data["logBefore"] = AbJson.V(beforeLog == null ? -1 : beforeLog.Length);
		try
		{
			string now2 = ConsoleLogText(ctx);
			st.Data["logAfter"] = AbJson.V(now2 == null ? -1 : now2.Length);
		}
		catch { }
		st.Note = lines.Count == 0
			? "no-output（命令已执行，但宿主没往控制台写任何东西；/debuglist 这类在发布版会静默返回）"
			: "printed";
		return AbStatus.Done;
	}

	/// <summary>读宿主控制台日志的纯文本（`/root/CommandConsole/ConsolePanel/VBox/OutputLog`）。</summary>
	private static string ConsoleLogText(AbCtx ctx)
	{
		try
		{
			Node root = ctx.Tree?.Root;
			if (root == null) { return null; }
			Node console = root.GetNodeOrNull("CommandConsole");
			if (console == null) { return null; }
			var label = FindRichTextByName(console, "OutputLog", 0) as RichTextLabel;
			if (label == null || !GodotObject.IsInstanceValid(label)) { return null; }
			// 三种取法都试，哪个能用用哪个（裁剪运行时里 GetParsedText 可能被裁掉）
			try
			{
				string parsed = label.GetParsedText();
				if (parsed != null) { return parsed; }
			}
			catch { }
			try
			{
				string plain = label.Text;
				if (plain != null) { return plain; }
			}
			catch { }
			try
			{
				Variant v = label.Get("text");
				if (v.VariantType != Variant.Type.Nil) { return v.AsString(); }
			}
			catch { }
		}
		catch { }
		return null;
	}

	private static Node FindRichTextByName(Node node, string name, int depth)
	{
		if (node == null || depth > 12) { return null; }
		try
		{
			if (node.Name.ToString() == name) { return node; }
			foreach (Node c in node.GetChildren())
			{
				Node hit = FindRichTextByName(c, name, depth + 1);
				if (hit != null) { return hit; }
			}
		}
		catch { }
		return null;
	}

	/// <summary>去掉 BBCode 标记（`[color=red]x[/color]` → `x`），便于外部直接读。</summary>
	private static string StripBbcode(string s)
	{
		if (string.IsNullOrEmpty(s) || s.IndexOf('[') < 0) { return s ?? ""; }
		var sb = new System.Text.StringBuilder(s.Length);
		int i = 0;
		while (i < s.Length)
		{
			if (s[i] == '[')
			{
				int close = s.IndexOf(']', i + 1);
				if (close > i) { i = close + 1; continue; }
			}
			sb.Append(s[i]);
			i++;
		}
		return sb.ToString();
	}

	private static bool ConsoleIsOpen()
	{
		try
		{
			CommandConsole c = CommandConsole.Instance;
			return c != null && GodotObject.IsInstanceValid(c) && c.IsOpen();
		}
		catch
		{
			return false;
		}
	}

	// ───────────────────────────────────────────────────────── backgrounder
	internal static AbStatus Backgrounder(AbCtx ctx, AbStep st, ulong now)
	{
		bool on = AbJson.Bool(st.Args, "on", true);
		try
		{
			GameSaveManager.Instance.SetConfigValue("Backgrounder", Variant.From(on));
		}
		catch (Exception ex)
		{
			return Fail(st, "写 Backgrounder 失败：" + ex.GetBaseException().Message);
		}
		bool now2 = false;
		try
		{
			now2 = AbCore.ConfigValue("Backgrounder").AsBool();
		}
		catch { }
		st.Data["backgrounder"] = AbJson.V(now2);
		st.Note = now2 == on ? "set" : "set-but-readback-differs";
		return AbStatus.Done;
	}

	internal static AbStatus Fail(AbStep st, string message)
	{
		st.Note = message;
		return AbStatus.Fail;
	}
}
