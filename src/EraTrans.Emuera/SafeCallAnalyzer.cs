using System.Text.RegularExpressions;
using MinorShift.Emuera.Runtime.Script.Statements;

namespace EraTrans.Emuera;

public sealed record UnresolvedCallStat(string FuncName, int Count);

public sealed record ExtractionDiagnostics(
    int SafeCallFuncCount,
    int SafeCallArgCount,
    int BlockedCallArgCount,
    IReadOnlyList<UnresolvedCallStat> TopUnresolvedCalls,
    int SafeReturnFuncCount = 0,
    int SafeReturnTextCount = 0
);

public sealed record CallArgSpan(int ArgIndex, string Payload, int SpanStart, int SpanEnd);

internal static partial class SafeCallAnalyzer
{
    private static readonly Regex FuncHeaderParamsRegex = new(
        @"^@([A-Za-z0-9_\u3000-\u9fff\uff00-\uffef]+)(?:\(([^)]*)\)|,\s*(.*))?$",
        RegexOptions.Compiled);

    private static readonly Regex IntReturnFuncRegex = new(
        @"\b(?:STRFIND|STRLENS|STRCOUNT|FINDELEMENT|GETNUM|VARSIZE|EXISTFILE)\s*\(",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex KeySinkFuncRegex = new(
        @"\b(?:GETNUM|FINDELEMENT|CSVNAME|CSVCALLNAME|CSVABL|CSVTALENT|CSVBASE|CSVEXP|CSVMARK|CSVCSTR|DT_CREATE|DT_COLUMN_ADD|DT_CELL_GET|DT_CELL_GETS|DT_CELL_SET|DT_SELECT|MAP_CREATE|MAP_GET|MAP_HAS|MAP_SET|XML_DOCUMENT|XML_GET|XML_SET|THROW)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ColonKeyVarRegex = new(
        @"\b(?:ABL|EXP|TALENT|CFLAG|FLAG|TFLAG|BASE|MAXBASE|PALAM|JUEL|MARK|SOURCE|EQUIP|TEQUIP|STAIN|ITEM|STR|TSTR|CSTR|RELATION)\s*:",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex QuotedCompareRegex = new(
        @"(?:==|!=)\s*""[^""]*""|""[^""]*""\s*(?:==|!=)|\b(?:GROUPMATCH|STRCOUNT)\s*\([^)]*""[^""]*""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SimpleAssignRegex = new(
        @"^([A-Za-z0-9_\u3000-\u9fff\uff00-\uffef:]+)\s*(?:'=|\+=|=)\s*(.+)$",
        RegexOptions.Compiled);

    private static readonly Regex CallStmtRegex = new(
        @"^(?:TRYC?CALL(?:FORM)?F?|CALL(?:FORM)?F?)\s+([A-Za-z0-9_\u3000-\u9fff\uff00-\uffef]+)\s*(?:,\s*(.*)|\((.*)\))?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static (Dictionary<string, HashSet<int>> SafeMap, Dictionary<string, HashSet<int>> UnsafeMap) Analyze(
        IReadOnlyList<FunctionLabelLine> labels,
        Func<MinorShift.Emuera.Runtime.Utils.ScriptPosition?, string> getRawLine,
        HashSet<FunctionCode> printCodes,
        HashSet<FunctionCode> htmlCodes,
        HashSet<FunctionCode> buttonCodes)
    {
        var funcParams = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);
        var funcLines = new Dictionary<string, List<(InstructionLine Instr, string Raw)>>(StringComparer.OrdinalIgnoreCase);

        foreach (var label in labels)
        {
            string fn = label.LabelName;
            string headerRaw = getRawLine(label.Position).Trim();
            var pMap = ParseFormalParams(headerRaw);
            funcParams[fn] = pMap;

            var list = new List<(InstructionLine, string)>();
            LogicalLine? cur = label.NextLine;
            while (cur != null && cur is not NullLine && cur is not FunctionLabelLine)
            {
                if (cur is InstructionLine instr && instr.Position != null)
                {
                    list.Add((instr, getRawLine(instr.Position).Trim()));
                }
                cur = cur.NextLine;
            }
            funcLines[fn] = list;
        }

        var uiSink = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
        var keySink = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
        var callEdges = new List<(string Caller, string Callee, int CallerArgIdx, int CalleeArgIdx)>();

        foreach (var (fn, lines) in funcLines)
        {
            var pMap = funcParams[fn];
            var aliasToArg = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var (k, v) in pMap) aliasToArg[k] = v;

            foreach (var (instr, raw) in lines)
            {
                if (string.IsNullOrEmpty(raw)) continue;

                // Track local string aliases (skip integer-returning functions)
                var assignM = SimpleAssignRegex.Match(raw);
                if (assignM.Success && !IntReturnFuncRegex.IsMatch(assignM.Groups[2].Value))
                {
                    string lhs = assignM.Groups[1].Value.Trim();
                    string rhs = assignM.Groups[2].Value;
                    foreach (var (varName, argIdx) in aliasToArg.ToList())
                    {
                        if (ContainsIdentifier(rhs, varName))
                        {
                            aliasToArg[lhs] = argIdx;
                            break;
                        }
                    }
                }

                // Check UI_SINK
                bool isPrint = printCodes.Contains(instr.FunctionCode) || htmlCodes.Contains(instr.FunctionCode);
                bool isBtn = buttonCodes.Contains(instr.FunctionCode);
                if (isPrint || isBtn)
                {
                    string checkText = isBtn ? raw.Split(',')[0] : raw;
                    foreach (var (varName, argIdx) in aliasToArg)
                    {
                        if (ContainsIdentifier(checkText, varName))
                        {
                            AddSink(uiSink, fn, argIdx);
                        }
                    }
                }

                // Check KEY_SINK
                if (KeySinkFuncRegex.IsMatch(raw) || ColonKeyVarRegex.IsMatch(raw) || QuotedCompareRegex.IsMatch(raw))
                {
                    foreach (var (varName, argIdx) in aliasToArg)
                    {
                        if (ContainsIdentifier(raw, varName))
                        {
                            AddSink(keySink, fn, argIdx);
                        }
                    }
                }

                // Collect CALL argument propagation edges
                var callM = CallStmtRegex.Match(raw);
                if (callM.Success)
                {
                    string callee = callM.Groups[1].Value;
                    string argStr = callM.Groups[2].Success ? callM.Groups[2].Value : (callM.Groups[3].Success ? callM.Groups[3].Value : "");
                    if (!string.IsNullOrEmpty(argStr))
                    {
                        var args = SplitTopLevelCommas(argStr);
                        for (int idx = 0; idx < args.Count; idx++)
                        {
                            foreach (var (varName, callerArgIdx) in aliasToArg)
                            {
                                if (ContainsIdentifier(args[idx], varName))
                                {
                                    callEdges.Add((fn, callee, callerArgIdx, idx));
                                }
                            }
                        }
                    }
                }
            }
        }

        // Propagate 3 hops across CALL edges
        for (int hop = 0; hop < 3; hop++)
        {
            bool changed = false;
            foreach (var (caller, callee, callerIdx, calleeIdx) in callEdges)
            {
                if (uiSink.TryGetValue(callee, out var cUi) && cUi.Contains(calleeIdx))
                {
                    if (AddSink(uiSink, caller, callerIdx)) changed = true;
                }
                if (keySink.TryGetValue(callee, out var cKey) && cKey.Contains(calleeIdx))
                {
                    if (AddSink(keySink, caller, callerIdx)) changed = true;
                }
            }
            if (!changed) break;
        }

        var safeMap = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (fn, uiIndices) in uiSink)
        {
            keySink.TryGetValue(fn, out var kIndices);
            foreach (int idx in uiIndices)
            {
                if (kIndices == null || !kIndices.Contains(idx))
                {
                    AddSink(safeMap, fn, idx);
                }
            }
        }

