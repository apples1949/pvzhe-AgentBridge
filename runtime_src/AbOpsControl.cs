using System;
using System.Text.Json.Nodes;
using Godot;
using PVZHE.ModEditor.ModSystem;

/// <summary>控制类 op：暂停/时间倍率、选卡（走原生 Pressed）、拖拽手势、原版章节关卡直达。</summary>
internal static class AbOpsControl
{
	// ───────────────────────────────────────────────────────── pause / timeScale
	internal static AbStatus Pause(AbCtx ctx, AbStep st, ulong now)
	{
		bool on = AbJson.Bool(st.Args, "on", true);
		double timeScale = AbJson.Num(st.Args, "timeScale", -1);
		try
		{
			if (ctx.Tree != null && GodotObject.IsInstanceValid(ctx.Tree))
			{
				ctx.Tree.Paused = on;   // process_frame 在 Paused 时仍会发，桥自己不受影响
			}
			if (timeScale > 0)
			{
				Engine.TimeScale = timeScale;
			}
			st.Data["paused"] = AbJson.V(ctx.Tree != null && ctx.Tree.Paused);
			st.Data["timeScale"] = AbJson.V(Engine.TimeScale);
			st.Note = "paused=" + (ctx.Tree != null && ctx.Tree.Paused) + " timeScale=" + Engine.TimeScale;
			return AbStatus.Done;
		}
		catch (Exception ex)
		{
			return AbOpsScene.Fail(st, "设置暂停/时间倍率异常：" + ex.GetBaseException().Message);
		}
	}

	// ───────────────────────────────────────────────────────── slot（选卡）
	internal static AbStatus Slot(AbCtx ctx, AbStep st, ulong now)
	{
		int slot = AbJson.Int(st.Args, "slot", AbJson.Int(st.Args, "index", 0));
		bool wantOn = AbJson.Bool(st.Args, "on", true);
		if (slot <= 0)
		{
			return AbOpsScene.Fail(st, "需要 slot（1 开始）");
		}
		Godot.Collections.Array<TowerDefenseInGamePacketShow> slots;
		try
		{
			slots = TowerDefenseManager.Instance?.GetSeedBankList();
		}
		catch (Exception ex)
		{
			return AbOpsScene.Fail(st, "取卡槽异常：" + ex.GetBaseException().Message);
		}
		if (slots == null || slots.Count == 0)
		{
			return AbOpsScene.Fail(st, "拿不到卡槽（不在战斗里？）");
		}
		if (slot > slots.Count)
		{
			return AbOpsScene.Fail(st, "槽位 " + slot + " 超出范围（当前 " + slots.Count + " 张）");
		}
		TowerDefenseInGamePacketShow card = slots[slot - 1];
		if (card == null || !GodotObject.IsInstanceValid(card))
		{
			return AbOpsScene.Fail(st, "槽位 " + slot + " 是空槽");
		}

		bool selected = false;
		try { selected = card.select; } catch { }
		try
		{
			st.Data["slot"] = AbJson.V(slot);
			st.Data["key"] = AbJson.V(card.config != null ? card.config.saveKey : "");
			st.Data["alive"] = AbJson.V(card.alive);
			st.Data["selected"] = AbJson.V(selected);
		}
		catch { }

		// 已经是要的状态 ⇒ 直接完成
		if (selected == wantOn)
		{
			st.Note = "already-" + (wantOn ? "selected" : "idle");
			return AbStatus.Done;
		}
		if (!card.alive && !AbJson.Bool(st.Args, "force", false))
		{
			return AbOpsScene.Fail(st, "卡当前不可用（alive=false）；可加 force:true 强行走原生按下");
		}

		// Pressed() 自带 0.2s 去抖（pressDelayTimer），所以这里要"按下 → 等 → 校验 → 必要时重按"
		const int maxAttempts = 8;
		if (st.Phase == 0 || now - st.PhaseMs >= 600)
		{
			int attempts = st.Counter;
			if (attempts >= maxAttempts)
			{
				st.Data["selected"] = AbJson.V(selected);
				return AbOpsScene.Fail(st, "按了 " + attempts + " 次仍没能把选中态切成 " + wantOn
					+ "（卡可能处于 pressDelayTimer 去抖或不可按下）");
			}
			try
			{
				card.Pressed();
			}
			catch (Exception ex)
			{
				return AbOpsScene.Fail(st, "Pressed() 异常：" + ex.GetBaseException().Message);
			}
			st.Counter = attempts + 1;
			st.Advance(now);
			return AbStatus.Wait;
		}

		// 正在等这一轮去抖结束
		try { selected = card.select; } catch { }
		st.Data["selected"] = AbJson.V(selected);
		if (selected == wantOn)
		{
			st.Data["tries"] = AbJson.V(st.Counter);
			st.Note = wantOn ? "selected" : "released";
			return AbStatus.Done;
		}
		return AbStatus.Wait;
	}

