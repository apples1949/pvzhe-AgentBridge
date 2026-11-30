using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using Godot;

/// <summary>探针/查询类 op：可用键清单、节点详情、卡片可用性等待。</summary>
internal static class AbOpsProbe
{
	/// <summary>列出可用的植物/僵尸键（供 agent 拼关卡 JSON、挑槽位）。</summary>
	internal static AbStatus Keys(AbCtx ctx, AbStep st, ulong now)
	{
		string kind = (AbJson.Str(st.Args, "kind", "plant") ?? "plant").ToLowerInvariant();
		int limit = Math.Max(1, AbJson.Int(st.Args, "limit", 400));
		var list = new List<string>();
		try
		{
			System.Collections.Generic.Dictionary<string, Resource> packets =
				ResourceManager.Instance.TOWERDEFENSE_PACKETS;
			if (packets == null)
			{
				return AbOpsScene.Fail(st, "资源未就绪（TOWERDEFENSE_PACKETS 为空）；先进一次关卡让资源加载完");
			}
			foreach (KeyValuePair<string, Resource> kv in packets)
			{
				Resource res = kv.Value;
				bool isZombie = res is TowerDefensePacketConfig pkt && pkt.characterConfig is TowerDefenseZombieConfig;
				if (kind == "plant" && isZombie) { continue; }
				if (kind == "zombie" && !isZombie) { continue; }
				list.Add(kv.Key);
			}
			list.Sort(StringComparer.OrdinalIgnoreCase);
		}
		catch (Exception ex)
		{
			return AbOpsScene.Fail(st, "读键清单异常：" + ex.GetBaseException().Message);
		}
		var arr = new JsonArray();
		int n = 0;
		foreach (string key in list)
		{
			if (n++ >= limit) { break; }
			arr.Add(AbJson.V(key));
		}
		bool truncated = list.Count > limit;
		st.Data["kind"] = AbJson.V(kind);
		st.Data["total"] = AbJson.V(list.Count);
		st.Data["count"] = AbJson.V(arr.Count);
		st.Data["limit"] = AbJson.V(limit);
		// v0.1.4：所有带上限的探针统一回 truncated（外部才不会把"没返回"读成"不存在"）
		st.Data["truncated"] = AbJson.V(truncated);
		st.Data["keys"] = arr;
		st.Note = truncated ? "truncated(" + limit + "/" + list.Count + ")" : "ok";
		return AbStatus.Done;
	}

