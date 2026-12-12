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

                    (string fieldName, int valueCol)? charaTarget = col0 switch
                    {
                        "名前" or "NAME" => ("NAME", 1),
                        "呼び名" or "CALLNAME" => ("CALLNAME", 1),
                        "あだ名" or "NICKNAME" => ("NICKNAME", 1),
                        "主人の呼び方" or "MASTERNAME" => ("MASTERNAME", 1),
                        "CSTR" when cols.Length >= 3 => ($"CSTR:{cols[1].Trim()}", 2),
                        _ => null
                    };

                    if (charaTarget == null ||
                        !EraLineSpanScanner.TryGetCsvColumnSpan(raw, charaTarget.Value.valueCol, out var charaSpan, out string val) ||
                        !EraTextUtils.JapaneseCharRegex().IsMatch(val))
                        continue;

                    AddCsvItem(outItems, val, csvTier, rel, i + 1, charaSpan.Start, charaSpan.End, $"CHARA:{charaNo}:{charaTarget.Value.fieldName}");
                }
                else if (isGameBase)
                {
                    if (col0 is not ("タイトル" or "TITLE" or "作者" or "AUTHOR"))
                        continue;

                    if (!EraLineSpanScanner.TryGetCsvColumnSpan(raw, 1, out var gbSpan, out string val) ||
                        !EraTextUtils.JapaneseCharRegex().IsMatch(val))
                        continue;

                    AddCsvItem(outItems, val, csvTier, rel, i + 1, gbSpan.Start, gbSpan.End, $"GAMEBASE:{col0}");
                }
                else
                {
                    if (!EraLineSpanScanner.TryGetCsvColumnSpan(raw, 1, out var colSpan, out string val) ||
                        !EraTextUtils.JapaneseCharRegex().IsMatch(val))
                        continue;

                    AddCsvItem(outItems, val, csvTier, rel, i + 1, colSpan.Start, colSpan.End, $"{fileStem}:{col0}");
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
