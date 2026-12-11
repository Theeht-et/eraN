using System.Text.Json;
using System.Text.RegularExpressions;

namespace EraTrans.Core.Overlay;

/// <summary>
/// 运行时非破坏性翻译覆盖层：加载 overlay.json，支持静态精确匹配与含占位符（%...%、{...}）的动态模板匹配。
/// </summary>
public sealed partial class I18nOverlay
{
    private readonly Dictionary<string, string> _exactMap = new(StringComparer.Ordinal);
    private readonly List<TemplateRule> _templateRules = [];

    public int ExactCount => _exactMap.Count;
    public int TemplateCount => _templateRules.Count;

    public static I18nOverlay LoadFromFile(string path)
    {
        string json = File.ReadAllText(path);
        return LoadFromJson(json);
    }

    public static I18nOverlay LoadFromJson(string json)
    {
        var overlay = new I18nOverlay();
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("globalStrings", out var globalStrings) ||
            globalStrings.ValueKind != JsonValueKind.Object)
        {
            return overlay;
        }

        foreach (var prop in globalStrings.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.Object)
                continue;

            string? orig = prop.Value.TryGetProperty("o", out var oEl) ? oEl.GetString() : null;
            string? trans = prop.Value.TryGetProperty("t", out var tEl) ? tEl.GetString() : null;
            if (string.IsNullOrEmpty(orig) || string.IsNullOrEmpty(trans))
                continue;

            overlay.AddEntry(orig, trans);
        }

        // 优先匹配字面量前缀更长、占位符更少的模板
        overlay._templateRules.Sort((a, b) =>
        {
            int cmp = b.LiteralScore.CompareTo(a.LiteralScore);
            return cmp != 0 ? cmp : a.Placeholders.Count.CompareTo(b.Placeholders.Count);
        });

        return overlay;
    }

    public void AddEntry(string original, string translation)
    {
        _exactMap[original] = translation;

        var matches = PlaceholderRegex().Matches(original);
        if (matches.Count > 0)
        {
            var rule = BuildTemplateRule(original, translation, matches);
            if (rule != null)
                _templateRules.Add(rule);
        }
    }

    public string Translate(string text)
    {
        if (string.IsNullOrEmpty(text))
            return text;

        if (_exactMap.TryGetValue(text, out string? exact))
            return exact;

        foreach (var rule in _templateRules)
        {
            var m = rule.Pattern.Match(text);
            if (!m.Success)
                continue;

            return rule.Apply(m);
        }

        return text;
    }

    private static TemplateRule? BuildTemplateRule(string original, string translation, MatchCollection matches)
    {
        // 构建 ^(literal)(.*?)(literal)...$ 正则，至少需包含一定非占位符字面量以免误匹配任意文本
        var patternSb = new System.Text.StringBuilder("^");
        var placeholders = new List<string>(matches.Count);
        int cursor = 0;
        int literalLen = 0;

        foreach (Match m in matches)
        {
            if (m.Index > cursor)
            {
                string lit = original[cursor..m.Index];
                literalLen += lit.Length;
                patternSb.Append(Regex.Escape(lit));
            }
            patternSb.Append("(.*?)");
            placeholders.Add(m.Value);
            cursor = m.Index + m.Length;
        }

        if (cursor < original.Length)
        {
            string tail = original[cursor..];
            literalLen += tail.Length;
            patternSb.Append(Regex.Escape(tail));
        }

        if (literalLen == 0)
            return null;

        patternSb.Append('$');
        var regex = new Regex(patternSb.ToString(), RegexOptions.Compiled | RegexOptions.Singleline);
        return new TemplateRule(regex, placeholders, translation, literalLen);
    }

    [GeneratedRegex(@"%[^%\r\n]+%|\{[^}\r\n]+\}|\\@[^@\r\n]+@\\", RegexOptions.Compiled)]
    private static partial Regex PlaceholderRegex();

    private sealed class TemplateRule(
        Regex pattern,
        List<string> placeholders,
        string translationTemplate,
        int literalScore)
    {
        public Regex Pattern { get; } = pattern;
        public List<string> Placeholders { get; } = placeholders;
        public int LiteralScore { get; } = literalScore;

        public string Apply(Match match)
        {
            // 按占位符名称建立队列，支持翻译时调换占位符顺序
            var queues = new Dictionary<string, Queue<string>>(StringComparer.Ordinal);
            for (int i = 0; i < Placeholders.Count; i++)
            {
                string key = Placeholders[i];
                if (!queues.TryGetValue(key, out var q))
                {
                    q = new Queue<string>();
                    queues[key] = q;
                }
                q.Enqueue(match.Groups[i + 1].Value);
            }

            return PlaceholderRegex().Replace(translationTemplate, m =>
            {
                if (queues.TryGetValue(m.Value, out var q) && q.Count > 0)
                    return q.Dequeue();
                return m.Value;
            });
        }
    }
}
