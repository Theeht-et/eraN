using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using EraTrans.Core.Models;

namespace EraTrans.Emuera;

public sealed record ExtractedFunction(
    string FuncName,
    string RelFile,
    bool IsReachable,
    TranslationTier Tier,
    int LineCount
);

public sealed record ExtractedItem(
    string TextHash,
    string Original,
    TranslationTier Tier,
    TextStage Stage,
    string PlaceholderSig,
    string RelFile,
    string FuncName,
    int LineNo,
    int SpanStart,
    int SpanEnd,
    string CommandKind,
    IReadOnlyList<string> BranchPath,
    string? CsvField,
    string? BlockLabel = null
);

public sealed record ExtractionBundle(
    IReadOnlyList<ExtractedFunction> Functions,
    IReadOnlyList<ExtractedItem> Items
);

public sealed partial class AstExtractor
{
    private static readonly HashSet<string> EntryFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "SYSTEM_TITLE", "EVENTFIRST", "EVENTLOAD", "EVENTSHOP", "SHOW_SHOP", "USERSHOP",
        "EVENTBUY", "SHOW_USERCOM", "USERCOM", "EVENTTRAIN", "EVENTCOM", "EVENTCOMEND",
        "EVENTTURNEND", "EVENTEND", "TITLE_LOADGAME"
    };

    private static readonly string[] EntryPrefixes = ["EVENT", "COM", "ABLUP", "SHOW_", "USER", "SYSTEM_"];

    [GeneratedRegex(@"[\u3040-\u309f\u30a0-\u30ff\u4e00-\u9fff]")]
    private static partial Regex JapaneseCharRegex();

    [GeneratedRegex(@"^[\s\u3000│┃─━┌┐└┘├┤┬┴┼╭╮╯╰／＼＿￣｜─\-_=+*#.:,;!?^~`'""()\[\]{}<>/\\|]+$")]
    private static partial Regex AsciiArtOnlyRegex();

    [GeneratedRegex(@"%[^%]+%|\{[^}]+\}|\\@[^@]+\\@")]
    private static partial Regex PlaceholderRegex();

    [GeneratedRegex(@"^@([A-Za-z0-9_\u3000-\u9fff\uff00-\uffef]+)")]
    private static partial Regex FuncDefRegex();

    [GeneratedRegex(@"^(?:CALL|CALLFORM|JUMP|JUMPFORM|TRYCALL|TRYCALLFORM|TRYCCALL|TRYCCALLFORM|CALLEVENT)\s+([A-Za-z0-9_\u3000-\u9fff\uff00-\uffef]+)", RegexOptions.IgnoreCase)]
    private static partial Regex CallTargetRegex();

    [GeneratedRegex(@"^(PRINT(?:FORM|FORMW|FORML|FORMLC|W|L|C|S|V|D|K|DATA|DATAL)?|HTML_PRINT|PRINTBUTTON|DRAWLINEFORM|REUSELASTLINE)\b(.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex PrintCmdRegex();

    static AstExtractor()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public ExtractionBundle ExtractFromGame(string gameDirectory)
    {
        if (!Directory.Exists(gameDirectory))
            throw new DirectoryNotFoundException($"Game directory not found: {gameDirectory}");

        string erbRoot = ResolveSubDir(gameDirectory, "ERB");
        string csvRoot = ResolveSubDir(gameDirectory, "CSV");

        var funcDefs = new Dictionary<string, (string RelFile, List<(int LineNo, string Line)> Lines)>(StringComparer.OrdinalIgnoreCase);
        var callEdges = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        if (Directory.Exists(erbRoot))
        {
            foreach (string file in Directory.EnumerateFiles(erbRoot, "*.erb", new EnumerationOptions { RecurseSubdirectories = true, MatchCasing = MatchCasing.CaseInsensitive }))
            {
                string rel = Path.GetRelativePath(gameDirectory, file).Replace('\\', '/');
                string curFunc = $"__TOPLEVEL__:{rel}";
                funcDefs[curFunc] = (rel, new List<(int, string)>());
                callEdges.TryAdd(curFunc, new HashSet<string>(StringComparer.OrdinalIgnoreCase));

                string[] lines = ReadGameLines(file);
                for (int i = 0; i < lines.Length; i++)
                {
                    string raw = lines[i];
                    string s = raw.Trim();
                    if (s.StartsWith(';'))
                    {
                        funcDefs[curFunc].Lines.Add((i + 1, raw));
                        continue;
                    }

                    var fm = FuncDefRegex().Match(s);
                    if (fm.Success)
                    {
                        curFunc = fm.Groups[1].Value;
                        funcDefs[curFunc] = (rel, new List<(int, string)> { (i + 1, raw) });
                        callEdges.TryAdd(curFunc, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                        continue;
                    }

                    funcDefs[curFunc].Lines.Add((i + 1, raw));
                    var cm = CallTargetRegex().Match(s);
                    if (cm.Success)
                    {
                        callEdges[curFunc].Add(cm.Groups[1].Value);
                    }
                }
            }
        }

        var reachable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>();
        foreach (string fn in funcDefs.Keys)
        {
            if (EntryFunctions.Contains(fn) || EntryPrefixes.Any(p => fn.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
            {
                reachable.Add(fn);
                queue.Enqueue(fn);
            }
        }

        while (queue.Count > 0)
        {
            string cur = queue.Dequeue();
            if (!callEdges.TryGetValue(cur, out var targets)) continue;
            foreach (string nxt in targets)
            {
                if (funcDefs.ContainsKey(nxt) && reachable.Add(nxt))
                {
                    queue.Enqueue(nxt);
                }
            }
        }

        var outFuncs = new List<ExtractedFunction>(funcDefs.Count);
        var outItems = new List<ExtractedItem>();

        foreach (var (fn, (rel, flines)) in funcDefs)
        {
            bool isReach = reachable.Contains(fn);
            TranslationTier ftier = ClassifyTier(rel, isReach);
            outFuncs.Add(new ExtractedFunction(fn, rel, isReach, ftier, flines.Count));

            bool splitLarge = flines.Count > 300;
            var branchStack = new Stack<string>();
            string? currentBlock = null;

            foreach (var (lineNo, raw) in flines)
            {
                string s = raw.Trim();
                if (string.IsNullOrEmpty(s) || s.StartsWith(';')) continue;

                if (UpdateBranchStack(s, branchStack, splitLarge, ref currentBlock))
                    continue;

                var pm = PrintCmdRegex().Match(s);
                if (!pm.Success) continue;

                string cmd = pm.Groups[1].Value.ToUpperInvariant();
                string payload = pm.Groups[2].Value.Trim();
                if (string.IsNullOrEmpty(payload) || !JapaneseCharRegex().IsMatch(payload)) continue;

                bool isNoise = IsNoiseOrAsciiArt(payload);
                TextStage stage = isNoise ? TextStage.Ignored : TextStage.Pending;
                TranslationTier itemTier = isNoise ? TranslationTier.L0_DeadOrNoise : ftier;
                string hash = ComputeTextHash(payload);
                string sig = ExtractPlaceholderSignature(payload);
                var branchPath = BuildCollapsedBranchPath(branchStack.Reverse());

                outItems.Add(new ExtractedItem(
                    TextHash: hash,
                    Original: payload,
                    Tier: itemTier,
                    Stage: stage,
                    PlaceholderSig: sig,
                    RelFile: rel,
                    FuncName: fn,
                    LineNo: lineNo,
                    SpanStart: 0,
                    SpanEnd: payload.Length,
                    CommandKind: cmd,
                    BranchPath: branchPath,
                    CsvField: null,
                    BlockLabel: splitLarge ? currentBlock : null
                ));
            }
        }

        if (Directory.Exists(csvRoot))
        {
            foreach (string file in Directory.EnumerateFiles(csvRoot, "*.csv", new EnumerationOptions { RecurseSubdirectories = true, MatchCasing = MatchCasing.CaseInsensitive }))
            {
                string rel = Path.GetRelativePath(gameDirectory, file).Replace('\\', '/');
                TranslationTier csvTier = ClassifyTier(rel, isReachable: true);
                string[] lines = ReadGameLines(file);
                for (int i = 0; i < lines.Length; i++)
                {
                    string s = lines[i].Trim();
                    if (string.IsNullOrEmpty(s) || s.StartsWith(';') || !JapaneseCharRegex().IsMatch(s))
                        continue;

                    string? csvField = InferCsvField(rel, s);
                    string hash = ComputeTextHash(s);
                    outItems.Add(new ExtractedItem(
                        TextHash: hash,
                        Original: s,
                        Tier: csvTier,
                        Stage: TextStage.Pending,
                        PlaceholderSig: ExtractPlaceholderSignature(s),
                        RelFile: rel,
                        FuncName: "__CSV__",
                        LineNo: i + 1,
                        SpanStart: 0,
                        SpanEnd: s.Length,
                        CommandKind: "CSV",
                        BranchPath: Array.Empty<string>(),
                        CsvField: csvField
                    ));
                }
            }
        }

        return new ExtractionBundle(outFuncs, outItems);
    }

    private static bool UpdateBranchStack(string s, Stack<string> stack, bool trackTopBlock, ref string? currentBlock)
    {
        if (s.StartsWith("IF ", StringComparison.OrdinalIgnoreCase))
        {
            stack.Push(s);
            if (trackTopBlock && stack.Count == 1) currentBlock = s;
            return true;
        }
        if (s.StartsWith("ELSEIF ", StringComparison.OrdinalIgnoreCase) || s.Equals("ELSE", StringComparison.OrdinalIgnoreCase))
        {
            if (stack.Count > 0) stack.Pop();
            stack.Push(s);
            if (trackTopBlock && stack.Count == 1) currentBlock = s;
            return true;
        }
        if (s.Equals("ENDIF", StringComparison.OrdinalIgnoreCase))
        {
            if (stack.Count > 0) stack.Pop();
            if (trackTopBlock && stack.Count == 0) currentBlock = null;
            return true;
        }
        if (s.StartsWith("SELECTCASE ", StringComparison.OrdinalIgnoreCase))
        {
            stack.Push(s);
            return true;
        }
        if (s.StartsWith("CASE ", StringComparison.OrdinalIgnoreCase) || s.Equals("CASEELSE", StringComparison.OrdinalIgnoreCase))
        {
            if (stack.Count > 0 && (stack.Peek().StartsWith("CASE ", StringComparison.OrdinalIgnoreCase) || stack.Peek().Equals("CASEELSE", StringComparison.OrdinalIgnoreCase)))
                stack.Pop();
            stack.Push(s);
            if (trackTopBlock) currentBlock = s;
            return true;
        }
        if (s.Equals("ENDSELECT", StringComparison.OrdinalIgnoreCase))
        {
            while (stack.Count > 0)
            {
                string top = stack.Pop();
                if (top.StartsWith("SELECTCASE ", StringComparison.OrdinalIgnoreCase)) break;
            }
            if (trackTopBlock && stack.Count == 0) currentBlock = null;
            return true;
        }
        return false;
    }

    private static string? InferCsvField(string relPath, string line)
    {
        string file = Path.GetFileNameWithoutExtension(relPath).ToUpperInvariant();
        int comma = line.IndexOf(',');
        string prefix = comma > 0 ? line[..comma].Trim() : file;
        return $"{file}:{prefix}";
    }

    private static string ResolveSubDir(string root, string target)
    {
        string direct = Path.Combine(root, target);
        if (Directory.Exists(direct)) return direct;
        return Directory.EnumerateDirectories(root)
            .FirstOrDefault(d => string.Equals(Path.GetFileName(d), target, StringComparison.OrdinalIgnoreCase))
            ?? direct;
    }

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static string[] ReadGameLines(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        string content;
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            content = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        }
        else
        {
            try
            {
                content = StrictUtf8.GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                content = Encoding.GetEncoding(932).GetString(bytes);
            }
        }
        return content.Split(["\r\n", "\n"], StringSplitOptions.None);
    }

    public static IReadOnlyList<string> BuildCollapsedBranchPath(IEnumerable<string> activeBranchStack) =>
        activeBranchStack
            .Where(b => !string.IsNullOrWhiteSpace(b))
            .Select(b => b.Trim())
            .ToArray();

    public static bool IsNoiseOrAsciiArt(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;
        string trimmed = text.Trim();
        if (!JapaneseCharRegex().IsMatch(trimmed)) return true;
        return AsciiArtOnlyRegex().IsMatch(trimmed);
    }

    public static string ComputeTextHash(string original)
    {
        byte[] bytes = SHA1.HashData(Encoding.UTF8.GetBytes(original));
        return Convert.ToHexString(bytes)[..16].ToLowerInvariant();
    }

    public static string ExtractPlaceholderSignature(string text)
    {
        var matches = PlaceholderRegex().Matches(text);
        if (matches.Count == 0) return string.Empty;
        return string.Join("|", matches.Select(m => m.Value).OrderBy(v => v, StringComparer.Ordinal));
    }

    public static TranslationTier ClassifyTier(string relFile, bool isReachable)
    {
        string norm = relFile.Replace('\\', '/');
        if (!isReachable && norm.Contains("OLD FILE", StringComparison.OrdinalIgnoreCase))
            return TranslationTier.L0_DeadOrNoise;

        if (norm.StartsWith("CSV/", StringComparison.OrdinalIgnoreCase))
        {
            return norm.EndsWith("Str.csv", StringComparison.OrdinalIgnoreCase) ||
                   norm.Contains("/Chara", StringComparison.OrdinalIgnoreCase)
                ? TranslationTier.L3_BulkContentAndKojo
                : TranslationTier.L1_CoreSkeleton;
        }

        if (norm.Contains("02_TitlePage", StringComparison.OrdinalIgnoreCase) ||
            norm.Contains("03_System", StringComparison.OrdinalIgnoreCase) ||
            norm.Contains("04_NewGame", StringComparison.OrdinalIgnoreCase) ||
            norm.Contains("07_Shop", StringComparison.OrdinalIgnoreCase) ||
            norm.Contains("01_Function", StringComparison.OrdinalIgnoreCase))
        {
            return TranslationTier.L1_CoreSkeleton;
        }

        if (norm.Contains("口上", StringComparison.Ordinal) ||
            norm.Contains("初期セット", StringComparison.Ordinal))
        {
            return TranslationTier.L3_BulkContentAndKojo;
        }

        return isReachable ? TranslationTier.L2_ReachableGameplay : TranslationTier.L0_DeadOrNoise;
    }
}