	/// <summary>列出关卡大类/章节/关卡（拼 adventure 参数用）。</summary>
	internal static AbStatus LevelList(AbCtx ctx, AbStep st, ulong now)
	{
		string modeKey = AbJson.Str(st.Args, "modeKey", "Adventure");
		int chapter = AbJson.Int(st.Args, "chapter", 0);    // 0 = 所有章节
		int level = AbJson.Int(st.Args, "level", 0);        // 0 = 该章所有关卡
		try
		{
			System.Collections.Generic.Dictionary<string, Godot.Collections.Dictionary> levels =
				ResourceManager.Instance?.LEVELS;
			if (levels == null || levels.Count == 0)
			{
				return AbOpsScene.Fail(st, "关卡表未加载（TOWERDEFENSE/LEVELS 为空）；先进一次关卡或调 prepare");
			}
			var modeNames = new JsonArray();
			foreach (string k in levels.Keys) { modeNames.Add(AbJson.V(k)); }
			st.Data["modes"] = modeNames;
			if (!levels.TryGetValue(modeKey, out Godot.Collections.Dictionary modeDict))
			{
				st.Note = "unknown-mode（见 modes）";
				return AbStatus.Done;
			}
			var chapters = (Godot.Collections.Array)modeDict["Chapter"];
			var outArr = new JsonArray();
			for (int ci = 0; ci < chapters.Count; ci++)
			{
				int chapterNo = ci + 1;
				if (chapter > 0 && chapter != chapterNo) { continue; }
				var ch = (Godot.Collections.Dictionary)chapters[ci];
				var lvls = (Godot.Collections.Array)ch["Level"];
				var chapterObj = new JsonObject
				{
					["chapter"] = AbJson.V(chapterNo),
					["name"] = AbJson.V(ch.GetValueOrDefault("Name", "").AsString()),
					["levelCount"] = AbJson.V(lvls.Count),
				};
				var levelArr = new JsonArray();
				for (int li = 0; li < lvls.Count; li++)
				{
					int levelNo = li + 1;
					if (level > 0 && level != levelNo) { continue; }
					var lv = (Godot.Collections.Dictionary)lvls[li];
					var byDiff = (Godot.Collections.Dictionary)lv.GetValueOrDefault("Level", new Godot.Collections.Dictionary());
					var diffs = new JsonObject();
					foreach (Variant dk in byDiff.Keys)
					{
						diffs[dk.AsString()] = AbJson.V(byDiff[dk].AsString());
					}
					levelArr.Add(new JsonObject
					{
						["level"] = AbJson.V(levelNo),
						["saveKey"] = AbJson.V(lv.GetValueOrDefault("SaveKey", "").AsString()),
						["paths"] = diffs,
					});
				}
				chapterObj["levels"] = levelArr;
				outArr.Add(chapterObj);
			}
			st.Data["modeKey"] = AbJson.V(modeKey);
			st.Data["chapters"] = outArr;
			// v0.1.4：章节号/关卡号是"位置序号"，过滤不命中时返回空数组容易被误读成"这关不存在"，
			// 所以把总数和"是否被过滤过"一并报出来。
			st.Data["modeCount"] = AbJson.V(levels.Count);
			st.Data["chapterCount"] = AbJson.V(chapters.Count);
			st.Data["filtered"] = AbJson.V(chapter > 0 || level > 0);
			st.Data["truncated"] = AbJson.V(false);
			if (outArr.Count == 0)
			{
				st.Note = "empty（chapter=" + chapter + " level=" + level
					+ " 没有命中的关卡；chapterCount=" + chapters.Count + "，去掉过滤看看）";
			}
			return AbStatus.Done;
		}
		catch (Exception ex)
		{
			return AbOpsScene.Fail(st, "列关卡异常：" + ex.GetBaseException().Message);
		}
	}

