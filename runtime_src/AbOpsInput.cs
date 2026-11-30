using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using Godot;

/// <summary>截图、鼠标点击、按键注入、按名字点按钮。</summary>
internal static class AbOpsInput
{
	// ───────────────────────────────────────────────────────── shot
	internal static AbStatus Shot(AbCtx ctx, AbStep st, ulong now)
	{
		string name = AbJson.Str(st.Args, "name", "shot");
		double scale = AbJson.Num(st.Args, "scale", 1.0);
		JsonArray clip = st.Args["clip"] as JsonArray;       // [x,y,w,h] 只截这一块
		JsonArray box = st.Args["box"] as JsonArray;         // [x,y,w,h] 在原图上画个红框（标注用）
		int clipX = 0, clipY = 0;                            // clip 左上角（v0.1.4：换算 ignoreRects 用）

		// 阶段 A0：先静候一小段（默认 180ms）再做任何判定。
		// ⚠️ 宿主的加载浮层是 `CallDeferred("add_child")` 挂上去的：`scene` op 判"已到达"的那一帧
		//    浮层还没上屏，此时立刻截就会拍到**旧场景 + 遮罩还没上来的空窗**（实测 ov-d 拍到"加载中"、
		//    与下一帧差异 99.8%）。这段等待让浮层有机会出现，后面的"每帧复查"才能看见它。
		if (st.Phase == 0 && !st.Args.ContainsKey("_settled"))
		{
			int settle = AbJson.Int(st.Args, "settleMs", 180);
			if (settle > 0 && now - st.PhaseMs < (ulong)settle)
			{
				return AbStatus.Wait;
			}
			st.Args["_settled"] = AbJson.V(true);
			st.PhaseMs = now;
			st.Probe = null;
			if (!st.Args.ContainsKey("_startScene"))
			{
				st.Args["_startScene"] = AbJson.V(AbCore.CurrentSceneKey(ctx));
			}
		}

		// 阶段 A：等「加载中…」遮罩出现/消失
		// ⚠️ 每一帧都要复查（不只在 Phase 0）：从切场景到浮层真正上屏有若干帧的空窗，
		//    这期间 `SceneLoading()` 可能还是 false。一旦发现浮层就把稳定计时清零重来。
		// ⚠️ 还有反过来的空窗（2026-11-28 实测踩到）：`scene` op 已经判定"到达"，但宿主那边
		//    `ChangeScene` 的 async void 还没跑完、浮层还没上屏 —— 此时截到的是一张
		//    **两帧叠在一起的过渡画面**（差异 99.8%），等浮层出现时早已截完。
		//    所以先看"是不是刚切过场景"：SceneManager 的切换标志还在就等它。
		//    （SceneManager.isSceneChanging 是 private，只能靠节点/浮层与 `isLoading` 组合判断，
		//      这里补一条更实用的：`CurrentScene` 与最后截到的不一致时，也要再等一帧。）
		if (AbJson.Bool(st.Args, "waitOverlay", true))
		{
			bool transitioning = AbCore.SceneTransitioning();
			if (transitioning)
			{
				ulong start = st.Args.ContainsKey("_overlayStart")
					? (ulong)AbJson.Num(st.Args, "_overlayStart", now)
					: now;
				if (!st.Args.ContainsKey("_overlayStart"))
				{
					st.Args["_overlayStart"] = AbJson.V((double)now);
				}
				if (now - start < 8000)
				{
					st.Data["waitedOverlay"] = AbJson.V(true);
					st.Probe = null;
					st.Phase = 0;
					st.PhaseMs = now;
					return AbStatus.Wait;
				}
			}
		}

		// 阶段 B：等「画面稳定」——隔 stableGapMs 再取一帧，两帧差异 ≤ stableTolerance 就截。
		// 否则会截到淡入/滑动中的过渡帧（曾把基线图拍成"加载中"画面）。
		// ⚠️ 老实现只比"像素签名完全相等"，遇到主菜单/选关界面的常驻小动画就永远不相等
		//    ⇒ 每次都超时、stable=false，基线里永远留着 0.1~0.3% 自然抖动（交接文档 §9-5）。
		//    现在改成**容差判定**：差异比例在容差内即视为"已稳"，把实测抖动值写进 data.settledDiff，
		//    外部据此决定基线 maxDiffRatio 要不要放宽（默认 1% 已经覆盖这类抖动）。
		if (AbJson.Bool(st.Args, "stable", true) && st.Phase < 2)
		{
			int stableMaxMs = AbJson.Int(st.Args, "stableMaxMs", 2500);
			int gap = Math.Max(60, AbJson.Int(st.Args, "stableGapMs", 150));
			double tol = AbJson.Num(st.Args, "stableTolerance", 0.01);   // 1%：主菜单常驻动画实测 0.25%
			if (tol < 0) { tol = 0; }
			int stride = Math.Max(1, AbJson.Int(st.Args, "stableStride", 2));
			ulong started = (ulong)AbJson.Num(st.Args, "_stableStart", now);
			if (!st.Args.ContainsKey("_stableStart"))
			{
				st.Args["_stableStart"] = AbJson.V((double)now);
			}
			if (now - st.PhaseMs < (ulong)gap)
			{
				return AbStatus.Wait;
			}
			Image probe = null;
			try
			{
				RenderingServer.ForceDraw();
				probe = ctx.Tree?.Root?.GetTexture()?.GetImage();
			}
			catch { }
			bool timedOut = now - started > (ulong)stableMaxMs;
			double diff = -1;    // <0 = 还没有可比对象（第一帧）
			bool same = false;
			if (probe != null && st.Probe != null
				&& st.Probe.GetWidth() == probe.GetWidth() && st.Probe.GetHeight() == probe.GetHeight())
			{
				diff = FrameDiffRatio(st.Probe, probe, stride);
				same = diff <= tol;
				st.ProbeCount++;
			}
			st.Probe = probe;
			st.PhaseMs = now;
			if (same || timedOut)
			{
				st.Data["stable"] = AbJson.V(same);
				st.Data["stableMode"] = AbJson.V(tol > 0 ? "tolerance" : "exact");
				st.Data["stableFrames"] = AbJson.V(st.ProbeCount);
				st.Data["stableTolerance"] = AbJson.V(tol);
				if (diff >= 0) { st.Data["settledDiff"] = AbJson.V(diff); }
				st.Phase = 2;
			}
			else
			{
				return AbStatus.Wait;
			}
		}
		try
		{
			RenderingServer.ForceDraw();
			// 阶段 C：拍完**再复查一次**过渡状态。等待和取帧之间仍有一个帧的窗口，
			// 实测「先等到不加载 → 取帧 → 浮层刚上屏」会被拍进"加载中"（基线假差异 99.7%）。
			// 这里丢掉这一帧、回到阶段 0 重来（最多重试 settleRetry 次，默认 3）。
			// 另一条同样重要的判据：**场景在这一步中途换了**（例如上一条 touch 点中了会切场景的按钮）
			// ⇒ 拍到的多半是"正在加载"或旧场景残影，也重拍。
			if (AbJson.Bool(st.Args, "waitOverlay", true))
			{
				string startScene = AbJson.Str(st.Args, "_startScene", null);
				string nowScene = AbCore.CurrentSceneKey(ctx);
				bool sceneChanged = !string.IsNullOrEmpty(startScene)
					&& !string.Equals(startScene, nowScene, StringComparison.Ordinal);
				if (AbCore.SceneTransitioning() || sceneChanged)
				{
					int retry = AbJson.Int(st.Args, "_settleRetry", 0);
					int maxRetry = Math.Max(0, AbJson.Int(st.Args, "settleRetry", 3));
					if (retry < maxRetry && now < st.DeadlineMs)
					{
						st.Args["_settleRetry"] = AbJson.V(retry + 1);
						st.Args.Remove("_settled");
						st.Args.Remove("_overlayStart");
						st.Args["_startScene"] = AbJson.V(nowScene);
						st.Probe = null;
						st.Phase = 0;
						st.PhaseMs = now;
						st.Data["retriedTransition"] = AbJson.V(retry + 1);
						st.Data["retriedReason"] = AbJson.V(sceneChanged ? "scene-changed" : "loading");
						return AbStatus.Wait;
					}
				}
			}
			Window root = ctx.Tree?.Root;
			if (root == null || !GodotObject.IsInstanceValid(root))
			{
				return AbOpsScene.Fail(st, "拿不到根窗口");
			}
			Image img = root.GetTexture()?.GetImage();
			if (img == null)
			{
				return AbOpsScene.Fail(st, "视口纹理为空（最小化 / 尚未渲染）");
			}
			int fullW = img.GetWidth();
			int fullH = img.GetHeight();
			st.Data["fullWidth"] = AbJson.V(fullW);
			st.Data["fullHeight"] = AbJson.V(fullH);

			if (box != null && box.Count >= 4)
			{
				DrawBox(img,
					(int)box[0].GetValue<double>(), (int)box[1].GetValue<double>(),
					(int)box[2].GetValue<double>(), (int)box[3].GetValue<double>());
			}
			if (clip != null && clip.Count >= 4)
			{
				int cx = Math.Max(0, (int)clip[0].GetValue<double>());
				int cy = Math.Max(0, (int)clip[1].GetValue<double>());
				int cw = (int)clip[2].GetValue<double>();
				int ch = (int)clip[3].GetValue<double>();
				cw = Math.Max(1, Math.Min(cw, fullW - cx));
				ch = Math.Max(1, Math.Min(ch, fullH - cy));
				clipX = cx;
				clipY = cy;
				img = img.GetRegion(new Rect2I(cx, cy, cw, ch));
				st.Data["clip"] = AbJson.Numbers(new double[] { cx, cy, cw, ch });
			}
			if (scale > 0 && Math.Abs(scale - 1.0) > 0.001)
			{
				int w = Math.Max(1, (int)Math.Round(img.GetWidth() * scale));
				int h = Math.Max(1, (int)Math.Round(img.GetHeight() * scale));
				img.Resize(w, h, Image.Interpolation.Bilinear);
			}
			string safe = SanitizeName(name);
			string fileName = safe + "_" + DateTime.Now.ToString("HHmmss") + ".png";
			string abs = Path.Combine(ctx.Fs.Shots, fileName);
			string godotPath = AbFs.ToGodotPath(abs);
			Error err = img.SavePng(godotPath);
			if (err != Error.Ok)
			{
				return AbOpsScene.Fail(st, "SavePng 失败 err=" + err + " path=" + godotPath);
			}
			st.Data["path"] = AbJson.V(abs);

			// 可选：与基准图比对（shots\\baselines\\<name>.png）
			string baselineName = AbJson.Str(st.Args, "baseline");
			if (!string.IsNullOrWhiteSpace(baselineName))
			{
				double maxRatio = AbJson.Num(st.Args, "maxDiffRatio", 0.01);
				bool autoCreate = AbJson.Bool(st.Args, "autoBaseline", true);
				// v0.1.4：忽略区域（常驻动画的 HUD/时钟/粒子等），坐标按**整屏窗口像素**给，
				// 内部会自动减去 clip 偏移换算到本次截图的坐标系。
				List<Rect2I> pIgnore = ParseIgnoreRects(st.Args["ignoreRects"] as JsonArray, clipX, clipY);
				long pIgnoredPx;
				// v0.1.4：rebaseline:true ⇒ 先把旧基准删掉，这一张重新当"黄金图"。
				// 解决"脚本不可重复执行"：主菜单有视差/常驻动画，隔一轮再跑旧基准就漂了
				// （实测同一条 09 隔 10 分钟再跑，差异 0.87% 直接判失败）。
				if (AbJson.Bool(st.Args, "rebaseline", false))
				{
					try
					{
						string gp = System.IO.Path.Combine(BaselineDir(ctx), SanitizeName(baselineName) + ".png");
						if (System.IO.File.Exists(gp)) { System.IO.File.Delete(gp); }
					}
					catch { }
					st.Data["rebaselined"] = AbJson.V(true);
				}
				JsonObject cmp = CompareToBaseline(ctx, img, baselineName, autoCreate,
					AbJson.Bool(st.Args, "heatmap", true), maxRatio, pIgnore, out pIgnoredPx);
				if (pIgnoredPx > 0)
				{
					cmp["ignoredPixels"] = AbJson.V(pIgnoredPx);
					st.Data["ignoreRects"] = st.Args["ignoreRects"]?.DeepClone();
				}
				st.Data["baseline"] = cmp;
				bool okBase = AbJson.Bool(cmp, "ok", false);
				bool created = string.Equals(AbJson.Str(cmp, "status", ""), "created", StringComparison.Ordinal);
				if (!okBase && !created)
				{
					string status = AbJson.Str(cmp, "status", "");
					if (status == "size-mismatch")
					{
						return AbOpsScene.Fail(st, "与基准图 " + baselineName + " 尺寸不符（"
							+ string.Join("x", new[] {
								((long)AbJson.Num(cmp, "sizeGolden", 0)).ToString(),
								"…", "见 data.baseline.hint" })
							+ "）：多半是换了 clip/scale 或窗口大小变了；局部基线与整屏基线请用不同名字");
					}
					double ratio = AbJson.Num(cmp, "changedRatio", 1.0);
					return AbOpsScene.Fail(st, "与基准图 " + baselineName + " 不一致：变化 "
						+ (ratio * 100).ToString("0.00") + "%（上限 " + (maxRatio * 100).ToString("0.00")
						+ "%）；热区图见 data.baseline.heatmap");
				}
				st.Note = created ? "baseline-created" : "baseline-match";
			}
			st.Data["godotPath"] = AbJson.V(godotPath);
			st.Data["width"] = AbJson.V(img.GetWidth());
			st.Data["height"] = AbJson.V(img.GetHeight());
			try
			{
				st.Data["sizeBytes"] = AbJson.V(new FileInfo(abs).Length);
			}
			catch { }
			try
			{
				st.Data["windowFocused"] = AbJson.V(DisplayServer.WindowIsFocused());
				st.Data["paused"] = AbJson.V(ctx.Tree.Paused);
			}
			catch { }
			st.Note = "saved";
			return AbStatus.Done;
		}
		catch (Exception ex)
		{
			return AbOpsScene.Fail(st, "截图异常：" + ex.GetBaseException().Message);
		}
	}

