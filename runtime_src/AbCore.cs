using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using Godot;

/// <summary>一步命令的执行结果：完成 / 还需下一帧继续 / 失败。</summary>
internal enum AbStatus
{
	Done,
	Wait,
	Fail,
}

/// <summary>一条命令里的一个步骤（op）。多帧步骤靠 <see cref="Phase"/> + <see cref="PhaseMs"/> 记进度。</summary>
internal sealed class AbStep
{
	internal string Op;
	internal JsonObject Args;
	internal int Phase;
	internal ulong PhaseMs;
	internal ulong DeadlineMs;
	internal JsonObject Data = new JsonObject();
	internal string Note;

	/// <summary>跨帧要复用的坐标（点击类 op 用：按下时算一次，抬起时不再重新查找）。</summary>
	internal Vector2 Point;

	/// <summary>跨帧进度计数（打字第几个字符 / 滚轮第几格）。</summary>
	internal int Counter;

	/// <summary>
	/// 跨帧的"上一帧画面探针"（仅 shot 的稳定判定用）。
	/// ⚠️ 不能塞进 <see cref="Args"/>：那是 JSON，存不下 Image；历史坑见交接文档 §7.5-21。
	/// </summary>
	internal Image Probe;

	/// <summary>稳定判定已经比过的帧数（写进回包，便于诊断"到底等了几帧"）。</summary>
	internal int ProbeCount;

	internal void Advance(ulong now)
	{
		Phase++;
		PhaseMs = now;
	}
}

/// <summary>桥的运行时上下文（入口创建，操作函数共享）。</summary>
internal sealed class AbCtx
{
	internal SceneTree Tree;
	internal AbFs Fs;
	internal bool LogOn;
	internal string Version = "0.1.0";

	internal void Log(string msg)
	{
		if (LogOn)
		{
			GD.Print("[AgentBridge] " + msg);
		}
	}

	/// <summary>
	/// 正在执行的那条命令的文件名（没有则为空）。
	/// 由入口每次取命令时写入；<c>drop</c> 与外部 bridge.py 靠它避开"正在跑的那条"。
	/// </summary>
	internal string ActiveFile = "";
	internal string ActiveId = "";

	internal void Warn(string msg) => GD.PushWarning("[AgentBridge] " + msg);
}

/// <summary>场景名 ↔ 场景根节点名、战斗就绪判定、UI 坐标换算、节点查找等共用工具。</summary>
internal static class AbCore
{
	/// <summary>
	/// <c>SceneManager.SCENES</c> 里只有这 8 个键；<see cref="SceneRootName"/> 是它们的场景根节点名。
	/// （ZenGarden / Sandbox / TowerDefense 三个的节点名与场景键不同，必须单独对照。）
	/// </summary>
	internal static readonly Dictionary<string, string> SceneRootName =
		new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
		{
			{ "Loading", "Loading" },
			{ "MainMenu", "MainMenu" },
			{ "Sandbox", "SandboxScreen" },
			{ "ZenGarden", "ZenGardenScreen" },
			{ "TowerDefense", "TowerDefenseControlNew" },
			{ "LevelChoose", "LevelChoose" },
			{ "AwardSettlement", "AwardSettlement" },
			{ "LevelEditorStage", "LevelEditorStage" },
		};

	internal static bool IsKnownScene(string key)
	{
		return !string.IsNullOrEmpty(key) && SceneRootName.ContainsKey(key);
	}

	/// <summary>当前场景键（尽力而为：先按根节点名反查，再退回 SceneManager.currentScene）。</summary>
	internal static string CurrentSceneKey(AbCtx ctx)
	{
		try
		{
			SceneTree tree = ctx?.Tree;
			if (tree == null)
			{
				try { tree = SceneManager.Instance?.GetTree(); } catch { }
			}
			Node cur = tree?.CurrentScene;
			if (cur != null)
			{
				string name = cur.Name.ToString();
				foreach (KeyValuePair<string, string> kv in SceneRootName)
				{
					if (string.Equals(kv.Value, name, StringComparison.Ordinal))
					{
						return kv.Key;
					}
				}
				return name;
			}
		}
		catch { }
		try
		{
			return SceneManager.CurrentScene ?? "";
		}
		catch
		{
			return "";
		}
	}