	/// <summary>
	/// 节点详情：类名、路径、可见性、窗口像素矩形、可读文本、关键属性。
	/// <para>
	/// v0.1.4 新增 <c>property</c>（别名 <c>get</c>）：按属性名取**任意**节点字段，
	/// 支持 <c>a/b/c</c> 这种点路径（每一段可以是 Godot 属性名、C# 属性名，或带 <c>()</c> 的无参方法）。
	/// 以前只能靠 <c>props:true</c> 把 80 个属性全倒出来、再在外部挑，既慢又容易漏
	/// （<c>GetPropertyList</c> 里根本没有 <c>LineEdit.text</c> 这类字段）。
	/// </para>
	/// </summary>
	internal static AbStatus Node(AbCtx ctx, AbStep st, ulong now)
	{
		string path = AbJson.Str(st.Args, "path");
		string name = AbJson.Str(st.Args, "name");
		bool deep = AbJson.Bool(st.Args, "props", false);
		string propPath = AbJson.Str(st.Args, "property") ?? AbJson.Str(st.Args, "get");
		Node found = null;
		try
		{
			if (!string.IsNullOrEmpty(path))
			{
				found = ctx.Tree?.Root?.GetNodeOrNull(path);
			}
			else if (!string.IsNullOrEmpty(name))
			{
				found = AbCore.FindByClassName(ctx.Tree?.Root, name) ?? ctx.Tree?.Root?.FindChild(name, true, false);
			}
			else
			{
				found = ctx.Tree?.CurrentScene;
			}
		}
		catch (Exception ex)
		{
			return AbOpsScene.Fail(st, "找节点异常：" + ex.GetBaseException().Message);
		}
		if (found == null || !GodotObject.IsInstanceValid(found))
		{
			return AbOpsScene.Fail(st, "找不到节点（path=" + path + " name=" + name + "）");
		}
		var o = new JsonObject
		{
			["path"] = AbJson.V(found.GetPath().ToString()),
			["name"] = AbJson.V(found.Name.ToString()),
			["type"] = AbJson.V(found.GetType().Name),
			["class"] = AbJson.V(found.GetClass()),
			["children"] = AbJson.V(found.GetChildCount()),
		};
		try
		{
			if (found is CanvasItem ci)
			{
				o["visible"] = AbJson.V(ci.IsVisibleInTree());
				o["modulate"] = AbJson.V(ci.Modulate.ToHtml());
			}
			if (found is Control c)
			{
				Rect2 wr = AbCore.WindowRect(c);
				o["rect"] = AbJson.Numbers(new double[]
				{
					wr.Position.X, wr.Position.Y, wr.Size.X, wr.Size.Y,
				});
				o["center"] = AbJson.Numbers(new double[]
				{
					wr.Position.X + wr.Size.X / 2f, wr.Position.Y + wr.Size.Y / 2f,
				});
			}
			string label = AbCore.ControlLabel(found);
			if (!string.IsNullOrEmpty(label)) { o["text"] = AbJson.V(label); }
		}
		catch { }

		// v0.1.4：按属性名取字段（可点路径）。查不到就明确失败，而不是给个空值让人猜。
		// ⚠️ 以前这里取到值就 `return Done`，导致 property 与 props:true 互斥
		//    （同时给两个参数时属性表被静默丢掉）。现在只记录结果，继续往下走。
		bool propFailed = false;
		if (!string.IsNullOrWhiteSpace(propPath))
		{
			string err;
			JsonNode val = ReadPropPath(found, propPath.Trim(), out err);
			o["property"] = AbJson.V(propPath);
			if (err != null)
			{
				o["propertyError"] = AbJson.V(err);
				propFailed = true;
			}
			else
			{
				o["value"] = val;
			}
		}

		if (deep)
		{
			var props = new JsonObject();
			try
			{
				int count = 0;
				int emitted = 0;
				foreach (Godot.Collections.Dictionary item in found.GetPropertyList())
				{
					if (count++ > 80) { break; }
					string pname = item.GetValueOrDefault("name", "").AsString();
					if (string.IsNullOrEmpty(pname) || pname.StartsWith("_")) { continue; }
					Variant v;
					try { v = found.Get(pname); } catch { continue; }
					try
					{
						props[pname] = VariantToJson(v);
						emitted++;
					}
					catch { }
				}
				// v0.1.4：带上限的探针必须报 truncated（否则外部把"没列出来"当成"不存在"）
				o["propsCount"] = AbJson.V(emitted);
				if (count > 80)
				{
					o["truncated"] = AbJson.V(true);
					o["truncatedAt"] = AbJson.V(80);
				}
			}
			catch (Exception ex)
			{
				props["error"] = AbJson.V(ex.GetBaseException().Message);
			}
			o["props"] = props;
		}
		st.Data["node"] = o;
		if (propFailed)
		{
			return AbOpsScene.Fail(st, "取属性 '" + propPath + "' 失败（其余字段仍已返回，见 data.node）");
		}
		return AbStatus.Done;
	}