	// ───────────────────────────────────────────────────────── click
	/// <summary>快速点击：坐标按**窗口像素**给（= 截图的像素坐标），引擎内部自己换算视口坐标。</summary>
	internal static AbStatus Click(AbCtx ctx, AbStep st, ulong now)
	{
		float x = (float)AbJson.Num(st.Args, "x", double.NaN);
		float y = (float)AbJson.Num(st.Args, "y", double.NaN);
		if (double.IsNaN(x) || double.IsNaN(y))
		{
			if (!AbJson.TryPoint(st.Args, "at", out x, out y))
			{
				return AbOpsScene.Fail(st, "需要 x / y（窗口像素，和截图坐标一致）");
			}
		}
		string button = (AbJson.Str(st.Args, "button", "left") ?? "left").ToLowerInvariant();
		double holdMs = Math.Max(34, AbJson.Num(st.Args, "holdMs", 70));
		int count = Math.Max(1, AbJson.Int(st.Args, "count", 1));
		bool warp = AbJson.Bool(st.Args, "warp", false);
		var pos = new Vector2(x, y);

		Vector2 savedMouse = Vector2.Zero;
		if (warp && st.Phase == 0)
		{
			try
			{
				savedMouse = ctx.Tree.Root.GetMousePosition();
				Input.WarpMouse(pos);
			}
			catch { }
			st.Data["warped"] = AbJson.V(true);
			st.Data["savedMouse"] = AbJson.Numbers(new double[] { savedMouse.X, savedMouse.Y });
		}

		int idx = st.Counter;

		if (st.Phase == 0)
		{
			try
			{
				Input.ParseInputEvent(MouseEvent(pos, button, true, 0));
			}
			catch (Exception ex)
			{
				return AbOpsScene.Fail(st, "注入按下异常：" + ex.GetBaseException().Message);
			}
			st.Advance(now);
			return AbStatus.Wait;
		}

		if (now - st.PhaseMs < (ulong)holdMs)
		{
			return AbStatus.Wait;
		}

		try
		{
			Input.ParseInputEvent(MouseEvent(pos, button, false, 0));
		}
		catch (Exception ex)
		{
			return AbOpsScene.Fail(st, "注入抬起异常：" + ex.GetBaseException().Message);
		}

		idx++;
		st.Counter = idx;
		if (idx < count)
		{
			// 连点间隔：宿主双按窗口 0.25s，这里留够；间隔期间保持 Phase=1（不重复按下）
			if (now - st.PhaseMs < (ulong)(holdMs + 300))
			{
				return AbStatus.Wait;
			}
			st.Phase = 0;
			st.PhaseMs = now;
			return AbStatus.Wait;
		}

		if (warp)
		{
			try
			{
				Input.WarpMouse(savedMouse);
			}
			catch { }
		}
		st.Data["clicked"] = AbJson.Numbers(new double[] { x, y, count });
		st.Note = "clicked";
		return AbStatus.Done;
	}