        return (safeMap, keySink);
    }

    public static (string? Callee, List<CallArgSpan> Spans) ExtractCallQuotedArgs(string rawLine)
    {
        var m = CallStmtRegex.Match(rawLine.Trim());
        if (!m.Success) return (null, []);

        string callee = m.Groups[1].Value;
        Group argGroup = m.Groups[2].Success ? m.Groups[2] : m.Groups[3];
        if (!argGroup.Success || string.IsNullOrWhiteSpace(argGroup.Value))
            return (callee, []);

        // Map relative offset inside rawLine
        int leadingTrim = rawLine.Length - rawLine.TrimStart().Length;
        int baseOffset = leadingTrim + argGroup.Index;
        string argStr = argGroup.Value;

        var result = new List<CallArgSpan>();
        int argIdx = 0;
        int start = 0;
        int depth = 0;
        bool inQuotes = false;

        for (int i = 0; i <= argStr.Length; i++)
        {
            bool atEnd = i == argStr.Length;
            char ch = atEnd ? ',' : argStr[i];
            if (!atEnd)
            {
                if (ch == '"' && (i == 0 || argStr[i - 1] != '\\')) inQuotes = !inQuotes;
                else if (!inQuotes)
                {
                    if (ch == '(') depth++;
                    else if (ch == ')' && depth > 0) depth--;
                }
            }

            if (atEnd || (!inQuotes && depth == 0 && ch == ','))
            {
                string rawArg = argStr[start..i];
                int trimLeft = rawArg.Length - rawArg.TrimStart().Length;
                string trimmed = rawArg.Trim();

                // Match @"..." or "..."
                if (trimmed.StartsWith("@\"", StringComparison.Ordinal) && trimmed.EndsWith('"') && trimmed.Length >= 3)
                {
                    int spanStart = baseOffset + start + trimLeft + 2;
                    int spanEnd = baseOffset + start + trimLeft + trimmed.Length - 1;
                    result.Add(new CallArgSpan(argIdx, trimmed[2..^1], spanStart, spanEnd));
                }
                else if (trimmed.StartsWith('"') && trimmed.EndsWith('"') && trimmed.Length >= 2)
                {
                    int spanStart = baseOffset + start + trimLeft + 1;
                    int spanEnd = baseOffset + start + trimLeft + trimmed.Length - 1;
                    result.Add(new CallArgSpan(argIdx, trimmed[1..^1], spanStart, spanEnd));
                }

                argIdx++;
                start = i + 1;
            }
        }

        return (callee, result);
    }

    private static Dictionary<string, int> ParseFormalParams(string headerRaw)
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["ARGS"] = 0,
            ["ARGS:0"] = 0
        };
        for (int i = 1; i <= 7; i++) map[$"ARGS:{i}"] = i;

        var m = FuncHeaderParamsRegex.Match(headerRaw);
        if (!m.Success) return map;

        string pList = m.Groups[2].Success ? m.Groups[2].Value : (m.Groups[3].Success ? m.Groups[3].Value : "");
        if (string.IsNullOrWhiteSpace(pList)) return map;

        var parts = SplitTopLevelCommas(pList);
        for (int i = 0; i < parts.Count; i++)
        {
            string p = parts[i].Split('=')[0].Trim();
            if (!string.IsNullOrEmpty(p) && !p.StartsWith("ARG", StringComparison.OrdinalIgnoreCase))
            {
                map[p] = i;
            }
        }
        return map;
    }

    private static List<string> SplitTopLevelCommas(string s)
    {
        var list = new List<string>();
        int start = 0;
        int depth = 0;
        bool inQuotes = false;
        for (int i = 0; i <= s.Length; i++)
        {
            bool atEnd = i == s.Length;
            char ch = atEnd ? ',' : s[i];
            if (!atEnd)
            {
                if (ch == '"' && (i == 0 || s[i - 1] != '\\')) inQuotes = !inQuotes;
                else if (!inQuotes)
                {
                    if (ch == '(') depth++;
                    else if (ch == ')' && depth > 0) depth--;
                }
            }
            if (atEnd || (!inQuotes && depth == 0 && ch == ','))
            {
                list.Add(s[start..i].Trim());
                start = i + 1;
            }
        }
        return list;
    }

    private static bool ContainsIdentifier(string expr, string ident)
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

    private static bool AddSink(Dictionary<string, HashSet<int>> dict, string fn, int idx)
    {
        if (!dict.TryGetValue(fn, out var set))
        {
            set = [];
            dict[fn] = set;
        }
        return set.Add(idx);
    }
}