	/// <summary>
	/// 按点路径读节点字段：<c>text</c> / <c>position/x</c> / <c>config/name</c> / <c>get_children()</c>。
	/// 每段尝试顺序：Godot 属性（<c>Get</c>）→ C# 属性/字段 → 无参方法 → <c>GetMeta</c>。
	/// 返回 JSON 节点；失败时 <paramref name="error"/> 说明卡在哪一段。
	/// </summary>
	internal static JsonNode ReadPropPath(GodotObject obj, string propPath, out string error)
	{
		error = null;
		if (obj == null || !GodotObject.IsInstanceValid(obj))
		{
			error = "对象无效";
			return null;
		}
		object cur = obj;
		string[] segs = propPath.Split('/');
		string walked = "";
		foreach (string rawSeg in segs)
		{
			string seg = rawSeg.Trim();
			if (seg.Length == 0) { continue; }
			walked = walked.Length == 0 ? seg : walked + "/" + seg;
			if (cur == null)
			{
				error = "'" + walked + "' 之前已经是 null";
				return null;
			}
			bool isCall = seg.EndsWith("()", StringComparison.Ordinal);
			string member = isCall ? seg.Substring(0, seg.Length - 2).Trim() : seg;

			bool got = false;
			object next = null;
			// ① Godot 属性表（snake_case 与 C# 名都能试）
			if (cur is GodotObject go && GodotObject.IsInstanceValid(go))
			{
				if (!isCall)
				{
					try
					{
						if (go.HasMeta(member)) { next = go.GetMeta(member); got = true; }
					}
					catch { }
					if (!got)
					{
						try
						{
							// ⚠️ Godot 的 Object.Get() 对**不存在的属性不抛异常**，而是返回 null
							//    （实测 no_such_field 静默拿到 value:null，看起来像"这个字段就是空"）。
							//    所以先查属性表，只有在表里才认这次 Get。
							Variant v = go.Get(member);
							if (HasGodotProperty(go, member)) { next = v; got = true; }
						}
						catch { }
					}
					if (!got)
					{
						try
						{
							// C# 侧名字（LineEdit.Text → GetPropertyList 里叫 "text"）
							string camel = CamelToSnake(member);
							if (!string.Equals(camel, member, StringComparison.Ordinal)
								&& HasGodotProperty(go, camel))
							{
								next = go.Get(camel);
								got = true;
							}
						}
						catch { }
					}
				}
				else
				{
					try
					{
						Variant v = go.Call(new StringName(member));
						next = v;
						got = true;
					}
					catch { }
				}
			}
			// ② C# 属性 / 字段（Godot 没暴露的：config、instance 这类）
			if (!got && cur != null)
			{
				System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Public
					| System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.IgnoreCase;
				try
				{
					System.Reflection.PropertyInfo pi = cur.GetType().GetProperty(member, flags);
					if (pi != null && pi.CanRead && pi.GetIndexParameters().Length == 0)
					{
						next = pi.GetValue(cur);
						got = true;
					}
					else
					{
						System.Reflection.FieldInfo fi = cur.GetType().GetField(member, flags);
						if (fi != null)
						{
							next = fi.GetValue(cur);
							got = true;
						}
						else if (isCall)
						{
							System.Reflection.MethodInfo mi = cur.GetType().GetMethod(member, flags, null,
								Type.EmptyTypes, null);
							if (mi != null)
							{
								next = mi.Invoke(cur, null);
								got = true;
							}
						}
					}
				}
				catch (Exception ex)
				{
					error = "'" + walked + "' 反射取值抛异常：" + (ex.InnerException ?? ex).GetBaseException().Message;
					return null;
				}
			}
			if (!got)
			{
				error = "'" + walked + "' 不是该对象可读的属性/字段/无参方法（类型 "
					+ cur.GetType().Name + "）";
				return null;
			}
			// Variant 拆成 object 再继续下钻
			// ⚠️ 只有 GodotObject 能继续 Get()；Vector2/Rect2/Color 这类**值类型**若留在 Variant 里，
			//    下一段 `position/x` 会报"不是该对象可读的属性"（v0.1.4 实测踩到）。
			//    这里统一"解包"成 CLR 值，后续靠反射取 X/Y 字段（IgnoreCase 让 x 也能命中 X）。
			if (next is Variant vv)
			{
				switch (vv.VariantType)
				{
					case Variant.Type.Nil:
						next = null;
						break;
					case Variant.Type.Object:
						next = vv.AsGodotObject();
						break;
					case Variant.Type.Bool:
						next = vv.AsBool();
						break;
					case Variant.Type.Int:
						next = vv.AsInt64();
						break;
					case Variant.Type.Float:
						next = vv.AsDouble();
						break;
					case Variant.Type.String:
					case Variant.Type.StringName:
					case Variant.Type.NodePath:
						next = vv.ToString();
						break;
					case Variant.Type.Vector2:
						next = vv.AsVector2();
						break;
					case Variant.Type.Vector2I:
						next = vv.AsVector2I();
						break;
					case Variant.Type.Vector3:
						next = vv.AsVector3();
						break;
					case Variant.Type.Rect2:
						next = vv.AsRect2();
						break;
					case Variant.Type.Color:
						next = vv.AsColor();
						break;
					default:
						// 其它类型（数组/字典/Transform2D…）没有可靠的逐段下钻语义，
						// 留在 Variant 里交给最后的 ToJsonValue 转成字符串
						break;
				}
			}
			cur = next;
		}
		return ToJsonValue(cur);
	}

