using System.Text.RegularExpressions;

namespace EraTrans.Emuera;

/// <summary>
/// SafeCallAnalyzer 与 SafeReturnAnalyzer 共用的安全规则与词法辅助函数。
/// 将逻辑键值黑名单（KEY_SINK）和变量赋值/注释剥离规则集中在一处维护。
/// </summary>
internal static partial class EraSafetyRules
{
    /// <summary>
    /// 绝对禁止将参数/返回值用于逻辑查找、动态表达式求值、动态表或异常抛出的内置函数。
    /// </summary>
    internal static readonly Regex KeySinkFuncRegex = new(
        @"\b(?:GETNUM|FINDELEMENT|STRFORM|EXISTVAR|VARSIZE|GETVAR|SETVAR|GETVARS|SETVARS|CSVNAME|CSVCALLNAME|CSVABL|CSVTALENT|CSVBASE|CSVEXP|CSVMARK|CSVCSTR|DT_CREATE|DT_COLUMN_ADD|DT_CELL_GET|DT_CELL_GETS|DT_CELL_SET|DT_SELECT|MAP_CREATE|MAP_GET|MAP_HAS|MAP_SET|XML_DOCUMENT|XML_GET|XML_SET|THROW)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// 字符串检索/匹配函数（在 #FUNCTIONS 返回值追踪中视为高风险逻辑键）。
    /// </summary>
    internal static readonly Regex StringMatchKeyFuncRegex = new(
        @"\b(?:STRFIND|STRCOUNT|GROUPMATCH)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// 使用冒号索引的 ERA 核心数组变量（如 TALENT:xxx、CFLAG:xxx），其键名不可翻译。
    /// </summary>
    internal static readonly Regex ColonKeyVarRegex = new(
        @"\b(?:ABL|EXP|TALENT|CFLAG|FLAG|TFLAG|BASE|MAXBASE|PALAM|JUEL|MARK|SOURCE|EQUIP|TEQUIP|STAIN|ITEM|STR|TSTR|CSTR|RELATION)\s*:",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// 与字符串字面量进行等值比较或 GROUPMATCH/STRCOUNT 字面量匹配。
    /// </summary>
    internal static readonly Regex QuotedCompareRegex = new(
        @"(?:==|!=)\s*""[^""]*""|""[^""]*""\s*(?:==|!=)|\b(?:GROUPMATCH|STRCOUNT)\s*\([^)]*""[^""]*""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// 简单赋值语句（支持 '=', '+=', '\'='）。
    /// </summary>
    internal static readonly Regex SimpleAssignRegex = new(
        @"^(?<lhs>[A-Za-z0-9_\u3000-\u9fff\uff00-\uffef:]+)\s*(?<op>'=|\+=|=)\s*(?<rhs>.+)$",
        RegexOptions.Compiled);

    /// <summary>
    /// 系统变量核心 CSV 表名（精细保护规则仅针对这些会作为变量下标的表，排除 CHARA / STR / _RENAME / GAMEBASE）。
    /// </summary>
    internal static readonly HashSet<string> CoreIdentifierCsvTables = new(StringComparer.OrdinalIgnoreCase)
    {
        "ABL", "TALENT", "MARK", "EXP", "PALAM", "BASE", "MAXBASE",
        "JUEL", "SOURCE", "EQUIP", "TEQUIP", "STAIN", "ITEM",
        "FLAG", "CFLAG", "TFLAG", "TCVAR", "EX", "RELATION"
    };

    internal static bool ContainsIdentifier(string expr, string ident)
    {
        int idx = expr.IndexOf(ident, StringComparison.OrdinalIgnoreCase);
        while (idx >= 0)
        {
            bool leftOk = idx == 0 || !(char.IsLetterOrDigit(expr[idx - 1]) || expr[idx - 1] == '_');
            int end = idx + ident.Length;
            bool rightOk = end == expr.Length || !(char.IsLetterOrDigit(expr[end]) || expr[end] == '_');
            if (leftOk && rightOk) return true;
            idx = expr.IndexOf(ident, idx + 1, StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    internal static string StripInlineComment(string line)
    {
        bool inQuotes = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '"' && (i == 0 || line[i - 1] != '\\')) inQuotes = !inQuotes;
            else if (c == ';' && !inQuotes) return line[..i];
        }
        return line;
    }
}
