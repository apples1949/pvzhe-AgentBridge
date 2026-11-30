using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using Godot;

/// <summary>
/// 断言 op：让脚本自己判断"界面/画面是否符合预期"，而不只是"命令是否执行成功"。
///
/// 支持五种断言（同一条命令里可写多个 assert，也可用 asserts:[...] 一次多条）：
/// <code>
/// {"op":"assert","scene":"TowerDefense"}                       场景键匹配
/// {"op":"assert","node":"TowerDefenseInGameSeedBank"}          节点存在（可按 path/类名/名字）
/// {"op":"assert","node":"...","visible":true}                  节点可见（默认要求可见）
/// {"op":"assert","text":"点击开始","contains":true}             界面上有（/没有）这段文字
/// {"op":"assert","pixel":[x,y,"#cda56e"],"tolerance":24}        截图取色比对（窗口像素）
/// {"op":"assert","region":[x,y,w,h,"#cda56e"],"tolerance":24}   区域主色比对
/// {"op":"assert","slot":1,"ready":true}                         某槽位的卡可用
/// {"op":"assert","battle":true}                                 战斗运行中
/// </code>
/// 不满足 ⇒ 返回 Fail（整条命令中止），并在失败时自动截一张图存证（见 AgentBridgeEntry.Finish）。
/// </summary>
internal static class AbOpsAssert
{
	internal static AbStatus Assert(AbCtx ctx, AbStep st, ulong now)
	{
		var checks = new JsonArray();
		int passed = 0;
		int total = 0;

		// 1) scene
		string scene = AbJson.Str(st.Args, "scene");
		if (!string.IsNullOrEmpty(scene))
		{
			total++;
			string actual = AbCore.CurrentSceneKey(ctx);
			bool ok = string.Equals(actual, scene, StringComparison.Ordinal);
			checks.Add(Check("scene", ok, "期望 " + scene + "，实际 " + actual));
			if (ok) { passed++; }
		}

		// 2) battle
		if (st.Args.ContainsKey("battle"))
		{
			total++;
			bool want = AbJson.Bool(st.Args, "battle", true);
			bool actual = AbCore.BattleReady();
			checks.Add(Check("battle", actual == want, "期望 battleReady=" + want + "，实际 " + actual));
			if (actual == want) { passed++; }
		}

		// 3) node
		string node = AbJson.Str(st.Args, "node");
		string path = AbJson.Str(st.Args, "path");
		if (!string.IsNullOrEmpty(node) || !string.IsNullOrEmpty(path))
		{
			total++;
			Node found = null;
			try
			{
				found = !string.IsNullOrEmpty(path)
					? ctx.Tree?.Root?.GetNodeOrNull(path)
					: (AbCore.FindByClassName(ctx.Tree?.Root, node) ?? ctx.Tree?.Root?.FindChild(node, true, false));
			}
			catch { }
			bool exists = found != null && GodotObject.IsInstanceValid(found);
			bool wantVisible = AbJson.Bool(st.Args, "visible", true);
			bool visible = exists && (!(found is CanvasItem ci) || ci.IsVisibleInTree());
			bool ok = exists && (!wantVisible || visible);
			string label = string.IsNullOrEmpty(path) ? node : path;
			checks.Add(Check("node", ok, (exists ? (visible ? "存在且可见" : "存在但不可见") : "不存在") + "：" + label));
			if (ok) { passed++; }
		}

		// 4) text
		string text = AbJson.Str(st.Args, "text");
		if (!string.IsNullOrEmpty(text))
		{
			total++;
			bool wantContains = AbJson.Bool(st.Args, "contains", true);
			bool found = FindText(ctx.Tree?.Root, text);
			bool ok = found == wantContains;
			checks.Add(Check("text", ok, (found ? "找到" : "未找到") + "文字「" + text + "」"));
			if (ok) { passed++; }
		}

		// 5) card slot
		int slot = AbJson.Int(st.Args, "slot", 0);
		if (slot > 0)
		{
			total++;
			bool wantReady = AbJson.Bool(st.Args, "ready", true);
			bool ready = false;
			string key = "";
			try
			{
				Godot.Collections.Array<TowerDefenseInGamePacketShow> slots =
					TowerDefenseManager.Instance?.GetSeedBankList();
				if (slots != null && slot <= slots.Count)
				{
					TowerDefenseInGamePacketShow card = slots[slot - 1];
					ready = card != null && GodotObject.IsInstanceValid(card)
						&& card.alive && !card.coldDownOpen && !card.@lock && !card.onlyDraw;
					key = card?.config?.saveKey ?? "";
				}
			}
			catch { }
			bool ok = ready == wantReady;
			checks.Add(Check("slot", ok, "槽位 " + slot + "(" + key + ") ready=" + ready + "，期望 " + wantReady));
			if (ok) { passed++; }
		}

		// 6) pixel / region（取色）
		JsonArray pixel = st.Args["pixel"] as JsonArray;
		JsonArray region = st.Args["region"] as JsonArray;
		if (pixel != null || region != null)
		{
			total++;
			string detail = "";
			bool ok = CheckColor(ctx, pixel, region, AbJson.Num(st.Args, "tolerance", 24),
				out detail);
			checks.Add(Check("color", ok, detail));
			if (ok) { passed++; }
		}

		// 6b) button：按钮存在、可见、未禁用（图片按钮没文字，用它替代 text 断言）
		string buttonLabel = AbJson.Str(st.Args, "buttonLabel");
		string buttonName = AbJson.Str(st.Args, "buttonName");
		if (!string.IsNullOrEmpty(buttonLabel) || !string.IsNullOrEmpty(buttonName))
		{
			total++;
			BaseButton btn = FindButtonForAssert(ctx, new[] { buttonName, buttonLabel }, null);
			bool exists = btn != null;
			bool visible = exists && btn.IsVisibleInTree();
			bool enabled = exists && !btn.Disabled;
			bool wantEnabled = AbJson.Bool(st.Args, "enabled", true);
			bool ok = exists && visible && (enabled == wantEnabled);
			string which = !string.IsNullOrEmpty(buttonName) ? buttonName : buttonLabel;
			checks.Add(Check("button", ok,
				(exists ? (visible ? (enabled ? "存在/可见/可点" : "存在/可见/被禁用") : "存在但不可见")
					: "不存在") + "：" + which));
			if (ok) { passed++; }
			if (ok)
			{
				try
				{
					Rect2 wr = AbCore.WindowRect(btn);
					st.Data["buttonCenter"] = AbJson.Numbers(new double[]
					{
						wr.Position.X + wr.Size.X / 2f, wr.Position.Y + wr.Size.Y / 2f,
					});
				}
				catch { }
			}
		}

		// 6c) slotKey：某槽位必须是指定卡（按 saveKey 或角色名匹配）
		int slotIdx = AbJson.Int(st.Args, "slotKey", 0);
		string wantKey = AbJson.Str(st.Args, "key");
		if (slotIdx > 0 && !string.IsNullOrEmpty(wantKey))
		{
			total++;
			string actual = "";
			bool haveList = false;
			try
			{
				Godot.Collections.Array<TowerDefenseInGamePacketShow> slots =
					TowerDefenseManager.Instance?.GetSeedBankList();
				if (slots != null)
				{
					haveList = true;
					if (slotIdx <= slots.Count)
					{
						TowerDefenseInGamePacketShow card = slots[slotIdx - 1];
						if (card != null && GodotObject.IsInstanceValid(card))
						{
							actual = card.config?.saveKey ?? "";
							if (!string.IsNullOrEmpty(card.config?.name))
							{
								actual += "|" + card.config.name;
							}
						}
					}
				}
			}
			catch { }
			bool ok = actual.IndexOf(wantKey, StringComparison.OrdinalIgnoreCase) >= 0;
			string detail = !haveList
				? "拿不到卡槽列表（不在战斗里？）槽位 " + slotIdx + " 期望含 " + wantKey
				: "槽位 " + slotIdx + " = " + (actual.Length > 0 ? actual : "<空>") + "，期望含 " + wantKey;
			checks.Add(Check("slotKey", ok, detail));
			if (ok) { passed++; }
		}

		// 6d) count：某类名/节点名的可见数量（用于"卡槽几张卡""弹窗几个"）
		string countName = AbJson.Str(st.Args, "countName");
		if (!string.IsNullOrEmpty(countName))
		{
			total++;
			int wantCount = AbJson.Int(st.Args, "count", 1);
			int actualCount = CountNodes(ctx.Tree?.Root, countName, AbJson.Bool(st.Args, "countVisible", true), 0);
			bool ok = actualCount == wantCount;
			checks.Add(Check("count", ok, countName + " 数量 = " + actualCount + "，期望 " + wantCount));
			if (ok) { passed++; }
		}

		// 7) asserts:[...] 批量（每条是 {kind, ...} 的简化对象）
		if (st.Args["asserts"] is JsonArray multi)
		{
			foreach (JsonNode one in multi)
			{
				if (one is not JsonObject sub) { continue; }
				total++;
				string kind = (AbJson.Str(sub, "kind") ?? "").ToLowerInvariant();
				bool ok = false;
				string detail = kind;
				switch (kind)
				{
					case "scene":
						{
							string want = AbJson.Str(sub, "value");
							ok = string.Equals(AbCore.CurrentSceneKey(ctx), want, StringComparison.Ordinal);
							detail = "scene=" + AbCore.CurrentSceneKey(ctx) + " 期望 " + want;
							break;
						}
					case "node":
						{
							string nm = AbJson.Str(sub, "value");
							// 既按类名、也按节点名找（AdventureButton 这类是节点名，不是类名）
							Node n = AbCore.FindByClassName(ctx.Tree?.Root, nm)
								?? ctx.Tree?.Root?.FindChild(nm, true, false);
							ok = n != null && GodotObject.IsInstanceValid(n);
							detail = "node " + nm + (ok ? " 存在" : " 不存在");
							break;
						}
					case "text":
						{
							string t = AbJson.Str(sub, "value");
							ok = FindText(ctx.Tree?.Root, t);
							detail = "text " + t + (ok ? " 找到" : " 未找到");
							break;
						}
					case "pixel":
						{
							JsonNode v = sub["value"];
							if (v is JsonArray arr)
							{
								ok = CheckColor(ctx, arr, null, AbJson.Num(sub, "tolerance", 24), out detail);
							}
							break;
						}
					default:
						detail = "未知断言类型 " + kind;
						break;
				}
				checks.Add(Check(kind, ok, detail));
				if (ok) { passed++; }
			}
		}

		if (total == 0)
		{
			return AbOpsScene.Fail(st, "assert 需要至少一个条件（scene/battle/node/text/button/slot/slotKey/count/pixel/region/asserts）");
		}

		st.Data["checks"] = checks;
		st.Data["passed"] = AbJson.V(passed);
		st.Data["total"] = AbJson.V(total);
		if (passed != total)
		{
			return AbOpsScene.Fail(st, "断言失败 " + (total - passed) + "/" + total + " 项（详见 data.checks）");
		}
		st.Note = "all-passed(" + passed + "/" + total + ")";
		return AbStatus.Done;
	}

