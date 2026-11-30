using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Nodes;
using Godot;
using PVZHE.ModEditor.ModSystem;

/// <summary>战斗内操作：卡槽、种植、铲子、手套、关卡 JSON 直达。</summary>
internal static class AbOpsBattle
{
	// ───────────────────────────────────────────────────────── 取槽位
	private static TowerDefenseInGameSeedBank SeedBank()
	{
		try
		{
			return TowerDefenseManager.Instance?.GetSeedBank();
		}
		catch
		{
			return null;
		}
	}

	private static Godot.Collections.Array<TowerDefenseInGamePacketShow> Slots()
	{
		try
		{
			return TowerDefenseManager.Instance?.GetSeedBankList();
		}
		catch
		{
			return null;
		}
	}

	private static string CardKey(TowerDefenseInGamePacketShow card)
	{
		try
		{
			return card?.config?.saveKey ?? "";
		}
		catch
		{
			return "";
		}
	}

	/// <summary>卡片对应的角色名（植物/僵尸的 name）。多路兜底：config.name → characterConfig.name → saveKey。</summary>
	private static string CardCharacterName(TowerDefenseInGamePacketShow card)
	{
		try
		{
			if (card?.config == null) { return ""; }
			try
			{
				// TowerDefensePacketConfig.name 是卡牌展示名（中文名），最直观
				string n = card.config.name;
				if (!string.IsNullOrEmpty(n)) { return n; }
			}
			catch { }
			try
			{
				string n = card.config.characterConfig?.name;
				if (!string.IsNullOrEmpty(n)) { return n; }
			}
			catch { }
			try { return card.config.saveKey ?? ""; } catch { }
		}
		catch { }
		return "";
	}

	/// <summary>
	/// 卡片在"可见那套容器"里的窗口像素矩形。
	/// ⚠️ 某些时刻（切卡组、刚开局）卡片自己还没进可见容器，`IsVisibleInTree()` 为 false，
	/// 此时它的 `GetScreenTransform()` 是隐藏容器（手机预设布局）的变换，坐标完全不能用。
	/// 这里退一步：拿**卡槽容器**（TowerDefenseInGamePacketBank）里同序号的槽位矩形来当参考。
	/// 实在拿不到就返回空矩形（w/h=0），外部据此知道"这格没有可靠坐标"。
	/// </summary>
	private static Rect2 CardWindowRectFromBank(TowerDefenseInGamePacketShow card)
	{
		try
		{
			// 卡片自己的 global_rect 在隐藏容器里没意义，改用父链上可见的那个祖先的变换
			Node n = card;
			int guard = 0;
			while (n != null && guard++ < 32)
			{
				if (n is CanvasItem ci && ci.IsVisibleInTree())
				{
					break;
				}
				n = n.GetParent();
			}
			if (n is Control visibleAncestor && GodotObject.IsInstanceValid(visibleAncestor))
			{
				Rect2 ar = AbCore.WindowRect(visibleAncestor);
				if (ar.Size.X > 1 && ar.Size.Y > 1)
				{
					return ar;
				}
			}
		}
		catch { }
		return new Rect2();
	}

