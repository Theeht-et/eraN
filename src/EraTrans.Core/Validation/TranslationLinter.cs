using System.Text;
using System.Text.RegularExpressions;

namespace EraTrans.Core.Validation;

public enum LintSeverity
{
    Warning = 0,
    Error = 1
}

public sealed record LintIssue(
    LintSeverity Severity,
    string Code,
    string Message,
    string? TextHash = null,
    string? RelFile = null,
    string? FuncName = null,
    int LineNo = 0,
    string? CommandKind = null,
    int OriginalWidth = 0,
    int TranslationWidth = 0
);

public sealed record LintReport(
    int CheckedOccurrences,
    int ErrorCount,
    int WarningCount,
    IReadOnlyList<LintIssue> Issues
);

/// <summary>
/// 阶段 1 静态翻译质检器（零引擎启动开销、纯托管跨平台）：
/// 1) 校验 FORM 表达式定界符完整性（未闭合 % / { } / \@、非法换行）；
/// 2) 按指令类型区分固定栏宽（PRINTC/PRINTLC/PRINTBUTTONC）与普通剧情文本，计算东亚等宽字符显示宽度，
///    避免对自动折行的长剧情产生误报。
/// </summary>
public static partial class TranslationLinter
{
    public const int DefaultMaxPrintCWidth = 28;