	// ───────────────────────────────────────────────────────── choose（选卡界面）
	/// <summary>
	/// 在"选卡"界面按名字选卡，然后点「一起摇滚吧」开打。
	/// 参数：cards:"PlantA,PlantB"（可多次调用逐个选）/ start:true（默认 true 选完就开打）
	/// </summary>
	internal static AbStatus Choose(AbCtx ctx, AbStep st, ulong now)
	{
		string cards = AbJson.Str(st.Args, "cards") ?? AbJson.Str(st.Args, "card");
		bool start = AbJson.Bool(st.Args, "start", true);
		int waitReadyMs = AbJson.Int(st.Args, "waitReadyMs", 15000);

		TowerDefenseBattleFeaturePacketBank bank = null;
		try { bank = TowerDefenseManager.Instance?.GetPacketBankFeature(); } catch { }
		if (bank == null || !GodotObject.IsInstanceValid(bank))
		{
			return AbOpsScene.Fail(st, "当前没有选卡 Feature（不在选卡阶段？）");
		}

		// ── 阶段 0：等选卡界面真正就绪 ────────────────────────────────
		// ⚠️ 关键：ProcessWave 要等相机过渡动画跑完才 `OnChooseOver += ChooseOverHandler`。
		//    在此之前点"一起摇滚吧"，事件没人接 ⇒ 1 秒后 PacketClear() 把卡池清空、
		//    界面变空白、战斗永不开始（本轮踩过，用户当场看到空白界面）。
		//    判据：事件订阅链非空（说明 ProcessWave 已在等我们）。
		if (st.Phase == 0)
		{
			if (!ChooseHooked(bank))
			{
				if (now - st.PhaseMs > (ulong)waitReadyMs)
				{
					return AbOpsScene.Fail(st, "选卡界面 " + (waitReadyMs / 1000) + "s 内没进入等待状态"
						+ "（skipPacketChoose=" + SafeSkip(bank) + "），不点开始以免清空卡池");
				}
				return AbStatus.Wait;
			}
			st.Advance(now);
		}

		// ── 阶段 1：按名字选卡（宿主原生 PacketChooseFromName）──────────
		if (st.Phase == 1)
		{
			var picked = new System.Collections.Generic.List<string>();

			// 也支持"不指定卡名，按数量自动补满"：count:N [category:"White"] [prefer:"PlantA,PlantB"]
			int want = AbJson.Int(st.Args, "count", 0);
			if (want > 0 && string.IsNullOrWhiteSpace(cards))
			{
				picked.AddRange(AutoPick(bank, want, AbJson.Str(st.Args, "category")));
			}

			if (!string.IsNullOrWhiteSpace(cards))
			{
				foreach (string one in cards.Split(','))
				{
					string key = one.Trim();
					if (key.Length == 0) { continue; }
					try
					{
						bank.PacketChooseFromName(key);
						picked.Add(key);
					}
					catch (Exception ex)
					{
						st.Data["error_" + key] = AbJson.V(ex.GetBaseException().Message);
					}
				}
			}
			int chosen = 0;
			try { chosen = TowerDefenseManager.Instance?.GetSeedBank()?.packetNum ?? 0; } catch { }
			st.Data["chosenCount"] = AbJson.V(chosen);
			if (picked.Count > 0) { st.Data["picked"] = AbJson.V(string.Join(",", picked)); }

			if (!start)
			{
				st.Note = "chosen=" + chosen + "（未点开始）";
				return AbStatus.Done;
			}
			if (chosen <= 0)
			{
				return AbOpsScene.Fail(st, "一张卡都没选上（卡名拼错了？可用 keys op 查）");
			}
			st.Advance(now);
		}

		// ── 阶段 2：点「一起摇滚吧」（宿主原生 RockButtonPressed）───────
		if (st.Phase == 2)
		{
			if (!ChooseHooked(bank))
			{
				// 订阅掉了（已经有人接过）⇒ 说明流程已经在走，直接等战斗
				st.Data["hookLost"] = AbJson.V(true);
				st.Advance(now);
			}
			else
			{
				try
				{
					bank.RockButtonPressed();
				}
				catch (Exception ex)
				{
					return AbOpsScene.Fail(st, "点开始失败：" + ex.GetBaseException().Message);
				}
				st.Advance(now);
			}
		}

		// ── 阶段 3：等战斗真正跑起来 ──────────────────────────────────
		if (AbCore.BattleReady())
		{
			int final = 0;
			try { final = TowerDefenseManager.Instance?.GetSeedBank()?.packetNum ?? 0; } catch { }
			st.Data["finalSlots"] = AbJson.V(final);
			st.Note = "battle-running";
			return AbStatus.Done;
		}
		return now > st.DeadlineMs
			? AbOpsScene.Fail(st, "点了开始但战斗没跑起来（当前选卡数=" + (SafePacketNum()) + "）")
			: AbStatus.Wait;
	}

