using System.Globalization;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

internal static class ItemQuery
{
	private const string Name = @"[\p{L}_][\w-]*";
	private const string PathPattern = @"\.?" + Name + @"(?:\." + Name + @"|\[[0-9]+\])*";
	private const string Number = @"-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?";
	private static readonly Regex Tokens = new(
		PathPattern + "|" + Number + """|'(?:\\.|[^'\\])*'|"(?:\\.|[^"\\])*"|==|!=|<=|>=|[<>!()]|&&|\|\|""",
		RegexOptions.CultureInvariant);
	private static string Path(string text) =>
		Regex.IsMatch(text, @"\A" + PathPattern + @"\z") ? text.TrimStart('.')
			: throw new ArgumentException($"Invalid property path '{text}'.");

	private static JToken? Read(JObject item, string path) => item.SelectToken(path);

	public static Func<JObject, JToken> Projection(string? expression)
	{
		if (expression is null) return item => item;
		var paths = expression.Split(',').Select(s => Path(s.Trim())).ToArray();
		if (paths.Length == 1) return item => Read(item, paths[0]) ?? JValue.CreateNull();
		if (paths.Any(p => p.Contains('[')))
			throw new ArgumentException("Multi-field selections require dot-separated property names.");
		var fields = paths.Select(p => (path: p, parts: p.Split('.'))).OrderByDescending(p => p.parts.Length).ToArray();
		return item =>
		{
			var result = new JObject();
			foreach (var (path, parts) in fields)
			{
				var target = result;
				foreach (var part in parts.SkipLast(1))
				{
					target[part] ??= new JObject();
					target = (JObject)target[part]!;
				}
				target[parts[^1]] = Read(item, path)?.DeepClone() ?? JValue.CreateNull();
			}
			return result;
		};
	}

	private static bool Numeric(JToken? token) => token?.Type is JTokenType.Integer or JTokenType.Float;

	private static bool Compare(JToken? left, string op, JToken right)
	{
		int? order = null;
		if (Numeric(left) && Numeric(right))
			order = ((JValue)left!).CompareTo((JValue)right);
		else if (left?.Type == JTokenType.String && right.Type == JTokenType.String)
			order = string.CompareOrdinal((string?)left, (string?)right);
		bool equal = order == 0 || JToken.DeepEquals(left ?? JValue.CreateNull(), right);
		return op switch
		{
			"==" => equal, "!=" => !equal, "<" => order < 0, ">" => order > 0,
			"<=" => order <= 0, ">=" => order >= 0,
			"contains" when left?.Type == JTokenType.String && right.Type == JTokenType.String =>
				left.Value<string>()!.Contains(right.Value<string>()!, StringComparison.Ordinal),
			"startswith" when left?.Type == JTokenType.String && right.Type == JTokenType.String =>
				left.Value<string>()!.StartsWith(right.Value<string>()!, StringComparison.Ordinal),
			_ => false
		};
	}

	public static Func<JObject, bool> Predicate(string? expression)
	{
		if (expression is null) return _ => true;
		var tokens = new List<string>();
		int end = 0;
		foreach (Match match in Tokens.Matches(expression))
		{
			if (!string.IsNullOrWhiteSpace(expression[end..match.Index]) || tokens.Count >= 256)
				throw new ArgumentException("Invalid or oversized --where expression.");
			tokens.Add(match.Value);
			end = match.Index + match.Length;
		}
		if (!string.IsNullOrWhiteSpace(expression[end..])) throw new ArgumentException("Invalid character in --where.");
		var index = 0;
		string Take() => index < tokens.Count ? tokens[index++] : throw new ArgumentException("Incomplete --where expression.");

		Func<JObject, bool> Parse(int level = 0)
		{
			if (level < 2)
			{
				var children = new List<Func<JObject, bool>> { Parse(level + 1) };
				while (index < tokens.Count && (level == 0 ? tokens[index] is "||" or "or" : tokens[index] is "&&" or "and"))
				{
					Take();
					children.Add(Parse(level + 1));
				}
				if (children.Count == 1) return children[0];
				return level == 0 ? item => children.Any(test => test(item)) : item => children.All(test => test(item));
			}
			var token = Take();
			if (token is "!" or "not")
			{
				var child = Parse(2);
				return item => !child(item);
			}
			if (token == "(")
			{
				var group = Parse();
				if (Take() != ")") throw new ArgumentException("Expected ')' in --where.");
				return group;
			}
			var path = Path(token);
			var op = Take();
			if (op is not ("==" or "!=" or "<" or "<=" or ">" or ">=" or "contains" or "startswith"))
				throw new ArgumentException($"Unknown comparison '{op}'.");
			var value = Take();
			JToken literal;
			if (value.StartsWith('"') || value.StartsWith('\''))
			{
				try { literal = new JValue(JsonConvert.DeserializeObject<string>(value)); }
				catch (JsonException ex) { throw new ArgumentException("Invalid quoted string in --where.", ex); }
			}
			else if (value is "true" or "false") literal = new JValue(value == "true");
			else if (value == "null") literal = JValue.CreateNull();
			else if (decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
				literal = new JValue(number);
			else throw new ArgumentException($"Expected a literal, got '{value}'.");
			return item => Compare(Read(item, path), op, literal);
		}

		var predicate = Parse();
		if (index != tokens.Count) throw new ArgumentException($"Unexpected token '{tokens[index]}'.");
		return predicate;
	}
}
