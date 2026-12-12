using System.Text.RegularExpressions;
using EraTrans.Core.Models;
using MinorShift.Emuera.Runtime.Script.Statements;

namespace EraTrans.Emuera;

public sealed record CallArgSpan(int ArgIndex, string Payload, int SpanStart, int SpanEnd);

internal static partial class SafeCallAnalyzer
{
    private static readonly Regex FuncHeaderParamsRegex = new(
        @"^@([A-Za-z0-9_\u3000-\u9fff\uff00-\uffef]+)(?:\(([^)]*)\)|,\s*(.*))?$",
        RegexOptions.Compiled);

    private static readonly Regex IntReturnFuncRegex = new(
        @"\b(?:STRFIND|STRLENS|STRCOUNT|FINDELEMENT|GETNUM|VARSIZE|EXISTFILE)\s*\(",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CallStmtRegex = new(
        @"^(?:TRYC?CALL(?:FORM)?F?|CALL(?:FORM)?F?)\s+([A-Za-z0-9_\u3000-\u9fff\uff00-\uffef]+)\s*(?:,\s*(.*)|\((.*)\))?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ExprFuncCallRegex = new(
        @"\b([A-Za-z0-9_\u3000-\u9fff\uff00-\uffef]+)\s*\(",
        RegexOptions.Compiled);

    private static readonly Regex TableCueInNameRegex = new(
        @"(?:^|_)(?:BY_)?(ABL|TALENT|MARK|EXP|PALAM|BASE|MAXBASE|JUEL|SOURCE|EQUIP|TEQUIP|STAIN|ITEM|FLAG|CFLAG|TFLAG|TCVAR|EX|RELATION)(?:_|$|KEY|NAME|TYPE)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static (
        Dictionary<string, HashSet<int>> SafeMap,
        Dictionary<string, HashSet<int>> UnsafeMap,
        Dictionary<string, Dictionary<int, string>> FormalParamNames) Analyze(
        IReadOnlyList<FunctionLabelLine> labels,
        Func<MinorShift.Emuera.Runtime.Utils.ScriptPosition?, string> getRawLine,
        HashSet<FunctionCode> printCodes,
        HashSet<FunctionCode> htmlCodes,
        HashSet<FunctionCode> buttonCodes)
    {
        var funcParams = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);
        var formalParamNames = new Dictionary<string, Dictionary<int, string>>(StringComparer.OrdinalIgnoreCase);
        var funcLines = new Dictionary<string, List<(InstructionLine Instr, string Raw)>>(StringComparer.OrdinalIgnoreCase);

        foreach (var label in labels)
        {
            string fn = label.LabelName;
            string headerRaw = getRawLine(label.Position).Trim();
            var (pMap, idxToName) = ParseFormalParams(headerRaw);
            funcParams[fn] = pMap;
            formalParamNames[fn] = idxToName;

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
            var aliasToArgs = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
            foreach (var (k, v) in pMap)
            {
                AddAlias(aliasToArgs, k, v);
            }

            foreach (var (instr, raw) in lines)
            {
                if (string.IsNullOrEmpty(raw)) continue;

                // Track local string aliases across ALL referenced parameters (no early break)
                var assignM = EraSafetyRules.SimpleAssignRegex.Match(raw);
                if (assignM.Success && !IntReturnFuncRegex.IsMatch(assignM.Groups["rhs"].Value))
                {
                    string lhs = assignM.Groups["lhs"].Value.Trim();
                    string rhs = assignM.Groups["rhs"].Value;
                    foreach (var (varName, argIndices) in aliasToArgs.ToList())
                    {
                        if (EraSafetyRules.ContainsIdentifier(rhs, varName))
                        {
                            foreach (int idx in argIndices)
                            {
                                AddAlias(aliasToArgs, lhs, idx);
                            }
                        }
                    }
                }

                // Check UI_SINK
                bool isPrint = printCodes.Contains(instr.FunctionCode) || htmlCodes.Contains(instr.FunctionCode);
                bool isBtn = buttonCodes.Contains(instr.FunctionCode);
                if (isPrint || isBtn)
                {
                    string checkText = isBtn ? raw.Split(',')[0] : raw;
                    foreach (var (varName, argIndices) in aliasToArgs)
                    {
                        if (EraSafetyRules.ContainsIdentifier(checkText, varName))
                        {
                            foreach (int idx in argIndices)
                                AddSink(uiSink, fn, idx);
                        }
                    }
                }

                // Check KEY_SINK
                if (EraSafetyRules.KeySinkFuncRegex.IsMatch(raw) || EraSafetyRules.ColonKeyVarRegex.IsMatch(raw) || EraSafetyRules.QuotedCompareRegex.IsMatch(raw))
                {
                    foreach (var (varName, argIndices) in aliasToArgs)
                    {
                        if (EraSafetyRules.ContainsIdentifier(raw, varName))
                        {
                            foreach (int idx in argIndices)
                                AddSink(keySink, fn, idx);
                        }
                    }
                }

                // Collect CALL / CALLF statement argument propagation edges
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
                            foreach (var (varName, callerArgIndices) in aliasToArgs)
                            {
                                if (EraSafetyRules.ContainsIdentifier(args[idx], varName))
                                {
                                    foreach (int cIdx in callerArgIndices)
                                        callEdges.Add((fn, callee, cIdx, idx));
                                }
                            }
                        }
                    }
                }

