using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using EraTrans.Core.Models;

namespace EraTrans.Core.Text;

public static partial class EraTextUtils
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    static EraTextUtils()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    [GeneratedRegex(@"[\u3040-\u309f\u30a0-\u30ff\u4e00-\u9fff]")]
    public static partial Regex JapaneseCharRegex();

    [GeneratedRegex(@"^[\s\u3000│┃─━┌┐└┘├┤┬┴┼╭╮╯╰／＼＿￣｜─\-_=+*#.:,;!?^~`'""()\[\]{}<>/\\|]+$")]
    private static partial Regex AsciiArtOnlyRegex();

    [GeneratedRegex(@"""[^""]*""")]
    private static partial Regex QuotedLiteralInPlaceholderRegex();

    public static string[] ReadGameLines(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        string content;
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            content = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        }
        else if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            content = Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        }
        else if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            content = Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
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

    public static string ResolveSubDir(string root, string target)
    {
        string direct = Path.Combine(root, target);
        if (Directory.Exists(direct)) return direct;
        return Directory.EnumerateDirectories(root)
            .FirstOrDefault(d => string.Equals(Path.GetFileName(d), target, StringComparison.OrdinalIgnoreCase))
            ?? direct;
    }

    public static string ResolveCaseInsensitivePath(string root, string relPath)
    {
        string current = root;
        foreach (string part in relPath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries))
        {
            string direct = Path.Combine(current, part);
            if (File.Exists(direct) || Directory.Exists(direct))
            {
                current = direct;
                continue;
            }
            string? match = Directory.EnumerateFileSystemEntries(current)
                .FirstOrDefault(e => string.Equals(Path.GetFileName(e), part, StringComparison.OrdinalIgnoreCase));
            if (match == null)
                return Path.Combine(root, relPath);
            current = match;
        }
        return current;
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
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        var parsed = EraFormParser.Parse(text);
        var tokens = CollectSignatureTokens(parsed.Segments);
        if (tokens.Count == 0)
            return string.Empty;

        return string.Join("|", tokens.OrderBy(v => v, StringComparer.Ordinal));
    }

    private static List<string> CollectSignatureTokens(IReadOnlyList<FormSegment> segments)
    {
        var tokens = new List<string>();
        foreach (var seg in segments)
        {
            switch (seg.Kind)
            {
                case FormSegmentKind.StringInterpolation:
                case FormSegmentKind.IntInterpolation:
                    tokens.Add(QuotedLiteralInPlaceholderRegex().Replace(seg.RawText, "\"\""));
                    break;
                case FormSegmentKind.Triple:
                    tokens.Add("%%%");
                    break;
                case FormSegmentKind.Conditional:
                {
                    string cond = seg.Condition ?? string.Empty;
                    string thenNested = seg.ThenSegments is { Count: > 0 }
                        ? string.Join(",", CollectSignatureTokens(seg.ThenSegments).OrderBy(v => v, StringComparer.Ordinal))
                        : string.Empty;
                    if (seg.ElseSegments != null)
                    {
                        string elseNested = seg.ElseSegments.Count > 0
                            ? string.Join(",", CollectSignatureTokens(seg.ElseSegments).OrderBy(v => v, StringComparer.Ordinal))
                            : string.Empty;
                        tokens.Add($@"\@{cond}?{thenNested}#{elseNested}\@");
                    }
                    else
                    {
                        tokens.Add($@"\@{cond}?{thenNested}\@");
                    }
                    break;
                }
            }
        }
        return tokens;
    }

    public const int CoreSkeletonMaxDepth = 2;

    public static TranslationTier ClassifyTier(string relFile, bool isReachable, int? skeletonDepth = null)
    {
        string norm = relFile.Replace('\\', '/');
        if (!isReachable)
            return TranslationTier.L0_DeadOrNoise;

        if (norm.StartsWith("CSV/", StringComparison.OrdinalIgnoreCase))
        {
            return norm.EndsWith("Str.csv", StringComparison.OrdinalIgnoreCase) ||
                   norm.Contains("/Chara", StringComparison.OrdinalIgnoreCase)
                ? TranslationTier.L3_BulkContentAndKojo
                : TranslationTier.L1_CoreSkeleton;
        }

        if (norm.Contains("口上", StringComparison.Ordinal) ||
            norm.Contains("初期セット", StringComparison.Ordinal) ||
            norm.Contains("/KOJO", StringComparison.OrdinalIgnoreCase))
        {
            return TranslationTier.L3_BulkContentAndKojo;
        }

        if (norm.Contains("/DEBUG/", StringComparison.OrdinalIgnoreCase))
        {
            return TranslationTier.L2_ReachableGameplay;
        }

        if (skeletonDepth is int depth && depth <= CoreSkeletonMaxDepth)
        {
            return TranslationTier.L1_CoreSkeleton;
        }

        return TranslationTier.L2_ReachableGameplay;
    }
}