	private static JsonObject Check(string kind, bool ok, string detail)
	{
		return new JsonObject
		{
			["kind"] = AbJson.V(kind),
			["ok"] = AbJson.V(ok),
			["detail"] = AbJson.V(detail ?? ""),
		};
	}

	/// <summary>宽度优先找任意 Label/Button/RichTextLabel 里是否含这段文字。</summary>
	private static bool FindText(Node root, string needle)
	{
		if (root == null || string.IsNullOrEmpty(needle)) { return false; }
		var queue = new Queue<Node>();
		queue.Enqueue(root);
		int guard = 0;
		while (queue.Count > 0 && guard++ < 20000)
		{
			Node n = queue.Dequeue();
			try
			{
				string label = AbCore.ControlLabel(n);
				if (!string.IsNullOrEmpty(label)
				    && label.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0)
				{
					return true;
				}
			}
			catch { }
			try
			{
				foreach (Node child in n.GetChildren()) { queue.Enqueue(child); }
			}
			catch { break; }
		}
		return false;
	}

	/// <summary>
	/// 取色比对：<paramref name="pixel"/> = [x,y,"#rrggbb"]，<paramref name="region"/> = [x,y,w,h,"#rrggbb"]
	/// （都按**窗口像素**，和 shot 一致）。对区域按平均色比较。
	/// </summary>
	internal static bool CheckColor(AbCtx ctx, JsonArray pixel, JsonArray region, double tolerance,
		out string detail)
	{
		detail = "";
		try
		{
			int x, y, w = 1, h = 1;
			string wantHex;
			if (pixel != null && pixel.Count >= 3)
			{
				x = (int)pixel[0].GetValue<double>();
				y = (int)pixel[1].GetValue<double>();
				wantHex = pixel[2].GetValue<string>();
			}
			else if (region != null && region.Count >= 5)
			{
				x = (int)region[0].GetValue<double>();
				y = (int)region[1].GetValue<double>();
				w = Math.Max(1, (int)region[2].GetValue<double>());
				h = Math.Max(1, (int)region[3].GetValue<double>());
				wantHex = region[4].GetValue<string>();
			}
			else
			{
				detail = "pixel 需要 [x,y,\"#rrggbb\"]，region 需要 [x,y,w,h,\"#rrggbb\"]";
				return false;
			}

			RenderingServer.ForceDraw();
			Image img = ctx.Tree?.Root?.GetTexture()?.GetImage();
			if (img == null)
			{
				detail = "视口纹理为空";
				return false;
			}
			Color want = ColorFromHex(wantHex);
			double sumR = 0, sumG = 0, sumB = 0;
			int counted = 0;
			for (int j = y; j < y + h; j++)
			{
				for (int i = x; i < x + w; i++)
				{
					if (i < 0 || j < 0 || i >= img.GetWidth() || j >= img.GetHeight()) { continue; }
					Color c = img.GetPixel(i, j);
					sumR += c.R; sumG += c.G; sumB += c.B; counted++;
				}
			}
			if (counted == 0)
			{
				detail = "区域越界（" + x + "," + y + "," + w + "x" + h + "）";
				return false;
			}
			var avg = new Color((float)(sumR / counted), (float)(sumG / counted), (float)(sumB / counted));
			double dist = (Math.Abs(avg.R * 255 - want.R * 255)
				+ Math.Abs(avg.G * 255 - want.G * 255)
				+ Math.Abs(avg.B * 255 - want.B * 255)) / 3.0;
			bool ok = dist <= tolerance;
			detail = "实测 " + avg.ToHtml(true) + " 期望 " + wantHex
				+ "，平均通道差 " + dist.ToString("0.0") + "（容差 " + tolerance + "）";
			return ok;
		}
		catch (Exception ex)
		{
			detail = "取色异常：" + ex.GetBaseException().Message;
			return false;
		}
	}