    private static readonly HashSet<string> FixedColumnCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "PRINTC", "PRINTLC", "PRINTFORMC", "PRINTFORMLC", "PRINTBUTTONC",
        "PRINTBUTTONLC", "PRINTSINGLEC"
    };

    private static readonly HashSet<string> FormLikeCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "PRINTFORM", "PRINTFORML", "PRINTFORMW", "PRINTFORMC", "PRINTFORMLC",
        "PRINTFORMD", "PRINTFORMDL", "PRINTFORMDW", "PRINTFORMS", "PRINTFORMSL",
        "PRINTFORMSW", "HTML_PRINT", "RETURNFORM", "RETURNF", "LOCALS", "RESULTS",
        "STRFORM"
    };

    [GeneratedRegex(@"\\@.*?\\@|%[^%\r\n]+%|\{[^}\r\n]+\}", RegexOptions.Singleline)]
    private static partial Regex PlaceholderSpanRegex();

    [GeneratedRegex(@"\\@", RegexOptions.None)]
    private static partial Regex TernaryMarkerRegex();

    /// <summary>
    /// 计算字符串在等宽终端/Emuera 默认字体下的近似显示宽度（半角=1，全角/CJK=2）。
    /// </summary>
    public static int GetDisplayWidth(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        int width = 0;
        foreach (Rune rune in text.EnumerateRunes())
        {
            int v = rune.Value;
            if (v is '\r' or '\n' or '\t' || char.IsControl((char)Math.Min(v, 0xFFFF)))
            {
                if (v == '\t') width += 4;
                continue;
            }
            width += IsEastAsianWide(v) ? 2 : 1;
        }
        return width;
    }

    /// <summary>
    /// 剥离 %VAR% / {EXPR} / \@COND?A#B\@ 动态占位符后，测量静态文本部分的显示宽度。
    /// </summary>
    public static int GetStaticDisplayWidth(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        string stripped = PlaceholderSpanRegex().Replace(text, string.Empty);
        return GetDisplayWidth(stripped);
    }

    public static bool IsFixedColumnCommand(string? commandKind) =>
        !string.IsNullOrWhiteSpace(commandKind) && FixedColumnCommands.Contains(commandKind.Trim());

    public static bool IsFormLikeCommand(string? commandKind)
    {
        if (string.IsNullOrWhiteSpace(commandKind)) return false;
        string cmd = commandKind.Trim();
        return FormLikeCommands.Contains(cmd)
            || cmd.StartsWith("PRINTFORM", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 格式完整性校验（用于 Commit 严格拦截与静态 Lint）：
    /// 检查非法换行、未闭合的 \@、% 和 { }。
    /// </summary>
    public static IReadOnlyList<LintIssue> ValidateFormat(
        string original,
        string translation,
        string? commandKind = null,
        string? textHash = null,
        string? relFile = null,
        string? funcName = null,
        int lineNo = 0)
    {
        var issues = new List<LintIssue>();
        if (string.IsNullOrEmpty(translation))
            return issues;

        // 1. 单行词条中绝不允许出现原始换行符
        if (!original.Contains('\n') && !original.Contains('\r')
            && (translation.Contains('\n') || translation.Contains('\r')))
        {
            issues.Add(new LintIssue(
                LintSeverity.Error,
                "RAW_NEWLINE",
                "Translation contains raw newline characters in a single-line ERB/CSV entry.",
                textHash, relFile, funcName, lineNo, commandKind));
        }

        // 2. 检查 \@...\@ 三元条件标记是否成对
        int origTernary = TernaryMarkerRegex().Count(original);
        int transTernary = TernaryMarkerRegex().Count(translation);
        if (transTernary % 2 != 0 || (origTernary > 0 && transTernary != origTernary))
        {
            issues.Add(new LintIssue(
                LintSeverity.Error,
                "UNCLOSED_TERNARY",
                $"Ternary marker '\\@' count mismatch or unclosed (expected {origTernary}, got {transTernary}).",
                textHash, relFile, funcName, lineNo, commandKind));
        }

        // 3. 仅在 FORM 类指令（或未指定指令类型但原文含配对占位符）时校验 % 和 { } 配对；
        // 普通 PRINT/PRINTL/PRINTW/CSV 中的 % 属于字面量百分号，不做 FORM 校验
        bool checkFormDelimiters = IsFormLikeCommand(commandKind)
            || (string.IsNullOrWhiteSpace(commandKind)
                && (PlaceholderSpanRegex().IsMatch(original)));

        if (checkFormDelimiters)
        {
            string withoutTernary = StripTernaryBlocks(translation);

            int percentCount = CountUnescapedChar(withoutTernary, '%');
            if (percentCount % 2 != 0)
            {
                issues.Add(new LintIssue(
                    LintSeverity.Error,
                    "UNCLOSED_PERCENT",
                    $"Unclosed '%' expression delimiter in FORM string (unescaped '%' count={percentCount}).",
                    textHash, relFile, funcName, lineNo, commandKind));
            }

            if (!AreBracesBalanced(withoutTernary))
            {
                issues.Add(new LintIssue(
                    LintSeverity.Error,
                    "UNBALANCED_BRACE",
                    "Unbalanced '{' / '}' expression delimiters in FORM string.",
                    textHash, relFile, funcName, lineNo, commandKind));
            }
        }

        return issues;
    }

    /// <summary>
    /// 综合静态质检（格式错误 + 指令感知的显示宽度溢出检查）。
    /// </summary>
    public static IReadOnlyList<LintIssue> LintOccurrence(
        string original,
        string translation,
        string? commandKind,
        int maxPrintCWidth = DefaultMaxPrintCWidth,
        string? textHash = null,
        string? relFile = null,
        string? funcName = null,
        int lineNo = 0)
    {
        var issues = new List<LintIssue>(ValidateFormat(
            original, translation, commandKind, textHash, relFile, funcName, lineNo));

        if (string.IsNullOrEmpty(translation))
            return issues;

        int origW = GetStaticDisplayWidth(original);
        int transW = GetStaticDisplayWidth(translation);

        if (IsFixedColumnCommand(commandKind))
        {
            if (transW > maxPrintCWidth && transW > origW + 4)
            {
                issues.Add(new LintIssue(
                    LintSeverity.Warning,
                    "PRINTC_OVERFLOW",
                    $"Fixed-column '{commandKind}' static display width {transW} exceeds limit {maxPrintCWidth} (original={origW}).",
                    textHash, relFile, funcName, lineNo, commandKind, origW, transW));
            }
        }
        else if (string.Equals(commandKind, "PRINTBUTTON", StringComparison.OrdinalIgnoreCase)
                 || string.Equals(commandKind, "CSV", StringComparison.OrdinalIgnoreCase))
        {
            if (origW >= 4 && transW > origW * 2 + 8)
            {
                issues.Add(new LintIssue(
                    LintSeverity.Warning,
                    "BUTTON_EXPANSION",
                    $"'{commandKind}' label display width expanded excessively ({origW} -> {transW}).",
                    textHash, relFile, funcName, lineNo, commandKind, origW, transW));
            }
        }
        else
        {
            // 普通剧情文本允许正常折行，仅拦截极端异常膨胀（如模型重复输出/幻觉）
            if (origW >= 4 && transW > origW * 3 + 40)
            {
                issues.Add(new LintIssue(
                    LintSeverity.Warning,
                    "PROSE_ANOMALY",
                    $"Translation display width ({transW}) is abnormally larger than original ({origW}).",
                    textHash, relFile, funcName, lineNo, commandKind, origW, transW));
            }
        }

        return issues;
    }

    private static string StripTernaryBlocks(string s)
    {
        var sb = new StringBuilder(s.Length);
        int i = 0;
        while (i < s.Length)
        {
            if (i + 1 < s.Length && s[i] == '\\' && s[i + 1] == '@')
            {
                int end = s.IndexOf(@"\@", i + 2, StringComparison.Ordinal);
                if (end >= 0)
                {
                    i = end + 2;
                    continue;
                }
            }
            sb.Append(s[i]);
            i++;
        }
        return sb.ToString();
    }

    private static int CountUnescapedChar(string s, char target)
    {
        int count = 0;
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '\\')
            {
                i++; // skip escaped char
                continue;
            }
            if (s[i] == target)
                count++;
        }
        return count;
    }

    private static bool AreBracesBalanced(string s)
    {
        int depth = 0;
        bool inPercent = false;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '\\')
            {
                i++;
                continue;
            }
            if (c == '%')
            {
                inPercent = !inPercent;
                continue;
            }
            if (inPercent) continue;

            if (c == '{') depth++;
            else if (c == '}')
            {
                if (depth == 0) return false;
                depth--;
            }
        }
        return depth == 0;
    }

    private static bool IsEastAsianWide(int v)
    {
        return (v >= 0x1100 && v <= 0x115F)
            || v == 0x2329 || v == 0x232A
            || (v >= 0x2E80 && v <= 0x303E)
            || (v >= 0x3040 && v <= 0xA4CF)
            || (v >= 0xAC00 && v <= 0xD7A3)
            || (v >= 0xF900 && v <= 0xFAFF)
            || (v >= 0xFE10 && v <= 0xFE19)
            || (v >= 0xFE30 && v <= 0xFE6F)
            || (v >= 0xFF01 && v <= 0xFF60)
            || (v >= 0xFFE0 && v <= 0xFFE6)
            || (v >= 0x20000 && v <= 0x2FFFD)
            || (v >= 0x30000 && v <= 0x3FFFD);
    }
}