	// ───────────────────────────────────────────────────────── key
	internal static AbStatus KeyPress(AbCtx ctx, AbStep st, ulong now)
	{
		string keyName = AbJson.Str(st.Args, "key");
		string text = AbJson.Str(st.Args, "text");
		double holdMs = Math.Max(17, AbJson.Num(st.Args, "holdMs", 60));

		Key logical;
		Key physical;
		uint unicode = 0;
		bool ctrl = false, shift = false, alt = false;
		if (!string.IsNullOrEmpty(keyName))
		{
			string raw = keyName.Trim();
			// 组合键：Ctrl+A / Shift+Tab / Ctrl+Shift+S
			string[] parts = raw.Split('+');
			string main = parts[parts.Length - 1].Trim();
			for (int i = 0; i < parts.Length - 1; i++)
			{
				string m = parts[i].Trim().ToLowerInvariant();
				if (m == "ctrl" || m == "control") { ctrl = true; }
				else if (m == "shift") { shift = true; }
				else if (m == "alt") { alt = true; }
			}
			if (!Enum.TryParse(main, true, out logical))
			{
				return AbOpsScene.Fail(st, "不认识的键名 '" + main + "'（用 Godot Key 枚举名，如 Escape / Space / Enter / A）");
			}
			physical = logical;
			if (logical >= Key.A && logical <= Key.Z)
			{
				unicode = (uint)(shift ? ('A' + (logical - Key.A)) : ('a' + (logical - Key.A)));
			}
		}
		else if (!string.IsNullOrEmpty(text))
		{
			// 文本按字符逐个注入；每个字符"按下+抬起"在同一帧完成，字符之间留 30ms
			// ⚠️ 逐字符注入只对 ASCII 稳（宿主对非 ASCII 的 IME 提交通道不开，交接文档 §9-2）
			//    ⇒ 出现非 ASCII 时整串改走 input op 的等价路径（直接写控件 Text + 触发信号）。
			bool nonAscii = false;
			for (int k = 0; k < text.Length; k++)
			{
				if (text[k] > 0x7E) { nonAscii = true; break; }
			}
			if (nonAscii)
			{
				JsonObject patched = st.Args.DeepClone() as JsonObject;
				patched["text"] = AbJson.V(text);
				var sub = new AbStep { Op = "input", Args = patched };
				AbStatus r = InputText(ctx, sub, now);
				st.Data["fallback"] = AbJson.V("input");
				if (r == AbStatus.Done)
				{
					foreach (KeyValuePair<string, JsonNode> kv in sub.Data)
					{
						st.Data[kv.Key] = kv.Value?.DeepClone();
					}
					st.Note = "typed-via-input";
					return AbStatus.Done;
				}
				st.Note = sub.Note;
				return r;
			}
			int idx = st.Counter;
			if (idx >= text.Length)
			{
				st.Data["typed"] = AbJson.V(text.Length);
				st.Note = "typed";
				return AbStatus.Done;
			}
			if (idx > 0 && now - st.PhaseMs < 30)
			{
				return AbStatus.Wait;
			}
			char ch = text[idx];
			try
			{
				Input.ParseInputEvent(CharEvent(ch, true));
				Input.ParseInputEvent(CharEvent(ch, false));
			}
			catch (Exception ex)
			{
				return AbOpsScene.Fail(st, "打字注入异常：" + ex.GetBaseException().Message);
			}
			st.Counter = idx + 1;
			st.PhaseMs = now;
			if (idx + 1 >= text.Length)
			{
				st.Data["typed"] = AbJson.V(text.Length);
				st.Note = "typed";
				return AbStatus.Done;
			}
			return AbStatus.Wait;
		}
		else
		{
			return AbOpsScene.Fail(st, "需要 key（键名）或 text（文本）");
		}

		if (st.Phase == 0)
		{
			try
			{
				Input.ParseInputEvent(KeyEvent(logical, physical, unicode, true, ctrl, shift, alt));
			}
			catch (Exception ex)
			{
				return AbOpsScene.Fail(st, "按键注入异常：" + ex.GetBaseException().Message);
			}
			st.Advance(now);
			return AbStatus.Wait;
		}
		if (now - st.PhaseMs < (ulong)holdMs)
		{
			return AbStatus.Wait;
		}
		try
		{
			Input.ParseInputEvent(KeyEvent(logical, physical, unicode, false, ctrl, shift, alt));
		}
		catch (Exception ex)
		{
			return AbOpsScene.Fail(st, "抬键注入异常：" + ex.GetBaseException().Message);
		}
		st.Note = string.IsNullOrEmpty(keyName) ? "typed" : "key";
		return AbStatus.Done;
	}

	// ───────────────────────────────────────────────────────── clickButton
	internal static AbStatus ClickButton(AbCtx ctx, AbStep st, ulong now)
	{
		string label = AbJson.Str(st.Args, "label");
		string nodeName = AbJson.Str(st.Args, "name");
		string path = AbJson.Str(st.Args, "path");
		string mode = (AbJson.Str(st.Args, "mode", "signal") ?? "signal").ToLowerInvariant();

		if (st.Phase == 0)
		{
			BaseButton btn = FindButton(ctx, nodeName, label, path);
			if (btn == null)
			{
				return AbOpsScene.Fail(st, "没找到可见按钮（可先 dump buttons 看清单）");
			}
			st.Data["button"] = AbJson.V(btn.GetPath().ToString());
			st.Data["label"] = AbJson.V(AbCore.ControlLabel(btn));
			if (btn.Disabled)
			{
				return AbOpsScene.Fail(st, "按钮被禁用：" + btn.GetPath());
			}

			if (mode == "signal")
			{
				try
				{
					btn.EmitSignal(BaseButton.SignalName.Pressed);
					st.Note = "signal-emitted";
					return AbStatus.Done;
				}
				catch (Exception ex)
				{
					return AbOpsScene.Fail(st, "发信号失败：" + ex.GetBaseException().Message);
				}
			}

			// 默认走"真实鼠标事件"：对宿主 GUI 最忠实（signal 只对用内置 pressed 的按钮有效）
			Rect2 wr = AbCore.WindowRect(btn);
			var center = new Vector2(wr.Position.X + wr.Size.X / 2f, wr.Position.Y + wr.Size.Y / 2f);
			st.Point = center;
			st.Data["center"] = AbJson.Numbers(new double[] { center.X, center.Y });
			try
			{
				Input.ParseInputEvent(MouseEvent(center, "left", true, 0));
			}
			catch (Exception ex)
			{
				return AbOpsScene.Fail(st, "注入按下异常：" + ex.GetBaseException().Message);
			}
			st.Advance(now);
			return AbStatus.Wait;
		}

		if (now - st.PhaseMs < 70)
		{
			return AbStatus.Wait;
		}
		Vector2 at = st.Point;
		try
		{
			// ⚠️ 抬起**不能重新查找按钮**：这一步跨帧，按钮所在场景/弹窗可能已经被按下动作关掉了。
			Input.ParseInputEvent(MouseEvent(at, "left", false, 0));
		}
		catch (Exception ex)
		{
			return AbOpsScene.Fail(st, "注入抬起异常：" + ex.GetBaseException().Message);
		}
		st.Note = "mouse-clicked";
		return AbStatus.Done;
	}

	// ───────────────────────────────────────────────────────── longpress（长按）
	internal static AbStatus LongPress(AbCtx ctx, AbStep st, ulong now)
	{
		float x = (float)AbJson.Num(st.Args, "x", double.NaN);
		float y = (float)AbJson.Num(st.Args, "y", double.NaN);
		if (double.IsNaN(x) || double.IsNaN(y))
		{
			if (!AbJson.TryPoint(st.Args, "at", out x, out y))
			{
				return AbOpsScene.Fail(st, "需要 x / y（窗口像素）");
			}
		}
		double holdMs = Math.Max(200, AbJson.Num(st.Args, "holdMs", 800));
		var pos = new Vector2(x, y);
		if (st.Phase == 0)
		{
			try { Input.ParseInputEvent(MouseEvent(pos, "left", true, 0)); }
			catch (Exception ex) { return AbOpsScene.Fail(st, "长按按下异常：" + ex.GetBaseException().Message); }
			st.Advance(now);
			return AbStatus.Wait;
		}
		if (now - st.PhaseMs < (ulong)holdMs)
		{
			return AbStatus.Wait;
		}
		try { Input.ParseInputEvent(MouseEvent(pos, "left", false, 0)); }
		catch (Exception ex) { return AbOpsScene.Fail(st, "长按抬起异常：" + ex.GetBaseException().Message); }
		st.Data["holdMs"] = AbJson.V((long)holdMs);
		st.Note = "long-pressed";
		return AbStatus.Done;
	}

