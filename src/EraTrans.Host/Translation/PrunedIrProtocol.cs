using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using EraTrans.Core.Models;
using EraTrans.Core.Text;
using EraTrans.Store;

namespace EraTrans.Host.Translation;

public sealed record PrunedIrEntryMeta(
    string Hash,
    string Original,
    string CommandKind
);

public sealed record PrunedIrPayload(
    bool Ok,
    string ChunkId,
    string FuncName,
    string RelFile,
    TranslationTier Tier,
    int ItemCount,
    int LegacyJsonChars,
    int IrChars,
    double SavingsPercent,
    string IrPrompt,
    Dictionary<string, PrunedIrEntryMeta> IdMap
);

public sealed record IrLinterIssue(
    string Id,
    string Hash,
    string Original,
    string Translation,
    string Reason
);

public sealed partial class PrunedIrProtocol
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly HashSet<string> InlinePrintKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        "PRINT", "PRINTFORM", "PRINTS", "PRINTV", "PRINTK", "PRINTD", "PRINTFORMK", "PRINTFORMD",
        "PRINTSINGLE", "PRINTSINGLEFORM"
    };

    [GeneratedRegex(@"<(/?)([a-zA-Z0-9_]+)([^>]*)>")]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex(@"(?:,|\b)\s*(\d+)\s*(?:,|\s*(?:LEFT|RIGHT)\s*)?(?:%|\})", RegexOptions.IgnoreCase)]
    private static partial Regex FormatWidthRegex();

    [GeneratedRegex(@"\b(value|src|srcb|srcm|color|bcolor|align|width|height|xpos|ypos|display|pos)\s*=\s*(['""])(.*?)\2", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlLockedAttrRegex();

    public PrunedIrPayload? BuildNextIr(SqliteStore store, TranslationTier tier, int maxChars, int maxEntries)
    {
        var chunk = store.GetNextWorkChunk(tier, maxChars, maxEntries, csvOnly: true)
            ?? store.GetNextWorkChunk(tier, maxChars, maxEntries, csvOnly: false);
        if (chunk is null) return null;

        string legacyJson = JsonSerializer.Serialize(new { ok = true, chunk }, JsonOpts);
        var sb = new StringBuilder();

        // 1. Mini-Glossary: only terms appearing in this chunk
        var matchedTerms = new List<string>();
        foreach (var h in chunk.GlossaryHints)
        {
            if (string.IsNullOrWhiteSpace(h.Translation)) continue;
            if (chunk.Items.Any(it => it.Original.Contains(h.Original, StringComparison.Ordinal)))
            {
                matchedTerms.Add($"{h.Original}={h.Translation}");
            }
        }
        if (matchedTerms.Count > 0)
        {
            sb.AppendLine($"[GLOSSARY] {string.Join(" | ", matchedTerms.Distinct().Take(20))}");
        }

        var idMap = new Dictionary<string, PrunedIrEntryMeta>();
        var seenInChunk = new Dictionary<string, string>(StringComparer.Ordinal);
        var prevBranch = Array.Empty<string>();
        string? prevFile = null;
        string? prevFunc = null;
        int nextId = 1;
        bool inConcat = false;

        for (int i = 0; i < chunk.Items.Count; i++)
        {
            var item = chunk.Items[i];
            string itemFile = string.IsNullOrWhiteSpace(item.RelFile) ? chunk.RelFile : item.RelFile;
            string itemFunc = string.IsNullOrWhiteSpace(item.FuncName) ? chunk.FuncName : item.FuncName;
            bool locationChanged = !string.Equals(prevFile, itemFile, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(prevFunc, itemFunc, StringComparison.OrdinalIgnoreCase);

            if (locationChanged)
            {
                if (inConcat)
                {
                    sb.AppendLine($"{Indent(prevBranch.Length)}[/CONCAT_GROUP]");
                    inConcat = false;
                }
                if (prevBranch.Length > 0)
                {
                    EmitBranchDiff(sb, prevBranch, Array.Empty<string>());
                    prevBranch = Array.Empty<string>();
                }
                if (prevFile is not null)
                {
                    sb.AppendLine();
                }
                sb.AppendLine($"[FUNC] @{itemFunc} ({itemFile})");
                prevFile = itemFile;
                prevFunc = itemFunc;
            }

            var curBranch = item.BranchPath.ToArray();

            bool branchChanged = !prevBranch.SequenceEqual(curBranch);
            if (branchChanged && inConcat)
            {
                sb.AppendLine($"{Indent(prevBranch.Length)}[/CONCAT_GROUP]");
                inConcat = false;
            }

            if (branchChanged)
            {
                EmitBranchDiff(sb, prevBranch, curBranch);
                prevBranch = curBranch;
            }

            bool isInline = InlinePrintKinds.Contains(item.CommandKind);
            bool nextIsInlineSameBranch = false;
            if (i + 1 < chunk.Items.Count)
            {
                var nextItem = chunk.Items[i + 1];
                string nextFile = string.IsNullOrWhiteSpace(nextItem.RelFile) ? chunk.RelFile : nextItem.RelFile;
                string nextFunc = string.IsNullOrWhiteSpace(nextItem.FuncName) ? chunk.FuncName : nextItem.FuncName;
                nextIsInlineSameBranch = InlinePrintKinds.Contains(nextItem.CommandKind)
                    && curBranch.SequenceEqual(nextItem.BranchPath)
                    && string.Equals(itemFile, nextFile, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(itemFunc, nextFunc, StringComparison.OrdinalIgnoreCase);
            }

            if (!inConcat && isInline && nextIsInlineSameBranch)
            {
                sb.AppendLine($"{Indent(curBranch.Length)}[CONCAT_GROUP]");
                inConcat = true;
            }

            string indent = Indent(curBranch.Length + (inConcat ? 1 : 0));
            if (seenInChunk.TryGetValue(item.Hash, out string? firstId))
            {
                sb.AppendLine($"{indent}[=] {item.Original} -> (同[{firstId}])");
            }
            else
            {
                string sid = nextId.ToString();
                nextId++;
                seenInChunk[item.Hash] = sid;
                idMap[sid] = new PrunedIrEntryMeta(item.Hash, item.Original, item.CommandKind);

                string tags = BuildSemanticTags(item);
                sb.AppendLine($"{indent}[{sid}]{tags} {item.Original}");
            }

            if (inConcat && (!isInline || !nextIsInlineSameBranch))
            {
                sb.AppendLine($"{Indent(curBranch.Length)}[/CONCAT_GROUP]");
                inConcat = false;
            }
        }

        if (inConcat)
        {
            sb.AppendLine($"{Indent(prevBranch.Length)}[/CONCAT_GROUP]");
        }
        EmitBranchDiff(sb, prevBranch, Array.Empty<string>());

        string irPrompt = sb.ToString().TrimEnd();
        double savings = legacyJson.Length > 0
            ? Math.Round((1.0 - (double)irPrompt.Length / legacyJson.Length) * 100.0, 1)
            : 0.0;

        var distinctFiles = chunk.Items
            .Select(it => string.IsNullOrWhiteSpace(it.RelFile) ? chunk.RelFile : it.RelFile)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var distinctFuncs = chunk.Items
            .Select(it => string.IsNullOrWhiteSpace(it.FuncName) ? chunk.FuncName : it.FuncName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        string summaryRelFile = distinctFiles.Count > 1
            ? $"{distinctFiles[0]} (+{distinctFiles.Count - 1} files)"
            : (distinctFiles.FirstOrDefault() ?? chunk.RelFile);
        string summaryFuncName = distinctFuncs.Count > 1
            ? $"{distinctFuncs[0]} (+{distinctFuncs.Count - 1} funcs)"
            : (distinctFuncs.FirstOrDefault() ?? chunk.FuncName);

        return new PrunedIrPayload(
            Ok: true,
            ChunkId: chunk.ChunkId,
            FuncName: summaryFuncName,
            RelFile: summaryRelFile,
            Tier: chunk.Tier,
            ItemCount: idMap.Count,
            LegacyJsonChars: legacyJson.Length,
            IrChars: irPrompt.Length,
            SavingsPercent: savings,
            IrPrompt: irPrompt,
            IdMap: idMap
        );
    }

    public object CommitIr(SqliteStore store, string aiJson, string mapJson, bool allowPartial = false)
    {
        var aiDict = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(aiJson, JsonOpts)
            ?? throw new InvalidOperationException("Failed to parse AI JSON object.");
        var mapDict = JsonSerializer.Deserialize<Dictionary<string, PrunedIrEntryMeta>>(mapJson, JsonOpts)
            ?? throw new InvalidOperationException("Failed to parse ID map JSON.");

        var validCommits = new List<AgentCommitItem>();
        var linterIssues = new List<IrLinterIssue>();
        HashSet<string>? alreadyTranslated = null;

        foreach (var (sid, meta) in mapDict)
        {
            if (!aiDict.TryGetValue(sid, out var valEl))
            {
                if (allowPartial)
                    continue;
                alreadyTranslated ??= store.GetTranslatedHashes(mapDict.Values.Select(m => m.Hash));
                if (alreadyTranslated.Contains(meta.Hash))
                    continue;

                linterIssues.Add(new IrLinterIssue(sid, meta.Hash, meta.Original, "", $"Missing translation for id [{sid}]"));
                continue;
            }

            string translation = valEl.ValueKind == JsonValueKind.String
                ? valEl.GetString() ?? ""
                : valEl.ToString();

            string? lintError = LintTranslation(meta.Original, translation, meta.CommandKind);
            if (lintError is not null)
            {
                linterIssues.Add(new IrLinterIssue(sid, meta.Hash, meta.Original, translation, lintError));
                continue;
            }

            validCommits.Add(new AgentCommitItem(meta.Hash, translation, TextStage.Translated));
        }

        CommitReport storeReport = validCommits.Count > 0
            ? store.CommitTranslations(validCommits, strict: true)
            : new CommitReport(0, 0, 0, []);

        return new
        {
            ok = linterIssues.Count == 0 && storeReport.RejectedCount == 0,
            acceptedCount = storeReport.AcceptedCount,
            propagatedOccurrences = storeReport.PropagatedOccurrences,
            linterRejectedCount = linterIssues.Count,
            linterRejections = linterIssues,
            storeRejectedCount = storeReport.RejectedCount,
            storeRejections = storeReport.Rejections
        };
    }

    public static string? LintTranslation(string original, string translation, string commandKind)
    {
        if (string.IsNullOrWhiteSpace(translation))
            return "Empty translation.";

        // 1. Placeholder signature invariance (%...%, {...}, normalized \@cond?nested#nested\@)
        string origSig = EraTextUtils.ExtractPlaceholderSignature(original);
        string trSig = EraTextUtils.ExtractPlaceholderSignature(translation);
        if (!string.Equals(origSig, trSig, StringComparison.Ordinal))
        {
            return $"Placeholder mismatch: expected [{origSig}], got [{trSig}]";
        }

        // 2. Balanced \@...\@ ternary check
        int origAt = Regex.Matches(original, @"\\@").Count;
        int trAt = Regex.Matches(translation, @"\\@").Count;
        if (origAt != trAt || (trAt % 2 != 0))
        {
            return $"Unbalanced ternary delimiter \\@: expected {origAt}, got {trAt}";
        }

        // 3. HTML_PRINT tag & locked attribute invariance
        if (commandKind.StartsWith("HTML_PRINT", StringComparison.OrdinalIgnoreCase))
        {
            var origTags = ExtractHtmlSignature(original);
            var trTags = ExtractHtmlSignature(translation);
            if (!origTags.SequenceEqual(trTags, StringComparer.OrdinalIgnoreCase))
            {
                return $"HTML_PRINT structure mismatch: expected [{string.Join(" ", origTags)}], got [{string.Join(" ", trTags)}]";
            }
        }

        return null;
    }

    private static List<string> ExtractHtmlSignature(string text)
    {
        var list = new List<string>();
        foreach (Match m in HtmlTagRegex().Matches(text))
        {
            string slash = m.Groups[1].Value;
            string tagName = m.Groups[2].Value.ToLowerInvariant();
            string attrsRaw = m.Groups[3].Value;
            var lockedAttrs = HtmlLockedAttrRegex().Matches(attrsRaw)
                .Select(a => $"{a.Groups[1].Value.ToLowerInvariant()}={a.Groups[3].Value}")
                .OrderBy(x => x, StringComparer.Ordinal);
            list.Add($"<{slash}{tagName} {string.Join(" ", lockedAttrs)}>");
        }
        return list;
    }

    private static string BuildSemanticTags(AgentWorkItem item)
    {
        var tags = new StringBuilder();
        if (item.CommandKind.StartsWith("PRINTBUTTON", StringComparison.OrdinalIgnoreCase))
            tags.Append("[BTN]");
        if (item.CommandKind.StartsWith("HTML_PRINT", StringComparison.OrdinalIgnoreCase))
            tags.Append("[HTML]");

        if (item.CommandKind.EndsWith("C", StringComparison.OrdinalIgnoreCase) &&
            !item.CommandKind.Equals("PRINTSINGLE", StringComparison.OrdinalIgnoreCase))
        {
            tags.Append("[ALIGN_C]");
        }
        else
        {
            var m = FormatWidthRegex().Match(item.Original);
            if (m.Success)
                tags.Append($"[WIDTH:{m.Groups[1].Value}]");
        }

        return tags.ToString();
    }

    private static void EmitBranchDiff(StringBuilder sb, string[] prev, string[] cur)
    {
        int common = 0;
        while (common < prev.Length && common < cur.Length && string.Equals(prev[common], cur[common], StringComparison.Ordinal))
        {
            common++;
        }

        for (int i = prev.Length - 1; i >= common; i--)
        {
            if (i < cur.Length && IsSameBlockSibling(prev[i], cur[i]))
                continue;
            string? closing = CloseKeywordFor(prev[i]);
            if (closing is not null)
                sb.AppendLine($"{Indent(i)}# {closing}");
        }

        for (int i = common; i < cur.Length; i++)
        {
            sb.AppendLine($"{Indent(i)}# {cur[i]}");
        }
    }

    private static bool IsSameBlockSibling(string prevCond, string curCond)
    {
        string pu = prevCond.TrimStart().ToUpperInvariant();
        string cu = curCond.TrimStart().ToUpperInvariant();
        bool prevIsIf = pu.StartsWith("IF") || pu.StartsWith("ELSEIF");
        bool curIsElse = cu.StartsWith("ELSEIF") || cu.StartsWith("ELSE");
        if (prevIsIf && curIsElse) return true;
        if (pu.StartsWith("CASE") && cu.StartsWith("CASE")) return true;
        return false;
    }

    private static string? CloseKeywordFor(string branchCond)
    {
        string u = branchCond.TrimStart().ToUpperInvariant();
        if (u.StartsWith("SELECTCASE")) return "ENDSELECT";
        if (u.StartsWith("CASE")) return null; // closed by SELECTCASE
        if (u.StartsWith("IF") || u.StartsWith("ELSEIF") || u.StartsWith("ELSE")) return "ENDIF";
        if (u.StartsWith("FOR")) return "NEXT";
        if (u.StartsWith("WHILE")) return "WEND";
        if (u.StartsWith("REPEAT")) return "REND";
        return "END";
    }

    private static string Indent(int level) => level <= 0 ? string.Empty : new string(' ', level * 2);
}
