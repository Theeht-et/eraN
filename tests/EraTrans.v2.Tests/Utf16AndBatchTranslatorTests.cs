using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using EraTrans.Core.Models;
using EraTrans.Emuera;
using EraTrans.Host.Translation;
using EraTrans.Store;
using Xunit;

namespace EraTrans.v2.Tests;

[Collection("EmueraEngine")]
public sealed class Utf16AndBatchTranslatorTests
{
    private sealed class ScriptedLlmClient : ILlmClient
    {
        private readonly Func<string, string, int, string> _handler;
        private int _callCount;
        public int CallCount => _callCount;
        public ConcurrentQueue<(string System, string User)> Calls { get; } = new();

        public ScriptedLlmClient(Func<string, string, int, string> handler)
        {
            _handler = handler;
        }

        public Task<string> CompleteAsync(string systemPrompt, string userPrompt, CancellationToken ct = default)
        {
            int idx = Interlocked.Increment(ref _callCount);
            Calls.Enqueue((systemPrompt, userPrompt));
            return Task.FromResult(_handler(systemPrompt, userPrompt, idx));
        }
    }

    [Fact]
    public void Utf16LeBom_ErbFile_ExtractsWritesBackAndReparsesCleanly()
    {
        string root = Path.Combine(Path.GetTempPath(), $"era_utf16_src_{Guid.NewGuid():N}");
        string outDir = Path.Combine(Path.GetTempPath(), $"era_utf16_out_{Guid.NewGuid():N}");
        string erbDir = Path.Combine(root, "ERB", "SYSTEM");
        string csvDir = Path.Combine(root, "CSV");
        Directory.CreateDirectory(erbDir);
        Directory.CreateDirectory(csvDir);

        string erbPath = Path.Combine(erbDir, "SYSTEM_UTF16.ERB");
        var utf16LeBom = new UnicodeEncoding(bigEndian: false, byteOrderMark: true);
        File.WriteAllText(erbPath, """
            @EVENTFIRST
            PRINTFORML こんにちは、%CALLNAME:MASTER%！
            PRINTW UTF16テスト完了
            """, utf16LeBom);
        File.WriteAllText(Path.Combine(csvDir, "Abl.csv"), "0,体力\n", utf16LeBom);
        string dbPath = Path.Combine(root, "eratrans.db");

        try
        {
            var extractor = new AstExtractor();
            var bundle = extractor.ExtractFromGame(root);
            Assert.Contains(bundle.Items, i => i.Original == "こんにちは、%CALLNAME:MASTER%！");
            Assert.Contains(bundle.Items, i => i.Original == "UTF16テスト完了");

            using var store = new SqliteStore(dbPath);
            store.SaveExtraction(bundle);

            var chunk = store.GetNextWorkChunk(TranslationTier.L1_CoreSkeleton)!;
            var commits = chunk.Items.Select(i => i.Original switch
            {
                "こんにちは、%CALLNAME:MASTER%！" => new AgentCommitItem(i.Hash, "你好，%CALLNAME:MASTER%！"),
                "UTF16テスト完了" => new AgentCommitItem(i.Hash, "UTF16测试完成"),
                _ => new AgentCommitItem(i.Hash, "体力值")
            }).ToList();

            var commitReport = store.CommitTranslations(commits, strict: true);
            Assert.Equal(0, commitReport.RejectedCount);

            var wbReport = new SourceWriteBack().ApplyToDirectory(root, outDir, store.GetWriteBackOccurrences());
            Assert.Equal(0, wbReport.SkippedOccurrences);
            Assert.Empty(wbReport.Warnings);
            Assert.True(wbReport.AppliedOccurrences >= 2);

            string patchedPath = Path.Combine(outDir, "ERB", "SYSTEM", "SYSTEM_UTF16.ERB");
            string patchedText = File.ReadAllText(patchedPath, Encoding.UTF8);
            Assert.DoesNotContain('\0', patchedText);
            Assert.Contains("你好，%CALLNAME:MASTER%！", patchedText);
            Assert.Contains("UTF16测试完成", patchedText);

            var reparse = extractor.ExtractFromGame(outDir);
            Assert.Equal(bundle.Functions.Count, reparse.Functions.Count);
            Assert.Equal(bundle.Items.Count, reparse.Items.Count);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            if (Directory.Exists(outDir)) Directory.Delete(outDir, recursive: true);
        }
    }