	// ───────────────────────────────────────────────────────── touch（单点触摸）
	/// <summary>
	/// 单点触摸：发 <c>InputEventScreenTouch</c> / <c>InputEventScreenDrag</c>（带 finger <c>index</c>）。
	/// 坐标同样是**窗口像素**（和截图一致）。
	/// action：tap（默认，按下→等 holdMs→抬起）｜down｜up｜move（配 to/steps 做拖动）。
	/// ⚠️ 宿主有一次触摸后会抑制鼠标 250ms（README §8.4），触摸与鼠标事件别混着发。
	/// </summary>
	internal static AbStatus Touch(AbCtx ctx, AbStep st, ulong now)
	{
		float x = (float)AbJson.Num(st.Args, "x", double.NaN);
		float y = (float)AbJson.Num(st.Args, "y", double.NaN);
		if (double.IsNaN(x) || double.IsNaN(y))
		{
			if (!AbJson.TryPoint(st.Args, "at", out x, out y))
			{
				return AbOpsScene.Fail(st, "需要 x / y（窗口像素，和截图坐标一致）");
			}
		}
		int index = Math.Max(0, AbJson.Int(st.Args, "index", 0));
		string action = (AbJson.Str(st.Args, "action", "tap") ?? "tap").ToLowerInvariant();
		double holdMs = Math.Max(0, AbJson.Num(st.Args, "holdMs", 80));
		int steps = Math.Max(2, AbJson.Int(st.Args, "steps", 6));
		var pos = new Vector2(x, y);

		float tx = x, ty = y;
		bool hasTo = AbJson.TryPoint(st.Args, "to", out tx, out ty);
		bool dragMode = action == "move" || (action == "tap" && hasTo);

		if (action != "tap" && action != "down" && action != "up" && action != "move")
		{
			return AbOpsScene.Fail(st, "action 只能是 tap / down / up / move");
		}

		// 按下（tap / down / move 都从按下开始）
		if (st.Phase == 0 && action != "up")
		{
			try { Input.ParseInputEvent(TouchEvent(pos, index, true)); }
			catch (Exception ex) { return AbOpsScene.Fail(st, "触摸按下异常：" + ex.GetBaseException().Message); }
			st.Data["index"] = AbJson.V(index);
			if (!dragMode)
			{
				if (action == "down")
				{
					st.Note = "touch-down";
					return AbStatus.Done;
				}
				st.Advance(now);
				return AbStatus.Wait;
			}
			st.Advance(now);
			return AbStatus.Wait;
		}

		// 拖动：分步发 ScreenDrag，走完 steps 再抬起
		if (dragMode)
		{
			int step = st.Phase;
			if (now - st.PhaseMs < 16)
			{
				return AbStatus.Wait;
			}
			if (step <= steps)
			{
				float t = step / (float)steps;
				float tPrev = (step - 1) / (float)steps;
				var p = new Vector2(x + (tx - x) * t, y + (ty - y) * t);
				var prev = new Vector2(x + (tx - x) * tPrev, y + (ty - y) * tPrev);
				try { Input.ParseInputEvent(TouchDragEvent(p, p - prev, index)); }
				catch (Exception ex) { return AbOpsScene.Fail(st, "触摸拖动异常：" + ex.GetBaseException().Message); }
				st.Phase = step + 1;
				st.PhaseMs = now;
				return AbStatus.Wait;
			}
			try { Input.ParseInputEvent(TouchEvent(new Vector2(tx, ty), index, false)); }
			catch (Exception ex) { return AbOpsScene.Fail(st, "触摸抬起异常：" + ex.GetBaseException().Message); }
			st.Data["from"] = AbJson.Numbers(new double[] { x, y });
			st.Data["to"] = AbJson.Numbers(new double[] { tx, ty });
			st.Data["steps"] = AbJson.V(steps);
			st.Note = "touch-dragged";
			return AbStatus.Done;
		}

		// 抬起（tap / up）
		if (action != "up" && now - st.PhaseMs < (ulong)holdMs)
		{
			return AbStatus.Wait;
		}
		try { Input.ParseInputEvent(TouchEvent(action == "up" ? pos : new Vector2(x, y), index, false)); }
		catch (Exception ex) { return AbOpsScene.Fail(st, "触摸抬起异常：" + ex.GetBaseException().Message); }
		st.Data["holdMs"] = AbJson.V((long)holdMs);
		st.Note = action == "up" ? "touch-up" : "touch-tapped";
		return AbStatus.Done;
	}

	// ───────────────────────────────────────────────────────── pinch（双指缩放/旋转）
	/// <summary>
	/// 双指手势（缩放 + 可选旋转），用于手机上的双指缩放这类真实多点触摸场景。
	/// 参数：center:[x,y]（窗口像素，手势中心）｜from / to（两指**间距**，像素）｜
	///       angleDeg（旋转角度，正=顺时针）｜index:[a,b]（两根手指的 index，默认 0/1）｜
	///       steps（分几步，默认 10）｜holdMs（放手前保持，默认 0）。
	/// 两指坐标按"以 center 为中心、间距 from → to、整体旋转 angleDeg"逐帧计算。
	/// ⚠️ 宿主只在**开了战斗缩放的地图**上处理捏合（`TowerDefenseCameraControl.HandleTouchInput`
	///    要先过 `CanProcessBattleZoomInput()`，而它要求地图配置 `enableBattleZoom = true`）。
	///    目前只有 27×15 的 `FrontlawnMapFrontlawnSuperBig` 系列开了（如生存·娱乐玩法里的 ProMax 关）。
	/// 实测（2026-11-28）：在该类地图上 `pinch` 能把镜头 zoom 从 0.4 推到 0.8 再推回 0.4。
	/// </summary>
	internal static AbStatus Pinch(AbCtx ctx, AbStep st, ulong now)
	{
		float cx, cy;
		if (!AbJson.TryPoint(st.Args, "center", out cx, out cy))
		{
			if (!AbJson.TryPoint(st.Args, "at", out cx, out cy))
			{
				return AbOpsScene.Fail(st, "需要 center:[x,y]（手势中心，窗口像素）");
			}
		}
		double from = AbJson.Num(st.Args, "from", 120);
		double to = AbJson.Num(st.Args, "to", 260);
		if (from <= 0) { from = 120; }
		double angleDeg = AbJson.Num(st.Args, "angleDeg", 0);
		int steps = Math.Max(2, AbJson.Int(st.Args, "steps", 10));
		double holdMs = Math.Max(0, AbJson.Num(st.Args, "holdMs", 0));
		JsonArray idxArr = st.Args["index"] as JsonArray;
		int ia = 0, ib = 1;
		if (idxArr != null && idxArr.Count >= 2)
		{
			ia = (int)idxArr[0].GetValue<double>();
			ib = (int)idxArr[1].GetValue<double>();
		}
		var center = new Vector2(cx, cy);
		var fingers = new[] { ia, ib };

		Vector2 PairAt(int which, double dist, double deg)
		{
			// which=0 → 左指（-180°方向），which=1 → 右指（0°方向），整体再旋转 deg
			double baseDeg = which == 0 ? 180.0 : 0.0;
			double rad = (baseDeg + deg) * Math.PI / 180.0;
			double half = dist / 2.0;
			return new Vector2(
				center.X + (float)(Math.Cos(rad) * half),
				center.Y + (float)(Math.Sin(rad) * half));
		}

		if (st.Phase == 0)
		{
			try
			{
				foreach (int f in fingers)
				{
					Input.ParseInputEvent(TouchEvent(PairAt(f == ia ? 0 : 1, from, 0), f, true));
				}
			}
			catch (Exception ex) { return AbOpsScene.Fail(st, "双指按下异常：" + ex.GetBaseException().Message); }
			st.Data["index"] = AbJson.Numbers(new double[] { ia, ib });
			st.Data["from"] = AbJson.V(from);
			st.Data["to"] = AbJson.V(to);
			st.Advance(now);
			return AbStatus.Wait;
		}

		int step = st.Phase;
		if (step <= steps)
		{
			if (now - st.PhaseMs < 16)
			{
				return AbStatus.Wait;
			}
			double t = step / (double)steps;
			double dist = from + (to - from) * t;
			double deg = angleDeg * t;
			try
			{
				Vector2 pa = PairAt(0, dist, deg);
				Vector2 pb = PairAt(1, dist, deg);
				Vector2 paPrev = PairAt(0, from + (to - from) * ((step - 1) / (double)steps),
					angleDeg * ((step - 1) / (double)steps));
				Vector2 pbPrev = PairAt(1, from + (to - from) * ((step - 1) / (double)steps),
					angleDeg * ((step - 1) / (double)steps));
				Input.ParseInputEvent(TouchDragEvent(pa, pa - paPrev, ia));
				Input.ParseInputEvent(TouchDragEvent(pb, pb - pbPrev, ib));
			}
			catch (Exception ex) { return AbOpsScene.Fail(st, "双指拖动异常：" + ex.GetBaseException().Message); }
			st.Phase = step + 1;
			st.PhaseMs = now;
			return AbStatus.Wait;
		}

		// 收尾：可保持一下再同时抬起（缩放类手势常需要在末态停留）
		// ⚠️ 用 st.Counter 记"是否已经停够"，别往 Args 里塞进度（交接文档 §7.5-21）
		if (holdMs > 0 && st.Counter == 0)
		{
			if (now - st.PhaseMs < (ulong)holdMs)
			{
				return AbStatus.Wait;
			}
			st.Counter = 1;
		}
		try
		{
			foreach (int f in fingers)
			{
				Input.ParseInputEvent(TouchEvent(PairAt(f == ia ? 0 : 1, to, angleDeg), f, false));
			}
		}
		catch (Exception ex) { return AbOpsScene.Fail(st, "双指抬起异常：" + ex.GetBaseException().Message); }
		st.Data["scaleRatio"] = AbJson.V(from > 0 ? to / from : 1.0);
		st.Data["angleDeg"] = AbJson.V(angleDeg);
		st.Note = "pinched";
		return AbStatus.Done;
	}