		/// <summary>找可见按钮：先按节点名/类名精确一点，再按文字包含（图片按钮没文字，用节点名）。</summary>
	private static BaseButton FindButtonForAssert(AbCtx ctx, string[] names, string label)
	{
		Node root = ctx.Tree?.Root;
		if (root == null) { return null; }
		BaseButton byLabel = null;
		var stack = new System.Collections.Generic.Stack<Node>();
		stack.Push(root);
		int guard = 0;
		while (stack.Count > 0 && guard++ < 40000)
		{
			Node n = stack.Pop();
			try
			{
				if (n is BaseButton b && GodotObject.IsInstanceValid(b) && b.IsVisibleInTree())
				{
					string nm = b.Name.ToString();
					foreach (string want in names)
					{
						if (!string.IsNullOrEmpty(want)
							&& (nm.Equals(want, StringComparison.OrdinalIgnoreCase)
								|| nm.IndexOf(want, StringComparison.OrdinalIgnoreCase) >= 0))
						{
							return b;
						}
					}
					if (byLabel == null && !string.IsNullOrEmpty(label))
					{
						string txt = AbCore.ControlLabel(b);
						if (!string.IsNullOrEmpty(txt) && txt.IndexOf(label, StringComparison.OrdinalIgnoreCase) >= 0)
						{
							byLabel = b;
						}
					}
				}
			}
			catch { }
			try
			{
				foreach (Node c in n.GetChildren()) { stack.Push(c); }
			}
			catch { break; }
		}
		return byLabel;
	}

