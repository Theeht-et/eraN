using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using MinorShift.Emuera.Analysis;
using MinorShift.Emuera.Headless;
using MinorShift.Emuera.Runtime.Script.Data;
using MinorShift.Emuera.Runtime.Script.Statements;
using MinorShift.Emuera.Runtime.Utils;

namespace EraTrans.Emuera;

public sealed record VectorGenOptions(
    IReadOnlyList<string>? Functions = null,
    int MaxVectorsPerFunction = 64,
    bool IncludeBranchlessFunctions = true
);

public sealed record VectorGenReport(
    IReadOnlyList<BatchTestCase> Vectors,
    int TotalFunctionsScanned,
    int TotalBranchPathsFound,
    int UnsolvableBranchesSkipped,
    IReadOnlyList<string> Warnings
);

/// <summary>
/// Phase 3: Traverses Emuera AST with a real condition_stack (inheriting outer IF/SELECTCASE
/// conditions and negating prior IF/ELSEIF/CASE siblings) to automatically synthesize
/// BatchTestCase vectors (VarOverrides + ForcedRand) for headless batch execution.
/// </summary>
public sealed partial class ConditionStackVectorGenerator
{
    private abstract record ConditionFrame
    {
        public List<string> NegatedPriors { get; } = [];
        public string? CurrentCondition { get; set; }
        public bool InElse { get; set; }
    }

    private sealed record IfFrame : ConditionFrame;

    private sealed record SelectCaseFrame(string SelectorExpr) : ConditionFrame;

    private sealed class IntDomain
    {
        public long? Min { get; set; }
        public long? Max { get; set; }
        public bool MinInclusive { get; set; } = true;
        public bool MaxInclusive { get; set; } = true;
        public HashSet<long> Forbidden { get; } = [];
        public long? Exact { get; set; }

        public bool AddEqual(long value)
        {
            if (Exact.HasValue && Exact.Value != value)
                return false;
            if (Forbidden.Contains(value))
                return false;
            Exact = value;
            return IsSatisfiedBy(value);
        }

        public void AddNotEqual(long value) => Forbidden.Add(value);

        public void AddLowerBound(long value, bool inclusive)
        {
            if (!Min.HasValue || value > Min.Value || (value == Min.Value && !inclusive && MinInclusive))
            {
                Min = value;
                MinInclusive = inclusive;
            }
        }

        public void AddUpperBound(long value, bool inclusive)
        {
            if (!Max.HasValue || value < Max.Value || (value == Max.Value && !inclusive && MaxInclusive))
            {
                Max = value;
                MaxInclusive = inclusive;
            }
        }

        public bool IsSatisfiedBy(long val)
        {
            if (Exact.HasValue && val != Exact.Value) return false;
            if (Forbidden.Contains(val)) return false;
            if (Min.HasValue)
            {
                if (MinInclusive ? val < Min.Value : val <= Min.Value) return false;
            }
            if (Max.HasValue)
            {
                if (MaxInclusive ? val > Max.Value : val >= Max.Value) return false;
            }
            return true;
        }

        public bool TryPickValue(long defaultMin, long defaultMax, out long picked)
        {
            if (Exact.HasValue)
            {
                picked = Exact.Value;
                return IsSatisfiedBy(picked);
            }

            long lo = Min.HasValue ? (MinInclusive ? Min.Value : Min.Value + 1) : defaultMin;
            long hi = Max.HasValue ? (MaxInclusive ? Max.Value : Max.Value - 1) : defaultMax;

            if (lo > hi)
            {
                picked = 0;
                return false;
            }

            // Prefer 0 if in range and not forbidden, else lo, else scan up to a reasonable bound
            if (0 >= lo && 0 <= hi && IsSatisfiedBy(0))
            {
                picked = 0;
                return true;
            }

            long scanLimit = Math.Min(hi, lo + 256);
            for (long cand = lo; cand <= scanLimit; cand++)
            {
                if (IsSatisfiedBy(cand))
                {
                    picked = cand;
                    return true;
                }
            }

            picked = 0;
            return false;
        }

        public IntDomain Clone()
        {
            var copy = new IntDomain
            {
                Min = Min,
                Max = Max,
                MinInclusive = MinInclusive,
                MaxInclusive = MaxInclusive,
                Exact = Exact
            };
            foreach (long f in Forbidden) copy.Forbidden.Add(f);
            return copy;
        }
    }