	/// <summary>把任意值转成 JSON（Godot Variant / 集合 / 普通对象都能兜住）。</summary>
	private static JsonNode ToJsonValue(object v)
	{
		if (v == null) { return null; }
		if (v is JsonNode jn) { return jn; }
		if (v is Variant variant)
		{
			return VariantToJson(variant);
		}
		if (v is bool b) { return AbJson.V(b); }
		if (v is string s) { return AbJson.V(s); }
		if (v is int i) { return AbJson.V(i); }
		if (v is long l) { return AbJson.V(l); }
		if (v is float f) { return AbJson.V((double)f); }
		if (v is double d) { return AbJson.V(d); }
		if (v is GodotObject go)
		{
			try
			{
				return AbJson.V(go.GetType().Name + "#" + go.GetInstanceId());
			}
			catch { return AbJson.V(v.GetType().Name); }
		}
		return AbJson.V(v.ToString());
	}

	private static JsonNode VariantToJson(Variant v)
	{
		try
		{
			switch (v.VariantType)
			{
				case Variant.Type.Nil:
					return null;
				case Variant.Type.Bool:
					return AbJson.V(v.AsBool());
				case Variant.Type.Int:
					return AbJson.V(v.AsInt64());
				case Variant.Type.Float:
					return AbJson.V(v.AsDouble());
				case Variant.Type.String:
				case Variant.Type.StringName:
				case Variant.Type.NodePath:
					return AbJson.V(v.ToString());
				case Variant.Type.Vector2:
					{
						Vector2 p = v.AsVector2();
						return AbJson.Numbers(new double[] { p.X, p.Y });
					}
				case Variant.Type.Vector2I:
					{
						Vector2I p = v.AsVector2I();
						return AbJson.Numbers(new double[] { p.X, p.Y });
					}
				case Variant.Type.Rect2:
					{
						Rect2 r = v.AsRect2();
						return AbJson.Numbers(new double[]
						{
							r.Position.X, r.Position.Y, r.Size.X, r.Size.Y,
						});
					}
				case Variant.Type.Color:
					return AbJson.V(v.AsColor().ToHtml());
				case Variant.Type.Object:
					{
						GodotObject ob = v.AsGodotObject();
						return AbJson.V(ob == null ? "null" : ob.GetType().Name);
					}
				default:
					return AbJson.V(v.ToString());
			}
		}
		catch
		{
			return AbJson.V("<unreadable>");
		}
	}

	/// <summary>
	/// 该 Godot 对象是否真的暴露了这个属性（含 setter/getter）。
	/// 用来区分"属性存在但值是 null"和"根本没这个属性"——Godot 的 <c>Get()</c> 两种情况都返回 null。
	/// </summary>
	private static bool HasGodotProperty(GodotObject go, string name)
	{
		try
		{
			foreach (Godot.Collections.Dictionary item in go.GetPropertyList())
			{
				if (string.Equals(item.GetValueOrDefault("name", "").AsString(), name,
					StringComparison.OrdinalIgnoreCase))
				{
					return true;
				}
			}
		}
		catch { }
		return false;
	}