	/// <summary>
	/// 不指定卡名时按数量自动选：从宿主选卡库（或某个分类）里按顺序取 <paramref name="want"/> 张。
	/// 优先选费用低的（避免开局没钱），同费按名字排序，保证可复现。
	/// </summary>
	private static System.Collections.Generic.List<string> AutoPick(
		TowerDefenseBattleFeaturePacketBank bank, int want, string category)
	{
		var result = new System.Collections.Generic.List<string>();
		try
		{
			var data = bank.packetBankData;
			if (data == null || !GodotObject.IsInstanceValid(data)) { return result; }
			var names = new System.Collections.Generic.List<string>();
			System.Collections.IEnumerable src = null;
			if (!string.IsNullOrWhiteSpace(category) && data.category.ContainsKey(category))
			{
				src = data.GetCategory(category);
			}
			else
			{
				src = data.GetUnlockPacket();
			}
			if (src == null) { return result; }
			foreach (object o in src)
			{
				string nm = o?.ToString() ?? "";
				if (nm.Length > 0) { names.Add(nm); }
			}
			// ⚠️ 必须按"费用"排序：按名字排会选到贵卡，开局阳光不够 ⇒ plant 静默失败（踩过）
			names.Sort((a, b) =>
			{
				int ca = SafeCost(a), cb = SafeCost(b);
				if (ca != cb) { return ca.CompareTo(cb); }
				return string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
			});

			foreach (string nm in names)
			{
				if (result.Count >= want) { break; }
				try
				{
					// 同一张卡别重复选（宿主自己也会挡，但这里先过滤省一次调用）
					if (result.Contains(nm)) { continue; }
					bank.PacketChooseFromName(nm);
					TowerDefenseInGameSeedBank sb = TowerDefenseManager.Instance?.GetSeedBank();
					if (sb != null && sb.HasPacket(nm)) { result.Add(nm); }
				}
				catch { }
			}
		}
		catch { }
		return result;
	}

	/// <summary>取某张卡的阳光费用（拿不到就当很大，排到后面）。</summary>
	private static int SafeCost(string packetName)
	{
		try
		{
			TowerDefensePacketConfig cfg = TowerDefenseManager.GetPacketConfigReadOnly(packetName);
			if (cfg != null && GodotObject.IsInstanceValid(cfg))
			{
				return cfg.GetCost();
			}
		}
		catch { }
		return int.MaxValue;
	}

	/// <summary>选卡界面的 <c>OnChooseOver</c> 是否已经有人订阅（= ProcessWave 正在等我们）。</summary>
	private static bool ChooseHooked(TowerDefenseBattleFeaturePacketBank bank)
	{
		try
		{
			var field = typeof(TowerDefenseBattleFeaturePacketBank).GetField(
				"OnChooseOver",
				System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public
				| System.Reflection.BindingFlags.NonPublic);
			if (field == null) { return true; }   // 拿不到就不过度阻塞
			if (!(field.GetValue(bank) is Delegate del) || del == null) { return false; }
			return del.GetInvocationList().Length > 0;
		}
		catch
		{
			return true;
		}
	}

	private static string SafeSkip(TowerDefenseBattleFeaturePacketBank bank)
	{
		try { return bank.skipPacketChoose.ToString(); } catch { return "?"; }
	}

	private static int SafePacketNum()
	{
		try { return TowerDefenseManager.Instance?.GetSeedBank()?.packetNum ?? -1; } catch { return -1; }
	}