    private sealed class StrDomain
    {
        public string? Exact { get; set; }
        public HashSet<string> Forbidden { get; } = new(StringComparer.Ordinal);

        public bool AddEqual(string value)
        {
            if (Exact != null && !string.Equals(Exact, value, StringComparison.Ordinal))
                return false;
            if (Forbidden.Contains(value))
                return false;
            Exact = value;
            return true;
        }

        public void AddNotEqual(string value) => Forbidden.Add(value);

        public bool TryPickValue(out string picked)
        {
            if (Exact != null)
            {
                picked = Exact;
                return !Forbidden.Contains(picked);
            }

            string[] candidates = ["", "0", "1", "test"];
            foreach (string c in candidates)
            {
                if (!Forbidden.Contains(c))
                {
                    picked = c;
                    return true;
                }
            }

            picked = "_eratrans_other_";
            return !Forbidden.Contains(picked);
        }

        public StrDomain Clone()
        {
            var copy = new StrDomain { Exact = Exact };
            foreach (string f in Forbidden) copy.Forbidden.Add(f);
            return copy;
        }
    }

    private sealed class SolverState
    {
        public Dictionary<string, IntDomain> IntVars { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, StrDomain> StrVars { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<(long Modulo, IntDomain Domain)> RandConstraints { get; } = [];

        public IntDomain GetOrCreateInt(string name)
        {
            if (!IntVars.TryGetValue(name, out var dom))
            {
                dom = new IntDomain();
                IntVars[name] = dom;
            }
            return dom;
        }

        public StrDomain GetOrCreateStr(string name)
        {
            if (!StrVars.TryGetValue(name, out var dom))
            {
                dom = new StrDomain();
                StrVars[name] = dom;
            }
            return dom;
        }

        public SolverState Clone()
        {
            var copy = new SolverState();
            foreach (var (k, v) in IntVars) copy.IntVars[k] = v.Clone();
            foreach (var (k, v) in StrVars) copy.StrVars[k] = v.Clone();
            foreach (var (mod, dom) in RandConstraints) copy.RandConstraints.Add((mod, dom.Clone()));
            return copy;
        }
    }

    [GeneratedRegex(@"^RAND\s*(?::\s*(\d+)|\(\s*(\d+)\s*\))$", RegexOptions.IgnoreCase)]
    private static partial Regex RandExprRegex();

    [GeneratedRegex(@"^\s*(.+?)\s*(==|!=|>=|<=|>|<|=)\s*(.+?)\s*$")]
    private static partial Regex ComparisonRegex();

    [GeneratedRegex(@"^!?\s*[A-Za-z_\u3000-\u9fff\uff00-\uffef][A-Za-z0-9_:\u3000-\u9fff\uff00-\uffef]*$")]
    private static partial Regex BareVarRegex();

    static ConditionStackVectorGenerator()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public VectorGenReport Generate(string gameDirectory, VectorGenOptions? options = null)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory) || !Directory.Exists(gameDirectory))
            throw new DirectoryNotFoundException($"Game directory not found: {gameDirectory}");

        options ??= new VectorGenOptions();
        string erbRoot = ResolveSubDir(gameDirectory, "ERB");

        var targetSet = options.Functions != null && options.Functions.Count > 0
            ? new HashSet<string>(options.Functions.Select(f => f.TrimStart('@')), StringComparer.OrdinalIgnoreCase)
            : null;

        var vectors = new List<BatchTestCase>();
        var warnings = new List<string>();
        int functionsScanned = 0;
        int branchPathsFound = 0;
        int unsolvableSkipped = 0;