    [Fact]
    public async Task BatchTranslator_GlossaryHintsAndAutoRepairRetry_Succeeds()
    {
        string root = Path.Combine(Path.GetTempPath(), $"era_bt_src_{Guid.NewGuid():N}");
        string erbDir = Path.Combine(root, "ERB", "SYSTEM");
        string csvDir = Path.Combine(root, "CSV");
        Directory.CreateDirectory(erbDir);
        Directory.CreateDirectory(csvDir);

        File.WriteAllText(Path.Combine(erbDir, "MAIN.ERB"), """
            @EVENTFIRST
            PRINTFORML %CALLNAME:MASTER%の体力が回復した
            PRINTW ニューゲーム開始
            """);
        File.WriteAllText(Path.Combine(csvDir, "Abl.csv"), "0,体力\n");
        string dbPath = Path.Combine(root, "eratrans.db");

        try
        {
            var bundle = new AstExtractor().ExtractFromGame(root);
            using var store = new SqliteStore(dbPath);
            store.SaveExtraction(bundle);
            store.UpsertGlossaryEntries([new GlossaryEntry("ABL", "体力", "体力值", Verified: true)]);

            var chunk = store.GetNextWorkChunk(TranslationTier.L1_CoreSkeleton)!;
            var hpItem = chunk.Items.Single(i => i.Original.Contains("%CALLNAME:MASTER%"));
            var startItem = chunk.Items.Single(i => i.Original == "ニューゲーム開始");

            var llm = new ScriptedLlmClient((_, userPrompt, callIdx) =>
            {
                if (callIdx == 1)
                {
                    Assert.Contains("体力值", userPrompt);
                    // Intentionally drop %CALLNAME:MASTER% on hpItem to trigger automatic repair retry
                    var firstPass = new[]
                    {
                        new { hash = hpItem.Hash, translation = "主人的体力值恢复了" },
                        new { hash = startItem.Hash, translation = "开始新游戏" }
                    };
                    return $"```json\n{JsonSerializer.Serialize(firstPass)}\n```";
                }

                // Second call is the automatic repair call
                Assert.Contains("Placeholder mismatch", userPrompt);
                Assert.Contains(hpItem.Hash, userPrompt);
                var repaired = new[]
                {
                    new { hash = hpItem.Hash, translation = "%CALLNAME:MASTER%的体力值恢复了" }
                };
                return JsonSerializer.Serialize(repaired);
            });

            var translator = new BatchTranslator(store, llm);
            var report = await translator.RunAsync(new BatchTranslateOptions(
                Tier: TranslationTier.L1_CoreSkeleton,
                MaxChunks: 1,
                CsvFirst: false));

            Assert.False(report.DryRun);
            Assert.False(report.StoppedDueToZeroProgress);
            Assert.Equal(1, report.ChunksProcessed);
            Assert.Equal(1, report.RetriedCount);
            Assert.Equal(1, report.RepairedCount);
            Assert.Equal(0, report.RejectedCount);
            Assert.True(report.AcceptedCount >= 2);
            Assert.Equal(2, llm.CallCount);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task BatchTranslator_CsvFirstPhase_TranslatesCsvAndInjectsGlossaryHintsIntoErb()
    {
        string root = Path.Combine(Path.GetTempPath(), $"era_bt_csv_{Guid.NewGuid():N}");
        string erbDir = Path.Combine(root, "ERB", "SYSTEM");
        string csvDir = Path.Combine(root, "CSV");
        Directory.CreateDirectory(erbDir);
        Directory.CreateDirectory(csvDir);

        File.WriteAllText(Path.Combine(erbDir, "MAIN.ERB"), """
            @EVENTFIRST
            PRINTFORML %CALLNAME:MASTER%の体力が回復した
            """);
        File.WriteAllText(Path.Combine(csvDir, "Abl.csv"), "0,体力\n");
        string dbPath = Path.Combine(root, "eratrans.db");

        try
        {
            var bundle = new AstExtractor().ExtractFromGame(root);
            using var store = new SqliteStore(dbPath);
            store.SaveExtraction(bundle);

            var progressPhases = new List<string>();
            var llm = new ScriptedLlmClient((_, userPrompt, callIdx) =>
            {
                using var doc = JsonDocument.Parse(userPrompt);
                var items = doc.RootElement.GetProperty("items");
                if (callIdx == 1)
                {
                    Assert.Equal("CSV/Abl.csv", doc.RootElement.GetProperty("relFile").GetString());
                    string csvHash = items[0].GetProperty("hash").GetString()!;
                    return JsonSerializer.Serialize(new[]
                    {
                        new { hash = csvHash, translation = "体力值" }
                    });
                }

                // Phase 2 ERB chunk must automatically receive the CSV translation as a GlossaryHint!
                Assert.Equal("ERB/SYSTEM/MAIN.ERB", doc.RootElement.GetProperty("relFile").GetString());
                var hints = doc.RootElement.GetProperty("glossaryHints");
                Assert.True(hints.GetArrayLength() > 0);
                Assert.Contains("体力值", hints.ToString());

                string erbHash = items[0].GetProperty("hash").GetString()!;
                return JsonSerializer.Serialize(new[]
                {
                    new { hash = erbHash, translation = "%CALLNAME:MASTER%的体力值恢复了" }
                });
            });

            var translator = new BatchTranslator(store, llm);
            var report = await translator.RunAsync(
                new BatchTranslateOptions(Tier: TranslationTier.L1_CoreSkeleton, CsvFirst: true),
                onProgress: p => progressPhases.Add(p.Phase));

            Assert.Equal(2, report.ChunksProcessed);
            Assert.Equal(1, report.CsvGlossaryAccepted);
            Assert.Equal(2, report.AcceptedCount);
            Assert.Equal(0, report.RejectedCount);
            Assert.Equal(["CSV-Glossary", "ERB"], progressPhases);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task BatchTranslator_ConcurrentWorkers_ProcessWithoutDuplicateDispatch()
    {
        string root = Path.Combine(Path.GetTempPath(), $"era_bt_conc_{Guid.NewGuid():N}");
        string erbDir = Path.Combine(root, "ERB", "SYSTEM");
        Directory.CreateDirectory(erbDir);

        File.WriteAllText(Path.Combine(erbDir, "MAIN.ERB"), """
            @EVENTFIRST
            PRINTW メッセージ一
            PRINTW メッセージ二
            PRINTW メッセージ三
            PRINTW メッセージ四
            """);
        string dbPath = Path.Combine(root, "eratrans.db");

        try
        {
            var bundle = new AstExtractor().ExtractFromGame(root);
            using var store = new SqliteStore(dbPath);
            store.SaveExtraction(bundle);

            var seenHashes = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
            var llm = new ScriptedLlmClient((_, userPrompt, _) =>
            {
                Thread.Sleep(20);
                using var doc = JsonDocument.Parse(userPrompt);
                var items = doc.RootElement.GetProperty("items");
                var outList = new List<object>();
                foreach (var item in items.EnumerateArray())
                {
                    string h = item.GetProperty("hash").GetString()!;
                    seenHashes.AddOrUpdate(h, 1, (_, c) => c + 1);
                    outList.Add(new { hash = h, translation = $"已译_{h[..6]}" });
                }
                return JsonSerializer.Serialize(outList);
            });

            var translator = new BatchTranslator(store, llm);
            var report = await translator.RunAsync(new BatchTranslateOptions(
                Tier: TranslationTier.L1_CoreSkeleton,
                MaxEntries: 1,
                Concurrency: 3,
                CsvFirst: false));

            Assert.Equal(3, report.ConcurrencyUsed);
            Assert.Equal(4, report.ChunksProcessed);
            Assert.Equal(4, report.AcceptedCount);
            Assert.False(report.StoppedDueToZeroProgress);
            Assert.Equal(4, seenHashes.Count);
            Assert.All(seenHashes.Values, count => Assert.Equal(1, count));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task BatchTranslator_ZeroProgressGuard_StopsCleanly()
    {
        string root = Path.Combine(Path.GetTempPath(), $"era_bt_zero_{Guid.NewGuid():N}");
        string erbDir = Path.Combine(root, "ERB", "SYSTEM");
        Directory.CreateDirectory(erbDir);

        File.WriteAllText(Path.Combine(erbDir, "MAIN.ERB"), """
            @EVENTFIRST
            PRINTW テストメッセージ
            """);
        string dbPath = Path.Combine(root, "eratrans.db");

        try
        {
            var bundle = new AstExtractor().ExtractFromGame(root);
            using var store = new SqliteStore(dbPath);
            store.SaveExtraction(bundle);

            var llm = new ScriptedLlmClient((_, _, _) => "not valid json at all");
            var translator = new BatchTranslator(store, llm);

            var report = await translator.RunAsync(new BatchTranslateOptions(
                Tier: TranslationTier.L1_CoreSkeleton,
                MaxChunks: 5));

            Assert.True(report.StoppedDueToZeroProgress);
            Assert.Equal(1, report.ChunksProcessed);
            Assert.Equal(0, report.AcceptedCount);
            Assert.Equal(1, llm.CallCount);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task BatchTranslator_DryRun_GeneratesPromptsWithoutLlm()
    {
        string root = Path.Combine(Path.GetTempPath(), $"era_bt_dry_{Guid.NewGuid():N}");
        string erbDir = Path.Combine(root, "ERB", "SYSTEM");
        Directory.CreateDirectory(erbDir);

        File.WriteAllText(Path.Combine(erbDir, "MAIN.ERB"), """
            @EVENTFIRST
            PRINTW ドライランテスト
            """);
        string dbPath = Path.Combine(root, "eratrans.db");

        try
        {
            var bundle = new AstExtractor().ExtractFromGame(root);
            using var store = new SqliteStore(dbPath);
            store.SaveExtraction(bundle);

            var translator = new BatchTranslator(store, llmClient: null);
            var report = await translator.RunAsync(new BatchTranslateOptions(
                Tier: TranslationTier.L1_CoreSkeleton,
                DryRun: true));

            Assert.True(report.DryRun);
            Assert.Equal(1, report.ChunksProcessed);
            Assert.Equal(1, report.ItemsAttempted);
            Assert.Equal(0, report.AcceptedCount);
            Assert.False(string.IsNullOrWhiteSpace(report.SampleSystemPrompt));
            Assert.Contains("ドライランテスト", report.SampleUserPrompt);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
