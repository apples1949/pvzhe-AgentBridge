using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json.Nodes;

/// <summary>命令 JSON 的读取辅助：把 <c>{"op":"plant","slot":1,"row":2,"col":3}</c> 与
/// <c>{"op":"plant","args":{...}}</c> 两种写法归一化成一个参数对象。</summary>
internal static class AbJson
{
	internal static JsonObject Args(JsonObject op)
	{
		var merged = new JsonObject();
		if (op != null && op["args"] is JsonObject inner)
		{
			foreach (KeyValuePair<string, JsonNode> kv in inner)
			{
				merged[kv.Key] = kv.Value?.DeepClone();
			}
		}
		if (op != null)
		{
			foreach (KeyValuePair<string, JsonNode> kv in op)
			{
				if (kv.Key == "args" || kv.Key == "op")
				{
					continue;
				}
				merged[kv.Key] = kv.Value?.DeepClone();
			}
		}
		return merged;
	}

	/// <summary>
	/// ⚠️ 剪枝后的 Godot 运行时里 <c>JsonValue.Create(double)</c> / <c>JsonArray.Add(double)</c>
	/// 会抛 "JsonTypeInfo metadata for type 'System.Double' was not provided"（宿主把
	/// double 的序列化元数据裁掉了）。所以浮点一律走 <see cref="NumNode"/>：
	/// 用不变文化格式化后交给 <c>JsonNode.Parse</c>，不经过 JsonSerializer。
	/// </summary>
	internal static JsonNode NumNode(double v)
	{
		if (double.IsNaN(v) || double.IsInfinity(v))
		{
			v = 0;
		}
		return JsonNode.Parse(v.ToString("R", CultureInfo.InvariantCulture));
	}

	internal static JsonArray Numbers(double[] values)
	{
		var arr = new JsonArray();
		foreach (double v in values)
		{
			arr.Add(NumNode(v));
		}
		return arr;
	}

	internal static string Str(JsonObject o, string key, string def = null)
	{
		try
		{
			if (o == null || !o.TryGetPropertyValue(key, out JsonNode node) || node == null)
			{
				return def;
			}
			return node.GetValueKind() == System.Text.Json.JsonValueKind.String
				? node.GetValue<string>()
				: node.ToJsonString().Trim('"');
		}
		catch
		{
			return def;
		}
	}

	internal static double Num(JsonObject o, string key, double def)
	{
		try
		{
			if (o == null || !o.TryGetPropertyValue(key, out JsonNode node) || node == null)
			{
				return def;
			}
			switch (node.GetValueKind())
			{
				case System.Text.Json.JsonValueKind.Number:
					return node.GetValue<double>();
				case System.Text.Json.JsonValueKind.String:
					return double.TryParse(node.GetValue<string>(), NumberStyles.Float,
						CultureInfo.InvariantCulture, out double s) ? s : def;
				default:
					return def;
			}
		}
		catch
		{
			return def;
		}
	}

	internal static int Int(JsonObject o, string key, int def) => (int)Math.Round(Num(o, key, def));

	internal static bool Bool(JsonObject o, string key, bool def)
	{
		try
		{
			if (o == null || !o.TryGetPropertyValue(key, out JsonNode node) || node == null)
			{
				return def;
			}
			switch (node.GetValueKind())
			{
				case System.Text.Json.JsonValueKind.True:
					return true;
				case System.Text.Json.JsonValueKind.False:
					return false;
				case System.Text.Json.JsonValueKind.Number:
					return Math.Abs(node.GetValue<double>()) > 0.0001;
				case System.Text.Json.JsonValueKind.String:
					string v = node.GetValue<string>().Trim();
					return v.Equals("true", StringComparison.OrdinalIgnoreCase)
					       || v.Equals("on", StringComparison.OrdinalIgnoreCase)
					       || v == "1";
				default:
					return def;
			}
		}
		catch
		{
			return def;
		}
	}

	/// <summary>取 [x,y] 或 {"x":..,"y":..} 形式的坐标对。</summary>
	internal static bool TryPoint(JsonObject o, string key, out float x, out float y)
	{
		x = 0f;
		y = 0f;
		if (o == null || !o.TryGetPropertyValue(key, out JsonNode node) || node == null)
		{
			return false;
		}
		if (node is JsonArray arr && arr.Count >= 2)
		{
			x = (float)(arr[0]?.GetValue<double>() ?? 0d);
			y = (float)(arr[1]?.GetValue<double>() ?? 0d);
			return true;
		}
		if (node is JsonObject obj)
		{
			x = (float)Num(obj, "x", 0);
			y = (float)Num(obj, "y", 0);
			return true;
		}
		return false;
	}

	internal static JsonValue V(string s) => JsonValue.Create(s);
	internal static JsonNode V(double d) => NumNode(d);
	internal static JsonValue V(bool b) => JsonValue.Create(b);
	internal static JsonValue V(int i) => JsonValue.Create(i);
	internal static JsonValue V(long i) => JsonValue.Create(i);
}