        var lineCache = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);

        string[] GetLines(string fullPath)
        {
            if (!lineCache.TryGetValue(fullPath, out var lines))
            {
                lines = File.Exists(fullPath) ? ReadGameLines(fullPath) : [];
                lineCache[fullPath] = lines;
            }
            return lines;
        }

        string ResolveErbFullPath(ScriptPosition? pos)
        {
            if (pos == null || string.IsNullOrEmpty(pos.Value.Filename))
                return string.Empty;

            string rawPath = pos.Value.Filename.Replace('\\', Path.DirectorySeparatorChar);
            if (Path.IsPathRooted(rawPath) && File.Exists(rawPath))
                return rawPath;

            string trimmed = rawPath.TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string fromRoot = Path.DirectorySeparatorChar + trimmed;
            if (File.Exists(fromRoot))
                return fromRoot;

            string fullPath = Path.Combine(erbRoot, trimmed);
            if (!File.Exists(fullPath))
                fullPath = ResolveCaseInsensitivePath(erbRoot, trimmed);
            return fullPath;
        }

        string GetRawLine(ScriptPosition? pos)
        {
            if (pos == null || pos.Value.LineNo <= 0)
                return string.Empty;

            string fullPath = ResolveErbFullPath(pos);
            if (string.IsNullOrEmpty(fullPath))
                return string.Empty;

            var lines = GetLines(fullPath);
            int idx = pos.Value.LineNo - 1;
            return idx >= 0 && idx < lines.Length ? lines[idx] : string.Empty;
        }

        EmueraAnalyzer.AnalyzeAndInspect(gameDirectory, (_, _, labelDic, _) =>
        {
            if (labelDic == null)
                return;

            var allLabels = labelDic.GetAllLabels(false);
            foreach (var label in allLabels)
            {
                string funcName = label.LabelName;
                if (targetSet != null && !targetSet.Contains(funcName))
                    continue;
                if (funcName.StartsWith("ERATRANS_", StringComparison.OrdinalIgnoreCase))
                    continue;

                functionsScanned++;
                var stack = new Stack<ConditionFrame>();
                string? pendingSif = null;
                var seenKeys = new HashSet<string>(StringComparer.Ordinal);
                int emittedForFunc = 0;

                void TryEmitCurrentPath(string? extraSifCond)
                {
                    if (emittedForFunc >= options.MaxVectorsPerFunction)
                        return;

                    var pos = new List<string>();
                    var neg = new List<string>();

                    foreach (var frame in stack.Reverse())
                    {
                        foreach (string p in frame.NegatedPriors)
                        {
                            if (!string.IsNullOrWhiteSpace(p))
                                neg.Add(p);
                        }
                        if (!string.IsNullOrWhiteSpace(frame.CurrentCondition))
                            pos.Add(frame.CurrentCondition!);
                    }

                    if (!string.IsNullOrWhiteSpace(extraSifCond))
                        pos.Add(extraSifCond!);

                    if (pos.Count == 0 && neg.Count == 0 && !options.IncludeBranchlessFunctions)
                        return;

                    string dedupKey = string.Join("&&", pos) + "||NOT:" + string.Join(";", neg);
                    if (!seenKeys.Add(dedupKey))
                        return;

                    branchPathsFound++;
                    if (TrySolve(pos, neg, out var varOverrides, out var forcedRand))
                    {
                        emittedForFunc++;
                        string caseId = $"{funcName}_v{emittedForFunc}";
                        vectors.Add(new BatchTestCase(
                            CaseId: caseId,
                            FuncName: funcName,
                            VarOverrides: varOverrides.Count > 0 ? varOverrides : null,
                            ForcedRand: forcedRand));
                    }
                    else
                    {
                        unsolvableSkipped++;
                    }
                }

                bool hasExecutableAtRoot = false;
                LogicalLine? cur = label.NextLine;
                while (cur != null && cur is not NullLine && cur is not FunctionLabelLine)
                {
                    if (cur is not InstructionLine instr || instr.Position == null)
                    {
                        cur = cur.NextLine;
                        continue;
                    }

                    var code = instr.FunctionCode;
                    string raw = StripInlineComment(GetRawLine(instr.Position)).Trim();

                    if (code == FunctionCode.SIF)
                    {
                        pendingSif = ExtractAfterKeyword(raw, "SIF");
                        cur = cur.NextLine;
                        continue;
                    }

                    if (code == FunctionCode.IF)
                    {
                        pendingSif = null;
                        var frame = new IfFrame { CurrentCondition = ExtractAfterKeyword(raw, "IF") };
                        stack.Push(frame);
                        cur = cur.NextLine;
                        continue;
                    }

                    if (code == FunctionCode.ELSEIF)
                    {
                        pendingSif = null;
                        if (stack.Count > 0 && stack.Peek() is IfFrame frame)
                        {
                            if (!string.IsNullOrWhiteSpace(frame.CurrentCondition))
                                frame.NegatedPriors.Add(frame.CurrentCondition!);
                            frame.CurrentCondition = ExtractAfterKeyword(raw, "ELSEIF");
                        }
                        cur = cur.NextLine;
                        continue;
                    }

                    if (code == FunctionCode.ELSE)
                    {
                        pendingSif = null;
                        if (stack.Count > 0 && stack.Peek() is IfFrame frame)
                        {
                            if (!string.IsNullOrWhiteSpace(frame.CurrentCondition))
                                frame.NegatedPriors.Add(frame.CurrentCondition!);
                            frame.CurrentCondition = null;
                            frame.InElse = true;
                        }
                        cur = cur.NextLine;
                        continue;
                    }

                    if (code == FunctionCode.ENDIF)
                    {
                        pendingSif = null;
                        if (stack.Count > 0 && stack.Peek() is IfFrame)
                            stack.Pop();
                        cur = cur.NextLine;
                        continue;
                    }

                    if (code == FunctionCode.SELECTCASE)
                    {
                        pendingSif = null;
                        string sel = ExtractAfterKeyword(raw, "SELECTCASE");
                        stack.Push(new SelectCaseFrame(sel));
                        cur = cur.NextLine;
                        continue;
                    }

                    if (code == FunctionCode.CASE)
                    {
                        pendingSif = null;
                        if (stack.Count > 0 && stack.Peek() is SelectCaseFrame frame)
                        {
                            if (!string.IsNullOrWhiteSpace(frame.CurrentCondition))
                                frame.NegatedPriors.Add(frame.CurrentCondition!);
                            string caseArgs = ExtractAfterKeyword(raw, "CASE");
                            frame.CurrentCondition = BuildSelectCaseCondition(frame.SelectorExpr, caseArgs);
                        }
                        cur = cur.NextLine;
                        continue;
                    }

                    if (code == FunctionCode.CASEELSE)
                    {
                        pendingSif = null;
                        if (stack.Count > 0 && stack.Peek() is SelectCaseFrame frame)
                        {
                            if (!string.IsNullOrWhiteSpace(frame.CurrentCondition))
                                frame.NegatedPriors.Add(frame.CurrentCondition!);
                            frame.CurrentCondition = null;
                            frame.InElse = true;
                        }
                        cur = cur.NextLine;
                        continue;
                    }

                    if (code == FunctionCode.ENDSELECT)
                    {
                        pendingSif = null;
                        if (stack.Count > 0 && stack.Peek() is SelectCaseFrame)
                            stack.Pop();
                        cur = cur.NextLine;
                        continue;
                    }

                    // Skip data sublines and non-control declarations
                    if (code is FunctionCode.DATA or FunctionCode.DATAFORM or FunctionCode.DATALIST or FunctionCode.ENDLIST or FunctionCode.ENDDATA)
                    {
                        cur = cur.NextLine;
                        continue;
                    }

                    if (stack.Count == 0 && pendingSif == null)
                    {
                        bool isTrailingReturn = emittedForFunc > 0 &&
                            code is FunctionCode.RETURN or FunctionCode.RETURNFORM or FunctionCode.RETURNF;
                        if (!isTrailingReturn && !hasExecutableAtRoot)
                        {
                            hasExecutableAtRoot = true;
                            TryEmitCurrentPath(null);
                        }
                    }
                    else
                    {
                        TryEmitCurrentPath(pendingSif);
                    }

                    pendingSif = null;
                    cur = cur.NextLine;
                }
            }
        });

        return new VectorGenReport(vectors, functionsScanned, branchPathsFound, unsolvableSkipped, warnings);
    }

    internal static bool TrySolve(
        IReadOnlyList<string> positiveConds,
        IReadOnlyList<string> negativeConds,
        out Dictionary<string, object?> varOverrides,
        out IReadOnlyList<long>? forcedRand)
    {
        varOverrides = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        forcedRand = null;

        var state = new SolverState();

        // 1. Apply all positive conditions
        if (!ApplyPositiveList(state, positiveConds))
            return false;

        // 2. Apply all negated prior sibling conditions
        foreach (string neg in negativeConds)
        {
            if (!ApplyNegatedCondition(state, neg))
                return false;
        }

        // 3. Materialize variable overrides
        foreach (var (varName, dom) in state.IntVars)
        {
            if (!dom.TryPickValue(-10000, 100000, out long val))
                return false;
            varOverrides[varName] = val;
        }

        foreach (var (varName, dom) in state.StrVars)
        {
            if (!dom.TryPickValue(out string val))
                return false;
            varOverrides[varName] = val;
        }

        // 4. Materialize forced_rand values
        if (state.RandConstraints.Count > 0)
        {
            var rands = new List<long>(state.RandConstraints.Count);
            foreach (var (mod, dom) in state.RandConstraints)
            {
                long maxAllowed = Math.Max(0, mod - 1);
                if (!dom.TryPickValue(0, maxAllowed, out long val))
                    return false;
                rands.Add(val);
            }
            forcedRand = rands;
        }

        return true;
    }

    private static bool ApplyPositiveList(SolverState state, IReadOnlyList<string> conds)
    {
        foreach (string cond in conds)
        {
            if (!ApplyPositiveExpr(state, cond))
                return false;
        }
        return true;
    }

    private static bool ApplyPositiveExpr(SolverState state, string expr)
    {
        expr = StripOuterParens(expr.Trim());
        if (string.IsNullOrEmpty(expr))
            return true;

        // Split by && first
        var andParts = SplitTopLevel(expr, "&&");
        if (andParts.Count > 1)
        {
            foreach (string part in andParts)
            {
                if (!ApplyPositiveExpr(state, part))
                    return false;
            }
            return true;
        }

        // Split by ||: pick the first satisfiable branch
        var orParts = SplitTopLevel(expr, "||");
        if (orParts.Count > 1)
        {
            foreach (string part in orParts)
            {
                var candidate = state.Clone();
                if (ApplyPositiveExpr(candidate, part))
                {
                    CopyState(candidate, state);
                    return true;
                }
            }
            return false;
        }

        return ApplyAtomicCondition(state, expr, negate: false);
    }

    private static bool ApplyNegatedCondition(SolverState state, string expr)
    {
        expr = StripOuterParens(expr.Trim());
        if (string.IsNullOrEmpty(expr))
            return true;

        // !(A || B) == !A && !B
        var orParts = SplitTopLevel(expr, "||");
        if (orParts.Count > 1)
        {
            foreach (string part in orParts)
            {
                if (!ApplyNegatedCondition(state, part))
                    return false;
            }
            return true;
        }

        // !(A && B) == !A || !B -> try negating any single clause that remains satisfiable
        var andParts = SplitTopLevel(expr, "&&");
        if (andParts.Count > 1)
        {
            foreach (string part in andParts)
            {
                var candidate = state.Clone();
                if (ApplyNegatedCondition(candidate, part))
                {
                    CopyState(candidate, state);
                    return true;
                }
            }
            return false;
        }

        return ApplyAtomicCondition(state, expr, negate: true);
    }

    private static bool ApplyAtomicCondition(SolverState state, string expr, bool negate)
    {
        expr = StripOuterParens(expr.Trim());
        if (string.IsNullOrEmpty(expr))
            return true;

        if (expr.StartsWith("!", StringComparison.Ordinal))
        {
            return ApplyAtomicCondition(state, expr[1..].Trim(), !negate);
        }

        var compMatch = ComparisonRegex().Match(expr);
        if (compMatch.Success)
        {
            string lhs = compMatch.Groups[1].Value.Trim();
            string op = compMatch.Groups[2].Value;
            if (op == "=") op = "==";
            string rhs = compMatch.Groups[3].Value.Trim();

            if (negate)
                op = NegateOp(op);

            // Check if LHS is RAND:N or RAND(N)
            var randMatch = RandExprRegex().Match(lhs);
            if (randMatch.Success && TryParseLong(rhs, out long randRhs))
            {
                long mod = long.Parse(randMatch.Groups[1].Success ? randMatch.Groups[1].Value : randMatch.Groups[2].Value, CultureInfo.InvariantCulture);
                if (mod <= 0) mod = 1;
                var dom = new IntDomain();
                dom.AddLowerBound(0, true);
                dom.AddUpperBound(mod - 1, true);
                if (!ApplyIntOp(dom, op, randRhs))
                    return false;
                state.RandConstraints.Add((mod, dom));
                return true;
            }

            // String literal on RHS
            if (TryUnquoteString(rhs, out string? strLit))
            {
                if (!IsAssignableVar(lhs))
                    return true; // Skip complex expressions gracefully
                var sdom = state.GetOrCreateStr(lhs);
                if (op == "==") return sdom.AddEqual(strLit!);
                if (op == "!=") { sdom.AddNotEqual(strLit!); return true; }
                return true;
            }

            // Integer literal on RHS
            if (TryParseLong(rhs, out long numRhs))
            {
                if (!IsAssignableVar(lhs))
                    return true;
                var idom = state.GetOrCreateInt(lhs);
                return ApplyIntOp(idom, op, numRhs);
            }

            return true;
        }

        // Bare RAND:N (truthy => != 0, falsy => == 0)
        var bareRand = RandExprRegex().Match(expr);
        if (bareRand.Success)
        {
            long mod = long.Parse(bareRand.Groups[1].Success ? bareRand.Groups[1].Value : bareRand.Groups[2].Value, CultureInfo.InvariantCulture);
            if (mod <= 0) mod = 1;
            var dom = new IntDomain();
            dom.AddLowerBound(0, true);
            dom.AddUpperBound(mod - 1, true);
            if (!ApplyIntOp(dom, negate ? "==" : "!=", 0))
                return false;
            state.RandConstraints.Add((mod, dom));
            return true;
        }

        // Bare variable: IF TALENT:恋慕  => != 0 (prefer 1)
        if (BareVarRegex().IsMatch(expr) && IsAssignableVar(expr))
        {
            var idom = state.GetOrCreateInt(expr);
            if (negate)
                return idom.AddEqual(0);

            idom.AddNotEqual(0);
            if (!idom.Exact.HasValue && !idom.Min.HasValue)
                idom.AddLowerBound(1, true);
            return true;
        }

        return true;
    }

    private static bool ApplyIntOp(IntDomain dom, string op, long value)
    {
        switch (op)
        {
            case "==": return dom.AddEqual(value);
            case "!=": dom.AddNotEqual(value); return true;
            case ">=": dom.AddLowerBound(value, true); return true;
            case ">": dom.AddLowerBound(value, false); return true;
            case "<=": dom.AddUpperBound(value, true); return true;
            case "<": dom.AddUpperBound(value, false); return true;
            default: return true;
        }
    }

    private static string NegateOp(string op) => op switch
    {
        "==" => "!=",
        "!=" => "==",
        ">=" => "<",
        ">" => "<=",
        "<=" => ">",
        "<" => ">=",
        _ => op
    };

    private static void CopyState(SolverState src, SolverState dst)
    {
        dst.IntVars.Clear();
        foreach (var (k, v) in src.IntVars) dst.IntVars[k] = v;
        dst.StrVars.Clear();
        foreach (var (k, v) in src.StrVars) dst.StrVars[k] = v;
        dst.RandConstraints.Clear();
        dst.RandConstraints.AddRange(src.RandConstraints);
    }

    private static bool IsAssignableVar(string expr)
    {
        if (string.IsNullOrWhiteSpace(expr)) return false;
        if (expr.Contains('(') || expr.Contains('+') || expr.Contains('-') || expr.Contains('*') || expr.Contains('/'))
            return false;
        if (TryParseLong(expr, out _))
            return false;
        return BareVarRegex().IsMatch(expr.Trim());
    }

    private static bool TryParseLong(string s, out long val) =>
        long.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out val);

    private static bool TryUnquoteString(string s, out string? unquoted)
    {
        s = s.Trim();
        if (s.Length >= 2 && s[0] == '"' && s[^1] == '"')
        {
            unquoted = s[1..^1];
            return true;
        }
        unquoted = null;
        return false;
    }

    private static string BuildSelectCaseCondition(string selectorExpr, string caseArgs)
    {
        if (string.IsNullOrWhiteSpace(selectorExpr) || string.IsNullOrWhiteSpace(caseArgs))
            return string.Empty;

        var clauses = new List<string>();
        foreach (string rawPart in SplitTopLevel(caseArgs, ","))
        {
            string part = rawPart.Trim();
            if (string.IsNullOrEmpty(part)) continue;

            int toIdx = part.IndexOf(" TO ", StringComparison.OrdinalIgnoreCase);
            if (toIdx > 0)
            {
                string lo = part[..toIdx].Trim();
                string hi = part[(toIdx + 4)..].Trim();
                clauses.Add($"({selectorExpr} >= {lo} && {selectorExpr} <= {hi})");
                continue;
            }

            if (part.StartsWith("IS ", StringComparison.OrdinalIgnoreCase))
            {
                string rest = part[3..].Trim();
                clauses.Add($"{selectorExpr} {rest}");
                continue;
            }

            clauses.Add($"{selectorExpr} == {part}");
        }

        return clauses.Count switch
        {
            0 => string.Empty,
            1 => clauses[0],
            _ => "(" + string.Join(" || ", clauses) + ")"
        };
    }

    private static List<string> SplitTopLevel(string expr, string separator)
    {
        var result = new List<string>();
        int depth = 0;
        bool inQuotes = false;
        int start = 0;

        for (int i = 0; i < expr.Length; i++)
        {
            char c = expr[i];
            if (c == '"' && (i == 0 || expr[i - 1] != '\\'))
            {
                inQuotes = !inQuotes;
                continue;
            }
            if (inQuotes) continue;

            if (c == '(') { depth++; continue; }
            if (c == ')') { if (depth > 0) depth--; continue; }

            if (depth == 0 && i + separator.Length <= expr.Length &&
                string.Compare(expr, i, separator, 0, separator.Length, StringComparison.Ordinal) == 0)
            {
                result.Add(expr[start..i]);
                start = i + separator.Length;
                i += separator.Length - 1;
            }
        }

        result.Add(expr[start..]);
        return result;
    }

    private static string StripOuterParens(string expr)
    {
        while (expr.Length >= 2 && expr[0] == '(' && expr[^1] == ')')
        {
            int depth = 0;
            bool inQuotes = false;
            bool wrapsWhole = true;
            for (int i = 0; i < expr.Length; i++)
            {
                char c = expr[i];
                if (c == '"' && (i == 0 || expr[i - 1] != '\\')) inQuotes = !inQuotes;
                if (inQuotes) continue;
                if (c == '(') depth++;
                else if (c == ')')
                {
                    depth--;
                    if (depth == 0 && i < expr.Length - 1)
                    {
                        wrapsWhole = false;
                        break;
                    }
                }
            }

            if (!wrapsWhole) break;
            expr = expr[1..^1].Trim();
        }
        return expr;
    }

    private static string ExtractAfterKeyword(string rawLine, string keyword)
    {
        if (rawLine.Length < keyword.Length) return string.Empty;
        if (!rawLine.StartsWith(keyword, StringComparison.OrdinalIgnoreCase)) return rawLine;
        return rawLine[keyword.Length..].Trim();
    }

    private static string StripInlineComment(string line)
    {
        bool inQuotes = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '"' && (i == 0 || line[i - 1] != '\\'))
                inQuotes = !inQuotes;
            else if (c == ';' && !inQuotes)
                return line[..i];
        }
        return line;
    }

    private static string ResolveSubDir(string root, string expectedName)
    {
        string direct = Path.Combine(root, expectedName);
        if (Directory.Exists(direct)) return direct;
        return Directory.EnumerateDirectories(root)
            .FirstOrDefault(d => string.Equals(Path.GetFileName(d), expectedName, StringComparison.OrdinalIgnoreCase))
            ?? direct;
    }

    private static string ResolveCaseInsensitivePath(string rootDir, string relativePath)
    {
        string[] parts = relativePath.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        string current = rootDir;
        foreach (string part in parts)
        {
            if (!Directory.Exists(current)) return string.Empty;
            string? match = Directory.EnumerateFileSystemEntries(current)
                .FirstOrDefault(e => string.Equals(Path.GetFileName(e), part, StringComparison.OrdinalIgnoreCase));
            if (match == null) return string.Empty;
            current = match;
        }
        return current;
    }

    private static string[] ReadGameLines(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3).Split(["\r\n", "\n", "\r"], StringSplitOptions.None);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2).Split(["\r\n", "\n", "\r"], StringSplitOptions.None);

        try
        {
            var utf8Strict = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            return utf8Strict.GetString(bytes).Split(["\r\n", "\n", "\r"], StringSplitOptions.None);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.GetEncoding(932).GetString(bytes).Split(["\r\n", "\n", "\r"], StringSplitOptions.None);
        }
    }
}
