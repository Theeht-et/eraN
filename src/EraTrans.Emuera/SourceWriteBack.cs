using System.Text;
using EraTrans.Core.Models;

namespace EraTrans.Emuera;

/// <summary>
/// 源码写回兼容模式：非破坏性地将原始游戏复制到独立输出目录，并依据 AST 精确行号与字符跨度
/// 将已译词条写回 .erb/.csv 文件（UTF-8 with BOM），供原版 Emuera 或手机端模拟器直接运行。
/// </summary>
public sealed class SourceWriteBack
{
    static SourceWriteBack()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public WriteBackReport ApplyToDirectory(
        string gameDir,
        string outDir,
        IReadOnlyList<WriteBackOccurrence> occurrences)
    {
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir))
            throw new DirectoryNotFoundException($"Game directory not found: {gameDir}");
        if (string.IsNullOrWhiteSpace(outDir))
            throw new ArgumentException("Output directory cannot be empty.", nameof(outDir));

        string srcFull = Path.GetFullPath(gameDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string dstFull = Path.GetFullPath(outDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (string.Equals(srcFull, dstFull, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Refusing in-place overwrite: --out must be a separate directory from --game.");
        if (dstFull.StartsWith(srcFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Output directory cannot be nested inside the source game directory.");

        int copiedFiles = CopyDirectory(srcFull, dstFull);
        var warnings = new List<string>();
        int patchedFiles = 0;
        int applied = 0;
        int skipped = 0;

        var byFile = occurrences
            .GroupBy(o => NormalizeRelPath(o.RelFile), StringComparer.OrdinalIgnoreCase);

        var utf8Bom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);

        foreach (var fileGroup in byFile)
        {
            string targetPath = Path.Combine(dstFull, fileGroup.Key.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(targetPath))
            {
                int count = fileGroup.Count();
                skipped += count;
                warnings.Add($"Target file not found: {fileGroup.Key} ({count} occurrences skipped)");
                continue;
            }

            string rawText = ReadGameText(targetPath);
            string lineEnding = rawText.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            string[] lines = rawText.Replace("\r\n", "\n").Split('\n');

            bool fileModified = false;
            foreach (var lineGroup in fileGroup.GroupBy(o => o.LineNo))
            {
                int idx = lineGroup.Key - 1;
                if (idx < 0 || idx >= lines.Length)
                {
                    foreach (var _ in lineGroup) skipped++;
                    warnings.Add($"{fileGroup.Key}:{lineGroup.Key} out of range (total {lines.Length} lines)");
                    continue;
                }

                string line = lines[idx];
                // 按 SpanStart 降序替换，确保同一行多个替换不会相互偏移
                foreach (var occ in lineGroup.OrderByDescending(o => o.SpanStart))
                {
                    if (occ.SpanStart < 0 || occ.SpanEnd > line.Length || occ.SpanStart > occ.SpanEnd)
                    {
                        skipped++;
                        warnings.Add($"{fileGroup.Key}:{occ.LineNo} span [{occ.SpanStart}..{occ.SpanEnd}] out of bounds (len={line.Length})");
                        continue;
                    }

                    string slice = line[occ.SpanStart..occ.SpanEnd];
                    if (!string.Equals(slice, occ.Original, StringComparison.Ordinal))
                    {
                        skipped++;
                        warnings.Add($"{fileGroup.Key}:{occ.LineNo} span mismatch: expected '{occ.Original}', found '{slice}'");
                        continue;
                    }

                    line = string.Concat(line.AsSpan(0, occ.SpanStart), occ.Translation, line.AsSpan(occ.SpanEnd));
                    applied++;
                    fileModified = true;
                }

                lines[idx] = line;
            }

            if (fileModified)
            {
                File.WriteAllText(targetPath, string.Join(lineEnding, lines), utf8Bom);
                patchedFiles++;
            }
        }

        return new WriteBackReport(
            OutDir: dstFull,
            CopiedFiles: copiedFiles,
            PatchedFiles: patchedFiles,
            AppliedOccurrences: applied,
            SkippedOccurrences: skipped,
            Warnings: warnings
        );
    }

    private static int CopyDirectory(string srcDir, string dstDir)
    {
        int count = 0;
        Directory.CreateDirectory(dstDir);

        foreach (string file in Directory.EnumerateFiles(srcDir, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(srcDir, file);
            string dest = Path.Combine(dstDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(file, dest, overwrite: true);
            count++;
        }

        return count;
    }

    private static string NormalizeRelPath(string rel) =>
        rel.Replace('\\', '/').TrimStart('/');

    private static string ReadGameText(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);

        try
        {
            var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            return strictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.GetEncoding(932).GetString(bytes);
        }
    }
}