	/// <summary>按类名或节点名统计节点数（可选只算可见的）。</summary>
	private static int CountNodes(Node node, string name, bool visibleOnly, int depth)
	{
		if (node == null || depth > 64) { return 0; }
		int n = 0;
		try
		{
			bool hit = node.GetType().Name.Equals(name, StringComparison.OrdinalIgnoreCase)
				|| node.Name.ToString().Equals(name, StringComparison.OrdinalIgnoreCase);
			if (hit)
			{
				if (!visibleOnly || !(node is CanvasItem ci) || ci.IsVisibleInTree())
				{
					n++;
				}
			}
			foreach (Node c in node.GetChildren())
			{
				n += CountNodes(c, name, visibleOnly, depth + 1);
			}
		}
		catch { }
		return n;
	}

	private static Color ColorFromHex(string hex)
	{
		string h = (hex ?? "").Trim();
		if (h.StartsWith("#")) { h = h.Substring(1); }
		var c = new Color(0, 0, 0);
		try
		{
			if (h.Length >= 6)
			{
				c.R = Convert.ToInt32(h.Substring(0, 2), 16) / 255f;
				c.G = Convert.ToInt32(h.Substring(2, 2), 16) / 255f;
				c.B = Convert.ToInt32(h.Substring(4, 2), 16) / 255f;
				c.A = h.Length >= 8 ? Convert.ToInt32(h.Substring(6, 2), 16) / 255f : 1f;
			}
		}
		catch { }
		return c;
	}
}