	/// <summary>LineEditText → line_edit_text 这种粗粒度转换（只用于"C# 名 → Godot 属性名"的兜底）。</summary>
	private static string CamelToSnake(string s)
	{
		if (string.IsNullOrEmpty(s)) { return s; }
		var sb = new System.Text.StringBuilder(s.Length + 4);
		for (int i = 0; i < s.Length; i++)
		{
			char ch = s[i];
			if (char.IsUpper(ch))
			{
				if (i > 0) { sb.Append('_'); }
				sb.Append(char.ToLowerInvariant(ch));
			}
			else
			{
				sb.Append(ch);
			}
		}
		return sb.ToString();
	}

	/// <summary>音频探针：当前音量与正在播的流（BGM 名等）。</summary>
	internal static AbStatus Audio(AbCtx ctx, AbStep st, ulong now)
	{
		try
		{
			AudioManager mgr = AudioManager.Instance;
			if (mgr == null || !GodotObject.IsInstanceValid(mgr))
			{
				return AbOpsScene.Fail(st, "AudioManager 不可用");
			}
			var o = new JsonObject();
			o["volumeSfx"] = AbJson.V(mgr.VolumGet(AudioManagerEnum.TYPE.SFX));
			o["volumeMusic"] = AbJson.V(mgr.VolumGet(AudioManagerEnum.TYPE.MUSIC));
			var playing = new JsonArray();
			try
			{
				foreach (var kv in mgr.audioMemberDictionary)
				{
					foreach (var pair in kv.Value)
					{
						var member = pair.Value;
						if (member == null || !GodotObject.IsInstanceValid(member)) { continue; }
						bool isPlaying = false;
						try { isPlaying = member.Playing; } catch { }
						if (!isPlaying) { continue; }
						playing.Add(new JsonObject
						{
							["type"] = AbJson.V(kv.Key.ToString()),
							["stream"] = AbJson.V(pair.Key),
						});
					}
				}
			}
			catch { }
			o["playing"] = playing;
			o["queue"] = AbJson.V(mgr.audioStack?.Count ?? 0);
			st.Data["audio"] = o;
			return AbStatus.Done;
		}
		catch (Exception ex)
		{
			return AbOpsScene.Fail(st, "音频探针异常：" + ex.GetBaseException().Message);
		}
	}

