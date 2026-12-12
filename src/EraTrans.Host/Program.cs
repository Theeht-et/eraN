using System.Text.Encodings.Web;
using System.Text.Json;
using EraTrans.Core.Models;
using EraTrans.Core.Validation;
using EraTrans.Emuera;
using EraTrans.Host.Translation;
using EraTrans.Store;
using MinorShift.Emuera.Headless;

namespace EraTrans.Host;

public static class Program
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static int Main(string[] args)
    {
        if (args.Length == 0 || args.Contains("--help") || args.Contains("-h"))
        {
            PrintHelp();
            return 0;
        }

        string cmd = args[0].ToLowerInvariant();
        string? GetArg(string name)
        {
            int idx = Array.IndexOf(args, name);
            return (idx >= 0 && idx + 1 < args.Length) ? args[idx + 1] : null;
        }

        try
        {
            return cmd switch
            {
                "init" => RunInit(GetArg("--game"), GetArg("--db") ?? "eratrans.db"),
                "stats" => RunStats(GetArg("--db") ?? "eratrans.db"),
                "next" => RunNext(
                    GetArg("--db") ?? "eratrans.db",
                    GetArg("--tier"),
                    int.TryParse(GetArg("--max-chars"), out int mc) ? mc : 6000,
                    int.TryParse(GetArg("--max-entries"), out int me) ? me : 80),
                "commit" => RunCommit(GetArg("--db") ?? "eratrans.db"),
                "next-ir" => RunNextIr(
                    GetArg("--db") ?? "eratrans.db",
                    GetArg("--tier"),
                    int.TryParse(GetArg("--max-chars"), out int mc2) ? mc2 : 3500,
                    int.TryParse(GetArg("--max-entries"), out int me2) ? me2 : 80,
                    GetArg("--map-out")),
                "commit-ir" => RunCommitIr(
                    GetArg("--db") ?? "eratrans.db",
                    GetArg("--map") ?? throw new InvalidOperationException("Missing --map <idmap.json>"),
                    args.Contains("--allow-partial", StringComparer.OrdinalIgnoreCase)),
                "translate" => RunTranslate(
                    dbPath: GetArg("--db") ?? "eratrans.db",
                    tierArg: GetArg("--tier"),
                    apiBase: GetArg("--api-base")
                        ?? Environment.GetEnvironmentVariable("ERATRANS_API_BASE")
                        ?? Environment.GetEnvironmentVariable("OPENAI_API_BASE")
                        ?? "https://api.openai.com/v1",
                    apiKey: GetArg("--api-key")
                        ?? Environment.GetEnvironmentVariable("ERATRANS_API_KEY")
                        ?? Environment.GetEnvironmentVariable("OPENAI_API_KEY"),
                    model: GetArg("--model")
                        ?? Environment.GetEnvironmentVariable("ERATRANS_MODEL")
                        ?? Environment.GetEnvironmentVariable("OPENAI_MODEL")
                        ?? "gpt-4o-mini",
                    maxChars: int.TryParse(GetArg("--max-chars"), out int tmc) ? tmc : 4000,
                    maxEntries: int.TryParse(GetArg("--max-entries"), out int tme) ? tme : 40,
                    maxChunks: int.TryParse(GetArg("--max-chunks"), out int tmch) ? tmch : 0,
                    concurrency: int.TryParse(GetArg("--concurrency"), out int tcon) ? tcon : 1,
                    csvFirst: !args.Contains("--no-csv-first"),
                    dryRun: args.Contains("--dry-run")),
                "export" => RunExport(GetArg("--db") ?? "eratrans.db", GetArg("--out") ?? "overlay.json"),
                "apply" => RunApply(
                    GetArg("--game"),
                    GetArg("--db") ?? "eratrans.db",
                    GetArg("--out"),
                    preserveCsvIdentifiers: !args.Contains("--raw-csv"),
                    injectDisplayNames: !args.Contains("--no-display-inject"),
                    verify: args.Contains("--verify")),
                "verify" => RunVerify(GetArg("--game"), GetArg("--baseline")),
                "lint" => RunLint(GetArg("--db") ?? "eratrans.db", int.TryParse(GetArg("--max-printc-width"), out int lpw) ? lpw : TranslationLinter.DefaultMaxPrintCWidth, int.TryParse(GetArg("--limit"), out int llim) ? llim : 200),
                "glossary-list" => RunGlossaryList(
                    GetArg("--db") ?? "eratrans.db",
                    GetArg("--table"),
                    args.Contains("--translated-only"),
                    int.TryParse(GetArg("--limit"), out int lim) ? lim : 200),
                "glossary-set" => RunGlossarySet(
                    GetArg("--db") ?? "eratrans.db",
                    GetArg("--table"),
                    GetArg("--original"),
                    GetArg("--translation"),
                    args.Contains("--verified")),
                "gen-vectors" => RunGenVectors(GetArg("--game"), GetArg("--func")),
                "run-batch" => RunBatchCli(
                    GetArg("--game"),
                    GetArg("--cases"),
                    int.TryParse(GetArg("--max-width"), out int mw) ? mw : 0,
                    args.Contains("--auto")),
                "mcp" => RunMcp(GetArg("--db") ?? "eratrans.db"),
                _ => Fail($"Unknown command: {cmd}")
            };
        }
        catch (Exception ex)
        {
            return Fail(ex.Message);
        }
    }

    private static int RunInit(string? gameDir, string dbPath)
    {
        if (string.IsNullOrWhiteSpace(gameDir)) return Fail("Missing --game <dir>");
        var extractor = new AstExtractor();
        var bundle = extractor.ExtractFromGame(gameDir);
        using var store = new SqliteStore(dbPath);
        store.SaveExtraction(bundle);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            ok = true,
            dbPath,
            functionCount = bundle.Functions.Count,
            occurrenceCount = bundle.Items.Count,
            diagnostics = bundle.Diagnostics
        }, JsonOpts));
        return 0;
    }

    private static int RunStats(string dbPath)
    {
        using var store = new SqliteStore(dbPath);
        var stats = store.GetStats();
        Console.WriteLine(JsonSerializer.Serialize(new { ok = true, dbPath, stats }, JsonOpts));
        return 0;
    }

    private static int RunNext(string dbPath, string? tierArg, int maxChars, int maxEntries)
    {
        var tier = Enum.TryParse<TranslationTier>(tierArg, true, out var parsed)
            ? parsed
            : TranslationTier.L1_CoreSkeleton;

        using var store = new SqliteStore(dbPath);
        var chunk = store.GetNextWorkChunk(tier, maxChars, maxEntries);
        Console.WriteLine(JsonSerializer.Serialize(new { ok = true, chunk }, JsonOpts));
        return 0;
    }

    private static int RunNextIr(string dbPath, string? tierArg, int maxChars, int maxEntries, string? mapOut)
    {
        var tier = Enum.TryParse<TranslationTier>(tierArg, true, out var parsed)
            ? parsed
            : TranslationTier.L1_CoreSkeleton;

        using var store = new SqliteStore(dbPath);
        var proto = new PrunedIrProtocol();
        var payload = proto.BuildNextIr(store, tier, maxChars, maxEntries);
        if (payload is null)
        {
            Console.WriteLine(JsonSerializer.Serialize(new { ok = true, payload = (object?)null }, JsonOpts));
            return 0;
        }
        if (!string.IsNullOrWhiteSpace(mapOut))
        {
            File.WriteAllText(mapOut, JsonSerializer.Serialize(payload.IdMap, JsonOpts));
        }
        Console.WriteLine(JsonSerializer.Serialize(payload, JsonOpts));
        return 0;
    }

    private static int RunCommitIr(string dbPath, string mapPath, bool allowPartial)
    {
        string aiJson = Console.In.ReadToEnd();
        string mapJson = File.ReadAllText(mapPath);
        using var store = new SqliteStore(dbPath);
        var proto = new PrunedIrProtocol();
        var result = proto.CommitIr(store, aiJson, mapJson, allowPartial);
        Console.WriteLine(JsonSerializer.Serialize(result, JsonOpts));
        return 0;
    }

    private static int RunCommit(string dbPath)
    {
        string stdin = Console.In.ReadToEnd();
        var items = JsonSerializer.Deserialize<List<AgentCommitItem>>(stdin, JsonOpts) ?? [];
        using var store = new SqliteStore(dbPath);
        var report = store.CommitTranslations(items, strict: true);
        Console.WriteLine(JsonSerializer.Serialize(new { ok = report.RejectedCount == 0, report }, JsonOpts));
        return report.RejectedCount == 0 ? 0 : 2;
    }

    private static int RunTranslate(
        string dbPath,
        string? tierArg,
        string apiBase,
        string? apiKey,
        string model,
        int maxChars,
        int maxEntries,
        int maxChunks,
        int concurrency,
        bool csvFirst,
        bool dryRun)
    {
        var tier = Enum.TryParse<TranslationTier>(tierArg, true, out var parsed)
            ? parsed
            : TranslationTier.L1_CoreSkeleton;

        if (!dryRun && string.IsNullOrWhiteSpace(apiKey))
        {
            return Fail("Missing API key (--api-key or ERATRANS_API_KEY / OPENAI_API_KEY)");
        }

        using var store = new SqliteStore(dbPath);
        using var llmClient = dryRun ? null : new OpenAiCompatibleLlmClient(apiBase, apiKey!, model);
        var translator = new BatchTranslator(store, llmClient);
        var options = new BatchTranslateOptions(
            Tier: tier,
            MaxChars: maxChars,
            MaxEntries: maxEntries,
            MaxChunks: maxChunks,
            Concurrency: concurrency,
            CsvFirst: csvFirst,
            DryRun: dryRun);

        var progressLock = new object();
        var report = translator.RunAsync(options, p =>
        {
            lock (progressLock)
            {
                string repairedTag = p.ChunkRepaired > 0 ? $" (repaired {p.ChunkRepaired})" : "";
                Console.Error.WriteLine(
                    $"[{p.Phase}] #{p.ChunksProcessed} {p.RelFile} | +{p.ChunkAccepted}/{p.ChunkAttempted}{repairedTag} | total={p.TotalAccepted} | pending={p.TotalPendingRemaining} | {p.Elapsed.TotalSeconds:F1}s");
            }
        }).GetAwaiter().GetResult();

        Console.WriteLine(JsonSerializer.Serialize(new
        {
            ok = !report.StoppedDueToZeroProgress,
            dbPath,
            model = dryRun ? null : model,
            report
        }, JsonOpts));
        return report.StoppedDueToZeroProgress ? 2 : 0;
    }

    private static int RunExport(string dbPath, string outPath)
    {
        using var store = new SqliteStore(dbPath);
        int exported = store.ExportOverlayPack(outPath);
        Console.WriteLine(JsonSerializer.Serialize(new { ok = true, dbPath, outPath, exported }, JsonOpts));
        return 0;
    }

    private static int RunApply(
        string? gameDir,
        string dbPath,
        string? outDir,
        bool preserveCsvIdentifiers,
        bool injectDisplayNames,
        bool verify)
    {
        if (string.IsNullOrWhiteSpace(gameDir)) return Fail("Missing --game <dir>");
        if (string.IsNullOrWhiteSpace(outDir)) return Fail("Missing --out <dir>");

        using var store = new SqliteStore(dbPath);
        var occurrences = store.GetWriteBackOccurrences();
        var glossary = injectDisplayNames
            ? store.GetGlossaryEntries(tableFilter: null, onlyTranslated: true, limit: 20000)
            : null;
        var options = new WriteBackOptions(preserveCsvIdentifiers, injectDisplayNames);
        var report = new SourceWriteBack().ApplyToDirectory(gameDir, outDir, occurrences, options, glossary);

        var lintReport = store.LintTranslations(maxIssues: 50);
        EmueraVerifyReport? verifyReport = verify ? new EmueraVerifier().Verify(outDir) : null;
        Console.WriteLine(JsonSerializer.Serialize(new { ok = lintReport.ErrorCount == 0, dbPath, report, lintReport, verifyReport }, JsonOpts));
        return lintReport.ErrorCount == 0 ? 0 : 2;
    }

    private static int RunVerify(string? gameDir, string? baselineDir)
    {
        if (string.IsNullOrWhiteSpace(gameDir)) return Fail("Missing --game <dir>");

        var verifier = new EmueraVerifier();
        var report = verifier.Verify(gameDir);
        EmueraVerifyReport? baseline = !string.IsNullOrWhiteSpace(baselineDir) ? verifier.Verify(baselineDir) : null;
        int? newLevel2 = baseline != null ? report.Level2Count - baseline.Level2Count : null;
        int? newLevel3 = baseline != null ? report.Level3Count - baseline.Level3Count : null;
        Console.WriteLine(JsonSerializer.Serialize(new { ok = report.Success, report, baseline, newLevel2, newLevel3 }, JsonOpts));
        return report.Success ? 0 : 1;
    }

    private static int RunLint(string dbPath, int maxPrintCWidth, int limit)
    {
        using var store = new SqliteStore(dbPath);
        var report = store.LintTranslations(maxPrintCWidth, limit);
        Console.WriteLine(JsonSerializer.Serialize(new { ok = report.ErrorCount == 0, dbPath, report }, JsonOpts));
        return report.ErrorCount == 0 ? 0 : 2;
    }

    private static int RunGlossaryList(string dbPath, string? table, bool onlyTranslated, int limit)
    {
        using var store = new SqliteStore(dbPath);
        var entries = store.GetGlossaryEntries(table, onlyTranslated, limit);
        Console.WriteLine(JsonSerializer.Serialize(new { ok = true, dbPath, count = entries.Count, entries }, JsonOpts));
        return 0;
    }

    private static int RunGlossarySet(string dbPath, string? table, string? original, string? translation, bool verified)
    {
        List<GlossaryEntry> entries;
        if (!string.IsNullOrWhiteSpace(table) && !string.IsNullOrWhiteSpace(original) && translation != null)
        {
            entries = [new GlossaryEntry(table, original, translation, verified)];
        }
        else
        {
            string stdin = Console.In.ReadToEnd();
            entries = JsonSerializer.Deserialize<List<GlossaryEntry>>(stdin, JsonOpts) ?? [];
        }

        using var store = new SqliteStore(dbPath);
        int upserted = store.UpsertGlossaryEntries(entries);
        Console.WriteLine(JsonSerializer.Serialize(new { ok = true, dbPath, upserted }, JsonOpts));
        return 0;
    }

    private static int RunGenVectors(string? gameDir, string? funcArg)
    {
        if (string.IsNullOrWhiteSpace(gameDir)) return Fail("Missing --game <dir>");
        var funcs = string.IsNullOrWhiteSpace(funcArg)
            ? null
            : funcArg.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var report = new ConditionStackVectorGenerator().Generate(gameDir, new VectorGenOptions(funcs));
        Console.WriteLine(JsonSerializer.Serialize(new { ok = true, report }, JsonOpts));
        return 0;
    }

    private static int RunBatchCli(string? gameDir, string? casesPath, int maxWidthChars, bool autoGen)
    {
        if (string.IsNullOrWhiteSpace(gameDir)) return Fail("Missing --game <dir>");
        List<BatchTestCase> cases;
        if (!string.IsNullOrWhiteSpace(casesPath))
        {
            cases = JsonSerializer.Deserialize<List<BatchTestCase>>(File.ReadAllText(casesPath), JsonOpts) ?? [];
        }
        else if (autoGen)
        {
            cases = new ConditionStackVectorGenerator().Generate(gameDir).Vectors.ToList();
        }
        else
        {
            string stdin = Console.In.ReadToEnd();
            if (string.IsNullOrWhiteSpace(stdin))
                return Fail("Missing --cases <file>, --auto, or stdin JSON");
            cases = JsonSerializer.Deserialize<List<BatchTestCase>>(stdin, JsonOpts) ?? [];
        }

        using var session = new HeadlessRuntimeSession();
        session.Initialize(gameDir);
        var report = session.RunBatch(new BatchRunRequest(cases, MaxLineWidthChars: maxWidthChars));
        Console.WriteLine(JsonSerializer.Serialize(new { ok = report.FailedCases == 0, report }, JsonOpts));
        return report.FailedCases == 0 ? 0 : 2;
    }

    private static int RunMcp(string dbPath)
    {
        var server = new McpServer(dbPath);
        server.Run(Console.In, Console.Out);
        return 0;
    }

    private static int Fail(string error)
    {
        Console.WriteLine(JsonSerializer.Serialize(new { ok = false, error }, JsonOpts));
        return 1;
    }

    private static void PrintHelp()
    {
        Console.WriteLine("""
            EraTrans v2 — AI-Agent Native ERA Localization Tool
            Commands:
              init      --game <dir> --db <path>     Analyze call graph & extract deduplicated SQLite DB
              stats     --db <path>                  Show L0-L3 translation progress statistics
              next      --db <path> [--tier L1_...]  Fetch next chunk with folded branch_path context
              commit    --db <path>                  Read [{hash, translation}] from stdin & auto-propagate
              next-ir   --db <path> [--tier L1_...] [--map-out <file>]  Fetch Pruned-IR chunk for AI
              commit-ir --db <path> --map <idmap.json> [--allow-partial] Commit minimal {"id":"trans"} JSON
              translate --db <path> [--tier L1_...]  Run automated LLM batch translation with CSV-first glossary & retry
                        [--api-base <url>] [--api-key <key>] [--model <name>]
                        [--max-chars 4000] [--max-entries 40] [--max-chunks 0]
                        [--concurrency 1] [--no-csv-first] [--dry-run]
              export    --db <path> --out <file>     Export non-destructive runtime overlay.json
              apply     --game <dir> --db <path> --out <dir>  Write translations back (preserves CSV IDs + injects _ERATRANS_TR_NAME)
                        [--raw-csv] [--no-display-inject] [--verify]
              verify    --game <dir> [--baseline <origDir>]  Run headless EmueraAnalyzer verification
              lint      --db <path> [--max-printc-width 28] [--limit 200]  Run static format & width lint
              glossary-list --db <path> [--table T] [--translated-only]  List glossary terms
              glossary-set  --db <path> [--table T --original O --translation X]  Upsert glossary terms
              gen-vectors --game <dir> [--func F1,F2]  Auto-generate condition_stack test vectors
              run-batch   --game <dir> [--cases f.json | --auto] [--max-width N]  Run headless batch test
              mcp       [--db <path>]                Run stdio MCP Server for AI Agents
            """);
    }
}