	/// <summary>
	/// 是否还在换场景：`isLoading` 只覆盖线程加载阶段，真正的「加载中…」遮罩是
	/// `SceneManager.scaneLoading`（SceneLoading 这个 CanvasLayer）。两者都要看，
	/// 否则会在遮罩还在屏幕上时就判定"已到达"，截图里全是"加载中"。
	/// </summary>
	internal static bool SceneLoading()
	{
		try
		{
			SceneManager sm = SceneManager.Instance;
			if (sm != null && GodotObject.IsInstanceValid(sm))
			{
				if (sm.isLoading)
				{
					return true;
				}
				SceneLoading overlay = sm.scaneLoading;
				if (overlay != null && GodotObject.IsInstanceValid(overlay) && overlay.Visible)
				{
					return true;
				}
			}
		}
		catch { }
		// ⚠️ 只查 SceneManager 的字段不够：`scaneLoading` 是 CallDeferred 加进树里的，
		//    而且 Mod 自己的 XWModLoadingView 会挂在同一层 ⇒ 曾经出现过"字段说没在加载、
		//    画面其实还是『加载中…』"的漏判（基线图因此拍到过渡帧，差异 99.7%）。
		//    这里再直接看树里有没有可见的 SceneLoading 节点。
		try
		{
			Node root = SceneManager.Instance != null ? (Node)SceneManager.Instance.GetTree()?.Root : null;
			if (root != null)
			{
				Node overlay = root.GetNodeOrNull("SceneLoading");
				if (overlay is CanvasLayer cl && GodotObject.IsInstanceValid(cl) && cl.Visible)
				{
					return true;
				}
				if (overlay is CanvasItem ci && GodotObject.IsInstanceValid(ci) && ci.IsVisibleInTree())
				{
					return true;
				}
			}
		}
		catch { }
		return false;
	}

	/// <summary>
	/// 是否已经"真正到达"某个场景。
	/// ⚠️ 不能用 <c>SceneManager.currentScene</c> / <c>OnSceneChange</c>：两者在切换**开始时**就置位/触发。
	/// 这里看 <c>SceneTree.CurrentScene</c> 的节点名，战斗额外等 <c>isGameRunning</c>。
	/// </summary>
	internal static bool IsAtScene(AbCtx ctx, string key)
	{
		if (!IsKnownScene(key) || ctx == null || ctx.Tree == null)
		{
			return false;
		}
		if (SceneLoading())
		{
			return false;
		}
		Node cur = ctx.Tree.CurrentScene;
		if (cur == null || !GodotObject.IsInstanceValid(cur))
		{
			return false;
		}
		string name = cur.Name.ToString();
		if (!string.Equals(name, SceneRootName[key], StringComparison.Ordinal))
		{
			return false;
		}
		if (key == "TowerDefense")
		{
			return BattleReady();
		}
		return true;
	}

	/// <summary>
	/// 是否正处在"切场景"过程中（比 <see cref="SceneLoading"/> 更宽）。
	/// ⚠️ 宿主的切换顺序是：`ExitLoadingScene()`（浮层先消失）→ `ChangeSceneToPacked()`，
	///    中间有几帧"旧场景已禁处理、新场景还没上屏"的空窗，此时截图会拍到两帧叠影
	///    （实测与正常画面差异 99.8%）。这期间 <c>SceneLoading()</c> 是 false，所以另外看：
	///    `SceneManager.currentScene`（切换**开始**时就改）与树里当前场景是否对不上。
	/// </summary>
	internal static bool SceneTransitioning()
	{
		if (SceneLoading())
		{
			return true;
		}
		try
		{
			SceneManager sm = SceneManager.Instance;
			if (sm == null || !GodotObject.IsInstanceValid(sm))
			{
				return false;
			}
			string target = sm.currentScene ?? "";
			string nowKey = CurrentSceneKey(null);
			if (target.Length == 0 || nowKey.Length == 0)
			{
				return false;
			}
			if (!string.Equals(target, nowKey, StringComparison.OrdinalIgnoreCase))
			{
				return true;   // 切换已开始但还没真正到位
			}
		}
		catch { }
		return false;
	}