	// ───────────────────────────────────────────────────────── input（文本直填，中文可用）
	/// <summary>
	/// 直接给输入框赋值（中文/emoji 都可靠，绕开 IME 与逐字符注入）。
	/// 目标：path（绝对路径）/ name（节点名或类名）/ focus（默认：当前有焦点的控件）。
	/// 支持 LineEdit 与 TextEdit；mode=replace（默认，覆盖）| append（追加）；submit=true 额外触发 text_submitted。
	/// ⚠️ `key text` 只能可靠输入 ASCII（宿主对 unicode 键事件的 IME 通道不开放，见交接文档 §9-2）；
	///    中文请用本 op。若 `key text` 里出现非 ASCII，会自动退回到本 op 的等价行为。
	/// </summary>
	internal static AbStatus InputText(AbCtx ctx, AbStep st, ulong now)
	{
		string text = AbJson.Str(st.Args, "text");
		if (text == null)
		{
			return AbOpsScene.Fail(st, "需要 text");
		}
		string mode = (AbJson.Str(st.Args, "mode", "replace") ?? "replace").ToLowerInvariant();
		bool submit = AbJson.Bool(st.Args, "submit", false);
		bool wantFocus = AbJson.Bool(st.Args, "focus", true);
		string path = AbJson.Str(st.Args, "path");
		string name = AbJson.Str(st.Args, "name");

		Control target = null;
		try
		{
			if (!string.IsNullOrEmpty(path))
			{
				target = ctx.Tree?.Root?.GetNodeOrNull(path) as Control;
			}
			else if (!string.IsNullOrEmpty(name))
			{
				Node n = AbCore.FindByClassName(ctx.Tree?.Root, name) ?? ctx.Tree?.Root?.FindChild(name, true, false);
				target = n as Control;
			}
			else
			{
				try { target = ctx.Tree?.Root?.GuiGetFocusOwner() as Control; } catch { }
			}
		}
		catch (Exception ex)
		{
			return AbOpsScene.Fail(st, "找输入框异常：" + ex.GetBaseException().Message);
		}
		if (target == null || !GodotObject.IsInstanceValid(target))
		{
			return AbOpsScene.Fail(st, "找不到输入框（先 click 一下让它拿到焦点，或给 path/name）");
		}

		string newValue = text;
		try
		{
			if (target is LineEdit le)
			{
				newValue = mode == "append" ? (le.Text ?? "") + text : text;
				le.Text = newValue;
				le.CaretColumn = newValue.Length;
				try { le.EmitSignal(LineEdit.SignalName.TextChanged, newValue); } catch { }
				if (submit)
				{
					try { le.EmitSignal(LineEdit.SignalName.TextSubmitted, newValue); } catch { }
					try { le.ReleaseFocus(); } catch { }
				}
				st.Data["type"] = AbJson.V("LineEdit");
			}
			else if (target is TextEdit te)
			{
				newValue = mode == "append" ? (te.Text ?? "") + text : text;
				te.Text = newValue;
				try
				{
					te.SetCaretLine(te.GetLineCount() - 1);
					te.SetCaretColumn(te.GetLine(te.GetLineCount() - 1).Length);
				}
				catch { }
				try { te.EmitSignal(TextEdit.SignalName.TextChanged); } catch { }
				if (submit)
				{
					// Godot 4 的 TextEdit **没有** text_submitted 信号（只有 LineEdit 有），
					// 所以这里按名字探测：宿主若自己加了同名信号就发，没有就只发 text_changed。
					try
					{
						if (te.HasSignal("text_submitted")) { te.EmitSignal("text_submitted"); }
					}
					catch { }
					try { te.ReleaseFocus(); } catch { }
				}
				st.Data["type"] = AbJson.V("TextEdit");
			}
			else
			{
				return AbOpsScene.Fail(st, "目标不是输入框（类名=" + target.GetType().Name
					+ "）；只能用 LineEdit / TextEdit");
			}
		}
		catch (Exception ex)
		{
			return AbOpsScene.Fail(st, "写入文本异常：" + ex.GetBaseException().Message);
		}

		st.Data["path"] = AbJson.V(target.GetPath().ToString());
		st.Data["text"] = AbJson.V(newValue);
		st.Data["length"] = AbJson.V(newValue.Length);
		st.Data["submitted"] = AbJson.V(submit);
		if (wantFocus)
		{
			try { st.Data["hasFocus"] = AbJson.V(target.HasFocus()); } catch { }
		}
		st.Note = submit ? "input-submitted" : "input-set";
		return AbStatus.Done;
	}

	// ───────────────────────────────────────────────────────── pixel（取色采样）
	internal static AbStatus Pixel(AbCtx ctx, AbStep st, ulong now)
	{
		JsonArray points = st.Args["points"] as JsonArray;
		var coords = new System.Collections.Generic.List<Vector2I>();
		if (points != null)
		{
			foreach (JsonNode p in points)
			{
				if (p is JsonArray pair && pair.Count >= 2)
				{
					coords.Add(new Vector2I((int)pair[0].GetValue<double>(), (int)pair[1].GetValue<double>()));
				}
			}
		}
		if (coords.Count == 0)
		{
			float x = (float)AbJson.Num(st.Args, "x", double.NaN);
			float y = (float)AbJson.Num(st.Args, "y", double.NaN);
			if (double.IsNaN(x) || double.IsNaN(y))
			{
				return AbOpsScene.Fail(st, "需要 x/y 或 points:[[x,y],...]（窗口像素）");
			}
			coords.Add(new Vector2I((int)x, (int)y));
		}

		try
		{
			RenderingServer.ForceDraw();
			Window root = ctx.Tree?.Root;
			Image img = root?.GetTexture()?.GetImage();
			if (img == null)
			{
				return AbOpsScene.Fail(st, "视口纹理为空（最小化 / 尚未渲染）");
			}
			var outArr = new JsonArray();
			foreach (Vector2I pt in coords)
			{
				if (pt.X < 0 || pt.Y < 0 || pt.X >= img.GetWidth() || pt.Y >= img.GetHeight())
				{
					outArr.Add(new JsonObject { ["point"] = AbJson.Numbers(new double[] { pt.X, pt.Y }), ["error"] = AbJson.V("out-of-range") });
					continue;
				}
				Color c = img.GetPixel(pt.X, pt.Y);
				outArr.Add(new JsonObject
				{
					["point"] = AbJson.Numbers(new double[] { pt.X, pt.Y }),
					["hex"] = AbJson.V(c.ToHtml(true)),
					["rgba"] = AbJson.Numbers(new double[] { c.R, c.G, c.B, c.A }),
				});
			}
			st.Data["size"] = AbJson.Numbers(new double[] { img.GetWidth(), img.GetHeight() });
			st.Data["pixels"] = outArr;
			return AbStatus.Done;
		}
		catch (Exception ex)
		{
			return AbOpsScene.Fail(st, "取色异常：" + ex.GetBaseException().Message);
		}
	}

