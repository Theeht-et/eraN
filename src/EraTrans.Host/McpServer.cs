using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using EraTrans.Core.Models;
using EraTrans.Core.Validation;
using EraTrans.Host.Translation;
using EraTrans.Emuera;
using EraTrans.Store;
using MinorShift.Emuera.Headless;

namespace EraTrans.Host;

public sealed class McpServer
{
    private static readonly JsonSerializerOptions CompactJson = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly JsonSerializerOptions PrettyJson = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly string _defaultDbPath;

    public McpServer(string defaultDbPath = "eratrans.db")
    {
        _defaultDbPath = defaultDbPath;
    }

    public void Run(TextReader input, TextWriter output)
    {
        string? line;
        while ((line = input.ReadLine()) != null)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;

            string? response = ProcessLine(line);
            if (response != null)
            {
                output.WriteLine(response);
                output.Flush();
            }
        }
    }

    public string? ProcessLine(string rawJson)
    {
        JsonNode? idNode = null;
        try
        {
            var req = JsonNode.Parse(rawJson)?.AsObject();
            if (req == null)
                return MakeError(null, -32600, "Invalid Request");

            idNode = req["id"]?.DeepClone();
            string? method = req["method"]?.GetValue<string>();
            if (string.IsNullOrEmpty(method))
                return idNode == null ? null : MakeError(idNode, -32600, "Missing method");

            // Notifications (no id) must not receive a JSON-RPC response
            if (idNode == null || method.StartsWith("notifications/", StringComparison.Ordinal))
                return null;

            var @params = req["params"] as JsonObject;
            object result = method switch
            {
                "initialize" => new
                {
                    protocolVersion = "2024-11-05",
                    capabilities = new { tools = new { } },
                    serverInfo = new { name = "eratrans-mcp", version = "2.0.0" }
                },
                "ping" => new { },
                "tools/list" => new { tools = GetToolDefinitions() },
                "tools/call" => HandleToolCall(@params),
                _ => throw new McpMethodNotFoundException($"Method not found: {method}")
            };

            return JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = idNode,
                result
            }, CompactJson);
        }
        catch (McpMethodNotFoundException ex)
        {
            return idNode == null ? null : MakeError(idNode, -32601, ex.Message);
        }
        catch (Exception ex)
        {
            return idNode == null ? null : MakeError(idNode, -32603, ex.Message);
        }
    }

    private object HandleToolCall(JsonObject? @params)
    {
        string? toolName = @params?["name"]?.GetValue<string>();
        var args = @params?["arguments"] as JsonObject ?? new JsonObject();

        try
        {
            object payload = toolName switch
            {
                "eratrans_init" => CallInit(args),
                "eratrans_stats" => CallStats(args),
                "eratrans_next" => CallNext(args),
                "eratrans_commit" => CallCommit(args),
                "eratrans_next_ir" => CallNextIr(args),
                "eratrans_commit_ir" => CallCommitIr(args),
                "eratrans_export" => CallExport(args),
                "eratrans_apply" => CallApply(args),
                "eratrans_verify" => CallVerify(args),
                "eratrans_lint" => CallLint(args),
                "eratrans_glossary_list" => CallGlossaryList(args),
                "eratrans_glossary_upsert" => CallGlossaryUpsert(args),
                "eratrans_gen_vectors" => CallGenVectors(args),
                "eratrans_run_batch" => CallRunBatch(args),
                _ => throw new ArgumentException($"Unknown tool: {toolName}")
            };

            return new
            {
                content = new[]
                {
                    new { type = "text", text = JsonSerializer.Serialize(payload, PrettyJson) }
                },
                isError = false
            };
        }
        catch (Exception ex)
        {
            return new
            {
                content = new[]
                {
                    new { type = "text", text = JsonSerializer.Serialize(new { ok = false, error = ex.Message }, PrettyJson) }
                },
                isError = true
            };
        }
    }

    private object CallInit(JsonObject args)
    {
        string gameDir = args["gameDir"]?.GetValue<string>()
            ?? throw new ArgumentException("Missing required argument: gameDir");
        string dbPath = args["dbPath"]?.GetValue<string>() ?? _defaultDbPath;

        var bundle = new AstExtractor().ExtractFromGame(gameDir);
        using var store = new SqliteStore(dbPath);
        store.SaveExtraction(bundle);
        var stats = store.GetStats();

        return new
        {
            ok = true,
            dbPath,
            functionCount = bundle.Functions.Count,
            occurrenceCount = bundle.Items.Count,
            diagnostics = bundle.Diagnostics,
            stats
        };
    }

    private object CallStats(JsonObject args)
    {
        string dbPath = args["dbPath"]?.GetValue<string>() ?? _defaultDbPath;
        using var store = new SqliteStore(dbPath);
        return new { ok = true, dbPath, stats = store.GetStats() };
    }

    private object CallNext(JsonObject args)
    {
        string dbPath = args["dbPath"]?.GetValue<string>() ?? _defaultDbPath;
        string? tierStr = args["tier"]?.GetValue<string>();
        var tier = Enum.TryParse<TranslationTier>(tierStr, true, out var parsed)
            ? parsed
            : TranslationTier.L1_CoreSkeleton;
        int maxChars = args["maxChars"]?.GetValue<int>() ?? 6000;
        int maxEntries = args["maxEntries"]?.GetValue<int>() ?? 80;
        bool? csvOnly = args["csvOnly"] is JsonValue csvVal && csvVal.TryGetValue<bool>(out bool csvFlag)
            ? csvFlag
            : null;

        using var store = new SqliteStore(dbPath);
        var chunk = store.GetNextWorkChunk(tier, maxChars, maxEntries, csvOnly);
        return new { ok = true, chunk };
    }

    private object CallCommit(JsonObject args)
    {
        string dbPath = args["dbPath"]?.GetValue<string>() ?? _defaultDbPath;
        bool strict = args["strict"]?.GetValue<bool>() ?? true;
        var itemsNode = args["items"]
            ?? throw new ArgumentException("Missing required argument: items");
        var items = JsonSerializer.Deserialize<List<AgentCommitItem>>(itemsNode.ToJsonString(), PrettyJson) ?? [];

        using var store = new SqliteStore(dbPath);
        var report = store.CommitTranslations(items, strict);
        return new { ok = report.RejectedCount == 0, report };
    }

    private object CallNextIr(JsonObject args)
    {
        string dbPath = args["dbPath"]?.GetValue<string>() ?? _defaultDbPath;
        string? tierStr = args["tier"]?.GetValue<string>();
        var tier = Enum.TryParse<TranslationTier>(tierStr, true, out var parsed)
            ? parsed
            : TranslationTier.L1_CoreSkeleton;
        int maxChars = args["maxChars"]?.GetValue<int>() ?? 3500;
        int maxEntries = args["maxEntries"]?.GetValue<int>() ?? 80;

        using var store = new SqliteStore(dbPath);
        var payload = new PrunedIrProtocol().BuildNextIr(store, tier, maxChars, maxEntries);
        return new { ok = true, payload };
    }

    private object CallCommitIr(JsonObject args)
    {
        string dbPath = args["dbPath"]?.GetValue<string>() ?? _defaultDbPath;
        var translationsNode = args["translations"] ?? args["aiJson"]
            ?? throw new ArgumentException("Missing required argument: translations");
        var idMapNode = args["idMap"] ?? args["mapJson"]
            ?? throw new ArgumentException("Missing required argument: idMap");

        string aiJson = translationsNode is JsonValue tv && tv.TryGetValue<string>(out string? trStr)
            ? trStr
            : translationsNode.ToJsonString();
        string mapJson = idMapNode is JsonValue mv && mv.TryGetValue<string>(out string? mapStr)
            ? mapStr
            : idMapNode.ToJsonString();

        bool allowPartial = args["allowPartial"]?.GetValue<bool>() ?? false;

        using var store = new SqliteStore(dbPath);
        return new PrunedIrProtocol().CommitIr(store, aiJson, mapJson, allowPartial);
    }

    private object CallExport(JsonObject args)
    {
        string dbPath = args["dbPath"]?.GetValue<string>() ?? _defaultDbPath;
        string outPath = args["outPath"]?.GetValue<string>() ?? "overlay.json";

        using var store = new SqliteStore(dbPath);
        int exported = store.ExportOverlayPack(outPath);
        return new { ok = true, dbPath, outPath, exported };
    }

    private object CallApply(JsonObject args)
    {
        string gameDir = args["gameDir"]?.GetValue<string>()
            ?? throw new ArgumentException("Missing required argument: gameDir");
        string outDir = args["outDir"]?.GetValue<string>()
            ?? throw new ArgumentException("Missing required argument: outDir");
        string dbPath = args["dbPath"]?.GetValue<string>() ?? _defaultDbPath;
        bool preserveCsvIds = args["preserveCsvIdentifiers"]?.GetValue<bool>() ?? true;
        bool injectDisplayNames = args["injectDisplayNames"]?.GetValue<bool>() ?? true;
        bool verify = args["verify"]?.GetValue<bool>() ?? false;

        using var store = new SqliteStore(dbPath);
        var occurrences = store.GetWriteBackOccurrences();
        var glossary = injectDisplayNames
            ? store.GetGlossaryEntries(tableFilter: null, onlyTranslated: true, limit: 20000)
            : null;
        var report = new SourceWriteBack().ApplyToDirectory(
            gameDir,
            outDir,
            occurrences,
            new WriteBackOptions(preserveCsvIds, injectDisplayNames),
            glossary);
        var lintReport = store.LintTranslations(maxIssues: 50);
        EmueraVerifyReport? verifyReport = verify ? new EmueraVerifier().Verify(outDir) : null;
        return new { ok = lintReport.ErrorCount == 0, dbPath, report, lintReport, verifyReport };
    }

    private object CallVerify(JsonObject args)
    {
        string gameDir = args["gameDir"]?.GetValue<string>()
            ?? throw new ArgumentException("Missing required argument: gameDir");
        string? baselineDir = args["baselineDir"]?.GetValue<string>();
        var verifier = new EmueraVerifier();
        var report = verifier.Verify(gameDir);
        EmueraVerifyReport? baseline = !string.IsNullOrWhiteSpace(baselineDir) ? verifier.Verify(baselineDir) : null;
        int? newLevel2 = baseline != null ? report.Level2Count - baseline.Level2Count : null;
        int? newLevel3 = baseline != null ? report.Level3Count - baseline.Level3Count : null;
        return new { ok = report.Success, report, baseline, newLevel2, newLevel3 };
    }

    private object CallLint(JsonObject args)
    {
        string dbPath = args["dbPath"]?.GetValue<string>() ?? _defaultDbPath;
        int maxPrintCWidth = args["maxPrintCWidth"]?.GetValue<int>() ?? TranslationLinter.DefaultMaxPrintCWidth;
        int limit = args["limit"]?.GetValue<int>() ?? 200;

        using var store = new SqliteStore(dbPath);
        var report = store.LintTranslations(maxPrintCWidth, limit);
        return new { ok = report.ErrorCount == 0, dbPath, report };
    }

    private object CallGlossaryList(JsonObject args)
    {
        string dbPath = args["dbPath"]?.GetValue<string>() ?? _defaultDbPath;
        string? table = args["table"]?.GetValue<string>();
        bool onlyTranslated = args["onlyTranslated"]?.GetValue<bool>() ?? false;
        int limit = args["limit"]?.GetValue<int>() ?? 200;

        using var store = new SqliteStore(dbPath);
        var entries = store.GetGlossaryEntries(table, onlyTranslated, limit);
        return new { ok = true, dbPath, count = entries.Count, entries };
    }

    private object CallGlossaryUpsert(JsonObject args)
    {
        string dbPath = args["dbPath"]?.GetValue<string>() ?? _defaultDbPath;
        var entriesNode = args["entries"]
            ?? throw new ArgumentException("Missing required argument: entries");
        var entries = JsonSerializer.Deserialize<List<GlossaryEntry>>(entriesNode.ToJsonString(), PrettyJson) ?? [];

        using var store = new SqliteStore(dbPath);
        int upserted = store.UpsertGlossaryEntries(entries);
        return new { ok = true, dbPath, upserted };
    }

    private object CallGenVectors(JsonObject args)
    {
        string gameDir = args["gameDir"]?.GetValue<string>()
            ?? throw new ArgumentException("Missing required argument: gameDir");
        var functions = args["functions"] is JsonArray fnArr
            ? fnArr.Select(n => n?.GetValue<string>()).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).ToList()
            : null;
        int maxVectors = args["maxVectorsPerFunction"]?.GetValue<int>() ?? 64;
        bool includeBranchless = args["includeBranchlessFunctions"]?.GetValue<bool>() ?? true;

        var report = new ConditionStackVectorGenerator().Generate(
            gameDir,
            new VectorGenOptions(functions, maxVectors, includeBranchless));
        return new { ok = true, report };
    }

    private object CallRunBatch(JsonObject args)
    {
        string gameDir = args["gameDir"]?.GetValue<string>()
            ?? throw new ArgumentException("Missing required argument: gameDir");
        bool autoGenerate = args["autoGenerate"]?.GetValue<bool>() ?? false;
        int maxLineWidthChars = args["maxLineWidthChars"]?.GetValue<int>() ?? 0;
        int maxLineWidthPx = args["maxLineWidthPx"]?.GetValue<int>() ?? 0;
        bool checkPlaceholders = args["checkUnresolvedPlaceholders"]?.GetValue<bool>() ?? true;
        var scopeFunctions = args["coverageScopeFunctions"] is JsonArray scopeArr
            ? scopeArr.Select(n => n?.GetValue<string>()).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).ToList()
            : null;

        List<BatchTestCase> cases;
        if (args["cases"] is JsonNode casesNode)
        {
            cases = JsonSerializer.Deserialize<List<BatchTestCase>>(casesNode.ToJsonString(), PrettyJson) ?? [];
        }
        else if (autoGenerate)
        {
            var functions = args["functions"] is JsonArray fnArr
                ? fnArr.Select(n => n?.GetValue<string>()).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).ToList()
                : null;
            cases = new ConditionStackVectorGenerator()
                .Generate(gameDir, new VectorGenOptions(functions))
                .Vectors
                .ToList();
        }
        else
        {
            throw new ArgumentException("Missing required argument: cases (or set autoGenerate: true)");
        }

        using var session = new HeadlessRuntimeSession();
        session.Initialize(gameDir);
        var report = session.RunBatch(new BatchRunRequest(
            Cases: cases,
            MaxLineWidthChars: maxLineWidthChars,
            MaxLineWidthPx: maxLineWidthPx,
            CheckUnresolvedPlaceholders: checkPlaceholders,
            CoverageScopeFunctions: scopeFunctions));

        return new { ok = report.FailedCases == 0, report };
    }

    private static string MakeError(JsonNode? id, int code, string message) =>
        JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id,
            error = new { code, message }
        }, CompactJson);

    private static object[] GetToolDefinitions() =>
    [
        new
        {
            name = "eratrans_init",
            description = "Analyze an ERA game's ERB/CSV files via Emuera.Core AST + call graph and initialize/refresh the deduplicated SQLite localization database.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    gameDir = new { type = "string", description = "Path to the ERA game root directory (containing ERB/ and CSV/)." },
                    dbPath = new { type = "string", description = "Optional path to eratrans.db." }
                },
                required = new[] { "gameDir" }
            }
        },
        new
        {
            name = "eratrans_stats",
            description = "Get translation progress statistics broken down by L0-L3 tier and stage.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    dbPath = new { type = "string", description = "Optional path to eratrans.db." }
                }
            }
        },
        new
        {
            name = "eratrans_next",
            description = "Fetch the next pending translation chunk for a tier with folded branch_path context and CSV semantics.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    dbPath = new { type = "string", description = "Optional path to eratrans.db." },
                    tier = new { type = "string", description = "TranslationTier (L1_CoreSkeleton, L2_ReachableGameplay, L3_BulkContentAndKojo)." },
                    maxChars = new { type = "integer", description = "Maximum Japanese characters per chunk (default 6000)." },
                    maxEntries = new { type = "integer", description = "Maximum unique entries per chunk (default 80)." },
                    csvOnly = new { type = "boolean", description = "Optional filter: true for CSV glossary entries only, false for ERB script entries only, omit for both." }
                }
            }
        },
        new
        {
            name = "eratrans_commit",
            description = "Commit translated [{hash, translation}] items into SQLite with strict placeholder validation and automatic global propagation.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    dbPath = new { type = "string", description = "Optional path to eratrans.db." },
                    strict = new { type = "boolean", description = "Validate placeholder signatures (%...%, {...}, \\@...@\\) before accepting (default true)." },
                    items = new
                    {
                        type = "array",
                        items = new
                        {
                            type = "object",
                            properties = new
                            {
                                hash = new { type = "string" },
                                translation = new { type = "string" }
                            },
                            required = new[] { "hash", "translation" }
                        }
                    }
                },
                required = new[] { "items" }
            }
        },
        new
        {
            name = "eratrans_next_ir",
            description = "Fetch the next pending translation chunk in token-saving Pruned-IR format (short IDs S001/S002, branch diff, inline [CONCAT_GROUP], mini-glossary) along with IdMap.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    dbPath = new { type = "string", description = "Optional path to eratrans.db." },
                    tier = new { type = "string", description = "TranslationTier (L1_CoreSkeleton, L2_ReachableGameplay, L3_BulkContentAndKojo)." },
                    maxChars = new { type = "integer", description = "Maximum Japanese characters per chunk (default 3500)." },
                    maxEntries = new { type = "integer", description = "Maximum unique entries per chunk (default 80)." }
                }
            }
        },
        new
        {
            name = "eratrans_commit_ir",
            description = "Commit Pruned-IR translations ({S001: \"...\"}) using the IdMap returned by eratrans_next_ir, running Emuera Linter (placeholders, \\@...\\@ balance, HTML_PRINT attributes) before SQLite strict commit.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    dbPath = new { type = "string", description = "Optional path to eratrans.db." },
                    translations = new { type = "object", description = "JSON object (or JSON string) mapping short IDs like S001 to translated strings." },
                    idMap = new { type = "object", description = "IdMap object (or JSON string) returned by eratrans_next_ir." },
                    allowPartial = new { type = "boolean", description = "Optional. Skip missing ID errors for partial commits (already-translated IDs are always skipped automatically)." }
                },
                required = new[] { "translations", "idMap" }
            }
        },
        new
        {
            name = "eratrans_export",
            description = "Export translated entries from SQLite to a non-destructive runtime overlay.json pack.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    dbPath = new { type = "string", description = "Optional path to eratrans.db." },
                    outPath = new { type = "string", description = "Output path for overlay.json." }
                }
            }
        },
        new
        {
            name = "eratrans_apply",
            description = "Compatibility mode: non-destructively copy gameDir to outDir, write translated ERB/GameBase entries back, preserve CSV identifiers, and inject _ERATRANS_TR_NAME display wrapper.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    gameDir = new { type = "string", description = "Source ERA game directory (never modified)." },
                    outDir = new { type = "string", description = "Target output directory for the patched game copy." },
                    dbPath = new { type = "string", description = "Optional path to eratrans.db." },
                    preserveCsvIdentifiers = new { type = "boolean", description = "Preserve CSV identifier tables (default true)." },
                    injectDisplayNames = new { type = "boolean", description = "Inject _ERATRANS_TR_NAME display wrapper (default true)." },
                    verify = new { type = "boolean", description = "Run headless EmueraVerifier after apply (default false)." }
                },
                required = new[] { "gameDir", "outDir" }
            }
        },
        new
        {
            name = "eratrans_verify",
            description = "Run headless EmueraAnalyzer verification on a game directory (optionally comparing against baselineDir).",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    gameDir = new { type = "string", description = "Game directory to verify." },
                    baselineDir = new { type = "string", description = "Optional original game directory for baseline diff." }
                },
                required = new[] { "gameDir" }
            }
        },
        new
        {
            name = "eratrans_lint",
            description = "Run static format integrity (unclosed %, {, \\@, raw newlines) and command-aware East Asian display width lint (PRINTC overflow) on translated entries.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    dbPath = new { type = "string", description = "SQLite DB path." },
                    maxPrintCWidth = new { type = "integer", description = "Max static display width for fixed-column PRINTC commands (default 28)." },
                    limit = new { type = "integer", description = "Max issues returned (default 200)." }
                }
            }
        },
        new
        {
            name = "eratrans_glossary_list",
            description = "List extracted CSV & custom glossary terms from SQLite (optionally filtered by table or translated status).",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    dbPath = new { type = "string", description = "Optional path to eratrans.db." },
                    table = new { type = "string", description = "Optional CSV table filter (e.g. ABL, TALENT, CHARA)." },
                    onlyTranslated = new { type = "boolean", description = "Return only entries with non-empty translations." },
                    limit = new { type = "integer", description = "Maximum entries to return (default 200)." }
                }
            }
        },
        new
        {
            name = "eratrans_glossary_upsert",
            description = "Add or update glossary terminology entries [{table, original, translation, verified}] for consistent AI translation hints.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    dbPath = new { type = "string", description = "Optional path to eratrans.db." },
                    entries = new
                    {
                        type = "array",
                        items = new
                        {
                            type = "object",
                            properties = new
                            {
                                table = new { type = "string" },
                                original = new { type = "string" },
                                translation = new { type = "string" },
                                verified = new { type = "boolean" }
                            },
                            required = new[] { "table", "original", "translation" }
                        }
                    }
                },
                required = new[] { "entries" }
            }
        },
        new
        {
            name = "eratrans_gen_vectors",
            description = "Traverse Emuera AST with a condition_stack (inheriting outer IF/SELECTCASE conditions and negating prior siblings) to auto-generate BatchTestCase vectors.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    gameDir = new { type = "string", description = "Path to the ERA game root directory." },
                    functions = new { type = "array", items = new { type = "string" }, description = "Optional list of target @FUNC names to scan." },
                    maxVectorsPerFunction = new { type = "integer", description = "Maximum vectors generated per function (default 64)." },
                    includeBranchlessFunctions = new { type = "boolean", description = "Include a baseline vector for functions without IF/SELECTCASE branches (default true)." }
                },
                required = new[] { "gameDir" }
            }
        },
        new
        {
            name = "eratrans_run_batch",
            description = "Execute batch test cases in headless Emuera using snapshot/restore, variable overrides, forced_rand, runtime UI/placeholder assertions, and line coverage tracking.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    gameDir = new { type = "string", description = "Path to the ERA game root directory." },
                    cases = new
                    {
                        type = "array",
                        description = "Batch test cases [{caseId, funcName, varOverrides, forcedRand, inputs, useTitleFlow, autoEnsureCharacter}]. Optional if autoGenerate is true.",
                        items = new
                        {
                            type = "object",
                            properties = new
                            {
                                caseId = new { type = "string" },
                                funcName = new { type = "string" },
                                varOverrides = new { type = "object" },
                                forcedRand = new { type = "array", items = new { type = "integer" } },
                                inputs = new { type = "array", items = new { type = "string" } },
                                useTitleFlow = new { type = "boolean" },
                                autoEnsureCharacter = new { type = "boolean" }
                            },
                            required = new[] { "funcName" }
                        }
                    },
                    autoGenerate = new { type = "boolean", description = "If true and cases is omitted, auto-generate vectors via ConditionStackVectorGenerator." },
                    functions = new { type = "array", items = new { type = "string" }, description = "Optional target functions when autoGenerate is true." },
                    maxLineWidthChars = new { type = "integer", description = "Maximum display width in East Asian half-width chars before flagging UI_OVERFLOW (0 disables)." },
                    maxLineWidthPx = new { type = "integer", description = "Maximum display width in pixels before flagging UI_OVERFLOW_PX (0 disables)." },
                    checkUnresolvedPlaceholders = new { type = "boolean", description = "Flag unresolved %...% placeholders in runtime output (default true)." },
                    coverageScopeFunctions = new { type = "array", items = new { type = "string" }, description = "Optional list of function names to scope the coverage denominator." }
                },
                required = new[] { "gameDir" }
            }
        }
    ];

    private sealed class McpMethodNotFoundException(string message) : Exception(message);
}