                // Collect expression-level #FUNCTION calls (e.g. calcResult = EVALUATE(ruleText, targetChara))
                foreach (var (exprCallee, exprArgs) in ExtractExpressionFuncCalls(raw, funcParams))
                {
                    for (int idx = 0; idx < exprArgs.Count; idx++)
                    {
                        foreach (var (varName, callerArgIndices) in aliasToArgs)
                        {
                            if (EraSafetyRules.ContainsIdentifier(exprArgs[idx], varName))
                            {
                                foreach (int cIdx in callerArgIndices)
                                    callEdges.Add((fn, exprCallee, cIdx, idx));
                            }
                        }
                    }
                }
            }
        }

        // Propagate up to 8 hops across CALL / #FUNCTION edges
        for (int hop = 0; hop < 8; hop++)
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

        return (safeMap, keySink, formalParamNames);
    }

    /// <summary>
    /// 精细保护规则：避免把全量 CSV 术语表一刀切屏蔽（会误杀 eraFGOK 等游戏里的纯显示标签），
    /// 仅当同时满足「命中核心系统变量 CSV 表」与「调用上下文带有变量类型暗号（成对暗号或函数名/形参名指名）」时才拦截。
    /// </summary>
    public static bool IsProtectedCsvCallArgument(
        string callee,
        CallArgSpan targetArg,
        IReadOnlyList<CallArgSpan> allArgsAtCallSite,
        IReadOnlyDictionary<string, HashSet<string>> csvIdentifierTables,
        IReadOnlyDictionary<string, Dictionary<int, string>> formalParamNames)
    {
        if (csvIdentifierTables.Count == 0)
            return false;

        // 1. 成对暗号：同一次 CALL 中，另一参数是系统变量大类字符串（如 "MARK"、"TALENT"、"ABL"）
        foreach (var other in allArgsAtCallSite)
        {
            if (other.ArgIndex == targetArg.ArgIndex) continue;
            string candidateTable = other.Payload.Trim();
            if (EraSafetyRules.CoreIdentifierCsvTables.Contains(candidateTable) &&
                csvIdentifierTables.TryGetValue(candidateTable, out var terms) &&
                terms.Contains(targetArg.Payload))
            {
                return true;
            }
        }

        // 2. 函数名指名：如 COM_ORDER_CALC_VALUE_BY_MARK、SHOW_TALENT_EFFECT
        foreach (Match m in TableCueInNameRegex.Matches(callee))
        {
            string tableCue = m.Groups[1].Value;
            if (EraSafetyRules.CoreIdentifierCsvTables.Contains(tableCue) &&
                csvIdentifierTables.TryGetValue(tableCue, out var terms) &&
                terms.Contains(targetArg.Payload))
            {
                return true;
            }
        }

        // 3. 形参名指名：如 @FUNC(markKey, ...) / @FUNC(talentName, ...)
        if (formalParamNames.TryGetValue(callee, out var idxToParam) &&
            idxToParam.TryGetValue(targetArg.ArgIndex, out string? paramName))
        {
            foreach (Match m in TableCueInNameRegex.Matches(paramName))
            {
                string tableCue = m.Groups[1].Value;
                if (EraSafetyRules.CoreIdentifierCsvTables.Contains(tableCue) &&
                    csvIdentifierTables.TryGetValue(tableCue, out var terms) &&
                    terms.Contains(targetArg.Payload))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public static Dictionary<string, HashSet<string>> BuildCoreCsvIdentifierTables(IEnumerable<ExtractedItem> csvItems)
    {
        var tables = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in csvItems)
        {
            if (string.IsNullOrEmpty(item.CsvField) || string.IsNullOrEmpty(item.Original))
                continue;

            int colon = item.CsvField.IndexOf(':');
            if (colon <= 0) continue;

            string tableName = item.CsvField[..colon];
            if (!EraSafetyRules.CoreIdentifierCsvTables.Contains(tableName))
                continue;

            if (!tables.TryGetValue(tableName, out var set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                tables[tableName] = set;
            }
            set.Add(item.Original);
        }
        return tables;
    }

    public static (string? Callee, List<CallArgSpan> Spans) ExtractCallQuotedArgs(string rawLine)
    {
        var m = CallStmtRegex.Match(rawLine.Trim());
        if (!m.Success) return (null, []);

        string callee = m.Groups[1].Value;
        Group argGroup = m.Groups[2].Success ? m.Groups[2] : m.Groups[3];
        if (!argGroup.Success || string.IsNullOrWhiteSpace(argGroup.Value))
            return (callee, []);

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

    private static List<(string Callee, List<string> Args)> ExtractExpressionFuncCalls(
        string raw,
        Dictionary<string, Dictionary<string, int>> knownFunctions)
    {
        var results = new List<(string, List<string>)>();
        foreach (Match m in ExprFuncCallRegex.Match(raw) is { Success: true } ? ExprFuncCallRegex.Matches(raw) : Enumerable.Empty<Match>())
        {
            string fn = m.Groups[1].Value;
            if (!knownFunctions.ContainsKey(fn))
                continue;

            int openParen = m.Index + m.Length - 1;
            int depth = 1;
            bool inQuotes = false;
            int closeParen = -1;
            for (int i = openParen + 1; i < raw.Length; i++)
            {
                char ch = raw[i];
                if (ch == '"' && (i == 0 || raw[i - 1] != '\\'))
                {
                    inQuotes = !inQuotes;
                }
                else if (!inQuotes)
                {
                    if (ch == '(') depth++;
                    else if (ch == ')')
                    {
                        depth--;
                        if (depth == 0)
                        {
                            closeParen = i;
                            break;
                        }
                    }
                }
            }

            if (closeParen > openParen)
            {
                string inside = raw[(openParen + 1)..closeParen];
                results.Add((fn, SplitTopLevelCommas(inside)));
            }
        }
        return results;
    }

    private static (Dictionary<string, int> ParamToIndex, Dictionary<int, string> IndexToParam) ParseFormalParams(string headerRaw)
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["ARGS"] = 0,
            ["ARGS:0"] = 0
        };
        var idxToName = new Dictionary<int, string>();
        for (int i = 1; i <= 7; i++) map[$"ARGS:{i}"] = i;

        var m = FuncHeaderParamsRegex.Match(headerRaw);
        if (!m.Success) return (map, idxToName);

        string pList = m.Groups[2].Success ? m.Groups[2].Value : (m.Groups[3].Success ? m.Groups[3].Value : "");
        if (string.IsNullOrWhiteSpace(pList)) return (map, idxToName);

        var parts = SplitTopLevelCommas(pList);
        for (int i = 0; i < parts.Count; i++)
        {
            string p = parts[i].Split('=')[0].Trim();
            if (!string.IsNullOrEmpty(p) && !p.StartsWith("ARG", StringComparison.OrdinalIgnoreCase))
            {
                map[p] = i;
                idxToName[i] = p;
            }
        }
        return (map, idxToName);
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

    private static void AddAlias(Dictionary<string, HashSet<int>> dict, string varName, int argIdx)
    {
        if (!dict.TryGetValue(varName, out var set))
        {
            set = [];
            dict[varName] = set;
        }
        set.Add(argIdx);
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