	// ───────────────────────────────────────────────────────── drag
	internal static AbStatus Drag(AbCtx ctx, AbStep st, ulong now)
	{
		float fx, fy, tx, ty;
		if (!AbJson.TryPoint(st.Args, "from", out fx, out fy) || !AbJson.TryPoint(st.Args, "to", out tx, out ty))
		{
			if (!(AbJson.TryPoint(st.Args, "from", out fx, out fy)))
			{
				return AbOpsScene.Fail(st, "需要 from:[x,y] 与 to:[x,y]（窗口像素）");
			}
			return AbOpsScene.Fail(st, "需要 to:[x,y]（窗口像素）");
		}
		int steps = Math.Max(2, AbJson.Int(st.Args, "steps", 8));
		int step = st.Phase;

		if (st.Phase == 0)
		{
			try
			{
				Input.ParseInputEvent(Motion(new Vector2(fx, fy), Vector2.Zero, false));
				Input.ParseInputEvent(Button(new Vector2(fx, fy), true));
			}
			catch (Exception ex)
			{
				return AbOpsScene.Fail(st, "拖拽按下异常：" + ex.GetBaseException().Message);
			}
			st.Advance(now);
			return AbStatus.Wait;
		}

		if (step <= steps)
		{
			float t = step / (float)steps;
			var p = new Vector2(fx + (tx - fx) * t, fy + (ty - fy) * t);
			var prev = new Vector2(fx + (tx - fx) * ((step - 1) / (float)steps),
				fy + (ty - fy) * ((step - 1) / (float)steps));
			try
			{
				Input.ParseInputEvent(Motion(p, p - prev, pressed: true));
			}
			catch (Exception ex)
			{
				return AbOpsScene.Fail(st, "拖拽移动异常：" + ex.GetBaseException().Message);
			}
			if (step == steps)
			{
				try
				{
					Input.ParseInputEvent(Button(new Vector2(tx, ty), false));
				}
				catch (Exception ex)
				{
					return AbOpsScene.Fail(st, "拖拽抬起异常：" + ex.GetBaseException().Message);
				}
				st.Data["from"] = AbJson.Numbers(new double[] { fx, fy });
				st.Data["to"] = AbJson.Numbers(new double[] { tx, ty });
				st.Data["steps"] = AbJson.V(steps);
				st.Note = "dragged";
				return AbStatus.Done;
			}
			st.Phase = step + 1;
			return AbStatus.Wait;
		}
		st.Note = "dragged";
		return AbStatus.Done;
	}

