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
    string? CsvField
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

    [GeneratedRegex(@"[\u3040-\u309f\u30a0-\u30ff\u4e00-\u9fff]")]
    private static partial Regex JapaneseCharRegex();

    [GeneratedRegex(@"^[\s\u3000│┃─━┌┐└┘├┤┬┴┼╭╮╯╰／＼＿￣｜─\-_=+*#.:,;!?^~`'""()\[\]{}<>/\\|]+$")]
    private static partial Regex AsciiArtOnlyRegex();

    [GeneratedRegex(@"%[^%]+%|\{[^}]+\}|\\@[^@]+\\@")]
    private static partial Regex PlaceholderRegex();

    public ExtractionBundle ExtractFromGame(string gameDirectory)
    {
        var functions = new List<ExtractedFunction>();
        var items = new List<ExtractedItem>();
        return new ExtractionBundle(functions, items);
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
