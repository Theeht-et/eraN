using System.Text;
using EraTrans.Core.Models;

namespace EraTrans.Emuera;

/// <summary>
/// 显示层变量名安全注入器（EraTrans v2 原生实现）：
/// 保留原始 CSV 变量定义（Talent.csv / Abl.csv / Base.csv 等）与脚本逻辑引用不动，
/// 生成只读映射函数 _ERATRANS_TR_NAME.ERB，并仅在纯显示位置将平衡的 %XXXNAME:expr[, width[, align]]%
/// 包裹为 %ERATRANS_TR_NAME(XXXNAME:expr)[, width[, align]]%。
/// </summary>
public sealed class DisplayNameTranslationInjector
{
    public const string HelperFileName = "_ERATRANS_TR_NAME.ERB";
    public const string HelperFunctionName = "ERATRANS_TR_NAME";

    private static readonly HashSet<string> VisibleNamePrefixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "TALENTNAME", "ABLNAME", "SOURCENAME", "PALAMNAME",
        "EXPNAME", "ITEMNAME", "TRAINNAME", "MARKNAME",
        "BASENAME", "EXNAME", "EQUIPNAME", "STAINNAME"
    };

    private static readonly HashSet<string> NonDisplayLineKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "IF", "ELSEIF", "SIF", "SELECTCASE", "CASE",
        "WHILE", "UNTIL", "REPEAT", "FOR",
        "RETURN", "RETURNF", "VARSET", "SETVAR",
        "#DIM", "#DIMS", "#DEFINE"
    };

    private static readonly HashSet<string> NonFormPrintCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "PRINT", "PRINTL", "PRINTW", "PRINTC", "PRINTLC",
        "PRINTK", "PRINTKL", "PRINTKW", "PRINTD", "PRINTDL", "PRINTDW",
        "PRINTPLAIN", "PRINTSINGLE", "DATA"
    };

    private static readonly UTF8Encoding Utf8WithBom = new(encoderShouldEmitUTF8Identifier: true);

    static DisplayNameTranslationInjector()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public DisplayNameInjectionReport ApplyToGameCopy(
        string gameCopyDirectory,
        IReadOnlyList<GlossaryEntry>? glossaryEntries,
        bool dryRun = false)
    {
        if (string.IsNullOrWhiteSpace(gameCopyDirectory) || !Directory.Exists(gameCopyDirectory))
            return new DisplayNameInjectionReport(0, 0, 0, null);

        string? erbDir = FindErbDirectory(gameCopyDirectory);
        if (erbDir == null)
            return new DisplayNameInjectionReport(0, 0, 0, null);

        string helperPath = Path.Combine(erbDir, HelperFileName);
        var mappings = BuildSafeMappings(glossaryEntries);

        if (mappings.Count == 0)
        {
            if (File.Exists(helperPath))
            {
                if (!dryRun)
                    WriteTextAtomic(helperPath, BuildHelperErbSource(mappings));
                return new DisplayNameInjectionReport(0, 0, 0, helperPath);
            }
            return new DisplayNameInjectionReport(0, 0, 0, null);
        }

        int modifiedFiles = 0;
        int wrappedTokens = 0;

        foreach (string erbFile in Directory.EnumerateFiles(erbDir, "*", SearchOption.AllDirectories))
        {
            if (!Path.GetExtension(erbFile).Equals(".erb", StringComparison.OrdinalIgnoreCase))
                continue;
            if (Path.GetFileName(erbFile).Equals(HelperFileName, StringComparison.OrdinalIgnoreCase))
                continue;

            string originalText = ReadGameText(erbFile);
            string rewritten = RewriteContent(originalText, out int fileWrapped);
            if (fileWrapped > 0)
            {
                if (!dryRun)
                    File.WriteAllText(erbFile, rewritten, Utf8WithBom);
                modifiedFiles++;
                wrappedTokens += fileWrapped;
            }
        }

        if (wrappedTokens == 0 && !File.Exists(helperPath))
            return new DisplayNameInjectionReport(mappings.Count, 0, 0, null);

        if (!dryRun)
            WriteTextAtomic(helperPath, BuildHelperErbSource(mappings));

        return new DisplayNameInjectionReport(mappings.Count, modifiedFiles, wrappedTokens, helperPath);
    }

    public static string RewriteContent(string content, out int totalWrapped)
    {
        totalWrapped = 0;
        if (string.IsNullOrEmpty(content))
            return content ?? string.Empty;

        var sb = new StringBuilder(content.Length + 64);
        int pos = 0;
        int len = content.Length;

        while (pos < len)
        {
            int lineEnd = content.IndexOfAny(['\r', '\n'], pos);
            string line;
            string newline;
            int nextPos;

            if (lineEnd < 0)
            {
                line = content[pos..];
                newline = string.Empty;
                nextPos = len;
            }
            else
            {
                line = content[pos..lineEnd];
                if (content[lineEnd] == '\r' && lineEnd + 1 < len && content[lineEnd + 1] == '\n')
                {
                    newline = "\r\n";
                    nextPos = lineEnd + 2;
                }
                else
                {
                    newline = content[lineEnd].ToString();
                    nextPos = lineEnd + 1;
                }
            }

            sb.Append(RewriteLine(line, out int lineWrapped));
            sb.Append(newline);
            totalWrapped += lineWrapped;
            pos = nextPos;
        }

        return sb.ToString();
    }

    public static string RewriteLine(string line, out int wrappedCount)
    {
        wrappedCount = 0;
        if (string.IsNullOrEmpty(line) || !line.Contains('%'))
            return line ?? string.Empty;

        ReadOnlySpan<char> trimmed = line.AsSpan().TrimStart();
        if (trimmed.IsEmpty || trimmed[0] == ';' || ShouldSkipLine(trimmed))
            return line;

        var output = new StringBuilder(line.Length + 32);
        int i = 0;
        int n = line.Length;

        while (i < n)
        {
            if (line[i] != '%' || IsEscaped(line, i) || !TryMatchVisibleNamePrefix(line, i + 1))
            {
                output.Append(line[i]);
                i++;
                continue;
            }

            int j = i + 1;
            int parenDepth = 0;
            bool inString = false;
            int firstTopLevelComma = -1;
            bool closed = false;

            while (j < n)
            {
                char ch = line[j];
                if (inString)
                {
                    if (ch == '"' && !IsEscaped(line, j))
                        inString = false;
                }
                else
                {
                    if (ch == '"')
                        inString = true;
                    else if (ch == '(')
                        parenDepth++;
                    else if (ch == ')')
                    {
                        if (parenDepth == 0) break;
                        parenDepth--;
                    }
                    else if (ch == ',' && parenDepth == 0 && firstTopLevelComma < 0)
                        firstTopLevelComma = j;
                    else if (ch == '%' && parenDepth == 0)
                    {
                        closed = true;
                        break;
                    }
                }
                j++;
            }

            if (!closed || parenDepth != 0 || inString)
            {
                output.Append(line[i]);
                i++;
                continue;
            }

            string expr = firstTopLevelComma >= 0
                ? line[(i + 1)..firstTopLevelComma].Trim()
                : line[(i + 1)..j].Trim();
            string formatSuffix = firstTopLevelComma >= 0
                ? line[firstTopLevelComma..j]
                : string.Empty;

            if (expr.Length == 0 || HasTopLevelOperator(expr))
            {
                output.Append(line, i, j - i + 1);
            }
            else
            {
                output.Append('%');
                output.Append(HelperFunctionName);
                output.Append('(');
                output.Append(expr);
                output.Append(')');
                output.Append(formatSuffix);
                output.Append('%');
                wrappedCount++;
            }

            i = j + 1;
        }

        return wrappedCount == 0 ? line : output.ToString();
    }

    public static string BuildHelperErbSource(IReadOnlyDictionary<string, string> mappings)
    {
        var sb = new StringBuilder();
        sb.AppendLine("; Auto-generated by EraTrans v2 (display-layer variable name translation).");
        sb.AppendLine("; Original CSV variable definitions remain untouched.");
        sb.AppendLine($"@{HelperFunctionName}(ARGS)");
        sb.AppendLine("#FUNCTIONS");
        sb.AppendLine("SELECTCASE ARGS");

        foreach ((string original, string translation) in mappings.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            sb.AppendLine($"\tCASE \"{original}\"");
            sb.AppendLine($"\t\tRETURNF \"{translation}\"");
        }

        sb.AppendLine("\tCASEELSE");
        sb.AppendLine("\t\tRETURNF ARGS");
        sb.AppendLine("ENDSELECT");
        return sb.ToString();
    }

    private static Dictionary<string, string> BuildSafeMappings(IReadOnlyList<GlossaryEntry>? entries)
    {
        var mappings = new Dictionary<string, string>(StringComparer.Ordinal);
        if (entries == null || entries.Count == 0)
            return mappings;

        foreach (var entry in entries)
        {
            string orig = (entry.Original ?? string.Empty).Trim();
            string trans = (entry.Translation ?? string.Empty).Trim();
            if (orig.Length == 0 || trans.Length == 0 || string.Equals(orig, trans, StringComparison.Ordinal))
                continue;
            if (orig.IndexOfAny(['"', '\r', '\n']) >= 0 || trans.IndexOfAny(['"', '\r', '\n']) >= 0)
                continue;

            mappings.TryAdd(orig, trans);
        }

        return mappings;
    }

    private static bool ShouldSkipLine(ReadOnlySpan<char> trimmed)
    {
        int i = 0;
        while (i < trimmed.Length &&
               !char.IsWhiteSpace(trimmed[i]) &&
               trimmed[i] is not (':' or '=' or '+' or '\'' or '('))
        {
            i++;
        }

        if (i == 0)
            return false;

        string firstToken = trimmed[..i].ToString();
        if (NonDisplayLineKeywords.Contains(firstToken))
            return true;

        // 纯非 FORM 打印命令（PRINT/PRINTL/PRINTW 等）默认不展开 %...%，除非内部包含 @"..." 插值
        if (NonFormPrintCommands.Contains(firstToken) && !trimmed.Contains("@\"", StringComparison.Ordinal))
            return true;

        // 跳过变量赋值行（如 LOCALS = %TALENTNAME:0% 或 LOCALS:0 += ...）
        while (i < trimmed.Length && trimmed[i] == ':')
        {
            i++;
            if (i < trimmed.Length && trimmed[i] == '(')
            {
                int depth = 0;
                bool inStr = false;
                while (i < trimmed.Length)
                {
                    char c = trimmed[i];
                    if (inStr)
                    {
                        if (c == '"' && (i == 0 || trimmed[i - 1] != '\\'))
                            inStr = false;
                    }
                    else if (c == '"') inStr = true;
                    else if (c == '(') depth++;
                    else if (c == ')')
                    {
                        depth--;
                        if (depth == 0) { i++; break; }
                    }
                    i++;
                }
            }
            else
            {
                while (i < trimmed.Length &&
                       !char.IsWhiteSpace(trimmed[i]) &&
                       trimmed[i] is not (':' or '=' or '+' or '\''))
                {
                    i++;
                }
            }
        }

        while (i < trimmed.Length && trimmed[i] is ' ' or '\t')
            i++;

        if (i >= trimmed.Length)
            return false;

        if (trimmed[i] == '=')
            return i + 1 >= trimmed.Length || trimmed[i + 1] != '=';

        return trimmed[i] is '+' or '\'' && i + 1 < trimmed.Length && trimmed[i + 1] == '=';
    }

    private static bool TryMatchVisibleNamePrefix(string line, int startIndex)
    {
        int pos = startIndex;
        while (pos < line.Length && char.IsAsciiLetter(line[pos]))
            pos++;

        if (pos == startIndex)
            return false;

        if (!VisibleNamePrefixes.Contains(line[startIndex..pos]))
            return false;

        while (pos < line.Length && char.IsWhiteSpace(line[pos]))
            pos++;

        return pos < line.Length && line[pos] == ':';
    }

    private static bool HasTopLevelOperator(string expr)
    {
        int parenDepth = 0;
        bool inString = false;

        for (int idx = 0; idx < expr.Length; idx++)
        {
            char ch = expr[idx];
            if (inString)
            {
                if (ch == '"' && !IsEscaped(expr, idx))
                    inString = false;
                continue;
            }

            if (ch == '"') inString = true;
            else if (ch == '(') parenDepth++;
            else if (ch == ')') { if (parenDepth > 0) parenDepth--; }
            else if (parenDepth == 0 && ch is '+' or '-' or '*' or '/' or '=' or '!' or '<' or '>' or '?' or '&' or '|')
                return true;
        }

        return false;
    }

    private static bool IsEscaped(string text, int index)
    {
        int backslashes = 0;
        for (int pos = index - 1; pos >= 0 && text[pos] == '\\'; pos--)
            backslashes++;
        return (backslashes & 1) == 1;
    }

    private static string? FindErbDirectory(string gameCopyDirectory)
    {
        string direct = Path.Combine(gameCopyDirectory, "ERB");
        if (Directory.Exists(direct))
            return direct;

        foreach (string subDir in Directory.EnumerateDirectories(gameCopyDirectory))
        {
            if (Path.GetFileName(subDir).Equals("ERB", StringComparison.OrdinalIgnoreCase))
                return subDir;
        }

        return null;
    }

    private static string ReadGameText(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);

        try
        {
            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.GetEncoding(932).GetString(bytes);
        }
    }

    private static void WriteTextAtomic(string path, string content)
    {
        string dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);
        string tmp = Path.Combine(dir, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(tmp, content, Utf8WithBom);
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmp))
                File.Delete(tmp);
        }
    }
}
