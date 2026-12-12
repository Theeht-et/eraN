using System.Text;
using EraTrans.Core.Models;
using EraTrans.Core.Text;

namespace EraTrans.Emuera;

internal static class CsvExtractor
{
    private static readonly HashSet<string> SkippedCsvFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "_REPLACE", "VARIABLESIZE", "_DEFAULT", "_FIXED"
    };

    public static void ExtractCsvEntries(string gameDirectory, string csvRoot, List<ExtractedItem> outItems)
    {
        foreach (string file in Directory.EnumerateFiles(csvRoot, "*.csv", new EnumerationOptions { RecurseSubdirectories = true, MatchCasing = MatchCasing.CaseInsensitive }))
        {
            string fileStem = Path.GetFileNameWithoutExtension(file).ToUpperInvariant();
            if (SkippedCsvFiles.Contains(fileStem))
                continue;

            string rel = Path.GetRelativePath(gameDirectory, file).Replace('\\', '/');
            TranslationTier csvTier = EraTextUtils.ClassifyTier(rel, isReachable: true);
            bool isChara = fileStem.StartsWith("CHARA", StringComparison.OrdinalIgnoreCase) ||
                           rel.Contains("/Chara/", StringComparison.OrdinalIgnoreCase);
            bool isGameBase = string.Equals(fileStem, "GAMEBASE", StringComparison.OrdinalIgnoreCase);
            string charaNo = ExtractCharaNo(fileStem);

            string[] lines = EraTextUtils.ReadGameLines(file);
            for (int i = 0; i < lines.Length; i++)
            {
                string raw = lines[i];
                int semi = raw.IndexOf(';');
                string withoutComment = semi >= 0 ? raw[..semi] : raw;
                string trimmed = withoutComment.Trim();
                if (string.IsNullOrEmpty(trimmed))
                    continue;

                string[] cols = trimmed.Split(',');
                if (cols.Length < 2)
                    continue;

                string col0 = cols[0].Trim();
                if (isChara)
                {
                    if (col0 is "番号" or "NO")
                    {
                        charaNo = cols[1].Trim();
                        continue;
                    }

                    (string fieldName, string value)? charaEntry = col0 switch
                    {
                        "名前" or "NAME" => ("NAME", cols[1].Trim()),
                        "呼び名" or "CALLNAME" => ("CALLNAME", cols[1].Trim()),
                        "あだ名" or "NICKNAME" => ("NICKNAME", cols[1].Trim()),
                        "主人の呼び方" or "MASTERNAME" => ("MASTERNAME", cols[1].Trim()),
                        "CSTR" when cols.Length >= 3 => ($"CSTR:{cols[1].Trim()}", cols[2].Trim()),
                        _ => null
                    };

                    if (charaEntry == null || !EraTextUtils.JapaneseCharRegex().IsMatch(charaEntry.Value.value))
                        continue;

                    string val = charaEntry.Value.value;
                    int spanStart = raw.IndexOf(val, StringComparison.Ordinal);
                    int spanEnd = spanStart >= 0 ? spanStart + val.Length : val.Length;
                    AddCsvItem(outItems, val, csvTier, rel, i + 1, Math.Max(0, spanStart), spanEnd, $"CHARA:{charaNo}:{charaEntry.Value.fieldName}");
                }
                else if (isGameBase)
                {
                    if (col0 is not ("タイトル" or "TITLE" or "作者" or "AUTHOR"))
                        continue;

                    string val = cols[1].Trim();
                    if (!EraTextUtils.JapaneseCharRegex().IsMatch(val))
                        continue;

                    int spanStart = raw.IndexOf(val, StringComparison.Ordinal);
                    int spanEnd = spanStart >= 0 ? spanStart + val.Length : val.Length;
                    AddCsvItem(outItems, val, csvTier, rel, i + 1, Math.Max(0, spanStart), spanEnd, $"GAMEBASE:{col0}");
                }
                else
                {
                    string val = cols[1].Trim();
                    if (!EraTextUtils.JapaneseCharRegex().IsMatch(val))
                        continue;

                    int spanStart = raw.IndexOf(val, StringComparison.Ordinal);
                    int spanEnd = spanStart >= 0 ? spanStart + val.Length : val.Length;
                    AddCsvItem(outItems, val, csvTier, rel, i + 1, Math.Max(0, spanStart), spanEnd, $"{fileStem}:{col0}");
                }
            }
        }
    }

    private static void AddCsvItem(
        List<ExtractedItem> outItems,
        string value,
        TranslationTier tier,
        string rel,
        int lineNo,
        int spanStart,
        int spanEnd,
        string csvField)
    {
        bool isNoise = EraTextUtils.IsNoiseOrAsciiArt(value);
        outItems.Add(new ExtractedItem(
            TextHash: EraTextUtils.ComputeTextHash(value),
            Original: value,
            Tier: isNoise ? TranslationTier.L0_DeadOrNoise : tier,
            Stage: isNoise ? TextStage.Ignored : TextStage.Pending,
            PlaceholderSig: EraTextUtils.ExtractPlaceholderSignature(value),
            RelFile: rel,
            FuncName: "__CSV__",
            LineNo: lineNo,
            SpanStart: spanStart,
            SpanEnd: spanEnd,
            CommandKind: "CSV",
            BranchPath: Array.Empty<string>(),
            CsvField: csvField
        ));
    }

    private static string ExtractCharaNo(string fileStem)
    {
        var sb = new StringBuilder();
        foreach (char c in fileStem)
        {
            if (char.IsDigit(c)) sb.Append(c);
            else if (sb.Length > 0) break;
        }
        return sb.Length > 0 ? sb.ToString() : fileStem;
    }
}
