using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Godot;

/// <summary>
/// 调试桥的文件系统层（纯 IO，不含游戏逻辑）。
///
/// 目录布局（默认根 = <c>user://Mods/AgentBridge</c>，即
/// <c>%APPDATA%\Godot\app_userdata\植物大战僵尸杂交版\Mods\AgentBridge</c>）：
/// <code>
/// AgentBridge/
///   agent.md          本桥协议说明（Mod 启动时自动写入，外部 AI 先读这个）
///   inbox/            外部写 *.json 命令；按文件名升序依次执行
///   outbox/           每条命令的结果（同名 .json）
///   done/             执行完的命令归档（keepDone=true 时移到这里）
///   shots/            截图 PNG
///   logs/             桥自己的滚动日志
/// </code>
///
/// 写入约定：所有写入都走「临时文件 + 改名」，外部不会读到半个文件。
/// </summary>
internal sealed class AbFs
{
	internal const string SubInbox = "inbox";
	internal const string SubOutbox = "outbox";
	internal const string SubDone = "done";
	internal const string SubShots = "shots";
	internal const string SubLogs = "logs";

	private static readonly JsonSerializerOptions WriteOpts = new JsonSerializerOptions
	{
		WriteIndented = true,
		Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
	};

	internal string Root { get; private set; }
	internal string Inbox => Path.Combine(Root, SubInbox);
	internal string Outbox => Path.Combine(Root, SubOutbox);
	internal string Done => Path.Combine(Root, SubDone);
	internal string Shots => Path.Combine(Root, SubShots);
	internal string Logs => Path.Combine(Root, SubLogs);

	internal AbFs(string configuredRoot)
	{
		Root = ResolveRoot(configuredRoot);
	}

	/// <summary>解析命令根目录：设置里给了路径就用它（支持 user:// 前缀），否则 user://Mods/AgentBridge。</summary>
	internal static string ResolveRoot(string configured)
	{
		string root;
		if (!string.IsNullOrWhiteSpace(configured))
		{
			root = configured.Trim().Trim('"');
			if (root.StartsWith("user://", StringComparison.OrdinalIgnoreCase)
			    || root.StartsWith("res://", StringComparison.OrdinalIgnoreCase))
			{
				root = ProjectSettings.GlobalizePath(root);
			}
		}
		else
		{
			root = ProjectSettings.GlobalizePath("user://Mods/AgentBridge");
		}
		return Path.GetFullPath(root);
	}

