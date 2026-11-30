using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Nodes;
using Godot;
using PVZHE.ModEditor.ModSystem;

/// <summary>
/// 「AI 调试桥」Mod 入口。
///
/// 目标：外部 AI/脚本往桥目录的 <c>inbox\*.json</c> 写一条命令，游戏内逐帧执行并把结果写回
/// <c>outbox</c>，全程不需要抢窗口焦点（截图与输入都由游戏自己完成）。
///
/// ── 铁律（本项目多次踩过，见 FpsDisplay / LevelQuickJump / TimeStop 注释）────────
/// · 手写 csproj ⇒ **没有 Godot 源码生成器** ⇒ 自定义 Node 的 _Process/_Ready 不会被调用，
///   逐帧逻辑只能挂 `SceneTree.Connect("process_frame", Callable)`。
///   （`process_frame` 在 `Tree.Paused` 时仍会发，所以时停/暂停期间桥照样能跑命令。）
/// · 三个入口回调一律 try/catch 吞异常：抛出 = 整包回滚。
/// · 本类不是 Node ⇒ 没有 GetProcessDeltaTime，计时用 Time.GetTicksMsec()。
/// · 每条命令按"一帧一步"推进：需要等待的步骤（切场景、点击按下/抬起、wait）跨帧继续。
/// </summary>
public sealed class AgentBridgeEntry : IXWModRuntimeEntry
{
	private const string P = "[AgentBridge] ";

	// 配置键（与 mod.json 一致）
	private const string KEnabled = "enabled";
	private const string KDir = "bridgeDir";
	private const string KPoll = "pollMs";
	private const string KKeepDone = "keepDone";
	private const string KLog = "enableLog";
	private const string KReadOnly = "readOnly";
	private const string KAllowOps = "allowOps";
	private const string KKeepFiles = "keepFiles";
	private const string KKeepRuns = "keepRuns";
	private const string KKeepShotMB = "keepShotMB";

	/// <summary>只读模式下允许的 op（只查询、不改游戏状态）。</summary>
	private static readonly string[] ReadOnlyOps =
	{
		"status", "dump", "keys", "node", "shot", "screenshot", "wait", "pixel", "pick",
		"compare", "diff", "levellist", "audio", "readlog", "modsetting",
	};

	private XWModRuntimeContext _context;
	private XWModSettings _settings;
	private bool _settingsSubscribed;

	private SceneTree _tree;
	private Callable _tick;
	private bool _started;