	// ───────────────────────────────────────────────────────── plant
	/// <summary>批量展开失败时附在报错后面的一句话（静态字段由 AgentBridgeEntry.ExpandBatch 写入）。</summary>
	private static string BatchHint()
	{
		string why = AgentBridgeEntry.LastBatchError;
		return string.IsNullOrEmpty(why) ? "" : "（批量 items 展开失败：" + why + "）";
	}
	internal static AbStatus Plant(AbCtx ctx, AbStep st, ulong now)
	{
		string batchErr = AbJson.Str(st.Args, "_batchError");
		if (!string.IsNullOrEmpty(batchErr))
		{
			return AbOpsScene.Fail(st, batchErr);
		}
		if (!AbCore.BattleReady())
		{
			return AbOpsScene.Fail(st, "当前不在战斗运行态（battleReady=false）");
		}
		int slot = AbJson.Int(st.Args, "slot", 0);
		int row = AbJson.Int(st.Args, "row", 0);
		int col = AbJson.Int(st.Args, "col", 0);
		bool free = AbJson.Bool(st.Args, "free", false);
		bool useSun = AbJson.Bool(st.Args, "useSun", true);
		if (slot <= 0 || row <= 0 || col <= 0)
		{
			if (st.Args.ContainsKey("items"))
			{
				return AbOpsScene.Fail(st, "items 里的这一项没给出有效坐标"
					+ "（对象写法要 {slot,row,col}；数组写法要 [slot,row,col]）；"
					+ "当前 slot=" + slot + " row=" + row + " col=" + col);
			}
			return AbOpsScene.Fail(st, "需要 slot / row / col（slot 从 1 开始，row/col 也是 1 开始；X=列 Y=行）"
				+ BatchHint());
		}

		Godot.Collections.Array<TowerDefenseInGamePacketShow> slots = Slots();
		if (slots == null || slots.Count == 0)
		{
			string diag = "";
			try
			{
				TowerDefenseBattleFeatureSeedBank feat = TowerDefenseManager.Instance?.GetSeedBankFeature();
				if (feat == null || !GodotObject.IsInstanceValid(feat))
				{
					diag = "seedBankFeature=null";
				}
				else
				{
					int cfgCount = feat.config?.packetList?.Count ?? -1;
					diag = "method=" + (feat.config != null ? feat.config.method.ToString() : "?")
						+ " configPackets=" + cfgCount
						+ " seedBankVisible=" + (feat.seedBank != null && GodotObject.IsInstanceValid(feat.seedBank) && feat.seedBank.Visible)
						+ " hasGameStarted=" + (feat.seedBank != null && GodotObject.IsInstanceValid(feat.seedBank) && feat.seedBank.hasGameStarted)
						+ " uiPacketNum=" + (feat.seedBank != null && GodotObject.IsInstanceValid(feat.seedBank) ? feat.seedBank.packetNum : -1);
				}
			}
			catch (Exception ex) { diag = "diagErr:" + ex.GetBaseException().Message; }
			st.Data["seedBankDiag"] = AbJson.V(diag);
			return AbOpsScene.Fail(st, "拿不到卡槽（" + diag + "）");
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

		var grid = new Vector2I(col, row);   // ★ X=列，Y=行
		bool inGrid;
		try
		{
			inGrid = TowerDefenseManager.Instance.CheckMapGridPosIn(grid);
		}
		catch
		{
			inGrid = false;
		}
		if (!inGrid)
		{
			return AbOpsScene.Fail(st, "格子越界 (" + col + "," + row + ")");
		}

		try
		{
			st.Data["slot"] = AbJson.V(slot);
			st.Data["card"] = AbJson.V(CardKey(card));
			st.Data["cost"] = AbJson.V(card.itemCost);
			st.Data["coldDownOpen"] = AbJson.V(card.coldDownOpen);
			st.Data["gridPos"] = AbJson.Numbers(new double[] { col, row });
		}
		catch { }

		long sun = -1;
		try { sun = TowerDefenseManager.Instance.GetSun(); } catch { }
		st.Data["sun"] = AbJson.V(sun);
		try { st.Data["cost"] = AbJson.V(card.itemCost); } catch { }

		TowerDefenseCharacter spawned = null;
		string tried = "";
		try
		{
			if (free || AbJson.Bool(st.Args, "ignoreAlive", false))
			{
				// 纯生成：不扣阳光、不进冷却。先按最保守的调，再逐级放宽（结果里记下哪一档成功）。
				tried = "config.Plant(grid)";
				spawned = card.config.Plant(grid);
				if (spawned == null)
				{
					tried = "config.Plant(grid, skipPlacementCheck:true)";
					spawned = card.config.Plant(grid, true, false, default, true);
				}
				if (spawned == null)
				{
					tried = "config.Plant(grid, noLimit:true, skipPlacementCheck:true)";
					spawned = card.config.Plant(grid, true, true, default, true);
				}
				if (spawned == null)
				{
					// 宽占地卡（伞/南瓜类）走的是私有 PlantFootprint —— 反射调用
					tried = "card.PlantFootprint(grid) [反射]";
					spawned = InvokeFootprint(card, grid, true);
				}
			}
			else
			{
				if (card.coldDownOpen && !AbJson.Bool(st.Args, "ignoreCooldown", false))
				{
					return AbOpsScene.Fail(st, "卡还在冷却（coldDownOpen=true，剩余 " + card.coldDownTimer.ToString("0.0") + "s）");
				}
				if (!card.alive)
				{
					// 诊断：alive=false 只可能来自「阳光不够」或「需要底座/覆盖物」两条，
					// 把关键数值一起回传，省得再猜。
					st.Data["aliveFalse"] = AbJson.V(true);
					st.Data["hint"] = AbJson.V("alive=false：阳光=" + sun + " 费用=" + card.itemCost
						+ "；可加 free:true 或 ignoreAlive:true 走纯生成");
					return AbOpsScene.Fail(st, "卡当前不可用（alive=false）；阳光=" + sun + " 费用=" + card.itemCost);
				}
				tried = "card.Plant(grid, useSun:" + useSun + ")";
				spawned = card.Plant(grid, useSun, true);
			}
		}
		catch (Exception ex)
		{
			return AbOpsScene.Fail(st, "种植异常（" + tried + "）：" + ex.GetBaseException().Message);
		}
		st.Data["tried"] = AbJson.V(tried);

		if (spawned == null || !GodotObject.IsInstanceValid(spawned))
		{
			string diag = "cell=";
			try
			{
				TowerDefenseCellInstance c = TowerDefenseManager.GetMapCell(grid);
				diag += (c != null && GodotObject.IsInstanceValid(c)) ? "ok" : "null";
				if (c != null && GodotObject.IsInstanceValid(c))
				{
					diag += " canPacketPlant=" + c.CanPacketPlant(card.config);
				}
			}
			catch (Exception ex) { diag += "err:" + ex.GetBaseException().Message; }
			st.Data["diagnostics"] = AbJson.V(diag);
			return AbOpsScene.Fail(st, "种植未生成角色（" + tried + "）；" + diag);
		}
		try
		{
			st.Data["character"] = AbJson.V(spawned.config != null ? spawned.config.name : spawned.GetType().Name);
			st.Data["characterGridPos"] = AbJson.Numbers(new double[] { spawned.gridPos.X, spawned.gridPos.Y });
			st.Data["hp"] = AbJson.V(spawned.instance != null ? spawned.instance.hitpoints : 0);
		}
		catch { }
		st.Note = free ? "spawned-free" : "planted";
		return AbStatus.Done;
	}

	// ───────────────────────────────────────────────────────── shovel
	internal static AbStatus Shovel(AbCtx ctx, AbStep st, ulong now)
	{
		string batchErr = AbJson.Str(st.Args, "_batchError");
		if (!string.IsNullOrEmpty(batchErr))
		{
			return AbOpsScene.Fail(st, batchErr);
		}
		if (!AbCore.BattleReady())
		{
			return AbOpsScene.Fail(st, "当前不在战斗运行态（battleReady=false）");
		}
		int row = AbJson.Int(st.Args, "row", 0);
		int col = AbJson.Int(st.Args, "col", 0);
		double pct = AbJson.Num(st.Args, "percentage", 0.5);
		if (row <= 0 || col <= 0)
		{
			return AbOpsScene.Fail(st, "需要 row / col（1 开始）");
		}
		var grid = new Vector2I(col, row);

		ShovelConfig cfg = null;
		try
		{
			TowerDefenseControlNew ctrl = TowerDefenseManager.CurrentControl;
			if (ctrl != null && GodotObject.IsInstanceValid(ctrl))
			{
				if (ctrl.GetFeature("Shovel") is TowerDefenseBattleFeatureShovel feat && feat != null)
				{
					if (feat.shovelManager != null && GodotObject.IsInstanceValid(feat.shovelManager))
					{
						feat.shovelManager.ResolveShovel();
						cfg = feat.shovelManager.shovelConfig;
					}
				}
			}
		}
		catch { }
		if (cfg == null)
		{
			return AbOpsScene.Fail(st, "拿不到 ShovelConfig（本关没有铲子 Feature？）");
		}

		TowerDefenseCellInstance cell;
		try
		{
			cell = TowerDefenseManager.GetMapCell(grid);
		}
		catch (Exception ex)
		{
			return AbOpsScene.Fail(st, "取格子异常：" + ex.GetBaseException().Message);
		}
		if (cell == null || !GodotObject.IsInstanceValid(cell))
		{
			return AbOpsScene.Fail(st, "格子不存在 (" + col + "," + row + ")");
		}

		string wantCharacter = AbJson.Str(st.Args, "character");
		if (!string.IsNullOrEmpty(wantCharacter))
		{
			// 指定名字：直接对它执行铲子事件，不依赖 percentage 分层
			TowerDefenseCharacter hit = null;
			try
			{
				List<TowerDefenseCharacter> list = cell.GetCharacterList();
				if (list != null)
				{
					foreach (TowerDefenseCharacter ch in list)
					{
						if (ch != null && GodotObject.IsInstanceValid(ch) && ch.config != null
						    && string.Equals(ch.config.name, wantCharacter, StringComparison.OrdinalIgnoreCase))
						{
							hit = ch;
							break;
						}
					}
				}
			}
			catch { }
			if (hit == null)
			{
				return AbOpsScene.Fail(st, "该格没有名为 '" + wantCharacter + "' 的角色");
			}
			int before0 = 0, after0 = 0;
			try { before0 = cell.GetCharacterList()?.Count ?? 0; } catch { }
			try
			{
				cfg.Execute(hit);
				hit.EmitDestroy();
				cell.ClearEmpty();
			}
			catch (Exception ex)
			{
				return AbOpsScene.Fail(st, "定向铲除异常：" + ex.GetBaseException().Message);
			}
			try { after0 = cell.GetCharacterList()?.Count ?? 0; } catch { }
			st.Data["target"] = AbJson.V(wantCharacter);
			st.Data["before"] = AbJson.V(before0);
			st.Data["after"] = AbJson.V(after0);
			st.Note = "shoveled-by-name";
			return AbStatus.Done;
		}

		bool can;
		try
		{
			can = cell.CanShovel(pct, cfg);
		}
		catch
		{
			can = true;   // 判据异常就别拦，交给 Shovel 自己兜
		}
		if (!can)
		{
			return AbOpsScene.Fail(st, "该格没有可铲目标（percentage=" + pct + "）");
		}

		int before = 0;
		try
		{
			before = cell.GetCharacterList()?.Count ?? 0;
		}
		catch { }
		try
		{
			cell.Shovel(cfg, pct);
		}
		catch (Exception ex)
		{
			return AbOpsScene.Fail(st, "Shovel 异常：" + ex.GetBaseException().Message);
		}
		int after = before;
		try
		{
			after = cell.GetCharacterList()?.Count ?? 0;
		}
		catch { }
		st.Data["before"] = AbJson.V(before);
		st.Data["after"] = AbJson.V(after);
		st.Data["gridPos"] = AbJson.Numbers(new double[] { col, row });
		st.Note = after < before ? "shoveled" : "called(未观察到数量变化，可能铲的是附着层)";
		return AbStatus.Done;
	}

	// ───────────────────────────────────────────────────────── glove
	internal static AbStatus Glove(AbCtx ctx, AbStep st, ulong now)
	{
		if (!AbCore.BattleReady())
		{
			return AbOpsScene.Fail(st, "当前不在战斗运行态（battleReady=false）");
		}
		int fromRow = AbJson.Int(st.Args, "fromRow", 0);
		int fromCol = AbJson.Int(st.Args, "fromCol", 0);
		int toRow = AbJson.Int(st.Args, "toRow", 0);
		int toCol = AbJson.Int(st.Args, "toCol", 0);
		if (fromRow <= 0 || fromCol <= 0 || toRow <= 0 || toCol <= 0)
		{
			return AbOpsScene.Fail(st, "需要 fromRow / fromCol / toRow / toCol（1 开始）");
		}
		var from = new Vector2I(fromCol, fromRow);
		var to = new Vector2I(toCol, toRow);

		TowerDefenseBattleFeatureGlove feat;
		try
		{
			feat = TowerDefenseManager.Instance?.GetGloveFeature();
		}
		catch
		{
			feat = null;
		}
		if (feat == null || !GodotObject.IsInstanceValid(feat))
		{
			return AbOpsScene.Fail(st, "本关没有手套 Feature");
		}

		TowerDefenseCellInstance fromCell;
		TowerDefenseCellInstance toCell;
		try
		{
			fromCell = TowerDefenseManager.GetMapCell(from);
			toCell = TowerDefenseManager.GetMapCell(to);
		}
		catch (Exception ex)
		{
			return AbOpsScene.Fail(st, "取格子异常：" + ex.GetBaseException().Message);
		}
		if (fromCell == null || !GodotObject.IsInstanceValid(fromCell))
		{
			return AbOpsScene.Fail(st, "起点格子不存在");
		}
		if (toCell == null || !GodotObject.IsInstanceValid(toCell))
		{
			return AbOpsScene.Fail(st, "终点格子不存在");
		}

		TowerDefenseCharacter target = null;
		string wantName = AbJson.Str(st.Args, "character");
		int wantIndex = AbJson.Int(st.Args, "index", 0);   // 0 = 第一个
		try
		{
			List<TowerDefenseCharacter> list = fromCell.GetCharacterList();
			if (list != null)
			{
				int seen = 0;
				foreach (TowerDefenseCharacter ch in list)
				{
					if (ch == null || !GodotObject.IsInstanceValid(ch)) { continue; }
					if (!string.IsNullOrEmpty(wantName))
					{
						string cfgName = ch.config != null ? ch.config.name : "";
						if (!string.Equals(cfgName, wantName, StringComparison.OrdinalIgnoreCase)) { continue; }
					}
					if (seen++ < wantIndex) { continue; }
					target = ch;
					break;
				}
			}
		}
		catch { }
		if (target == null)
		{
			return AbOpsScene.Fail(st, "起点格子没有植物/角色");
		}

		if (st.Phase == 0)
		{
			try
			{
				if (!feat.glovePick)
				{
					feat.PickGlove(true);
				}
				feat.SelectCharacter(target, fromCell, from);
			}
			catch (Exception ex)
			{
				return AbOpsScene.Fail(st, "拿起异常：" + ex.GetBaseException().Message);
			}
			st.Data["picked"] = AbJson.V(target.config != null ? target.config.name : target.GetType().Name);
			st.Advance(now);
			return AbStatus.Wait;   // 下一帧再放，给宿主状态机一帧
		}

		// 目标格能不能放？不能就按行/列扫一个能放的格子（并把实际落点写回结果）
		bool canMove = true;
		try { canMove = toCell.CanMoveCharacterHere(target); } catch { }
		st.Data["targetCanMove"] = AbJson.V(canMove);
		if (!canMove)
		{
			Vector2I found = new Vector2I(-1, -1);
			try
			{
				Vector2I num = TowerDefenseManager.Instance.gridNum;
				for (int r = 1; r <= num.Y && found.X < 0; r++)
				{
					for (int c = 1; c <= num.X; c++)
					{
						var cand = new Vector2I(c, r);
						TowerDefenseCellInstance cc = TowerDefenseManager.GetMapCell(cand);
						if (cc != null && GodotObject.IsInstanceValid(cc) && cc.CanMoveCharacterHere(target))
						{
							found = cand;
							toCell = cc;
							break;
						}
					}
				}
			}
			catch { }
			if (found.X < 0)
			{
				try { feat.ClearPickedState(); } catch { }
				return AbOpsScene.Fail(st, "目标格不可放，且全图找不到可放的格子");
			}
			to = found;
			st.Data["fallbackGridPos"] = AbJson.Numbers(new double[] { to.X, to.Y });
		}

		try
		{
			feat.PlaceCharacter(toCell, to);
		}
		catch (Exception ex)
		{
			return AbOpsScene.Fail(st, "放下异常：" + ex.GetBaseException().Message);
		}
		Vector2I nowGrid = target.gridPos;
		st.Data["characterGridPos"] = AbJson.Numbers(new double[] { nowGrid.X, nowGrid.Y });
		try { feat.ClearPickedState(); } catch { }
		if (nowGrid == to)
		{
			st.Note = "moved";
			return AbStatus.Done;
		}
		return AbOpsScene.Fail(st, "放下未生效（目标格不可放？当前=" + nowGrid.X + "," + nowGrid.Y + "）");
	}

	// ───────────────────────────────────────────────────────── level（外部 JSON 直达战斗）
	internal static AbStatus Level(AbCtx ctx, AbStep st, ulong now)
	{
		string file = AbJson.Str(st.Args, "file");
		string inline = AbJson.Str(st.Args, "json");
		string mode = AbJson.Str(st.Args, "mode", "Sandbox");

		if (st.Phase == 0)
		{
			string text = inline;
			string resolved = "";
			if (string.IsNullOrEmpty(text))
			{
				if (string.IsNullOrWhiteSpace(file))
				{
					return AbOpsScene.Fail(st, "需要 file（关卡 JSON 的绝对路径）或 json（内联对象字符串）");
				}
				resolved = file.Trim().Trim('"');
				if (!Path.IsPathRooted(resolved))
				{
					// 相对路径按桥目录的 inbox 解析，方便 agent 把 json 和命令放一起
					resolved = Path.Combine(ctx.Fs.Inbox, resolved);
				}
				try
				{
					text = File.ReadAllText(resolved);
				}
				catch (Exception ex)
				{
					return AbOpsScene.Fail(st, "读关卡文件失败：" + ex.GetBaseException().Message);
				}
			}
			if (string.IsNullOrWhiteSpace(text))
			{
				return AbOpsScene.Fail(st, "关卡文件为空");
			}

			var json = new Json();
			Error err = json.Parse(text);
			if (err != Error.Ok)
			{
				return AbOpsScene.Fail(st, "关卡 JSON 解析失败：" + json.GetErrorMessage());
			}
			TowerDefenseLevelNewConfig cfg;
			try
			{
				cfg = new TowerDefenseLevelNewConfig { data = json };
			}
			catch (Exception ex)
			{
				return AbOpsScene.Fail(st, "构造关卡配置失败：" + ex.GetBaseException().Message);
			}
			if (string.IsNullOrWhiteSpace(cfg.name))
			{
				// 关卡名是进度/身份的键；为空时给一个稳定的临时名，避免宿主跳过整段流程
				try { cfg.name = "AgentBridgeLevel"; } catch { }
			}
			try
			{
				if (!XWModLevelValidation.Validate(cfg, out string verr))
				{
					return AbOpsScene.Fail(st, "关卡校验未通过：" + verr);
				}
			}
			catch (Exception ex)
			{
				ctx.Warn("关卡校验异常（继续尝试启动）：" + ex.GetBaseException().Message);
			}

			try
			{
				TowerDefenseManager.Instance.currentLevelConfig = cfg;
				Global.Instance.currentLevelId = 0;
				Global.Instance.enterLevelMode = mode;
				SceneManager.Instance.ChangeScene("TowerDefense");
			}
			catch (Exception ex)
			{
				return AbOpsScene.Fail(st, "启动战斗失败：" + ex.GetBaseException().Message);
			}
			st.Data["levelName"] = AbJson.V(cfg.name ?? "");
			st.Data["levelDisplayName"] = AbJson.V(cfg.levelName ?? "");
			st.Data["mode"] = AbJson.V(mode);
			st.Data["file"] = AbJson.V(resolved);
			st.Advance(now);
			return AbStatus.Wait;
		}

		// 等战斗场景真的进来（不要求 isGameRunning：选卡关会停在选卡阶段）
		if (AbCore.CurrentSceneKey(ctx) == "TowerDefense")
		{
			st.Note = AbCore.BattleReady() ? "battle-running" : "battle-scene（可能还在选卡/开场）";
			return AbStatus.Done;
		}
		return now > st.DeadlineMs ? AbOpsScene.Fail(st, "等待战斗场景超时（当前=" + AbCore.CurrentSceneKey(ctx) + "）") : AbStatus.Wait;
	}

	/// <summary>反射调 <c>TowerDefenseInGamePacketShow.PlantFootprint(Vector2I, bool, bool)</c>（私有）。</summary>
	private static TowerDefenseCharacter InvokeFootprint(TowerDefenseInGamePacketShow card,
		Vector2I gridPos, bool useSun)
	{
		try
		{
			var m = typeof(TowerDefenseInGamePacketShow).GetMethod(
				"PlantFootprint",
				System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
			if (m == null) { return null; }
			object r = m.Invoke(card, new object[] { gridPos, useSun, true });
			return r as TowerDefenseCharacter;
		}
		catch
		{
			return null;
		}
	}

	// ───────────────────────────────────────────────────────── dump cards
	internal static AbStatus DumpCards(AbCtx ctx, AbStep st)
	{
		var arr = new JsonArray();
		Godot.Collections.Array<TowerDefenseInGamePacketShow> slots = Slots();
		TowerDefenseInGameSeedBank bank = SeedBank();
		try
		{
			if (bank != null && GodotObject.IsInstanceValid(bank))
			{
				st.Data["hasGameStarted"] = AbJson.V(bank.hasGameStarted);
				st.Data["packetNum"] = AbJson.V(bank.packetNum);
			}
		}
		catch { }
		if (slots != null)
		{
			// 卡片挂在两套容器里：PC = pcPacketContainer，手机 = mobilePacketContainer，
			// 只有一套是可见的（另一套 Visible=false 且坐标是"手机预设"的坐标）。
			// 以前的 WindowRect(card) 会取到隐藏那套的坐标 ⇒ PC 上 rect 全错（指到栅栏）。
			// 这里优先用"卡片自己在树里可见"的那套算坐标。
			for (int i = 0; i < slots.Count; i++)
			{
				TowerDefenseInGamePacketShow card = slots[i];
				if (card == null || !GodotObject.IsInstanceValid(card))
				{
					continue;
				}
				var o = new JsonObject { ["slot"] = AbJson.V(i + 1) };
				try
				{
					o["key"] = AbJson.V(card.config != null ? card.config.saveKey : "");
					o["character"] = AbJson.V(CardCharacterName(card));
					o["cost"] = AbJson.V(card.itemCost);
					o["cooldown"] = AbJson.V(card.coldDown);
					o["cooldownLeft"] = AbJson.V(card.coldDownTimer);
					o["coolingDown"] = AbJson.V(card.coldDownOpen);
					o["alive"] = AbJson.V(card.alive);
					o["locked"] = AbJson.V(card.@lock);
					o["start"] = AbJson.V(card.start);
					o["onlyDraw"] = AbJson.V(card.onlyDraw);
					o["selected"] = AbJson.V(card.select);
					o["ready"] = AbJson.V(card.alive && !card.coldDownOpen && !card.@lock && !card.onlyDraw);
					// 卡片自身是否在可见的那套容器里（隐藏那套的坐标不可用）
					bool vis = false;
					try { vis = card.IsVisibleInTree(); } catch { }
					o["visible"] = AbJson.V(vis);
					// 三种算法都报出来：ScrollContainer 里的卡片用 GetScreenTransform() 会偏，
					// 而 GetGlobalRect()×finalTransform 与截图对得上（实测 2026-11-28）。
					Rect2 rectScreen = new Rect2();
					Rect2 rectGlobal = new Rect2();
					try { rectScreen = AbCore.WindowRect(card); } catch { }
					try
					{
						Rect2 g = card.GetGlobalRect();
						Vector2 scale = new Vector2(1f, 1f);
						Vector2 origin = Vector2.Zero;
						try
						{
							Transform2D ft = ctx.Tree.Root.GetFinalTransform();
							scale = ft.Scale;
							origin = ft.Origin;
						}
						catch { }
						rectGlobal = new Rect2(
							new Vector2(g.Position.X * scale.X + origin.X, g.Position.Y * scale.Y + origin.Y),
							new Vector2(g.Size.X * scale.X, g.Size.Y * scale.Y));
					}
					catch { }
					Rect2 wr = rectGlobal.Size.X > 1 && rectGlobal.Size.Y > 1 ? rectGlobal : rectScreen;
					// ⚠️ 卡片在开局/换卡组时有滑入动画，期间坐标可能是负数或屏幕外
					//    （实测刚开战瞬间 slot1 rect = [-327, -43.5]）。这种 rect 不能拿去点，
					//    外部必须能看出来 ⇒ 给 rectUsable 标记。
					bool usable = wr.Size.X > 1 && wr.Size.Y > 1
						&& wr.Position.X >= -1 && wr.Position.Y >= -1
						&& wr.Position.X < 4000 && wr.Position.Y < 4000;
					o["rectUsable"] = AbJson.V(usable);
					o["rect"] = AbJson.Numbers(new[]
					{
						(double)wr.Position.X, (double)wr.Position.Y, (double)wr.Size.X, (double)wr.Size.Y,
					});
					o["center"] = AbJson.Numbers(new[]
					{
						(double)(wr.Position.X + wr.Size.X / 2f), (double)(wr.Position.Y + wr.Size.Y / 2f),
					});
					// 诊断：原始两种算法的结果（排查"坐标对不上截图"时看这个）
					o["rectScreen"] = AbJson.Numbers(new[]
					{
						(double)rectScreen.Position.X, (double)rectScreen.Position.Y,
						(double)rectScreen.Size.X, (double)rectScreen.Size.Y,
					});
					try
					{
						Rect2 g = card.GetGlobalRect();
						o["globalRect"] = AbJson.Numbers(new[]
						{
							(double)g.Position.X, (double)g.Position.Y, (double)g.Size.X, (double)g.Size.Y,
						});
					}
					catch { }
				}
				catch { }
				arr.Add(o);
			}
		}
		st.Data["slots"] = arr;
		// v0.1.4：统一探针口径 —— 卡槽也是"带上限/可能为空"的清单，
		// 外部要知道"到底有几张卡、有没有卡片因为引擎对象失效被跳过"。
		st.Data["count"] = AbJson.V(arr.Count);
		st.Data["truncated"] = AbJson.V(false);
		if (slots == null || slots.Count == 0)
		{
			st.Data["slotsCount"] = AbJson.V(0);
			st.Note = "no-slots（不在战斗或卡槽还没建好）";
		}
		else
		{
			st.Data["slotsCount"] = AbJson.V(slots.Count);
			if (arr.Count < slots.Count)
			{
				st.Data["skipped"] = AbJson.V(slots.Count - arr.Count);
			}
		}
		return AbStatus.Done;
	}

	// ───────────────────────────────────────────────────────── dump grid
	internal static AbStatus DumpGrid(AbCtx ctx, AbStep st)
	{
		try
		{
			TowerDefenseManager mgr = TowerDefenseManager.Instance;
			if (mgr == null)
			{
				return AbOpsScene.Fail(st, "TowerDefenseManager 不可用");
			}
			Vector2I num = mgr.gridNum;
			st.Data["gridNum"] = AbJson.Numbers(new double[] { num.X, num.Y });
			Vector2 size = mgr.GetMapGridSize();
			Vector2 begin = mgr.GetMapGridBeginPos();
			st.Data["gridSize"] = AbJson.Numbers(new double[] { size.X, size.Y });
			st.Data["gridBeginPos"] = AbJson.Numbers(new double[] { begin.X, begin.Y });
			double sun = 0;
			try { sun = mgr.GetSun(); } catch { }
			st.Data["sun"] = AbJson.V(sun);

			// 给几个采样格：视口坐标 + 窗口坐标（截图坐标系），方便 AI 直接点/放
			var samples = new JsonArray();
			int[][] picks =
			{
				new[] { 1, 1 },
				new[] { 1, Math.Max(1, num.X) },
				new[] { Math.Max(1, num.Y), 1 },
				new[] { Math.Max(1, num.Y), Math.Max(1, num.X) },
				new[] { Math.Max(1, num.Y / 2), Math.Max(1, num.X / 2) },
			};
			foreach (int[] pick in picks)
			{
				int col = pick[1];
				int row = pick[0];
				var gp = new Vector2I(col, row);
				Vector2 vpos = mgr.GetMapCellPosCenter(gp);
				// ⚠️ 格子中心是**世界/画布坐标**，不能直接当视口坐标乘 finalTransform
				//    （实测那样算会整体偏 ~27px）。用 mapControl 的 canvas 变换换算。
				CanvasItem mc = AbCore.MapControl();
				Vector2 wpos = AbCore.WorldToWindow(ctx, vpos, mc);
				Vector2 vposViewport = vpos;
				try
				{
					if (mc != null) { vposViewport = mc.GetGlobalTransformWithCanvas() * vpos; }
				}
				catch { }
				samples.Add(new JsonObject
				{
					["col"] = AbJson.V(col),
					["row"] = AbJson.V(row),
					["world"] = AbJson.Numbers(new[] { (double)vpos.X, (double)vpos.Y }),
					["viewport"] = AbJson.Numbers(new[] { (double)vposViewport.X, (double)vposViewport.Y }),
					["window"] = AbJson.Numbers(new[] { (double)wpos.X, (double)wpos.Y }),
				});
			}
			st.Data["samples"] = samples;
			// v0.1.4：grid 的 samples 是固定 5 个采样点，永远不会被截断；
			// 显式写 truncated=false，让外部"看一个字段就够"，不必按 op 记差异。
			st.Data["count"] = AbJson.V(samples.Count);
			st.Data["truncated"] = AbJson.V(false);
			return AbStatus.Done;
		}
		catch (Exception ex)
		{
			return AbOpsScene.Fail(st, "grid 探针异常：" + ex.GetBaseException().Message);
		}
	}
}