	/// <summary>战斗是否已跑起来（波次循环已进入）。</summary>
	internal static bool BattleReady()
	{
		try
		{
			TowerDefenseControlNew ctrl = TowerDefenseManager.CurrentControl;
			return ctrl != null && GodotObject.IsInstanceValid(ctrl) && ctrl.isGameRunning;
		}
		catch
		{
			return false;
		}
	}

	/// <summary>是否在战斗场景里（不管有没有跑起来）。</summary>
	internal static bool InBattleScene()
	{
		try
		{
			TowerDefenseControlNew ctrl = TowerDefenseManager.CurrentControl;
			return ctrl != null && GodotObject.IsInstanceValid(ctrl);
		}
		catch
		{
			return false;
		}
	}

	/// <summary>按类名做广度优先查找（游戏里的节点名不可靠，类名可靠）。</summary>
	internal static Node FindByClassName(Node root, string className, int maxNodes = 20000)
	{
		if (root == null || string.IsNullOrEmpty(className))
		{
			return null;
		}
		var queue = new Queue<Node>();
		queue.Enqueue(root);
		int visited = 0;
		while (queue.Count > 0 && visited < maxNodes)
		{
			Node node = queue.Dequeue();
			visited++;
			if (node.GetClass() == className || node.GetType().Name == className)
			{
				return node;
			}
			foreach (Node child in node.GetChildren())
			{
				queue.Enqueue(child);
			}
		}
		return null;
	}

	internal static T FindByType<T>(Node root, int maxNodes = 20000) where T : class
	{
		Node node = FindByClassName(root, typeof(T).Name, maxNodes);
		return node as T;
	}

	/// <summary>在启动页找「点击开始」按钮（按文字或节点名 StartButton）。</summary>
	internal static BaseButton FindStartButton(Node root)
	{
		if (root == null) { return null; }
		var queue = new System.Collections.Generic.Queue<Node>();
		queue.Enqueue(root);
		int guard = 0;
		while (queue.Count > 0 && guard++ < 20000)
		{
			Node n = queue.Dequeue();
			try
			{
				if (n is BaseButton btn && GodotObject.IsInstanceValid(btn) && btn.IsVisibleInTree()
					&& !btn.Disabled)
				{
					string label = ControlLabel(btn);
					string nm = btn.Name.ToString();
					if (label.Contains("点击开始") || nm == "StartButton")
					{
						return btn;
					}
				}
			}
			catch { }
			try
			{
				foreach (Node child in n.GetChildren()) { queue.Enqueue(child); }
			}
			catch { break; }
		}
		return null;
	}

	/// <summary>视口坐标 → 窗口像素坐标（截图/点击用的坐标系）。</summary>
	internal static Vector2 ToWindow(AbCtx ctx, Vector2 viewportPos)
	{
		try
		{
			Window root = ctx?.Tree?.Root;
			if (root != null && GodotObject.IsInstanceValid(root))
			{
				return root.GetFinalTransform() * viewportPos;
			}
		}
		catch { }
		return viewportPos;
	}

	/// <summary>
	/// **世界/画布坐标** → 窗口像素。战斗地图的格子坐标来自 `mapControl.GlobalPosition`
	/// （在某个 CanvasLayer 的坐标系里），与「视口坐标」不是同一套：
	/// 直接套 <see cref="ToWindow"/>（= 视口 × finalTransform）会整体偏移（实测格子中心偏 ~27px）。
	/// 这里先经 CanvasItem 的 canvas transform 把世界坐标转成屏幕坐标，再乘 finalTransform。
	/// </summary>
	internal static Vector2 WorldToWindow(AbCtx ctx, Vector2 worldPos, CanvasItem reference)
	{
		try
		{
			Vector2 screen = worldPos;
			if (reference != null && GodotObject.IsInstanceValid(reference))
			{
				screen = reference.GetGlobalTransformWithCanvas() * worldPos;
			}
			Window root = ctx?.Tree?.Root;
			if (root != null && GodotObject.IsInstanceValid(root))
			{
				return root.GetFinalTransform() * screen;
			}
			return screen;
		}
		catch
		{
			return ToWindow(ctx, worldPos);
		}
	}