	private AbCtx _ctx;
	private bool _enabled = true;
	private int _pollMs = 200;
	private bool _keepDone = true;
	private bool _logOn;
	private bool _readOnly;
	private int _keepFiles = 48;
	private readonly System.Collections.Generic.HashSet<string> _allowOps =
		new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);

	private ulong _lastScanMs;
	private ActiveCommand _active;
	private bool _booted;
	private ulong _lastBootTryMs;
	private readonly bool _autoStartOnBoot = true;
	/// <summary>当前脚本是否允许自动点「点击开始」（脚本里写 "autoStart": false 关掉）。</summary>
	private bool _scriptAutoStart = true;
	private int _trimCounter;
	/// <summary>基线图单独上限（默认 30 张；基线是"黄金图"，删太狠会频繁重建）。</summary>
	private int _keepBaselines = 30;
	/// <summary>shots 目录总字节预算（MB），默认 40。</summary>
	private int _keepShotMB = 40;
	private int _doneCommands;
	private int _failCommands;

	/// <summary>一条正在执行的命令。</summary>
	private sealed class ActiveCommand
	{
		internal string Path;
		internal string FileName;
		internal string Id;
		internal JsonArray Ops;
		internal int Index;
		internal ulong StartedMs;
		internal AbStep Step;
		internal readonly List<JsonObject> Results = new List<JsonObject>();
		internal JsonObject Source;
		internal bool FromScript;
	}

	// ============================================================ 生命周期

	public void Initialize(XWModRuntimeContext context)
	{
		try
		{
			_context = context;
			try
			{
				_settings = context.Settings;
			}
			catch (Exception ex)
			{
				Warn("原生 Mod 配置不可用，用内置默认值：" + ex.GetBaseException().Message);
			}
			_ctx = new AbCtx { Version = "0.1.5" };
			ApplySettings();
			Log("初始化完成：enabled=" + _enabled + " poll=" + _pollMs + "ms dir=" + AbFs.ResolveRoot(ReadDirSetting()));
		}
		catch (Exception ex)
		{
			try { GD.PrintErr(P + "Initialize 异常（已吞）：" + ex.GetBaseException().Message); } catch { }
		}
	}

	public void OnAllModsLoaded()
	{
		try
		{
			if (_started)
			{
				return;
			}
			_tree = Engine.GetMainLoop() as SceneTree;
			if (_tree == null)
			{
				Warn("拿不到 SceneTree，调试桥不生效。");
				return;
			}
			_ctx.Tree = _tree;
			_ctx.Fs = new AbFs(ReadDirSetting());
			_ctx.LogOn = _logOn;
			if (!_ctx.Fs.EnsureLayout(out string error))
			{
				Warn("桥目录不可写：" + error + "（" + _ctx.Fs.Root + "）");
				return;
			}
			WriteAgentDoc();
			ReleaseBundled();
			_tick = Callable.From(new Action(OnFrame));
			_tree.Connect("process_frame", _tick);
			SubscribeSettings();
			_started = true;
			Log("已挂载 process_frame，命令目录：" + _ctx.Fs.Root);
		}
		catch (Exception ex)
		{
			try { GD.PrintErr(P + "OnAllModsLoaded 异常（已吞）：" + ex.GetBaseException().Message); } catch { }
		}
	}

	public void Shutdown()
	{
		try
		{
			UnsubscribeSettings();
			if (_started && _tree != null && GodotObject.IsInstanceValid(_tree) && _tick.Method != null)
			{
				if (_tree.IsConnected("process_frame", _tick))
				{
					_tree.Disconnect("process_frame", _tick);
				}
			}
			_active = null;
		}
		catch (Exception ex)
		{
			try { GD.PrintErr(P + "Shutdown 异常（已吞）：" + ex.GetBaseException().Message); } catch { }
		}
		finally
		{
			_started = false;
		}
	}

	// ============================================================ 每帧

	private void OnFrame()
	{
		try
		{
			if (!_started || !_enabled || _ctx == null || _ctx.Fs == null)
			{
				return;
			}
			ulong now = Time.GetTicksMsec();
			TickBoot(now);
			PollCancelSentinel();
			if (_active == null)
			{
				if (now - _lastScanMs < (ulong)Math.Max(100, _pollMs))
				{
					return;
				}
				_lastScanMs = now;
				TryStartNext(now);
				if (_active == null)
				{
					return;
				}
			}
			TickActive(now);
		}
		catch (Exception ex)
		{
			// 每帧异常绝不外抛：抛一次就可能整包回滚
			try { GD.PrintErr(P + "OnFrame 异常（已吞）：" + ex.GetBaseException().Message); } catch { }
		}
	}

	private void TryStartNext(ulong now)
	{
		List<string> files = _ctx.Fs.PendingCommands();
		bool fromScript = false;
		if (files.Count == 0)
		{
			// 预设脚本要等游戏真正到主菜单（启动页按钮可能还没渲染）
			if (!_booted)
			{
				return;
			}
			string script = NextScript();
			if (script == null)
			{
				return;
			}
			files.Add(script);
			fromScript = true;
		}
		string path = files[0];
		JsonObject doc = _ctx.Fs.TryReadObject(path, out string error);
		if (doc == null)
		{
			if (error != null && error.StartsWith("读取被占用", StringComparison.Ordinal))
			{
				return;   // 写入方还没写完：本轮跳过，不写结果也不归档
			}
			Log("跳过（" + error + "）：" + Path.GetFileName(path));
			// 真解析不了的文件不要卡住队列：写一条失败结果后归档
			var bad = new JsonObject
			{
				["file"] = AbJson.V(Path.GetFileName(path)),
				["ok"] = AbJson.V(false),
				["error"] = AbJson.V(error ?? "无法读取"),
				["time"] = AbJson.V(AbFs.Now()),
			};
			try
			{
				_ctx.Fs.WriteJson(_ctx.Fs.Outbox, Path.GetFileNameWithoutExtension(path) + ".result.json", bad);
			}
			catch { }
			_ctx.Fs.Retire(path, _keepDone);
			return;
		}

		JsonArray ops = ExtractOps(doc);
		if (ops == null || ops.Count == 0)
		{
			var bad = new JsonObject
			{
				["file"] = AbJson.V(Path.GetFileName(path)),
				["ok"] = AbJson.V(false),
				["error"] = AbJson.V("没有 op：需要 {\"op\":\"...\"} 或 {\"ops\":[...]}"),
				["time"] = AbJson.V(AbFs.Now()),
			};
			try
			{
				_ctx.Fs.WriteJson(_ctx.Fs.Outbox, Path.GetFileNameWithoutExtension(path) + ".result.json", bad);
			}
			catch { }
			_ctx.Fs.Retire(path, _keepDone);
			return;
		}

		if (fromScript)
		{
			_scriptAutoStart = AbJson.Bool(doc, "autoStart", true);
		}

		string id = AbJson.Str(doc, "id") ?? Path.GetFileNameWithoutExtension(path);
		_active = new ActiveCommand
		{
			FromScript = fromScript,
			Path = path,
			FileName = Path.GetFileName(path),
			Id = id,
			Ops = ops,
			Index = 0,
			StartedMs = now,
			Source = doc,
		};
		// 让 status / drop 能知道"正在跑的是哪条"，避免撤回时误删
		_ctx.ActiveFile = _active.FileName;
		_ctx.ActiveId = _active.Id;
		WriteActiveMarker(_active.FileName, _active.Id);
		StartStep(now);
		Log("开始执行 " + id + "（" + ops.Count + " 步）");
	}

	/// <summary>
	/// 把 <c>{"op":"plant","items":[{...},{...}]}</c>（或 <c>shovel</c>）就地展开成多个单步。
	/// <para>
	/// 为什么走"展开"而不是在 op 里 for 循环：桥是**一帧一步**的，
	/// 一次种 6 株若在单帧里循环，宿主这边地图/卡槽状态还没刷新、铲子判定也拿不到最新格子；
	/// 展开后每一步都独立占一帧、独立超时、独立失败信息，行为与手写 6 条命令完全一致。
	/// 顶层参数（free / useSun / percentage / optional 等）作为**默认值**向下继承，元素里可覆盖。
	/// </para>
	/// <returns>true 表示确实展开了（当前 index 处已是新的单步）。</returns>
	/// </summary>
	private bool ExpandBatch(JsonObject node, ulong now)
	{
		try
		{
			string op = (AbJson.Str(node, "op") ?? "").Trim().ToLowerInvariant();
			if (op != "plant" && op != "shovel")
			{
				return false;
			}
			if (!(node["items"] is JsonArray items) || items.Count == 0)
			{
				return false;
			}
			// 成功进入展开流程 ⇒ 清掉上一次的失败原因，否则后面某次不相干的 plant 失败
			// 会被拼上一条早已过期的"批量展开失败"提示（v0.1.4 复核发现）。
			_lastBatchError = "";
			// 深拷贝一份再摘掉 items：JsonNode 一旦被移出父对象，递归遍历会受影响，
			// 所以先克隆出独立副本，后续全用副本。
			var itemsCopy = (JsonArray)items.DeepClone();
			node.Remove("items");
			// 顶层可继承的默认参数（不含 items 自己）
			var defaults = new JsonObject();
			foreach (KeyValuePair<string, JsonNode> kv in node)
			{
				if (kv.Key == "items" || kv.Key == "op")
				{
					continue;
				}
				defaults[kv.Key] = kv.Value?.DeepClone();
			}
			// ⚠️ v0.1.4 实测踩到（关键坑）：JsonNode 是**有父对象**的 DOM 节点，
			//    一个节点同时挂到两个 JsonObject 上会抛 "The node already has a parent."。
			//    这里所有取值都必须 .DeepClone()，绝不能把原数组里的节点直接塞进新对象。
			// ⚠️ 关键：这里必须用 List<JsonNode> 而不是 JsonArray。
			//    JsonArray.Add() 会把节点的父对象设成该数组，之后再 Insert 进 _active.Ops 就会抛
			//    "The node already has a parent."（v0.1.4 实测连续踩了两轮）。
			//    放在普通 List 里的 JsonNode 没有父对象，插入时才被接管。
			var expanded = new List<JsonNode>();
			int idx = 0;
			foreach (JsonNode one in itemsCopy)
			{
				idx++;
				JsonNode safe = one?.DeepClone();
				// 每个元素可以是对象 {"slot":1,"row":3,"col":3}，也可以是数组 [slot,row,col]
				var stepArgs = new JsonObject();
				string badError = null;
				if (safe is JsonObject ob)
				{
					foreach (KeyValuePair<string, JsonNode> kv in ob)
					{
						stepArgs[kv.Key] = kv.Value?.DeepClone();
					}
				}
				else if (safe is JsonArray arr && arr.Count >= (op == "plant" ? 3 : 2))
				{
					if (op == "plant")
					{
						stepArgs["slot"] = arr[0]?.DeepClone();
						stepArgs["row"] = arr[1]?.DeepClone();
						stepArgs["col"] = arr[2]?.DeepClone();
					}
					else
					{
						// shovel 的数组写法是 [row, col]（第三项可选 = percentage），只有两项
						stepArgs["row"] = arr[0]?.DeepClone();
						stepArgs["col"] = arr[1]?.DeepClone();
						if (arr.Count >= 3) { stepArgs["percentage"] = arr[2]?.DeepClone(); }
					}
				}
				else
				{
					badError = op == "plant"
						? "items[" + idx + "] 既不是对象也不是 [slot,row,col] 数组"
						: "items[" + idx + "] 既不是对象也不是 [row,col]（或 [row,col,percentage]）数组";
				}
				// 先放默认值，再用元素自己的覆盖（写错的元素也走同一套，
				// 这样它仍然继承批次级 optional —— 显式 optional:true 就必须真的能容忍失败）。
				var merged = new JsonObject();
				foreach (KeyValuePair<string, JsonNode> kv in defaults)
				{
					merged[kv.Key] = kv.Value?.DeepClone();
				}
				foreach (KeyValuePair<string, JsonNode> kv in stepArgs)
				{
					merged[kv.Key] = kv.Value?.DeepClone();
				}
				merged["op"] = AbJson.V(op);
				merged["_batchIndex"] = AbJson.V(idx);
				if (badError != null)
				{
					merged["_batchError"] = AbJson.V(badError);
				}
				if (!merged.ContainsKey("optional"))
				{
					// batchOptional 的语义是"这一格种不下就算了"。
					// ⚠️ 但它**不覆盖写错的元素**：那种情况是命令本身有问题，应当失败
					//    （否则全元素写错时整条命令会假通过 —— v0.1.4 复核发现）。
					//    显式写 optional:true 才是"我知道可能失败、允许跳过"。
					bool batchOpt = AbJson.Bool(node, "batchOptional", false);
					if (batchOpt && badError == null)
					{
						merged["optional"] = AbJson.V(true);
					}
				}
				expanded.Add(merged);
			}
			// 就地替换当前这一步
			_active.Ops.RemoveAt(_active.Index);
			int at = _active.Index;
			int n = 0;
			foreach (JsonNode step in expanded)
			{
				_active.Ops.Insert(at + n, step);
				n++;
			}
			Log("批量 " + op + "：展开 " + n + " 步");
			// 展开后会重新进入 StartStep；若此时已经跑到末尾就交给 Finish
			return _active.Index < _active.Ops.Count;
		}
		catch (Exception ex)
		{
			// ⚠️ 以前这里静默 return false，导致"批量没生效"变成一个查不出原因的黑洞
			//    （v0.1.4 实测踩到：plant items 报"需要 slot/row/col"却看不出为什么没展开）。
			//    现在把原因留在静态字段里，由 plant/shovel 的失败信息带回给外部。
			_lastBatchError = ex.GetBaseException().Message;
			try { Warn("批量展开失败：" + _lastBatchError); } catch { }
			return false;
		}
	}

	/// <summary>最近一次批量展开失败的原因（供 plant/shovel 的报错引用）。</summary>
	private static string _lastBatchError = "";
	/// <summary>最近一次批量展开失败的原因；没有失败时为空串。</summary>
	internal static string LastBatchError
	{
		get { return _lastBatchError; }
		set { _lastBatchError = value ?? ""; }
	}

	private static JsonArray ExtractOps(JsonObject doc)
	{
		if (doc == null)
		{
			return null;
		}
		if (doc["ops"] is JsonArray arr)
		{
			return arr;
		}
		if (doc["cmds"] is JsonArray arr2)
		{
			return arr2;
		}
		if (doc.ContainsKey("op"))
		{
			return new JsonArray { doc.DeepClone() };
		}
		return null;
	}

	private void StartStep(ulong now)
	{
		JsonObject node = _active.Ops[_active.Index] as JsonObject;
		// v0.1.4：plant / shovel 的批量写法（items:[...]）在这里就地展开成多步。
		// 放在这里而不是各自的 op 里，是为了复用"一帧一步"的执行器：
		// 每个元素都是一次完整的 plant/shovel（自带校验与失败信息），
		// 而不是在一个 op 里循环 —— 那样会卡住帧、也没法给每一步单独超时。
		if (node != null && ExpandBatch(node, now))
		{
			node = _active.Ops[_active.Index] as JsonObject;
		}
		if (node == null)
		{
			// 非对象元素：直接当失败步骤记下来
			_active.Results.Add(new JsonObject { ["op"] = AbJson.V("?"), ["ok"] = AbJson.V(false), ["note"] = AbJson.V("步骤不是 JSON 对象") });
			_active.Index++;
			if (_active.Index >= _active.Ops.Count)
			{
				Finish(true, now);
			}
			else
			{
				StartStep(now);
			}
			return;
		}
		string op = (AbJson.Str(node, "op") ?? "").Trim().ToLowerInvariant();
		int timeout = AbJson.Int(node, "timeoutMs", AbJson.Int(_active.Source, "timeoutMs", 12000));
		// waitSlot 通常要等冷却，给足时间（可用 timeoutMs 覆盖）
		if (op == "waitslot" || op == "waitSlot")
		{
			timeout = AbJson.Int(node, "timeoutMs", 60000);
		}
		if (op == "wait")
		{
			// wait 自己的条件优先：给的 ms 比默认超时还长时，别让步骤先超时
			double waitMs = AbJson.Num(AbJson.Args(node), "ms", 0);
			if (waitMs > 0)
			{
				timeout = Math.Max(timeout, (int)Math.Ceiling(waitMs) + 2000);
			}
		}
		_active.Step = new AbStep
		{
			Op = op,
			Args = AbJson.Args(node),
			Phase = 0,
			PhaseMs = now,
			DeadlineMs = now + (ulong)Math.Max(200, timeout),
		};
		// 批量展开出来的步骤带上序号，失败时一眼看出是第几个元素挂的
		if (node.ContainsKey("_batchIndex"))
		{
			_active.Step.Data["batchIndex"] = node["_batchIndex"]?.DeepClone();
		}
	}

	/// <summary>
	/// 启动引导：停在启动页时周期性点「点击开始」，到达主菜单后把 _booted 置真。
	/// 预设脚本要等这个标志，否则会在按钮还没渲染出来时就去点、然后 wait 主菜单超时。
	/// </summary>
	private void TickBoot(ulong now)
	{
		try
		{
			if (_booted)
			{
				return;
			}
			if (now - _lastBootTryMs < 1500)
			{
				return;
			}
			_lastBootTryMs = now;
			string scene = AbCore.CurrentSceneKey(_ctx);
			if (scene == "MainMenu" || AbCore.BattleReady()) { _booted = true; return; }
			if (scene != "Loading") { _booted = true; return; }
			if (!_autoStartOnBoot || !PeekAutoStart()) { return; }
			BaseButton startBtn = AbCore.FindStartButton(_ctx.Tree?.Root);
			if (startBtn != null)
			{
				try { startBtn.EmitSignal(BaseButton.SignalName.Pressed); } catch { }
				Log("启动页：已点「点击开始」");
			}
		}
		catch { }
	}

	/// <summary>
	/// 预读"下一个待跑脚本"的 autoStart：false 时引导阶段就不点「点击开始」。
	/// ⚠️ 必须在引导阶段读：脚本要等引导完成才被取到，只在"取脚本时"读永远赶不上（踩过）。
	/// </summary>
	private bool PeekAutoStart()
	{
		try
		{
			string next = NextScript();
			if (next == null)
			{
				return true;
			}
			JsonObject doc = _ctx.Fs.TryReadObject(next, out string _err);
			return doc == null || AbJson.Bool(doc, "autoStart", true);
		}
		catch
		{
			return true;
		}
	}

	/// <summary>取 scripts\ 里下一个待执行脚本（按文件名升序）。</summary>
	private string NextScript()
	{
		try
		{
			string dir = Path.Combine(_ctx.Fs.Root, "scripts");
			if (!Directory.Exists(dir))
			{
				return null;
			}
			string[] files = Directory.GetFiles(dir, "*.json", SearchOption.TopDirectoryOnly);
			Array.Sort(files, StringComparer.OrdinalIgnoreCase);
			return files.Length > 0 ? files[0] : null;
		}
		catch
		{
			return null;
		}
	}

	/// <summary>外部写一个 <c>_cancel</c> 空文件即可中断当前命令（长 wait 也管用）。</summary>
	private void PollCancelSentinel()
	{
		if (_active == null)
		{
			return;
		}
		try
		{
			string sentinel = Path.Combine(_ctx.Fs.Root, "_cancel");
			if (File.Exists(sentinel))
			{
				File.Delete(sentinel);
				_cancelRequested = true;
			}
		}
		catch { }
	}

	private bool _cancelRequested;

	private void TickActive(ulong now)
	{
		if (_cancelRequested)
		{
			_cancelRequested = false;
			if (_active?.Step != null)
			{
				_active.Step.Note = "已按外部 _cancel 要求中断";
				RecordStep(_active.Step, AbStatus.Fail, now, _active.Step.Note);
			}
			Finish(false, now);
			return;
		}
		AbStep st = _active.Step;
		if (st == null)
		{
			Finish(true, now);
			return;
		}
		if (now > st.DeadlineMs && st.Op != "wait")
		{
			RecordStep(st, AbStatus.Fail, now, "步骤超时");
			Finish(false, now);
			return;
		}

		AbStatus status;
		try
		{
			status = Dispatch(st, now);
		}
		catch (Exception ex)
		{
			st.Note = "异常：" + ex.GetBaseException().Message;
			status = AbStatus.Fail;
		}

		if (status == AbStatus.Wait)
		{
			return;
		}

		if (status == AbStatus.Fail && AbJson.Bool(st.Args, "optional", false))
		{
			// optional:true ⇒ 这步失败不算错（例如"可能存在的按钮"）
			RecordStep(st, AbStatus.Done, now, "optional-skipped: " + (st.Note ?? ""));
			_active.Index++;
			if (_active.Index >= _active.Ops.Count)
			{
				Finish(true, now);
			}
			else
			{
				StartStep(now);
			}
			return;
		}
		RecordStep(st, status, now, st.Note);
		if (status == AbStatus.Fail)
		{
			Finish(false, now);
			return;
		}

		_active.Index++;
		if (_active.Index >= _active.Ops.Count)
		{
			Finish(true, now);
		}
		else
		{
			StartStep(now);
		}
	}

	/// <summary>只读 / 白名单闸门：不合规的 op 直接失败，不进入执行。</summary>
	private bool OpAllowed(string op)
	{
		if (_readOnly)
		{
			foreach (string allowed in ReadOnlyOps)
			{
				if (string.Equals(allowed, op, StringComparison.OrdinalIgnoreCase)) { return true; }
			}
			return false;
		}
		if (_allowOps.Count > 0)
		{
			return _allowOps.Contains(op);
		}
		return true;
	}

	private AbStatus Dispatch(AbStep st, ulong now)
	{
		if (!OpAllowed(st.Op))
		{
			st.Note = _readOnly
				? "只读模式：op '" + st.Op + "' 被拒绝（开关在 Mod 配置「只读模式」）"
				: "op '" + st.Op + "' 不在白名单里（Mod 配置「op 白名单」）";
			return AbStatus.Fail;
		}
		switch (st.Op)
		{
			case "status":
				return AbOpsScene.Status(_ctx, st, now);
			case "scene":
				return AbOpsScene.Scene(_ctx, st, now);
			case "dialog":
				return AbOpsScene.Dialog(_ctx, st, now);
			case "wait":
				return AbOpsScene.Wait(_ctx, st, now);
			case "dump":
				return AbOpsScene.Dump(_ctx, st, now);
			case "console":
			case "cmd":
				return AbOpsScene.Console(_ctx, st, now);
			case "consoleOpen":
			case "consoleopen":
				return AbOpsScene.ConsoleToggle(_ctx, st, now);
			case "backgrounder":
				return AbOpsScene.Backgrounder(_ctx, st, now);
			case "shot":
			case "screenshot":
				return AbOpsInput.Shot(_ctx, st, now);
			case "click":
				return AbOpsInput.Click(_ctx, st, now);
			case "key":
			case "press":
				return AbOpsInput.KeyPress(_ctx, st, now);
			case "clickButton":
			case "clickbutton":
				return AbOpsInput.ClickButton(_ctx, st, now);
			case "move":
				return AbOpsInput.Move(_ctx, st, now);
			case "scroll":
			case "wheel":
				return AbOpsInput.Scroll(_ctx, st, now);
			case "plant":
				return AbOpsBattle.Plant(_ctx, st, now);
			case "shovel":
				return AbOpsBattle.Shovel(_ctx, st, now);
			case "glove":
				return AbOpsBattle.Glove(_ctx, st, now);
			case "level":
			case "battle":
				return AbOpsBattle.Level(_ctx, st, now);
			case "pause":
			case "timescale":
				return AbOpsControl.Pause(_ctx, st, now);
			case "slot":
			case "select":
				return AbOpsControl.Slot(_ctx, st, now);
			case "drag":
				return AbOpsControl.Drag(_ctx, st, now);
			case "adventure":
			case "official":
				return AbOpsControl.Adventure(_ctx, st, now);
			case "keys":
				return AbOpsProbe.Keys(_ctx, st, now);
			case "node":
				return AbOpsProbe.Node(_ctx, st, now);
			case "waitSlot":
			case "waitslot":
				return AbOpsProbe.WaitSlot(_ctx, st, now);
			case "levellist":
			case "levels":
				return AbOpsProbe.LevelList(_ctx, st, now);
			case "audio":
				return AbOpsProbe.Audio(_ctx, st, now);
			case "readlog":
				return AbOpsProbe.ReadLog(_ctx, st, now);
			case "modsetting":
				return AbOpsProbe.ModSetting(_ctx, st, now);
			case "longpress":
				return AbOpsInput.LongPress(_ctx, st, now);
			case "pixel":
			case "pick":
				return AbOpsInput.Pixel(_ctx, st, now);
			case "compare":
			case "diff":
				return AbOpsInput.Compare(_ctx, st, now);
			case "clean":
				return Clean(_ctx, st);
			case "assert":
			case "expect":
				return AbOpsAssert.Assert(_ctx, st, now);
			case "call":
			case "include":
				return Call(st);
			case "choose":
			case "pickcards":
				return AbOpsControl.Choose(_ctx, st, now);
			case "gloveFeature":
			case "glovefeature":
				return EnableGlove(_ctx, st);
			case "drop":
				return Drop(_ctx, st);
			case "touch":
			case "tap":
				return AbOpsInput.Touch(_ctx, st, now);
			case "pinch":
			case "gesture":
				return AbOpsInput.Pinch(_ctx, st, now);
			case "input":
			case "settext":
				return AbOpsInput.InputText(_ctx, st, now);
			default:
				st.Note = "未知 op '" + st.Op + "'（可用见 README / agent.md 的 op 表）";
				return AbStatus.Fail;
		}
	}

	/// <summary>
	/// 手动给「原版关」挂上手套 Feature。
	/// ⚠️ 只有没装手套 Mod 时才需要：装了「手套」Mod 时它会自己 AddFeature + 补跑 GameInit/GameStart，
	///    本 op 会先检查，已存在就直接返回 present。
	/// </summary>
	private AbStatus EnableGlove(AbCtx ctx, AbStep st)
	{
		try
		{
			TowerDefenseControlNew ctrl = TowerDefenseManager.CurrentControl;
			if (ctrl == null || !GodotObject.IsInstanceValid(ctrl))
			{
				return AbOpsScene.Fail(st, "不在战斗场景里");
			}
			if (ctrl.GetFeature("Glove") != null)
			{
				st.Note = "present";
				return AbStatus.Done;
			}
			bool ok = ctrl.AddFeature(new StringName("Glove"), new Godot.Collections.Dictionary());
			st.Data["added"] = AbJson.V(ok);
			if (!ok)
			{
				return AbOpsScene.Fail(st, "AddFeature(\"Glove\") 返回 false（详情见 godot.log 的 [AddFeature] 行）");
			}
			// 中途加入必须补跑这两步（宿主只在关卡初始化时跑）
			TowerDefenseBattleFeatureGlove feat = null;
			try { feat = TowerDefenseManager.Instance?.GetGloveFeature(); } catch { }
			if (feat != null && GodotObject.IsInstanceValid(feat))
			{
				try { _ = feat.GameInit(); } catch { }
				try { _ = feat.GameStart(); } catch { }
			}
			st.Note = "added";
			return AbStatus.Done;
		}
		catch (Exception ex)
		{
			return AbOpsScene.Fail(st, "启用手套异常：" + ex.GetBaseException().Message);
		}
	}

	/// <summary>
	/// 追加一行运行记录到 <c>runs.jsonl</c>，并整体重写 <c>report.json</c>（脚本级汇总）。
	/// 外部 AI 读一个文件就能看到"每个脚本最近一次跑成什么样、总共跑了几次、失败在哪一步"。
	/// </summary>
	private void AppendRunRecord(ActiveCommand cmd, JsonObject result, bool ok)
	{
		try
		{
			var rec = new JsonObject
			{
				["id"] = AbJson.V(cmd.Id),
				["file"] = AbJson.V(cmd.FileName),
				["script"] = AbJson.V(cmd.FromScript),
				["ok"] = AbJson.V(ok),
				["time"] = AbJson.V(AbFs.Now()),
				["elapsedMs"] = result["elapsedMs"]?.DeepClone(),
				["steps"] = AbJson.V(cmd.Results.Count),
				["failedStep"] = AbJson.V(FirstFailedOp(cmd)),
				["error"] = AbJson.V(AbJson.Str(result, "error", "")),
				["expectFail"] = AbJson.V(AbJson.Bool(cmd.Source, "expectFail", false)),
			};
			string shot = AbJson.Str(result, "failureShot", null);
			if (!string.IsNullOrEmpty(shot)) { rec["failureShot"] = AbJson.V(shot); }

			string jsonl = Path.Combine(_ctx.Fs.Root, "runs.jsonl");
			try
			{
				using var fs = new System.IO.FileStream(jsonl, System.IO.FileMode.Append,
					System.IO.FileAccess.Write, System.IO.FileShare.ReadWrite | System.IO.FileShare.Delete);
				using var w = new System.IO.StreamWriter(fs, new System.Text.UTF8Encoding(false));
				w.WriteLine(rec.ToJsonString());
			}
			catch { }

			// runs.jsonl 只增不减会拖慢 WriteReport（每次全量重解析）。
			// 用文件长度快速判断（便宜），超过 2MB 就截半；阈值可用 keepRuns 覆盖。
			try
			{
				long size = 0;
				using (var probe = new System.IO.FileStream(jsonl, System.IO.FileMode.Open,
					System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite | System.IO.FileShare.Delete))
				{
					size = probe.Length;
				}
				int keepRuns = ReadInt(KKeepRuns, 5000);
				if (size > 2 * 1024 * 1024)
				{
					_ctx.Fs.RotateIfLarge(jsonl, keepRuns);
					_ctx.Fs.AppendLog(AbFs.Now() + " runs.jsonl rotated (was " + size + " bytes)");
				}
			}
			catch { }

			WriteReport();
		}
		catch { }
	}

	private static string FirstFailedOp(ActiveCommand cmd)
	{
		foreach (JsonObject step in cmd.Results)
		{
			if (AbJson.Str(step, "op") != null && !AbJson.Bool(step, "ok", true))
			{
				return AbJson.Str(step, "op");
			}
		}
		return "";
	}

	/// <summary>读 runs.jsonl，按 id 汇总成 report.json（只保留每个 id 的最近一次 + 计数）。</summary>
	private void WriteReport()
	{
		try
		{
			string jsonl = Path.Combine(_ctx.Fs.Root, "runs.jsonl");
			if (!File.Exists(jsonl)) { return; }
			var lines = AbFs.ReadAllLinesShared(jsonl);
			var order = new List<string>();
			var latest = new System.Collections.Generic.Dictionary<string, JsonObject>(StringComparer.Ordinal);
			var counts = new System.Collections.Generic.Dictionary<string, int[]>(StringComparer.Ordinal);

			foreach (string line in lines)
			{
				if (string.IsNullOrWhiteSpace(line)) { continue; }
				JsonObject one;
				try { one = JsonNode.Parse(line) as JsonObject; } catch { continue; }
				if (one == null) { continue; }
				string id = AbJson.Str(one, "id") ?? "";
				if (id.Length == 0) { continue; }
				if (!latest.ContainsKey(id)) { order.Add(id); }
				latest[id] = one;
				if (!counts.TryGetValue(id, out int[] c))
				{
					c = new int[2];
					counts[id] = c;
				}
				c[0]++;                       // 总次数
				if (AbJson.Bool(one, "ok", false)) { c[1]++; }   // 通过次数
			}

			var runs = new JsonArray();
			int totalRuns = 0, totalOk = 0, failed = 0, expectedFailed = 0;
			foreach (string id in order)
			{
				JsonObject rec = latest[id];
				int[] c = counts[id];
				bool okLast = AbJson.Bool(rec, "ok", false);
				var o = new JsonObject
				{
					["id"] = AbJson.V(id),
					["runs"] = AbJson.V(c[0]),
					["passes"] = AbJson.V(c[1]),
					["lastOk"] = AbJson.V(okLast),
					["lastTime"] = AbJson.V(AbJson.Str(rec, "time", "")),
					["lastElapsedMs"] = rec["elapsedMs"]?.DeepClone(),
					["lastFailedStep"] = AbJson.V(AbJson.Str(rec, "failedStep", "")),
					["lastError"] = AbJson.V(AbJson.Str(rec, "error", "")),
				};
				string shot = AbJson.Str(rec, "failureShot", null);
				if (!string.IsNullOrEmpty(shot)) { o["lastFailureShot"] = AbJson.V(shot); }
				bool expectFail = AbJson.Bool(rec, "expectFail", false);
				o["expectFail"] = AbJson.V(expectFail);
				runs.Add(o);
				totalRuns += c[0];
				totalOk += c[1];
				if (!okLast)
				{
					if (expectFail) { expectedFailed++; }
					else { failed++; }
				}
			}

			var report = new JsonObject
			{
				["generatedAt"] = AbJson.V(AbFs.Now()),
				["totalIds"] = AbJson.V(order.Count),
				["totalRuns"] = AbJson.V(totalRuns),
				["totalPasses"] = AbJson.V(totalOk),
				["lastRunFailed"] = AbJson.V(failed),
				["lastRunExpectedFailed"] = AbJson.V(expectedFailed),
				["runs"] = runs,
			};
			_ctx.Fs.WriteJson(_ctx.Fs.Root, "report.json", report);
		}
		catch { }
	}

	/// <summary>把命令 id 洗成安全文件名。</summary>
	private static string SanitizeFile(string raw)
	{
		if (string.IsNullOrWhiteSpace(raw)) { return "cmd"; }
		var sb = new System.Text.StringBuilder();
		foreach (char c in raw)
		{
			sb.Append(char.IsLetterOrDigit(c) || c == '_' || c == '-' ? c : '_');
		}
		string v = sb.ToString();
		return v.Length > 40 ? v.Substring(0, 40) : v;
	}

	/// <summary>
	/// 把另一个脚本的 ops 就地展开（复用）。参数 script 可用脚本名（不带 .json）。
	/// 只允许 scripts\\ 下的文件，且禁止自己调自己（深度上限 1 层）。
	/// </summary>
	private AbStatus Call(AbStep st)
	{
		string name = AbJson.Str(st.Args, "script");
		if (string.IsNullOrWhiteSpace(name))
		{
			return AbOpsScene.Fail(st, "call 需要 script（脚本名，不带 .json）");
		}
		if (name == _active?.Id || name == Path.GetFileNameWithoutExtension(_active?.FileName ?? ""))
		{
			return AbOpsScene.Fail(st, "call 不能调用自己");
		}
		try
		{
			string dir = Path.Combine(_ctx.Fs.Root, "scripts");
			string path = Path.Combine(dir, name.EndsWith(".json") ? name : name + ".json");
			if (!File.Exists(path))
			{
				// 退回 Mod 自带模板
				string fallback = Path.Combine(_ctx.Fs.Root, "scripts", name + ".json");
				if (!File.Exists(fallback))
				{
					return AbOpsScene.Fail(st, "找不到被调用的脚本：" + name);
				}
				path = fallback;
			}
			JsonObject doc = _ctx.Fs.TryReadObject(path, out string err);
			if (doc == null)
			{
				return AbOpsScene.Fail(st, "读被调用脚本失败：" + err);
			}
			JsonArray inner = ExtractOps(doc);
			if (inner == null || inner.Count == 0)
			{
				return AbOpsScene.Fail(st, "被调用脚本没有 ops：" + name);
			}
			// 就地插入到当前命令的 ops 里（后续步骤继续执行）
			JsonArray ops = _active.Ops;
			int insertAt = _active.Index + 1;
			int n = 0;
			foreach (JsonNode node in inner)
			{
				ops.Insert(insertAt + n, node?.DeepClone());
				n++;
			}
			st.Data["called"] = AbJson.V(name);
			st.Data["insertedSteps"] = AbJson.V(n);
			st.Note = "expanded " + n + " 步";
			return AbStatus.Done;
		}
		catch (Exception ex)
		{
			return AbOpsScene.Fail(st, "call 异常：" + ex.GetBaseException().Message);
		}
	}

	/// <summary>
	/// 统一裁剪：普通截图 / 热区图 / 失败存证 / 基线图 / done / outbox 各自上限。
	/// 之前只裁 *.png 顶层，热区图与基线图永远不删 —— 桥目录曾涨到 109MB（本轮修）。
	/// </summary>
	/// <summary>
	/// 写/删桥目录根下的 <c>active.json</c>：外部（bridge.py drop、人肉排查）不用发命令就能
	/// 知道"现在正在执行哪条"。⚠️ 不能只靠 status 拿这个信息——status 自己也要排队，
	/// 排在长命令后面就永远读不到"当前这条"。
	/// </summary>
	private void WriteActiveMarker(string file, string id)
	{
		try
		{
			if (_ctx?.Fs == null) { return; }
			string path = Path.Combine(_ctx.Fs.Root, "active.json");
			if (string.IsNullOrEmpty(file))
			{
				try { if (File.Exists(path)) { File.Delete(path); } } catch { }
				return;
			}
			var o = new JsonObject
			{
				["file"] = AbJson.V(file),
				["id"] = AbJson.V(id ?? ""),
				["since"] = AbJson.V(AbFs.Now()),
				["pid"] = AbJson.V(System.Diagnostics.Process.GetCurrentProcess().Id),
			};
			_ctx.Fs.WriteJson(_ctx.Fs.Root, "active.json", o);
		}
		catch { }
	}

	private void TrimEverything(int keep)
	{
		try
		{
			_ctx.Fs.TrimDir(_ctx.Fs.Shots, keep, "*.png", "heatmap-*");
			_ctx.Fs.TrimDir(_ctx.Fs.Shots, Math.Max(8, keep / 4), "heatmap-*.png", null);
			_ctx.Fs.TrimDir(_ctx.Fs.Shots, Math.Max(8, keep / 4), "fail_*.png", null);
			_ctx.Fs.TrimDir(AbOpsInput.BaselineDir(_ctx), _keepBaselines, "*.png");
			// 再按"总字节"收一次：文件数没超但单张很大时也能压住体积（基线目录不动）
			if (_keepShotMB > 0)
			{
				_ctx.Fs.TrimDirByBytes(_ctx.Fs.Shots, (long)_keepShotMB * 1024 * 1024, "*.png", null);
			}
			_ctx.Fs.TrimDir(_ctx.Fs.Done, keep, "*.json");
			_ctx.Fs.TrimDir(_ctx.Fs.Outbox, keep, "*.json");
			_ctx.Fs.RotateIfLarge(Path.Combine(_ctx.Fs.Root, "runs.jsonl"), 5000);
		}
		catch { }
	}

	/// <summary>
	/// 撤回排队中的命令（不是"中断当前这条"——那是 <c>_cancel</c> / bridge.py cancel）。
	///
	/// 参数（全可选）：
	///   match:"substr"  只撤文件名含这段文字的（不区分大小写）
	///   ids:["a","b"]   只撤文件名（不含 .json）或命令里的 id 命中这些的
	///   scripts:true    额外撤 <c>scripts\*.json</c> 里还没跑的预设脚本
	///   keep:1          保留最靠前的 N 条（按文件名升序），默认 0 = 全撤
	///   dryRun:true     只列不删
	///
	/// ⚠️ 正在执行的那条命令**永远不动**：它的文件还在 inbox 里（执行完才归档），
	///    删掉它会让宿主 Retire 失败、结果也写不全。
	/// ⚠️ 被撤的命令补一条 outbox 结果（ok=false, error="dropped"），
	///    免得外部 bridge.py 一直等到超时。
	/// </summary>
	private AbStatus Drop(AbCtx ctx, AbStep st)
	{
		string match = AbJson.Str(st.Args, "match");
		JsonArray ids = st.Args["ids"] as JsonArray;
		bool alsoScripts = AbJson.Bool(st.Args, "scripts", false);
		bool dryRun = AbJson.Bool(st.Args, "dryRun", false);
		int keep = Math.Max(0, AbJson.Int(st.Args, "keep", 0));

		var dropped = new JsonArray();
		var skipped = new JsonArray();
		try
		{
			string activePath = _active?.Path;
			string activeFile = _active?.FileName;
			string activeId = _active?.Id;

			// ── inbox 排队命令
			List<string> pending = ctx.Fs.PendingCommands();
			int idx = 0;
			foreach (string path in pending)
			{
				string file = Path.GetFileName(path);
				if (!string.IsNullOrEmpty(activePath)
					&& string.Equals(Path.GetFullPath(path), Path.GetFullPath(activePath), StringComparison.OrdinalIgnoreCase))
				{
					skipped.Add(new JsonObject { ["file"] = AbJson.V(file), ["why"] = AbJson.V("active") });
					continue;
				}
				idx++;
				if (idx <= keep)
				{
					skipped.Add(new JsonObject { ["file"] = AbJson.V(file), ["why"] = AbJson.V("keep") });
					continue;
				}
				string stem = Path.GetFileNameWithoutExtension(file);
				if (!string.IsNullOrEmpty(match)
					&& file.IndexOf(match, StringComparison.OrdinalIgnoreCase) < 0)
				{
					continue;
				}
				if (ids != null && ids.Count > 0)
				{
					bool hit = false;
					foreach (JsonNode one in ids)
					{
						string want = one?.GetValue<string>() ?? "";
						if (want.Length == 0) { continue; }
						if (string.Equals(stem, want, StringComparison.OrdinalIgnoreCase)
							|| file.IndexOf(want, StringComparison.OrdinalIgnoreCase) >= 0
							|| string.Equals(activeId, want, StringComparison.OrdinalIgnoreCase))
						{
							hit = true;
							break;
						}
					}
					if (!hit) { continue; }
				}
				if (dryRun)
				{
					dropped.Add(AbJson.V(file));
					continue;
				}
				try
				{
					File.Delete(path);
				}
				catch (Exception ex)
				{
					skipped.Add(new JsonObject { ["file"] = AbJson.V(file), ["why"] = AbJson.V("locked: " + ex.GetBaseException().Message) });
					continue;
				}
				// 补一条"已撤回"结果，外部等待方立刻拿到失败回包
				try
				{
					var note = new JsonObject
					{
						["id"] = AbJson.V(stem),
						["ok"] = AbJson.V(false),
						["dropped"] = AbJson.V(true),
						["error"] = AbJson.V("命令已被 drop 撤回（未执行）"),
						["time"] = AbJson.V(AbFs.Now()),
					};
					ctx.Fs.WriteJson(ctx.Fs.Outbox, stem + ".result.json", note);
				}
				catch { }
				dropped.Add(AbJson.V(file));
			}

			// ── scripts 预设脚本队列
			if (alsoScripts)
			{
				string dir = Path.Combine(ctx.Fs.Root, "scripts");
				if (Directory.Exists(dir))
				{
					string[] files = Directory.GetFiles(dir, "*.json", SearchOption.TopDirectoryOnly);
					Array.Sort(files, StringComparer.OrdinalIgnoreCase);
					foreach (string path in files)
					{
						string file = Path.GetFileName(path);
						if (!string.IsNullOrEmpty(activePath)
							&& string.Equals(Path.GetFullPath(path), Path.GetFullPath(activePath), StringComparison.OrdinalIgnoreCase))
						{
							skipped.Add(new JsonObject { ["file"] = AbJson.V("scripts/" + file), ["why"] = AbJson.V("active") });
							continue;
						}
						if (!string.IsNullOrEmpty(match)
							&& file.IndexOf(match, StringComparison.OrdinalIgnoreCase) < 0)
						{
							continue;
						}
						if (dryRun)
						{
							dropped.Add(AbJson.V("scripts/" + file));
							continue;
						}
						try
						{
							File.Delete(path);
							dropped.Add(AbJson.V("scripts/" + file));
						}
						catch (Exception ex)
						{
							skipped.Add(new JsonObject { ["file"] = AbJson.V("scripts/" + file), ["why"] = AbJson.V("locked: " + ex.GetBaseException().Message) });
						}
					}
				}
			}
		}
		catch (Exception ex)
		{
			return AbOpsScene.Fail(st, "撤回异常：" + ex.GetBaseException().Message);
		}

		st.Data["dropped"] = dropped;
		st.Data["count"] = AbJson.V(dropped.Count);
		st.Data["dryRun"] = AbJson.V(dryRun);
		if (skipped.Count > 0) { st.Data["skipped"] = skipped; }
		ctx.Fs.AppendLog(AbFs.Now() + " drop match=" + (match ?? "") + " count=" + dropped.Count
			+ (dryRun ? " (dryRun)" : ""));
		st.Note = dryRun ? "listed" : "dropped";
		return AbStatus.Done;
	}

	/// <summary>清理桥目录：按 keepFiles 裁剪 shots/done/outbox，可指定只清某一类。</summary>
	private AbStatus Clean(AbCtx ctx, AbStep st)
	{
		string target = (AbJson.Str(st.Args, "what", "all") ?? "all").ToLowerInvariant();
		int keep = AbJson.Int(st.Args, "keepFiles", _keepFiles);
		var deleted = new JsonObject();
		if (target == "all" || target == "shots")
		{
			// 只裁"普通截图"；热区图与失败存证单独有更小的上限
			deleted["shots"] = AbJson.V(ctx.Fs.TrimDir(ctx.Fs.Shots, keep, "*.png", "heatmap-*")
				+ ctx.Fs.TrimDir(ctx.Fs.Shots, Math.Max(8, keep / 4), "heatmap-*.png", null)
				+ ctx.Fs.TrimDir(ctx.Fs.Shots, Math.Max(8, keep / 4), "fail_*.png", null));
			string baseDir = AbOpsInput.BaselineDir(ctx);
			deleted["baselines"] = AbJson.V(ctx.Fs.TrimDir(baseDir, _keepBaselines, "*.png"));
			if (_keepShotMB > 0)
			{
				deleted["shotsBySize"] = AbJson.V(
					ctx.Fs.TrimDirByBytes(ctx.Fs.Shots, (long)_keepShotMB * 1024 * 1024, "*.png", null));
			}
		}
		if (target == "all" || target == "done")
		{
			deleted["done"] = AbJson.V(ctx.Fs.TrimDir(ctx.Fs.Done, keep, "*.json"));
		}
		if (target == "all" || target == "outbox")
		{
			deleted["outbox"] = AbJson.V(ctx.Fs.TrimDir(ctx.Fs.Outbox, keep, "*.json"));
		}
		ctx.Fs.AppendLog(AbFs.Now() + " clean " + target + " keep=" + keep + " -> " + deleted.ToJsonString());
		st.Data["removed"] = deleted;
		st.Data["keepFiles"] = AbJson.V(keep);
		st.Note = "cleaned";
		return AbStatus.Done;
	}

	private void RecordStep(AbStep st, AbStatus status, ulong now, string note)
	{
		var o = new JsonObject
		{
			["op"] = AbJson.V(st.Op),
			["ok"] = AbJson.V(status == AbStatus.Done),
			["ms"] = AbJson.V((long)(now - st.PhaseMs)),
		};
		if (!string.IsNullOrEmpty(note))
		{
			o["note"] = AbJson.V(note);
		}
		if (st.Data != null && st.Data.Count > 0)
		{
			o["data"] = st.Data.DeepClone();
		}
		_active.Results.Add(o);
	}

	private void Finish(bool ok, ulong now)
	{
		ActiveCommand cmd = _active;
		_active = null;
		if (_ctx != null)
		{
			_ctx.ActiveFile = "";
			_ctx.ActiveId = "";
		}
		WriteActiveMarker("", "");
		if (cmd == null)
		{
			return;
		}
		// 失败自动存证：截一张现场图，路径写进结果，方便外部 AI 直接看图定位
		string failShot = null;
		if (!ok)
		{
			try
			{
				RenderingServer.ForceDraw();
				Image img = _ctx.Tree?.Root?.GetTexture()?.GetImage();
				if (img != null)
				{
					string fn = "fail_" + SanitizeFile(cmd.Id) + "_" + DateTime.Now.ToString("HHmmss") + ".png";
					string abs = System.IO.Path.Combine(_ctx.Fs.Shots, fn);
					if (img.SavePng(AbFs.ToGodotPath(abs)) == Error.Ok)
					{
						failShot = abs;
					}
				}
			}
			catch { }
		}

		var result = new JsonObject
		{
			["id"] = AbJson.V(cmd.Id),
			["file"] = AbJson.V(cmd.FileName),
			["ok"] = AbJson.V(ok),
			["elapsedMs"] = AbJson.V((long)(now - cmd.StartedMs)),
			["time"] = AbJson.V(AbFs.Now()),
			["steps"] = new JsonArray(),
		};
		var steps = (JsonArray)result["steps"];
		foreach (JsonObject step in cmd.Results)
		{
			steps.Add(step.DeepClone());
		}
		result["state"] = AbCore.Snapshot(_ctx);
		if (!ok)
		{
			string last = "";
			if (cmd.Results.Count > 0)
			{
				last = AbJson.Str(cmd.Results[cmd.Results.Count - 1], "note", "");
			}
			result["error"] = AbJson.V(last);
			if (!string.IsNullOrEmpty(failShot))
			{
				result["failureShot"] = AbJson.V(failShot);
			}
			_failCommands++;
		}
		else
		{
			_doneCommands++;
		}
		try
		{
			string name = Path.GetFileNameWithoutExtension(cmd.FileName) + ".result.json";
			_ctx.Fs.WriteJson(_ctx.Fs.Outbox, name, result);
			AppendRunRecord(cmd, result, ok);
			if (cmd.FromScript)
			{
				_ctx.Fs.RetireTo(cmd.Path, Path.Combine(_ctx.Fs.Root, "scripts", "_done"));
			}
			else
			{
				_ctx.Fs.Retire(cmd.Path, _keepDone);
			}
		}
		catch (Exception ex)
		{
			Warn("写回结果失败：" + ex.GetBaseException().Message);
		}
		try
		{
			_ctx.Fs.AppendLog(AbFs.Now() + " " + (ok ? "OK " : "FAIL ") + cmd.Id
				+ " steps=" + cmd.Results.Count + " ms=" + (long)(now - cmd.StartedMs)
				+ (ok ? "" : " err=" + (AbJson.Str(result, "error", "") ?? "")));
		}
		catch { }
		if (_keepFiles > 0)
		{
			// 每 20 条命令顺带裁剪一次，避免目录无限膨胀
			if (++_trimCounter >= 20)
			{
				_trimCounter = 0;
				try
				{
					TrimEverything(_keepFiles);
				}
				catch { }
			}
		}
		Log((ok ? "完成 " : "失败 ") + cmd.Id + "（累计 ok=" + _doneCommands + " fail=" + _failCommands + "）");
		_lastScanMs = now;
	}

	// ============================================================ 配置

	private string ReadDirSetting()
	{
		object v = ReadRaw(KDir);
		return v as string ?? "";
	}

	private void ApplySettings()
	{
		_enabled = ReadBool(KEnabled, true);
		_pollMs = ReadInt(KPoll, 200);
		_keepDone = ReadBool(KKeepDone, true);
		_logOn = ReadBool(KLog, false);
		_readOnly = ReadBool(KReadOnly, false);
		_keepFiles = ReadInt(KKeepFiles, 48);
		_keepShotMB = ReadInt(KKeepShotMB, 40);
		_allowOps.Clear();
		object allowRaw = ReadRaw(KAllowOps);
		string allow = allowRaw as string ?? "";
		foreach (string one in allow.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
		{
			_allowOps.Add(one.Trim());
		}
		if (_ctx != null)
		{
			_ctx.LogOn = _logOn;
		}
	}

	private void SubscribeSettings()
	{
		try
		{
			if (_settings == null || _settingsSubscribed)
			{
				return;
			}
			_settings.Changed += OnSettingsChanged;
			_settingsSubscribed = true;
		}
		catch (Exception ex)
		{
			Warn("订阅配置失败：" + ex.GetBaseException().Message);
		}
	}

	private void UnsubscribeSettings()
	{
		try
		{
			if (_settings != null && _settingsSubscribed)
			{
				_settings.Changed -= OnSettingsChanged;
				_settingsSubscribed = false;
			}
		}
		catch { }
	}

	private void OnSettingsChanged(IReadOnlyList<string> keys)
	{
		try
		{
			string oldDir = _ctx?.Fs?.Root;
			ApplySettings();
			string newDir = AbFs.ResolveRoot(ReadDirSetting());
			if (_ctx != null && !string.Equals(oldDir, newDir, StringComparison.OrdinalIgnoreCase))
			{
				_ctx.Fs = new AbFs(ReadDirSetting());
				if (_ctx.Fs.EnsureLayout(out string err))
				{
					WriteAgentDoc();
					Log("命令目录已切换到 " + _ctx.Fs.Root);
				}
				else
				{
					Warn("新命令目录不可写：" + err);
				}
			}
			Log("配置已更新：" + string.Join("、", keys));
		}
		catch (Exception ex)
		{
			try { GD.PrintErr(P + "配置回调异常（已吞）：" + ex.GetBaseException().Message); } catch { }
		}
	}

	private object ReadRaw(string key)
	{
		if (_settings == null)
		{
			return null;
		}
		try
		{
			return _settings.Get<object>(key);
		}
		catch
		{
			return null;
		}
	}

	private bool ReadBool(string key, bool fallback)
	{
		object v = ReadRaw(key);
		if (v is bool b)
		{
			return b;
		}
		if (v is string s && bool.TryParse(s, out bool sb))
		{
			return sb;
		}
		try
		{
			if (v is System.Text.Json.JsonElement je)
			{
				if (je.ValueKind == System.Text.Json.JsonValueKind.True) { return true; }
				if (je.ValueKind == System.Text.Json.JsonValueKind.False) { return false; }
			}
		}
		catch { }
		return fallback;
	}

	private int ReadInt(string key, int fallback)
	{
		object v = ReadRaw(key);
		try
		{
			if (v is long l) { return (int)l; }
			if (v is int i) { return i; }
			if (v is double d) { return (int)Math.Round(d); }
			if (v is string s && int.TryParse(s, out int si)) { return si; }
			if (v is System.Text.Json.JsonElement je && je.ValueKind == System.Text.Json.JsonValueKind.Number)
			{
				return je.GetInt32();
			}
		}
		catch { }
		return fallback;
	}

	// ============================================================ 自述文档

	/// <summary>
	/// 把打包进 DLL 的预置脚本 + README 释放到桥目录（v0.1.5）。
	/// 只补缺、不覆盖：用户手改过的脚本/文档不能被冲掉。
	/// 脚本落在 <c>scripts/_templates/</c>，**不会**被自动执行（宿主只扫 scripts/ 顶层）。
	/// </summary>
	private void ReleaseBundled()
	{
		try
		{
			JsonObject res = AbBundled.Release(_ctx?.Fs);
			if (res == null)
			{
				return;
			}
			int written = (res["written"] as JsonArray)?.Count ?? 0;
			int failed = (res["failed"] as JsonArray)?.Count ?? 0;
			if (written > 0)
			{
				Log("释放随包文件 " + written + " 个（脚本模板进 scripts/_templates/，手册为 README-AgentBridge.md）");
			}
			if (failed > 0)
			{
				Warn("随包文件释放有 " + failed + " 项失败：" + res["failed"]?.ToJsonString());
			}
		}
		catch (Exception ex)
		{
			try { Warn("释放随包文件异常（已吞）：" + ex.GetBaseException().Message); } catch { }
		}
	}

	/// <summary>把协议写进桥目录，外部 AI 打开目录就能自查（避免文档和代码走散）。</summary>
	private void WriteAgentDoc()
	{
		try
		{
			_ctx.Fs.WriteText(_ctx.Fs.Root, "agent.md", AgentDoc);
		}
		catch (Exception ex)
		{
			Warn("写 agent.md 失败：" + ex.GetBaseException().Message);
		}
	}

	private const string AgentDoc = @"# AgentBridge · 游戏内调试桥协议

外部 AI 往 `inbox\` 写一条 JSON，游戏内逐帧执行，结果写到 `outbox\<同名>.result.json`。
命令文件按文件名升序执行；执行完（keepDone=true 时）移到 `done\`。

## 命令文件格式

单步：
```json
{ ""id"": ""c1"", ""op"": ""scene"", ""name"": ""LevelChoose"" }
```
多步（推荐，每帧推进一步）：
```json
{ ""id"": ""c2"", ""timeoutMs"": 12000, ""ops"": [
  { ""op"": ""scene"", ""name"": ""MainMenu"" },
  { ""op"": ""wait"",  ""scene"": ""MainMenu"" },
  { ""op"": ""shot"",  ""name"": ""menu"" }
] }
```
参数可平铺在 op 上，也可放进 `""args"": {...}`。

## op 清单

| op | 参数 | 说明 |
|---|---|---|
| status | — | 场景 / 战斗运行态 / 窗口尺寸 / Backgrounder / 格子数 |
| scene | name | 直达场景：MainMenu / LevelChoose / TowerDefense / ZenGarden / Sandbox / AwardSettlement / LevelEditorStage。等真正到达才返回 |
| dialog | name | 开弹窗：Shop / Almanac；name=close 关掉全部弹窗。要在到达主界面之后单独一步 |
| level | file 或 json, mode | 读一份关卡 JSON（Process/Feature 新格式）直接开战，默认 mode=Sandbox（不写进度） |
| wait | ms / scene / battle / notPaused / dialog / node / gone | 等到条件成立（gone=true 表示等它消失） |
| adventure | chapter, level, preset, difficulty | 按章节/关卡号开原版关（1 开始）；给 preset 会把卡槽改成预设直接开打 |
| slot | slot, on | 按槽位选/取消选卡（走宿主原生 Pressed，自动处理 0.2s 去抖） |
| pause | on, timeScale | 暂停/恢复、调时间倍率（桥在暂停态照样跑） |
| drag | from:[x,y], to:[x,y], steps | 拖拽手势（按下→分步移动→抬起） |
| keys | kind=plant/zombie, limit | 列出可用键（拼关卡 JSON 用）；回 total/count/limit/truncated |
| node | path 或 name, props, **property** | 节点详情：类名/矩形/中心/文本；props=true 附属性（超 80 回 truncated）；**property:""a/b/c"" 按点路径取任意字段**（如 position/x、config/name、get_children()），取不到则明确失败 |
| scroll | x, y, notches | 滚轮（负=向下） |
| waitSlot | slot, timeoutMs | 等某槽位的卡可用（冷却结束/阳光够） |
| cancel | — | 写 _cancel 哨兵中断当前命令（bridge.py cancel） |
| assert | scene/battle/node/path/text/button/slot/slotKey/count/pixel/region/asserts | 断言：不满足即失败并中止；失败自动存 `failureShot`。`button`=按钮存在/可见/可点（图片按钮没文字时用它）；`slotKey`=某槽位是指定卡；`count`=某类节点数量 |
| call | script | 展开另一个脚本的 ops（复用前置，只读 scripts/） |
| report | — | 汇总报告：桥目录 report.json / runs.jsonl（每条命令自动记账） |
| shot | name, scale, clip, box, baseline, maxDiffRatio, stableTolerance, **ignoreRects** | 截图到 shots\；clip 只截一块、box 画红框；baseline=名字 与基准图比对（首次自动建 baselines/<名字>.png），不一致即失败并给热区图；stableTolerance 是「画面已稳」的容差（默认 0.01=1%，0=要求逐帧完全一致），回包带 stable / settledDiff；**ignoreRects:[[x,y,w,h],..] 忽略区域**（整屏窗口像素，自动减 clip 偏移；分母=总像素-忽略像素）；rebaseline=true 先删旧基准再重建（脚本可重复执行） |
| compare | a, b, heatmap, **ignoreRects** | 两图比对，给 changedRatio/meanDiff，heatmap=true 产出热区图与差异包围盒 |
| click | x, y, button, holdMs, count, warp | 按窗口像素快速点击；warp=true 会把真实光标挪过去（用完复原） |
| clickButton | label / name / path, mode=mouse\|signal | 按文字/节点名找可见按钮并点击 |
| move | x, y, restore | 移动真实光标（种植/选卡这类读真光标的逻辑才需要） |
| key | key 或 text | 注入按键（Godot Key 枚举名）或文本；ASCII 逐字符注入，**含非 ASCII 自动走 input** |
| touch | x, y, action=tap\|down\|up\|move, index, holdMs, to, steps | 单点/多点触摸（InputEventScreenTouch+ScreenDrag，index=手指编号；给 to 就是单指拖动） |
| pinch | center:[x,y], from, to, angleDeg, steps, index:[a,b] | 双指缩放/旋转手势（手机上双指缩放用） |
| input | text, path\|name\|focus, mode=replace\|append, submit | **直接给输入框赋值**（LineEdit/TextEdit），中文/emoji 都可靠；submit=true 相当于按回车 |
| drop | match, ids, scripts, keep, dryRun | 撤回排队中的命令（不含正在执行的那条）；被撤的补一条 ok=false 结果，免得外部干等 |
| plant | slot, row, col, free, useSun, **items**, batchOptional | 第 slot 张卡（1 开始）种到 (col=列, row=行)（1 开始）；free=true 不扣阳光不进 CD；**items:[[slot,row,col],..] 或 [{slot,row,col},..] 批量种**（展开成多步，带 batchIndex） |
| shovel | row, col, percentage, **items** | 铲该格；percentage 默认 0.5（主植物层）；**items:[[row,col],..] 批量铲** |
| glove | fromRow/fromCol/toRow/toCol | 手套搬运 |
| console | text | 转发宿主控制台命令，如 /win /killall /sun 999 /debuglist |
| backgrounder | on | 写 Backgrounder 配置（失焦自动暂停开关；后台点击的前提） |
| dump | what=status\|tree\|buttons\|dialogs\|cards\|grid\|input\|all | 探针：按钮清单带窗口像素矩形与中心点；`cards` 的 `rect` 可直接拿去点（带 `rectUsable` 标记）；**所有探针都回 `truncated`/`count`**（tree/buttons 可用 `cap`）；`input` 给输入状态 + 所有输入框文本 |

## 坐标系
- `click` / `dump.buttons[].center` / 截图 **都用窗口像素**，三者一致，直接照抄即可。
- `plant` / `shovel` / `glove` 用格子语义：**col=X 列、row=Y 行，都从 1 开始**。

## 随包附件（v0.1.5）

Mod 自带 10 条示例脚本和完整使用手册，启动时释放到桥目录：

- `scripts/_templates/*.json` —— 示例脚本。**不会自动执行**；要用就复制到 `scripts/`（会自动跑）或照抄进 inbox。
- `README-AgentBridge.md` —— 完整手册（比本文件详细）。

两者**只补缺、不覆盖**：你改过的文件不会被重写。删掉它们，下次启动会重新释放。

## 中断
往桥目录写一个空的 `_cancel` 文件（`python bridge.py cancel` 就是干这个），当前命令会在下一帧中止并回写失败结果。

## 已知限制
1. 战斗内「点卡片再点地面」读的是真实系统光标 ⇒ 合成点击不会落格，请用 `plant`。
2. 未聚焦时游戏默认弹暂停框（Backgrounder=false）⇒ 后台操作前先 `backgrounder on`，并确保没开暂停框。
3. 切场景会清掉所有弹窗，且切换期间 ChangeScene 会被静默丢弃 ⇒ `scene` 与 `dialog` 要分两步。
4. 关卡 JSON 需新格式（Process/Feature 数组）；老的章节 JSON（Map/PacketBank/WaveManager 平铺）不能直接喂。
5. `key text` 只对 ASCII 稳（宿主不开非 ASCII 的 IME 提交通道）⇒ 中文用 `input`（会直接写控件 Text）。
6. 触摸事件（touch/pinch）与鼠标事件别混着发：宿主收到触摸后会抑制鼠标 250ms。
";

	private void Log(string msg)
	{
		if (_logOn)
		{
			GD.Print(P + msg);
		}
	}

	private void Warn(string msg) => GD.PushWarning(P + msg);
}