	// ───────────────────────────────────────────────────────── adventure（原版章节关卡）
	internal static AbStatus Adventure(AbCtx ctx, AbStep st, ulong now)
	{
		int chapter = AbJson.Int(st.Args, "chapter", 1);   // 1 开始
		int level = AbJson.Int(st.Args, "level", 1);       // 1 开始
		string difficulty = AbJson.Str(st.Args, "difficulty");   // 空=读存档设置
		string modeKey = AbJson.Str(st.Args, "modeKey", "Adventure");

		if (st.Phase == 0)
		{
			// ⚠️ 连续两条"开战"脚本会互相干扰：上一局还在战斗里时 ChangeScene 会被宿主丢弃
			//    （战斗 loading 未结束）。所以先回主菜单再开新局。
			// ⚠️ 判据用"当前场景是不是战斗"，别用 InBattleScene()：
			//    切回主菜单后 TowerDefenseManager.CurrentControl 仍旧非 null（未销毁），会漏判（踩过）。
			bool inBattleScene = AbCore.CurrentSceneKey(ctx) == "TowerDefense" || AbCore.BattleReady();
			if (AbJson.Bool(st.Args, "resetBefore", true)
				&& inBattleScene
				&& !AbJson.Bool(st.Args, "_resetDone", false))
			{
				try
				{
					SceneManager.Instance.ChangeScene("MainMenu");
					st.Data["reset"] = AbJson.V(true);
					st.Args["_resetDone"] = AbJson.V(true);
				}
				catch { }
				// ⚠️ 不要 Advance：否则下一帧会从"已到战斗场景"分支直接返回 Done，
				//    结果根本没开新局（踩过：03 脚本因此找不到选卡 Feature）。
				return AbStatus.Wait;
			}
			// 已请求过 reset：等回主菜单再继续往下开新局
			if (AbJson.Bool(st.Args, "_resetDone", false) && AbCore.CurrentSceneKey(ctx) != "MainMenu")
			{
				return now > st.DeadlineMs
					? AbOpsScene.Fail(st, "回主菜单超时（当前=" + AbCore.CurrentSceneKey(ctx) + "）")
					: AbStatus.Wait;
			}
			if (chapter <= 0 || level <= 0)
			{
				return AbOpsScene.Fail(st, "chapter / level 都从 1 开始");
			}
			try
			{
				try { ResourceManager.Instance.RequireFullGameplayResourcesReady("AgentBridge"); } catch { }

				System.Collections.Generic.Dictionary<string, Godot.Collections.Dictionary> levels =
					ResourceManager.Instance.LEVELS;
				if (levels == null || !levels.TryGetValue(modeKey, out Godot.Collections.Dictionary modeDict))
				{
					string keys = "";
					if (levels != null)
					{
						var list = new System.Collections.Generic.List<string>();
						foreach (string k in levels.Keys) { list.Add(k); }
						keys = string.Join("/", list);
					}
					return AbOpsScene.Fail(st, "没有关卡大类 '" + modeKey + "'（可用：" + keys + "）");
				}
				var chapters = (Godot.Collections.Array)modeDict["Chapter"];
				if (chapter > chapters.Count)
				{
					return AbOpsScene.Fail(st, "章节 " + chapter + " 超出范围（共 " + chapters.Count + "）");
				}
				var chapterDict = (Godot.Collections.Dictionary)chapters[chapter - 1];
				var levelList = (Godot.Collections.Array)chapterDict["Level"];
				if (level > levelList.Count)
				{
					return AbOpsScene.Fail(st, "关卡 " + level + " 超出范围（本章共 " + levelList.Count + "）");
				}
				var levelDict = (Godot.Collections.Dictionary)levelList[level - 1];
				var byDiff = (Godot.Collections.Dictionary)levelDict["Level"];
				string diff = string.IsNullOrWhiteSpace(difficulty)
					? GameSaveManager.Instance.GetKeyValue("CurrentDifficult").AsString()
					: difficulty;
				string path = "";
				if (!string.IsNullOrEmpty(diff) && byDiff.ContainsKey(diff))
				{
					path = byDiff[diff].AsString();
				}
				if (string.IsNullOrEmpty(path))
				{
					path = byDiff.ContainsKey("Normal") ? byDiff["Normal"].AsString() : "";
				}
				if (string.IsNullOrEmpty(path))
				{
					return AbOpsScene.Fail(st, "这一章这一关没有可用的关卡资源路径（难度 " + diff + "）");
				}

				TowerDefenseLevelConfig cfg = GD.Load<TowerDefenseLevelConfig>(path);
				if (cfg == null || !GodotObject.IsInstanceValid(cfg))
				{
					return AbOpsScene.Fail(st, "加载关卡资源失败：" + path);
				}
				// 可选：把这份原版关卡转成"新格式 JSON + PRESET 卡槽"，跳过选卡界面直接开打。
				// 做法：TowerDefenseLevelConfig.Export() 本来就产出 Feature/Process 新格式字典，
				//       改掉其中的 PacketBank/PacketPick/SeedBank，再用 TowerDefenseLevelNewConfig 装载。
				// （直接改 cfg.featureData 没用：Init() 会按 data 重建，本轮踩过。）
				// ── 一次性转换：原版 TowerDefenseLevelConfig ⇒ 新格式 TowerDefenseLevelNewConfig
				// 理由：① 直接改 cfg.featureData 会被 Init()/ExportToFeatureProcess() 覆盖；
				//       ② 追加 Feature 与替换 SeedBank 必须落在同一份 JSON 上，否则互相覆盖。
				TowerDefenseLevelBaseConfig chosen = cfg;
				string preset = AbJson.Str(st.Args, "preset");
				string extraFeatures = AbJson.Str(st.Args, "features");
				bool needPreset = !string.IsNullOrWhiteSpace(preset);
				bool needFeatures = !string.IsNullOrWhiteSpace(extraFeatures);
				if (needPreset || needFeatures)
				{
					try
					{
						Godot.Collections.Dictionary exported = cfg.Export();   // 官方产出的 Feature + Process
						var feat = (Godot.Collections.Array)exported["Feature"];
						var have = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
						foreach (Variant item in feat)
						{
							have.Add(item.AsGodotDictionary().GetValueOrDefault("Name", "").AsString());
						}

						if (needFeatures)
						{
							var added = new System.Collections.Generic.List<string>();
							foreach (string one in extraFeatures.Split(','))
							{
								string featureName = one.Trim();
								if (featureName.Length == 0 || have.Contains(featureName)) { continue; }
								feat.Add(new Godot.Collections.Dictionary
								{
									["Name"] = featureName,
									["Data"] = new Godot.Collections.Dictionary(),
								});
								have.Add(featureName);
								added.Add(featureName);
							}
							st.Data["featuresAdded"] = AbJson.V(string.Join(",", added));
						}

						if (needPreset)
						{
							var names = new System.Collections.Generic.List<string>();
							foreach (string one in preset.Split(','))
							{
								string key = one.Trim();
								if (key.Length > 0) { names.Add(key); }
							}
							var bank = new Godot.Collections.Dictionary();
							bank["Method"] = "PRESET";
							bank["ColdDownStart"] = false;
							bank["ColdDownUse"] = true;
							bank["PlantColumn"] = false;
							var packets = new Godot.Collections.Array();
							foreach (string key in names)
							{
								var pkt = new Godot.Collections.Dictionary();
								pkt["PacketName"] = key;
								packets.Add(pkt);
							}
							bank["Packet"] = packets;

							var keep = new Godot.Collections.Array();
							foreach (Variant item in feat)
							{
								var fd = item.AsGodotDictionary();
								string nm = fd.GetValueOrDefault("Name", "").AsString();
								// ⚠️ 只替换 SeedBank：PacketBank 才是"把卡塞进卡槽"的执行者
								//    （TowerDefenseBattleFeaturePacketBank.PacketBankInit 的 PRESET 分支），
								//    删掉它 ⇒ seedBank.packetList 永远为空（踩过）。
								if (nm == "SeedBank") { continue; }
								keep.Add(fd);
							}
							keep.Add(new Godot.Collections.Dictionary { ["Name"] = "SeedBank", ["Data"] = bank });
							feat = keep;
							st.Data["preset"] = AbJson.V(string.Join(",", names));
						}

						exported["Feature"] = feat;
						var j = new Json();
						if (j.Parse(Json.Stringify(exported)) == Error.Ok)
						{
							var newCfg = new TowerDefenseLevelNewConfig { data = j };
							if (string.IsNullOrWhiteSpace(newCfg.name)) { newCfg.name = cfg.name; }
							chosen = newCfg;
							st.Data["converted"] = AbJson.V(true);
						}
					}
					catch (Exception ex)
					{
						st.Data["convertError"] = AbJson.V(ex.GetBaseException().Message);
					}
				}

				TowerDefenseManager.Instance.currentLevelConfig = chosen;
				Global.Instance.currentLevelChoose = modeKey;
				Global.Instance.currentChapterId = chapter - 1;
				Global.Instance.currentLevelId = level - 1;
				Global.Instance.enterLevelMode = AbJson.Str(st.Args, "enterMode", "LevelChoose");
				st.Data["modeKey"] = AbJson.V(modeKey);
				st.Data["chapter"] = AbJson.V(chapter);
				st.Data["level"] = AbJson.V(level);
				st.Data["difficulty"] = AbJson.V(diff);
				st.Data["path"] = AbJson.V(path);
				st.Data["levelName"] = AbJson.V(cfg.name ?? "");
				SceneManager.Instance.ChangeScene("TowerDefense");
			}
			catch (Exception ex)
			{
				return AbOpsScene.Fail(st, "直达原版关卡异常：" + ex.GetBaseException().Message);
			}
			st.Advance(now);
			return AbStatus.Wait;
		}

		if (AbCore.CurrentSceneKey(ctx) == "TowerDefense")
		{
			st.Note = AbCore.BattleReady() ? "battle-running" : "battle-scene（可能还在开场/选卡）";
			return AbStatus.Done;
		}
		return now > st.DeadlineMs
			? AbOpsScene.Fail(st, "等待战斗场景超时（当前=" + AbCore.CurrentSceneKey(ctx) + "）")
			: AbStatus.Wait;
	}

	// ───────────────────────────────────────────────────────── 事件构造
	private static InputEventMouseButton Button(Vector2 pos, bool pressed)
	{
		return new InputEventMouseButton
		{
			ButtonIndex = MouseButton.Left,
			Pressed = pressed,
			Position = pos,
			GlobalPosition = pos,
			DoubleClick = false,
			Device = 0,
			ButtonMask = pressed ? MouseButtonMask.Left : (MouseButtonMask)0,
		};
	}

	private static InputEventMouseMotion Motion(Vector2 pos, Vector2 rel, bool pressed = false)
	{
		return new InputEventMouseMotion
		{
			Position = pos,
			GlobalPosition = pos,
			Relative = rel,
			Device = 0,
			ButtonMask = pressed ? MouseButtonMask.Left : (MouseButtonMask)0,
		};
	}
}