	/// <summary>读宿主 godot.log 的尾部若干行（可按关键字过滤）。</summary>
	internal static AbStatus ReadLog(AbCtx ctx, AbStep st, ulong now)
	{
		int lines = Math.Max(1, AbJson.Int(st.Args, "lines", 80));
		string filter = AbJson.Str(st.Args, "filter");
		try
		{
			string path = ProjectSettings.GlobalizePath("user://logs/godot.log");
			if (!System.IO.File.Exists(path))
			{
				return AbOpsScene.Fail(st, "找不到 godot.log（" + path + "）");
			}
			// 游戏自身占着 godot.log ⇒ 必须用共享读写方式取，不能 ReadAllLines
			string[] all;
			using (var fs = new System.IO.FileStream(path, System.IO.FileMode.Open,
				System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite | System.IO.FileShare.Delete))
			using (var reader = new System.IO.StreamReader(fs, System.Text.Encoding.UTF8))
			{
				all = reader.ReadToEnd().Replace("\r\n", "\n").Split('\n');
			}
			var picked = new System.Collections.Generic.List<string>();
			for (int i = all.Length - 1; i >= 0 && picked.Count < lines; i--)
			{
				if (!string.IsNullOrEmpty(filter)
				    && all[i].IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
				{
					continue;
				}
				picked.Add(all[i]);
			}
			picked.Reverse();
			var arr = new JsonArray();
			foreach (string line in picked) { arr.Add(AbJson.V(line)); }
			st.Data["path"] = AbJson.V(path);
			st.Data["totalLines"] = AbJson.V(all.Length);
			st.Data["count"] = AbJson.V(arr.Count);
			st.Data["limit"] = AbJson.V(lines);
			// v0.1.4：拿到上限就报 truncated，并给出"过滤命中了多少行"，避免误判"日志里没有"
			int matched = picked.Count;
			st.Data["matched"] = AbJson.V(matched);
			st.Data["truncated"] = AbJson.V(matched >= lines);
			st.Data["lines"] = arr;
			return AbStatus.Done;
		}
		catch (Exception ex)
		{
			return AbOpsScene.Fail(st, "读日志异常：" + ex.GetBaseException().Message);
		}
	}

	/// <summary>读写 ModSettings 里别的 Mod 的配置（宿主同一套存储格式）。</summary>
	internal static AbStatus ModSetting(AbCtx ctx, AbStep st, ulong now)
	{
		string modId = AbJson.Str(st.Args, "mod");
		string key = AbJson.Str(st.Args, "key");
		if (string.IsNullOrWhiteSpace(modId))
		{
			return AbOpsScene.Fail(st, "需要 mod（例如 fpsdisplay）");
		}
		try
		{
			string owner = modId.Trim().ToLowerInvariant();
			byte[] hash = System.Security.Cryptography.SHA256.HashData(
				System.Text.Encoding.UTF8.GetBytes(owner));
			string hex = Convert.ToHexString(hash).ToLowerInvariant();
			string path = ProjectSettings.GlobalizePath("user://ModSettings/" + hex + ".json");
			if (!System.IO.File.Exists(path))
			{
				return AbOpsScene.Fail(st, "该 Mod 没有配置文件：" + path);
			}
			var doc = System.Text.Json.Nodes.JsonNode.Parse(System.IO.File.ReadAllText(path)) as JsonObject;
			var values = doc?["values"] as JsonObject;
			st.Data["path"] = AbJson.V(path);
			if (string.IsNullOrEmpty(key))
			{
				st.Data["values"] = values?.DeepClone();
				return AbStatus.Done;
			}
			if (st.Args["set"] is JsonNode newVal && values != null)
			{
				// 改写：只动这一个键，其余保持
				values[key] = newVal.DeepClone();
				string tmp = path + ".ab.tmp";
				System.IO.File.WriteAllText(tmp, doc.ToJsonString(new System.Text.Json.JsonSerializerOptions
				{
					WriteIndented = true,
					Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
				}), new System.Text.UTF8Encoding(false));
				System.IO.File.Move(tmp, path, true);
				st.Data["wrote"] = AbJson.V(true);
				st.Data["value"] = values[key]?.DeepClone();
				st.Note = "written（游戏重启后生效；运行中的 Mod 可能已缓存旧值）";
				return AbStatus.Done;
			}
			st.Data["key"] = AbJson.V(key);
			st.Data["value"] = values?[key]?.DeepClone();
			return AbStatus.Done;
		}
		catch (Exception ex)
		{
			return AbOpsScene.Fail(st, "读写 ModSettings 异常：" + ex.GetBaseException().Message);
		}
	}

	/// <summary>等到某槽位的卡可用（冷却结束 / 阳光够）。</summary>
	internal static AbStatus WaitSlot(AbCtx ctx, AbStep st, ulong now)
	{
		int slot = AbJson.Int(st.Args, "slot", 0);
		if (slot <= 0)
		{
			return AbOpsScene.Fail(st, "需要 slot（1 开始）");
		}
		Godot.Collections.Array<TowerDefenseInGamePacketShow> slots = null;
		try { slots = TowerDefenseManager.Instance?.GetSeedBankList(); } catch { }
		if (slots == null || slot > slots.Count)
		{
			return now > st.DeadlineMs ? AbOpsScene.Fail(st, "槽位不存在或没进战斗") : AbStatus.Wait;
		}
		TowerDefenseInGamePacketShow card = slots[slot - 1];
		bool ready = false;
		try
		{
			ready = card != null && GodotObject.IsInstanceValid(card) && card.alive && !card.coldDownOpen;
		}
		catch { }
		if (ready)
		{
			st.Data["slot"] = AbJson.V(slot);
			st.Note = "ready";
			return AbStatus.Done;
		}
		return now > st.DeadlineMs ? AbOpsScene.Fail(st, "等卡可用超时（slot=" + slot + "）") : AbStatus.Wait;
	}
}