	/// <summary>战斗地图的 mapControl（世界坐标的参考系）。拿不到就返回 null（调用方回退到 ToWindow）。</summary>
	internal static CanvasItem MapControl()
	{
		try
		{
			TowerDefenseBattleFeatureMap feat = TowerDefenseManager.GetMapFeature();
			if (feat != null && GodotObject.IsInstanceValid(feat))
			{
				CanvasItem mc = feat.mapControl as CanvasItem;
				if (mc != null && GodotObject.IsInstanceValid(mc))
				{
					return mc;
				}
			}
		}
		catch { }
		return null;
	}

	internal static Vector2 WindowSize(AbCtx ctx)
	{
		try
		{
			Window root = ctx?.Tree?.Root;
			if (root != null && GodotObject.IsInstanceValid(root))
			{
				return root.Size;
			}
		}
		catch { }
		return Vector2.Zero;
	}

	/// <summary>控件在窗口像素坐标系里的矩形。</summary>
	internal static Rect2 WindowRect(Control control)
	{
		if (control == null || !GodotObject.IsInstanceValid(control))
		{
			return new Rect2();
		}
		try
		{
			return control.GetScreenTransform() * new Rect2(Vector2.Zero, control.Size);
		}
		catch
		{
			try
			{
				Rect2 g = control.GetGlobalRect();
				return g;
			}
			catch
			{
				return new Rect2();
			}
		}
	}

	internal static string ControlLabel(Node node)
	{
		try
		{
			if (node is Button b && !string.IsNullOrEmpty(b.Text))
			{
				return b.Text;
			}
			if (node is Label l && !string.IsNullOrEmpty(l.Text))
			{
				return l.Text;
			}
			if (node is RichTextLabel r && !string.IsNullOrEmpty(r.Text))
			{
				string t = r.Text.Replace("\n", " ");
				return t.Length > 40 ? t.Substring(0, 40) : t;
			}
		}
		catch { }
		return "";
	}

	internal static Variant ConfigValue(string key)
	{
		try
		{
			return GameSaveManager.Instance.GetConfigValue(key);
		}
		catch
		{
			return default(Variant);
		}
	}

	/// <summary>当前状态快照（status 命令与每条结果都带一份）。</summary>
	internal static JsonObject Snapshot(AbCtx ctx)
	{
		var o = new JsonObject();
		try
		{
			o["scene"] = AbJson.V(CurrentSceneKey(ctx));
			o["sceneLoading"] = AbJson.V(SceneLoading());
			try { o["sceneManagerCurrent"] = AbJson.V(SceneManager.CurrentScene ?? ""); } catch { }
			o["battleScene"] = AbJson.V(InBattleScene());
			o["battleReady"] = AbJson.V(BattleReady());
			try { o["paused"] = AbJson.V(ctx.Tree != null && ctx.Tree.Paused); } catch { }
			Vector2 win = WindowSize(ctx);
			o["windowSize"] = AbJson.Numbers(new[] { (double)win.X, (double)win.Y });
			try
			{
				o["viewportSize"] = AbJson.Numbers(new[]
				{
					(double)(ctx.Tree.Root.GetVisibleRect().Size.X),
					(double)(ctx.Tree.Root.GetVisibleRect().Size.Y),
				});
				Transform2D t = ctx.Tree.Root.GetFinalTransform();
				o["finalTransform"] = AbJson.Numbers(new[]
				{
					(double)t.Scale.X, (double)t.Scale.Y, (double)t.Origin.X, (double)t.Origin.Y,
				});
			}
			catch { }
			try
			{
				o["backgrounder"] = AbJson.V(ConfigValue("Backgrounder").AsBool());
			}
			catch { }
			try
			{
				Vector2I g = TowerDefenseManager.Instance.gridNum;
				o["gridNum"] = AbJson.Numbers(new[] { (double)g.X, (double)g.Y });
			}
			catch { }
			o["dir"] = AbJson.V(ctx?.Fs?.Root ?? "");
			o["version"] = AbJson.V(ctx?.Version ?? "");
			o["time"] = AbJson.V(AbFs.Now());
			o["activeFile"] = AbJson.V(ctx?.ActiveFile ?? "");
			o["activeId"] = AbJson.V(ctx?.ActiveId ?? "");
		}
		catch (Exception ex)
		{
			o["error"] = AbJson.V(ex.GetBaseException().Message);
		}
		return o;
	}
}