	/// <summary>建好全部子目录（幂等），并验证可写。</summary>
	internal bool EnsureLayout(out string error)
	{
		error = null;
		try
		{
			foreach (string dir in new[] { Root, Inbox, Outbox, Done, Shots, Logs })
			{
				Directory.CreateDirectory(dir);
			}
			File.WriteAllText(Path.Combine(Root, ".writable"),
				DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), new UTF8Encoding(false));
			return true;
		}
		catch (Exception ex)
		{
			error = ex.GetBaseException().Message;
			return false;
		}
	}

	/// <summary>inbox 里待执行的 *.json（按文件名升序）。</summary>
	internal List<string> PendingCommands()
	{
		var list = new List<string>();
		try
		{
			if (!Directory.Exists(Inbox))
			{
				return list;
			}
			string[] files = Directory.GetFiles(Inbox, "*.json", SearchOption.TopDirectoryOnly);
			Array.Sort(files, StringComparer.OrdinalIgnoreCase);
			list.AddRange(files);
		}
		catch (Exception ex)
		{
			GD.PrintErr("[AgentBridge] 列命令失败：" + ex.GetBaseException().Message);
		}
		return list;
	}

	/// <summary>读一个 JSON 对象；返回 null 表示读不到（正被写入/半截/格式错），本轮跳过。</summary>
	internal JsonObject TryReadObject(string path, out string error)
	{
		error = null;
		try
		{
			using var fs = new FileStream(path, System.IO.FileMode.Open, System.IO.FileAccess.Read,
				System.IO.FileShare.ReadWrite | System.IO.FileShare.Delete);
			using var reader = new StreamReader(fs, Encoding.UTF8);
			string text = reader.ReadToEnd();
			if (string.IsNullOrWhiteSpace(text))
			{
				error = "文件为空";
				return null;
			}
			return JsonNode.Parse(text) as JsonObject;
		}
		catch (IOException ioex)
		{
			error = "读取被占用：" + ioex.GetBaseException().Message;
			return null;
		}
		catch (Exception ex)
		{
			error = "解析失败：" + ex.GetBaseException().Message;
			return null;
		}
	}

	/// <summary>原子写 JSON。</summary>
	internal string WriteJson(string dir, string fileName, JsonObject payload)
	{
		return WriteText(dir, fileName, payload.ToJsonString(WriteOpts));
	}

	/// <summary>原子写文本。</summary>
	internal string WriteText(string dir, string fileName, string text)
	{
		Directory.CreateDirectory(dir);
		string final = Path.Combine(dir, fileName);
		string tmp = final + ".tmp";
		File.WriteAllText(tmp, text, new UTF8Encoding(false));
		if (File.Exists(final))
		{
			File.Delete(final);
		}
		File.Move(tmp, final);
		return final;
	}

	/// <summary>把文件移动到指定目录（目录不存在就建）。</summary>
	internal void RetireTo(string path, string targetDir)
	{
		try
		{
			Directory.CreateDirectory(targetDir);
			string dst = Path.Combine(targetDir, Path.GetFileName(path));
			if (File.Exists(dst))
			{
				File.Delete(dst);
			}
			File.Move(path, dst);
		}
		catch (Exception ex)
		{
			GD.PushWarning("[AgentBridge] 移动失败：" + ex.GetBaseException().Message);
		}
	}

	/// <summary>命令处理完后归档或删除。</summary>
	internal void Retire(string commandPath, bool keep)
	{
		try
		{
			if (keep)
			{
				string dst = Path.Combine(Done, Path.GetFileName(commandPath));
				if (File.Exists(dst))
				{
					File.Delete(dst);
				}
				File.Move(commandPath, dst);
			}
			else
			{
				File.Delete(commandPath);
			}
		}
		catch (Exception ex)
		{
			GD.PushWarning("[AgentBridge] 归档命令失败：" + ex.GetBaseException().Message);
		}
	}

	/// <summary>
	/// 按"最多保留 N 个文件"裁剪某个目录（按最后写入时间删最旧）。
	/// 返回删掉的文件数。<paramref name="keep"/> &lt;= 0 表示不清理。
	/// </summary>
	internal int TrimDir(string dir, int keep, string pattern = "*", string excludePrefix = null)
	{
		if (keep <= 0)
		{
			return 0;
		}
		int removed = 0;
		try
		{
			if (!Directory.Exists(dir))
			{
				return 0;
			}
			var files = new System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<string, DateTime>>();
			foreach (string f in Directory.GetFiles(dir, pattern, SearchOption.TopDirectoryOnly))
			{
				if (!string.IsNullOrEmpty(excludePrefix)
				    && Path.GetFileName(f).StartsWith(excludePrefix, StringComparison.OrdinalIgnoreCase))
				{
					continue;
				}
				try
				{
					// ⚠️ 别用 FileInfo：裁剪后的运行时里 FileSystemInfo.Delete() / LastWriteTimeUtc 可能缺失
					DateTime stamp;
					try { stamp = File.GetLastWriteTimeUtc(f); }
					catch { stamp = DateTime.MinValue; }
					if (stamp == DateTime.MinValue)
					{
						// 退化：用文件名里的时间戳排序（shots 是 name_HHmmss.png）
						try { stamp = new DateTime(2000, 1, 1).AddMilliseconds(f.GetHashCode() & 0xFFFFF); } catch { }
					}
					files.Add(new System.Collections.Generic.KeyValuePair<string, DateTime>(f, stamp));
				}
				catch { }
			}
			if (files.Count <= keep)
			{
				return 0;
			}
			files.Sort((a, b) => a.Value.CompareTo(b.Value));
			int overflow = files.Count - keep;
			for (int i = 0; i < overflow; i++)
			{
				try
				{
					File.Delete(files[i].Key);
					removed++;
				}
				catch { }
			}
		}
		catch (Exception ex)
		{
			GD.PushWarning("[AgentBridge] 裁剪 " + dir + " 失败：" + ex.GetBaseException().Message);
		}
		return removed;
	}

	/// <summary>
	/// 桥自己的滚动日志（logs/bridge.log）。
	/// ⚠️ 只能用 FileStream + StreamWriter：裁剪后的运行时里
	/// `File.ReadAllLines` / `File.WriteAllLines` / `FileInfo.Delete` 都会抛 Method not found。
	/// </summary>
	internal void AppendLog(string line, int keepLines = 2000)
	{
		try
		{
			Directory.CreateDirectory(Logs);
			string path = Path.Combine(Logs, "bridge.log");
			using (var fs = new FileStream(path, System.IO.FileMode.Append, System.IO.FileAccess.Write,
				System.IO.FileShare.ReadWrite | System.IO.FileShare.Delete))
			using (var writer = new StreamWriter(fs, new UTF8Encoding(false)))
			{
				writer.WriteLine(line);
			}
			if (keepLines > 0 && new FileStreamGuard(path).Length > 256 * 1024)
			{
				RotateLog(path, keepLines / 2);
			}
		}
		catch { }
	}

	/// <summary>取文件长度（用 FileStream，避免 FileInfo 缺失）。</summary>
	private readonly struct FileStreamGuard
	{
		private readonly string _path;
		internal FileStreamGuard(string path) { _path = path; }
		internal long Length
		{
			get
			{
				try
				{
					using var fs = new FileStream(_path, System.IO.FileMode.Open, System.IO.FileAccess.Read,
						System.IO.FileShare.ReadWrite | System.IO.FileShare.Delete);
					return fs.Length;
				}
				catch { return 0; }
			}
		}
	}

	/// <summary>
	/// 按"总字节预算"裁剪目录：超过 <paramref name="budgetBytes"/> 就按最后写入时间删最旧的，直到回到预算内。
	/// 用于几张图就上兆的截图目录（只按文件数限制根本压不住体积）。
	/// </summary>
	internal int TrimDirByBytes(string dir, long budgetBytes, string pattern = "*.png", string excludePrefix = null)
	{
		if (budgetBytes <= 0)
		{
			return 0;
		}
		int removed = 0;
		try
		{
			if (!Directory.Exists(dir))
			{
				return 0;
			}
			var files = new System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<string, long>>();
			var stamps = new System.Collections.Generic.Dictionary<string, DateTime>(StringComparer.Ordinal);
			long total = 0;
			foreach (string f in Directory.GetFiles(dir, pattern, SearchOption.TopDirectoryOnly))
			{
				if (!string.IsNullOrEmpty(excludePrefix)
				    && Path.GetFileName(f).StartsWith(excludePrefix, StringComparison.OrdinalIgnoreCase))
				{
					continue;
				}
				long len = 0;
				try
				{
					using var probe = new FileStream(f, System.IO.FileMode.Open, System.IO.FileAccess.Read,
						System.IO.FileShare.ReadWrite | System.IO.FileShare.Delete);
					len = probe.Length;
				}
				catch { continue; }
				files.Add(new System.Collections.Generic.KeyValuePair<string, long>(f, len));
				DateTime stamp;
				try { stamp = File.GetLastWriteTimeUtc(f); } catch { stamp = DateTime.MinValue; }
				stamps[f] = stamp;
				total += len;
			}
			if (total <= budgetBytes)
			{
				return 0;
			}
			files.Sort((x, y) => stamps[x.Key].CompareTo(stamps[y.Key]));
			foreach (var kv in files)
			{
				if (total <= budgetBytes) { break; }
				try
				{
					File.Delete(kv.Key);
					total -= kv.Value;
					removed++;
				}
				catch { }
			}
		}
		catch (Exception ex)
		{
			GD.PushWarning("[AgentBridge] 按体积裁剪 " + dir + " 失败：" + ex.GetBaseException().Message);
		}
		return removed;
	}

	/// <summary>行数超过 <paramref name="keepLines"/> 就把文件截半（用于 runs.jsonl 这类只增文件）。</summary>
	internal void RotateIfLarge(string path, int keepLines)
	{
		try
		{
			if (!File.Exists(path) || keepLines <= 0) { return; }
			var lines = ReadAllLinesShared(path);
			if (lines.Count <= keepLines) { return; }
			int from = lines.Count - keepLines / 2;
			using var fs = new FileStream(path, System.IO.FileMode.Create,
				System.IO.FileAccess.Write, System.IO.FileShare.Read);
			using var writer = new StreamWriter(fs, new UTF8Encoding(false));
			for (int i = from; i < lines.Count; i++)
			{
				writer.WriteLine(lines[i]);
			}
		}
		catch { }
	}

	/// <summary>把日志截成最后 <paramref name="keepLines"/> 行。</summary>
	private void RotateLog(string path, int keepLines)
	{
		try
		{
			var lines = ReadAllLinesShared(path);
			int from = Math.Max(0, lines.Count - keepLines);
			using var fs = new FileStream(path, System.IO.FileMode.Create, System.IO.FileAccess.Write, System.IO.FileShare.Read);
			using var writer = new StreamWriter(fs, new UTF8Encoding(false));
			for (int i = from; i < lines.Count; i++)
			{
				writer.WriteLine(lines[i]);
			}
		}
		catch { }
	}

	/// <summary>共享方式读全部行（游戏正占用某个日志文件时也能读）。</summary>
	internal static System.Collections.Generic.List<string> ReadAllLinesShared(string path)
	{
		var list = new System.Collections.Generic.List<string>();
		using var fs = new FileStream(path, System.IO.FileMode.Open, System.IO.FileAccess.Read,
			System.IO.FileShare.ReadWrite | System.IO.FileShare.Delete);
		using var reader = new StreamReader(fs, Encoding.UTF8);
		string text = reader.ReadToEnd();
		foreach (string line in text.Replace("\r\n", "\n").Split('\n'))
		{
			list.Add(line);
		}
		if (list.Count > 0 && list[list.Count - 1].Length == 0)
		{
			list.RemoveAt(list.Count - 1);
		}
		return list;
	}

	/// <summary>把绝对路径尽量写成 user:// 形式（Image.SavePng 对 user:// 最稳）。</summary>
	internal static string ToGodotPath(string absolutePath)
	{
		try
		{
			string userRoot = ProjectSettings.GlobalizePath("user://");
			if (!string.IsNullOrEmpty(userRoot))
			{
				userRoot = userRoot.Replace('\\', '/').TrimEnd('/') + "/";
				string norm = absolutePath.Replace('\\', '/');
				if (norm.StartsWith(userRoot, StringComparison.OrdinalIgnoreCase))
				{
					return "user://" + norm.Substring(userRoot.Length);
				}
			}
		}
		catch { }
		return absolutePath;
	}

	internal static string Now() => DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss.fff");
}
