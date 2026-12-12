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

    [GeneratedRegex(@"%[^%]+%|\{[^}]+\}|\\@[^@]+\\@")]
    private static partial Regex PlaceholderRegex();

    [GeneratedRegex(@"""[^""]*""")]
    private static partial Regex QuotedLiteralInPlaceholderRegex();

    [GeneratedRegex(@"%[^%]+%|\{[^}]+\}")]
    private static partial Regex NestedPlaceholderRegex();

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
        var matches = PlaceholderRegex().Matches(text);
        if (matches.Count == 0) return string.Empty;
        return string.Join("|", matches
            .Select(m => NormalizePlaceholderToken(m.Value))
            .OrderBy(v => v, StringComparer.Ordinal));
    }

    private static string NormalizePlaceholderToken(string token)
    {
        if (token.StartsWith(@"\@", StringComparison.Ordinal) && token.EndsWith(@"\@", StringComparison.Ordinal) && token.Length >= 4)
        {
            string inner = token[2..^2];
            int qIdx = inner.IndexOf('?');
            if (qIdx >= 0)
            {
                string cond = inner[..qIdx].Trim();
                string rest = inner[(qIdx + 1)..];
                int hashIdx = rest.IndexOf('#');
                if (hashIdx >= 0)
                {
                    string tNested = ExtractNestedPlaceholders(rest[..hashIdx]);
                    string fNested = ExtractNestedPlaceholders(rest[(hashIdx + 1)..]);
                    return $@"\@{cond}?{tNested}#{fNested}\@";
                }
                else
                {
                    string tNested = ExtractNestedPlaceholders(rest);
                    return $@"\@{cond}?{tNested}\@";
                }
            }
        }

        return QuotedLiteralInPlaceholderRegex().Replace(token, "\"\"");
    }

    private static string ExtractNestedPlaceholders(string branch)
    {
        var nested = NestedPlaceholderRegex().Matches(branch);
        if (nested.Count == 0) return string.Empty;
        return string.Join(",", nested
            .Select(m => QuotedLiteralInPlaceholderRegex().Replace(m.Value, "\"\""))
            .OrderBy(v => v, StringComparer.Ordinal));
    }

    public static TranslationTier ClassifyTier(string relFile, bool isReachable)
    {
        string norm = relFile.Replace('\\', '/');
        if (!isReachable && (norm.Contains("OLD FILE", StringComparison.OrdinalIgnoreCase) ||
                             norm.Contains("old_", StringComparison.OrdinalIgnoreCase) ||
                             norm.Contains("_backup", StringComparison.OrdinalIgnoreCase)))
        {
            return TranslationTier.L0_DeadOrNoise;
        }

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
            norm.Contains("初期セット", StringComparison.Ordinal) ||
            norm.Contains("/KOJO", StringComparison.OrdinalIgnoreCase))
        {
            return TranslationTier.L3_BulkContentAndKojo;
        }

        if (isReachable && !norm.Contains("/DEBUG/", StringComparison.OrdinalIgnoreCase))
        {
            string fileStem = Path.GetFileNameWithoutExtension(norm);
            if ((norm.Contains("/SYSTEM/", StringComparison.OrdinalIgnoreCase) &&
                 !norm.Contains("/EVENT_DAILY/", StringComparison.OrdinalIgnoreCase)) ||
                fileStem.Equals("SHOP", StringComparison.OrdinalIgnoreCase) ||
                fileStem.Equals("SHOP_LIFE", StringComparison.OrdinalIgnoreCase) ||
                fileStem.Equals("SHOP_SLG", StringComparison.OrdinalIgnoreCase) ||
                fileStem.StartsWith("TITLE", StringComparison.OrdinalIgnoreCase) ||
                fileStem.StartsWith("SYSTEM_TITLE", StringComparison.OrdinalIgnoreCase) ||
                fileStem.StartsWith("NEWGAME", StringComparison.OrdinalIgnoreCase) ||
                fileStem.StartsWith("NEWLOOP", StringComparison.OrdinalIgnoreCase) ||
                fileStem.StartsWith("SHOW_SHOP", StringComparison.OrdinalIgnoreCase) ||
                fileStem.StartsWith("USERSHOP", StringComparison.OrdinalIgnoreCase) ||
                fileStem.StartsWith("START_MESSAGE", StringComparison.OrdinalIgnoreCase) ||
                fileStem.StartsWith("CONFIG", StringComparison.OrdinalIgnoreCase))
            {
                return TranslationTier.L1_CoreSkeleton;
            }
        }

        return isReachable ? TranslationTier.L2_ReachableGameplay : TranslationTier.L0_DeadOrNoise;
    }
}