	// ───────────────────────────────────────────────────────── compare（两图差异比）
	internal static AbStatus Compare(AbCtx ctx, AbStep st, ulong now)
	{
		string a = AbJson.Str(st.Args, "a") ?? AbJson.Str(st.Args, "fileA");
		string b = AbJson.Str(st.Args, "b") ?? AbJson.Str(st.Args, "fileB");
		if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b))
		{
			return AbOpsScene.Fail(st, "需要 a / b（两张 PNG 的文件名或绝对路径；文件名会在 shots\\ 下找）");
		}
		try
		{
			Image ia = LoadShot(ctx, a);
			Image ib = LoadShot(ctx, b);
			if (ia == null || ib == null)
			{
				return AbOpsScene.Fail(st, "读不到图片（a=" + a + " b=" + b + "）");
			}
			if (ia.GetWidth() != ib.GetWidth() || ia.GetHeight() != ib.GetHeight())
			{
				st.Data["sizeA"] = AbJson.Numbers(new double[] { ia.GetWidth(), ia.GetHeight() });
				st.Data["sizeB"] = AbJson.Numbers(new double[] { ib.GetWidth(), ib.GetHeight() });
				st.Note = "size-mismatch";
				return AbStatus.Done;
			}
			int w = ia.GetWidth(), h = ia.GetHeight();
			long changed = 0;
			double sum = 0;
			int stride = Math.Max(1, AbJson.Int(st.Args, "stride", 1));
			double threshold = AbJson.Num(st.Args, "threshold", 8.0 / 255.0);
			// v0.1.4：compare 同样支持 ignoreRects（坐标就是这两张图的像素坐标）
			List<Rect2I> clipped = ClipIgnoreRects(
				ParseIgnoreRects(st.Args["ignoreRects"] as JsonArray, 0, 0), w, h);
			long ignored = 0;
			if (clipped.Count > 0)
			{
				st.Data["ignoreRects"] = RectListJson(clipped);
			}
			for (int y = 0; y < h; y += stride)
			{
				List<Rect2I> rowSpans = clipped.Count > 0 ? SpansAtRow(clipped, y) : null;
				for (int x = 0; x < w; x += stride)
				{
					if (rowSpans != null && InSpans(rowSpans, x))
					{
						ignored++;
						continue;
					}
					Color ca = ia.GetPixel(x, y);
					Color cb = ib.GetPixel(x, y);
					double d = (Math.Abs(ca.R - cb.R) + Math.Abs(ca.G - cb.G) + Math.Abs(ca.B - cb.B)) / 3.0;
					sum += d;
					if (d > threshold) { changed++; }
				}
			}
			long total = (long)((w + stride - 1) / stride) * ((h + stride - 1) / stride) - ignored;
			st.Data["width"] = AbJson.V(w);
			st.Data["height"] = AbJson.V(h);
			st.Data["changedPixels"] = AbJson.V(changed);
			st.Data["totalPixels"] = AbJson.V(total);
			if (ignored > 0)
			{
				st.Data["ignoredPixels"] = AbJson.V(ignored);
			}
			st.Data["changedRatio"] = AbJson.V(total > 0 ? (double)changed / total : 0.0);
			if (total <= 0)
			{
				// 同 shot：全被忽略 ⇒ 不能报 ratio=0（那是"完全一致"的意思）
				st.Data["changedRatio"] = AbJson.V(1.0);
				st.Note = "no-pixels（ignoreRects 把整张图都排除了，这次比对无效）";
				return AbStatus.Done;
			}
			st.Data["meanDiff"] = AbJson.V(total > 0 ? sum / total : 0.0);

			// 热区：把差异像素标红另存一张图，并给出差异包围盒（外部 AI 直接看哪里变了）
			if (AbJson.Bool(st.Args, "heatmap", true) && changed > 0)
			{
				JsonObject heat = BuildHeatmap(ctx, ia, ib, threshold, stride,
					AbJson.Str(st.Args, "heatmapName", "diff"), clipped);
				foreach (KeyValuePair<string, JsonNode> kv in heat)
				{
					st.Data[kv.Key] = kv.Value?.DeepClone();
				}
			}
			st.Note = changed == 0 ? "identical" : "differs";
			return AbStatus.Done;
		}
		catch (Exception ex)
		{
			return AbOpsScene.Fail(st, "比对异常：" + ex.GetBaseException().Message);
		}
	}

	/// <summary>
	/// 两帧画面的差异比例（0~1），用于"是否已稳"的容差判定。
	/// 逐像素比、按 stride 抽样（1620×900 全量比约 20~40ms，stride=2 足够且更快）。
	/// 任一帧为空/尺寸不同 ⇒ 返回 1.0（当"在变"，让调用方继续等）。
	/// </summary>
	private static double FrameDiffRatio(Image a, Image b, int stride)
	{
		try
		{
			if (a == null || b == null) { return 1.0; }
			int w = Math.Min(a.GetWidth(), b.GetWidth());
			int h = Math.Min(a.GetHeight(), b.GetHeight());
			if (w <= 0 || h <= 0) { return 1.0; }
			if (a.GetWidth() != b.GetWidth() || a.GetHeight() != b.GetHeight()) { return 1.0; }
			stride = Math.Max(1, stride);
			double threshold = 8.0 / 255.0;
			long changed = 0, total = 0;
			for (int y = 0; y < h; y += stride)
			{
				for (int x = 0; x < w; x += stride)
				{
					Color ca = a.GetPixel(x, y);
					Color cb = b.GetPixel(x, y);
					double d = (Math.Abs(ca.R - cb.R) + Math.Abs(ca.G - cb.G) + Math.Abs(ca.B - cb.B)) / 3.0;
					if (d > threshold) { changed++; }
					total++;
				}
			}
			return total > 0 ? (double)changed / total : 1.0;
		}
		catch
		{
			return 1.0;
		}
	}

	/// <summary>基准图目录：shots\\baselines\\</summary>
	internal static string BaselineDir(AbCtx ctx) => System.IO.Path.Combine(ctx.Fs.Shots, "baselines");

	/// <summary>
	/// 与基准图比对。不存在且 autoCreate ⇒ 把当前图存成基准（返回 status=created）。
	/// 返回字段：status / baselinePath / changedRatio / changedPixels / maxDiffRatio / ok / heatmap。
	/// <para>
	/// <paramref name="ignoreRects"/>（v0.1.4）：这些矩形内的像素**完全不计入**差异；
	/// 分母 = 总像素 − 忽略像素，所以忽略 10% 面积时剩下的 90% 里差 1% 才判 1%，
	/// 不会被"忽略了一大块导致比例反常变大"骗到。矩形坐标与 <paramref name="current"/> 同一坐标系
	/// （调用方已按 clip 换算过）。
	/// </para>
	/// </summary>
	internal static JsonObject CompareToBaseline(AbCtx ctx, Image current, string name,
		bool autoCreate, bool heatmap, double maxRatio)
	{
		return CompareToBaseline(ctx, current, name, autoCreate, heatmap, maxRatio, null, out _);
	}

	internal static JsonObject CompareToBaseline(AbCtx ctx, Image current, string name,
		bool autoCreate, bool heatmap, double maxRatio, List<Rect2I> ignoreRects, out long ignoredPixels)
	{
		ignoredPixels = 0;
		var o = new JsonObject();
		try
		{
			string dir = BaselineDir(ctx);
			System.IO.Directory.CreateDirectory(dir);
			string path = System.IO.Path.Combine(dir, SanitizeName(name) + ".png");
			string metaPath = path + ".meta.json";
			if (maxRatio <= 0 || maxRatio >= 1) { maxRatio = 0.01; }

			if (!System.IO.File.Exists(path))
			{
				if (!autoCreate)
				{
					o["status"] = AbJson.V("missing");
					o["baselinePath"] = AbJson.V(path);
					o["ok"] = AbJson.V(false);
					return o;
				}
				current.SavePng(AbFs.ToGodotPath(path));
				try
				{
					_listBaselineMeta(metaPath, current.GetWidth(), current.GetHeight());
				}
				catch { }
				o["status"] = AbJson.V("created");
				o["baselinePath"] = AbJson.V(path);
				o["ok"] = AbJson.V(true);
				return o;
			}

			var golden = new Image();
			if (golden.Load(path) != Error.Ok)
			{
				o["status"] = AbJson.V("unreadable");
				o["baselinePath"] = AbJson.V(path);
				o["ok"] = AbJson.V(false);
				return o;
			}
			if (golden.GetWidth() != current.GetWidth() || golden.GetHeight() != current.GetHeight())
			{
				o["status"] = AbJson.V("size-mismatch");
				o["baselinePath"] = AbJson.V(path);
				o["sizeGolden"] = AbJson.Numbers(new double[] { golden.GetWidth(), golden.GetHeight() });
				o["sizeCurrent"] = AbJson.Numbers(new double[] { current.GetWidth(), current.GetHeight() });
				o["hint"] = AbJson.V("尺寸不同：① 这次用了不同的 clip/scale；② 窗口大小变了；"
					+ "③ 基线是给整屏建的而你这次做了局部截图。局部基线与整屏基线请用不同 baseline 名字。");
				o["ok"] = AbJson.V(false);
				return o;
			}

			int w = current.GetWidth(), h = current.GetHeight();
			// 忽略区域先夹到图内并栅格化成逐行的 [x1,x2) 清单，避免逐像素做 N 次矩形判定
			List<Rect2I> clipped = ClipIgnoreRects(ignoreRects, w, h);
			if (clipped.Count > 0)
			{
				o["ignoreRects"] = RectListJson(clipped);
			}
			double threshold = 8.0 / 255.0;
			long changed = 0;
			long ignored = 0;
			double sum = 0;
			for (int y = 0; y < h; y++)
			{
				List<Rect2I> rowSpans = null;
				if (clipped.Count > 0) { rowSpans = SpansAtRow(clipped, y); }
				for (int x = 0; x < w; x++)
				{
					if (rowSpans != null && InSpans(rowSpans, x))
					{
						ignored++;
						continue;
					}
					Color ca = golden.GetPixel(x, y);
					Color cb = current.GetPixel(x, y);
					double d = (Math.Abs(ca.R - cb.R) + Math.Abs(ca.G - cb.G) + Math.Abs(ca.B - cb.B)) / 3.0;
					sum += d;
					if (d > threshold) { changed++; }
				}
			}
			long total = (long)w * h - ignored;
			ignoredPixels = ignored;
			// ⚠️ 全部被忽略时 total=0，若按 0 处理会算出 ratio=0 ⇒ **假通过**。
			//    这里显式报 no-pixels 并判失败：忽略区域把整张图吃掉，等于这次比对什么都不代表。
			if (total <= 0)
			{
				o["status"] = AbJson.V("no-pixels");
				o["baselinePath"] = AbJson.V(path);
				o["changedPixels"] = AbJson.V(0);
				o["changedRatio"] = AbJson.V(1.0);
				o["maxDiffRatio"] = AbJson.V(maxRatio);
				o["ok"] = AbJson.V(false);
				o["hint"] = AbJson.V("ignoreRects 把整张图都排除了（total=" + ((long)w * h)
					+ " ignored=" + ignored + "）⇒ 这次比对没有意义，请缩小忽略区域");
				return o;
			}
			double ratio = (double)changed / total;
			o["status"] = AbJson.V(changed == 0 ? "identical" : "differs");
			o["baselinePath"] = AbJson.V(path);
			o["changedPixels"] = AbJson.V(changed);
			o["changedRatio"] = AbJson.V(ratio);
			o["meanDiff"] = AbJson.V(total > 0 ? sum / total : 0.0);
			o["maxDiffRatio"] = AbJson.V(maxRatio);
			o["ok"] = AbJson.V(ratio <= maxRatio);

			if (heatmap && changed > 0)
			{
				JsonObject heat = BuildHeatmap(ctx, golden, current, threshold, 1,
					"baseline-diff-" + SanitizeName(name), clipped);
				foreach (KeyValuePair<string, JsonNode> kv in heat)
				{
					o[kv.Key] = kv.Value?.DeepClone();
				}
			}
		}
		catch (Exception ex)
		{
			o["status"] = AbJson.V("error");
			o["error"] = AbJson.V(ex.GetBaseException().Message);
			o["ok"] = AbJson.V(false);
		}
		return o;
	}

	/// <summary>给基线写一份 meta（尺寸），便于日后诊断"是 clip 变了还是窗口变了"。</summary>
	private static void _listBaselineMeta(string metaPath, int w, int h)
	{
		var meta = new JsonObject
		{
			["width"] = AbJson.V(w),
			["height"] = AbJson.V(h),
			["createdAt"] = AbJson.V(AbFs.Now()),
		};
		System.IO.File.WriteAllText(metaPath, meta.ToJsonString(), new System.Text.UTF8Encoding(false));
	}

	/// <summary>
	/// 生成热区图：差异像素涂红，其余压暗；同时算出**差异包围盒**与按 16x16 网格聚合的 Top 区域。
	/// 返回：heatmap（路径）/ diffBox（[x,y,w,h]）/ regions（[{x,y,w,h,count}]）。
	/// </summary>
	internal static JsonObject BuildHeatmap(AbCtx ctx, Image a, Image b, double threshold,
		int stride, string name)
	{
		return BuildHeatmap(ctx, a, b, threshold, stride, name, null);
	}

	/// <summary>
	/// <paramref name="ignoreRects"/>：这些矩形内不算差异，热区图上画成暗蓝（"这里被忽略了"），
	/// 免得外部看着一块红却不知道为什么没判失败。
	/// </summary>
	internal static JsonObject BuildHeatmap(AbCtx ctx, Image a, Image b, double threshold,
		int stride, string name, List<Rect2I> ignoreRects)
	{
		var o = new JsonObject();
		try
		{
			int w = a.GetWidth(), h = b.GetHeight();
			var heat = Image.CreateEmpty(w, h, false, Image.Format.Rgb8);
			int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1;
			var grid = new System.Collections.Generic.Dictionary<long, int>();
			const int CELL = 16;
			List<Rect2I> clipped = ClipIgnoreRects(ignoreRects, w, h);

			for (int y = 0; y < h; y++)
			{
				List<Rect2I> rowSpans = clipped.Count > 0 ? SpansAtRow(clipped, y) : null;
				for (int x = 0; x < w; x++)
				{
					if (rowSpans != null && InSpans(rowSpans, x))
					{
						heat.SetPixel(x, y, new Color(0.15f, 0.2f, 0.45f));   // 忽略区：暗蓝
						continue;
					}
					Color ca = a.GetPixel(x, y);
					Color cb = b.GetPixel(x, y);
					double d = (Math.Abs(ca.R - cb.R) + Math.Abs(ca.G - cb.G) + Math.Abs(ca.B - cb.B)) / 3.0;
					if (d > threshold)
					{
						heat.SetPixel(x, y, new Color(1f, 0.1f, 0.1f));
						if (x < minX) { minX = x; }
						if (y < minY) { minY = y; }
						if (x > maxX) { maxX = x; }
						if (y > maxY) { maxY = y; }
						long key = (long)(y / CELL) * 10000 + (x / CELL);
						grid[key] = (grid.TryGetValue(key, out int c) ? c : 0) + 1;
					}
					else
					{
						// 未变化区域压暗，便于一眼看出差异
						heat.SetPixel(x, y, new Color(cb.R * 0.25f, cb.G * 0.25f, cb.B * 0.25f));
					}
				}
			}

			string rel = "heatmap-" + SanitizeName(name) + ".png";
			string abs = System.IO.Path.Combine(ctx.Fs.Shots, rel);
			heat.SavePng(AbFs.ToGodotPath(abs));
			o["heatmap"] = AbJson.V(abs);

			if (maxX >= 0)
			{
				o["diffBox"] = AbJson.Numbers(new double[]
				{
					minX, minY, maxX - minX + 1, maxY - minY + 1,
				});
			}

			// Top 区域（按差异像素数排序取前 8）
			var list = new System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<long, int>>(grid);
			list.Sort((p1, p2) => p2.Value.CompareTo(p1.Value));
			var regions = new JsonArray();
			int n = 0;
			foreach (var kv in list)
			{
				if (n++ >= 8) { break; }
				int cellX = (int)(kv.Key % 10000);
				int cellY = (int)(kv.Key / 10000);
				regions.Add(new JsonObject
				{
					["x"] = AbJson.V(cellX * CELL),
					["y"] = AbJson.V(cellY * CELL),
					["w"] = AbJson.V(CELL),
					["h"] = AbJson.V(CELL),
					["count"] = AbJson.V(kv.Value),
				});
			}
			o["regions"] = regions;
		}
		catch (Exception ex)
		{
			o["heatmapError"] = AbJson.V(ex.GetBaseException().Message);
		}
		return o;
	}

	// ──────────────────────────────────────── 忽略区域（v0.1.4 shot/compare 共用）

	/// <summary>
	/// 解析 <c>ignoreRects</c>：<c>[[x,y,w,h], ...]</c> 或 <c>[{"x":..,"y":..,"w":..,"h":..}, ...]</c>。
	/// 坐标按**整屏窗口像素**给；给了 <paramref name="clipX"/>/<paramref name="clipY"/> 时会先平移，
	/// 让调用方不用自己减 clip 偏移（实测最容易写错的地方就是这里）。
	/// 负的 w/h 视为"写反了"，自动翻正。
	/// </summary>
	internal static List<Rect2I> ParseIgnoreRects(JsonArray arr, int clipX, int clipY)
	{
		var list = new List<Rect2I>();
		if (arr == null)
		{
			return list;
		}
		foreach (JsonNode node in arr)
		{
			int x, y, w, h;
			if (node is JsonArray a && a.Count >= 4)
			{
				x = (int)Math.Round(a[0]?.GetValue<double>() ?? 0);
				y = (int)Math.Round(a[1]?.GetValue<double>() ?? 0);
				w = (int)Math.Round(a[2]?.GetValue<double>() ?? 0);
				h = (int)Math.Round(a[3]?.GetValue<double>() ?? 0);
			}
			else if (node is JsonObject ob)
			{
				x = AbJson.Int(ob, "x", 0);
				y = AbJson.Int(ob, "y", 0);
				w = AbJson.Int(ob, "w", 0);
				h = AbJson.Int(ob, "h", 0);
			}
			else
			{
				continue;
			}
			if (w < 0) { x += w; w = -w; }
			if (h < 0) { y += h; h = -h; }
			if (w <= 0 || h <= 0) { continue; }
			list.Add(new Rect2I(x - clipX, y - clipY, w, h));
		}
		return list;
	}

	/// <summary>把忽略矩形夹到图内；完全在图外的丢掉（否则会把分母算成 0）。</summary>
	private static List<Rect2I> ClipIgnoreRects(List<Rect2I> rects, int w, int h)
	{
		var list = new List<Rect2I>();
		if (rects == null)
		{
			return list;
		}
		foreach (Rect2I r in rects)
		{
			int x1 = Math.Max(0, r.Position.X);
			int y1 = Math.Max(0, r.Position.Y);
			int x2 = Math.Min(w, r.Position.X + r.Size.X);
			int y2 = Math.Min(h, r.Position.Y + r.Size.Y);
			if (x2 - x1 <= 0 || y2 - y1 <= 0) { continue; }
			list.Add(new Rect2I(x1, y1, x2 - x1, y2 - y1));
		}
		return list;
	}

	/// <summary>取出与该行相交的矩形（按 x1 升序，供 <see cref="InSpans"/> 线性扫）。</summary>
	private static List<Rect2I> SpansAtRow(List<Rect2I> rects, int y)
	{
		var spans = new List<Rect2I>();
		if (rects == null)
		{
			return spans;
		}
		foreach (Rect2I r in rects)
		{
			if (y >= r.Position.Y && y < r.Position.Y + r.Size.Y)
			{
				spans.Add(r);
			}
		}
		return spans;
	}

	private static bool InSpans(List<Rect2I> spans, int x)
	{
		if (spans == null) { return false; }
		// 忽略区一般就 1~5 块，线性扫比排序更省事也更快
		for (int i = 0; i < spans.Count; i++)
		{
			Rect2I r = spans[i];
			if (x >= r.Position.X && x < r.Position.X + r.Size.X) { return true; }
		}
		return false;
	}

	private static JsonArray RectListJson(List<Rect2I> rects)
	{
		var arr = new JsonArray();
		foreach (Rect2I r in rects)
		{
			arr.Add(AbJson.Numbers(new double[]
			{
				r.Position.X, r.Position.Y, r.Size.X, r.Size.Y,
			}));
		}
		return arr;
	}

	private static Image LoadShot(AbCtx ctx, string nameOrPath)
	{
		// shot 落盘名是 <name>_<HHmmss>.png ⇒ 允许只给 name（取同前缀最新的那张）
		string path = nameOrPath;
		if (!System.IO.Path.IsPathRooted(path) && !path.Contains("/") && !path.Contains("\\"))
		{
			string exact = System.IO.Path.Combine(ctx.Fs.Shots, path);
			if (System.IO.File.Exists(exact))
			{
				path = exact;
			}
			else
			{
				string best = null;
				long bestMs = -1;
				try
				{
					// ⚠️ 两参 GetFiles 在裁剪运行时里缺失，用三参重载再按前缀过滤
					foreach (string f in System.IO.Directory.GetFiles(ctx.Fs.Shots, "*.png",
						System.IO.SearchOption.TopDirectoryOnly))
					{
						string baseName = System.IO.Path.GetFileName(f);
						if (!baseName.StartsWith(path + "_", StringComparison.OrdinalIgnoreCase))
						{
							continue;
						}
						long ms = 0;
						try { ms = System.IO.File.GetLastWriteTimeUtc(f).Ticks; } catch { }
						if (ms >= bestMs) { bestMs = ms; best = f; }
					}
				}
				catch { }
				if (best == null) { return null; }
				path = best;
			}
		}
		else if (path.StartsWith("user://", StringComparison.OrdinalIgnoreCase))
		{
			path = ProjectSettings.GlobalizePath(path);
		}
		if (!System.IO.File.Exists(path))
		{
			return null;
		}
		var img = new Image();
		return img.Load(path) == Error.Ok ? img : null;
	}

	// ───────────────────────────────────────────────────────── scroll（滚轮）
	internal static AbStatus Scroll(AbCtx ctx, AbStep st, ulong now)
	{
		float x = (float)AbJson.Num(st.Args, "x", double.NaN);
		float y = (float)AbJson.Num(st.Args, "y", double.NaN);
		int notches = AbJson.Int(st.Args, "notches", -1);   // 负=向下滚
		if (double.IsNaN(x) || double.IsNaN(y))
		{
			if (!AbJson.TryPoint(st.Args, "at", out x, out y))
			{
				return AbOpsScene.Fail(st, "需要 x / y（窗口像素，滚轮落点）");
			}
		}
		var pos = new Vector2(x, y);
		int done = st.Counter;
		if (done >= Math.Abs(notches))
		{
			st.Data["notches"] = AbJson.V(notches);
			st.Note = "scrolled";
			return AbStatus.Done;
		}
		if (done > 0 && now - st.PhaseMs < 40)
		{
			return AbStatus.Wait;
		}
		try
		{
			// 先把光标悬到目标上，再发滚轮（宿主卡带滚动读的是真实光标位置）
			Input.ParseInputEvent(new InputEventMouseMotion
			{
				Position = pos, GlobalPosition = pos, Relative = Vector2.Zero, Device = 0,
			});
			var up = new InputEventMouseButton
			{
				ButtonIndex = notches < 0 ? MouseButton.WheelDown : MouseButton.WheelUp,
				Pressed = true,
				Position = pos,
				GlobalPosition = pos,
				Factor = 1.0f,
				Device = 0,
			};
			Input.ParseInputEvent(up);
			var rel = (InputEventMouseButton)up.Duplicate();
			rel.Pressed = false;
			Input.ParseInputEvent(rel);
		}
		catch (Exception ex)
		{
			return AbOpsScene.Fail(st, "滚轮注入异常：" + ex.GetBaseException().Message);
		}
		st.Counter = done + 1;
		st.PhaseMs = now;
		return done + 1 >= Math.Abs(notches) ? AbStatus.Done : AbStatus.Wait;
	}

	// ───────────────────────────────────────────────────────── move
	internal static AbStatus Move(AbCtx ctx, AbStep st, ulong now)
	{
		float x = (float)AbJson.Num(st.Args, "x", double.NaN);
		float y = (float)AbJson.Num(st.Args, "y", double.NaN);
		if (double.IsNaN(x) || double.IsNaN(y))
		{
			return AbOpsScene.Fail(st, "需要 x / y（窗口像素）");
		}
		Vector2 before = Vector2.Zero;
		try
		{
			before = ctx.Tree.Root.GetMousePosition();
			Input.WarpMouse(new Vector2(x, y));
		}
		catch (Exception ex)
		{
			return AbOpsScene.Fail(st, "WarpMouse 失败：" + ex.GetBaseException().Message);
		}
		st.Data["from"] = AbJson.Numbers(new double[] { before.X, before.Y });
		st.Data["to"] = AbJson.Numbers(new double[] { x, y });
		if (AbJson.Bool(st.Args, "restore", false))
		{
			try { Input.WarpMouse(before); } catch { }
			st.Note = "moved-and-restored";
		}
		else
		{
			st.Note = "moved";
		}
		return AbStatus.Done;
	}

	// ───────────────────────────────────────────────────────── 工具
	private static InputEventMouseButton MouseEvent(Vector2 pos, string button, bool pressed, int doubleClick)
	{
		MouseButton idx = MouseButton.Left;
		if (button == "right")
		{
			idx = MouseButton.Right;
		}
		else if (button == "middle")
		{
			idx = MouseButton.Middle;
		}
		var ev = new InputEventMouseButton
		{
			ButtonIndex = idx,
			Pressed = pressed,
			Position = pos,
			GlobalPosition = pos,
			DoubleClick = doubleClick != 0,
			// ⚠️ Device 必须是 0：-1 是"触摸模拟出来的鼠标"，宿主卡片按钮会直接早退丢弃
			Device = 0,
			ButtonMask = pressed ? MaskOf(idx) : (MouseButtonMask)0,
		};
		return ev;
	}

	private static MouseButtonMask MaskOf(MouseButton idx)
	{
		return idx switch
		{
			MouseButton.Right => MouseButtonMask.Right,
			MouseButton.Middle => MouseButtonMask.Middle,
			_ => MouseButtonMask.Left,
		};
	}

	private static InputEventKey KeyEvent(Key logical, Key physical, uint unicode, bool pressed,
		bool ctrl = false, bool shift = false, bool alt = false)
	{
		return new InputEventKey
		{
			Keycode = logical,
			PhysicalKeycode = physical,
			Unicode = unicode,
			Pressed = pressed,
			Echo = false,
			Device = 0,
			CtrlPressed = ctrl,
			ShiftPressed = shift,
			AltPressed = alt,
		};
	}

	/// <summary>文本输入用：只给 Unicode（宿主 LineEdit 读它），Keycode 尽量从字符推。</summary>
	private static InputEventKey CharEvent(char ch, bool pressed)
	{
		Key key = Key.None;
		char up = char.ToUpperInvariant(ch);
		if (up >= 'A' && up <= 'Z') { key = Key.A + (up - 'A'); }
		else if (ch >= '0' && ch <= '9') { key = Key.Key0 + (ch - '0'); }
		else if (ch == ' ') { key = Key.Space; }
		return new InputEventKey
		{
			Keycode = key,
			PhysicalKeycode = key,
			Unicode = (uint)ch,
			Pressed = pressed,
			Echo = false,
			Device = 0,
			ShiftPressed = char.IsUpper(ch),
		};
	}

	/// <summary>
	/// 单指触摸事件。Device 固定 0（与鼠标事件一致）；<c>index</c> 就是手指编号，
	/// 多点手势靠它区分（第二根手指 index=1）。
	/// </summary>
	private static InputEventScreenTouch TouchEvent(Vector2 pos, int index, bool pressed)
	{
		return new InputEventScreenTouch
		{
			Index = index,
			Position = pos,
			Pressed = pressed,
			Device = 0,
			Canceled = false,
			DoubleTap = false,
		};
	}

	private static InputEventScreenDrag TouchDragEvent(Vector2 pos, Vector2 rel, int index)
	{
		return new InputEventScreenDrag
		{
			Index = index,
			Position = pos,
			Relative = rel,
			Device = 0,
		};
	}

	/// <summary>在截图上画一个 3px 红框（给外部 AI 做标注）。</summary>
	private static void DrawBox(Image img, int x, int y, int w, int h)
	{
		try
		{
			var red = new Color(1f, 0f, 0f, 1f);
			int x2 = Math.Min(img.GetWidth() - 1, x + Math.Max(1, w));
			int y2 = Math.Min(img.GetHeight() - 1, y + Math.Max(1, h));
			x = Math.Max(0, x); y = Math.Max(0, y);
			for (int t = 0; t < 3; t++)
			{
				for (int i = x; i <= x2; i++)
				{
					SafeSet(img, i, y + t, red);
					SafeSet(img, i, y2 - t, red);
				}
				for (int j = y; j <= y2; j++)
				{
					SafeSet(img, x + t, j, red);
					SafeSet(img, x2 - t, j, red);
				}
			}
		}
		catch { }
	}

	private static void SafeSet(Image img, int x, int y, Color c)
	{
		if (x >= 0 && y >= 0 && x < img.GetWidth() && y < img.GetHeight())
		{
			img.SetPixel(x, y, c);
		}
	}

	private static BaseButton FindButton(AbCtx ctx, string nodeName, string label, string path)
	{
		return FindButtonRec(ctx.Tree?.Root, nodeName, label, path, 0);
	}

	private static BaseButton FindButtonRec(Node node, string nodeName, string label, string path, int guard)
	{
		if (node == null || guard > 40000)
		{
			return null;
		}
		try
		{
			if (node is BaseButton btn && GodotObject.IsInstanceValid(btn) && btn.IsVisibleInTree())
			{
				bool hit = true;
				if (!string.IsNullOrEmpty(path))
				{
					hit &= btn.GetPath().ToString().IndexOf(path, StringComparison.OrdinalIgnoreCase) >= 0;
				}
				if (!string.IsNullOrEmpty(nodeName))
				{
					hit &= btn.Name.ToString().IndexOf(nodeName, StringComparison.OrdinalIgnoreCase) >= 0;
				}
				if (!string.IsNullOrEmpty(label))
				{
					string text = AbCore.ControlLabel(btn);
					hit &= text.IndexOf(label, StringComparison.OrdinalIgnoreCase) >= 0;
				}
				if (hit)
				{
					return btn;
				}
			}
		}
		catch { }
		foreach (Node child in node.GetChildren())
		{
			BaseButton found = FindButtonRec(child, nodeName, label, path, guard + 1);
			if (found != null)
			{
				return found;
			}
		}
		return null;
	}

	private static string SanitizeName(string raw)
	{
		if (string.IsNullOrWhiteSpace(raw))
		{
			return "shot";
		}
		var sb = new System.Text.StringBuilder();
		foreach (char c in raw.Trim())
		{
			sb.Append(char.IsLetterOrDigit(c) || c == '_' || c == '-' || c > 0x2E80 ? c : '_');
		}
		string s = sb.ToString();
		return s.Length > 60 ? s.Substring(0, 60) : s;
	}
}
