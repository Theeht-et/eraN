using System.Text.Encodings.Web;
using System.Text.Json;
using EraTrans.Core.Models;
using EraTrans.Emuera;
using Microsoft.Data.Sqlite;

namespace EraTrans.Store;

public sealed class SqliteStore : IDisposable
{
    private readonly SqliteConnection _conn;

    public SqliteStore(string dbPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(dbPath))!);
        _conn = new SqliteConnection($"Data Source={dbPath}");
        _conn.Open();
        InitializeSchema();
    }

    private void InitializeSchema()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=NORMAL;

            CREATE TABLE IF NOT EXISTS functions (
                func_name   TEXT PRIMARY KEY,
                rel_file    TEXT NOT NULL,
                reachable   INTEGER NOT NULL,
                tier        INTEGER NOT NULL,
                line_count  INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS texts (
                text_hash       TEXT PRIMARY KEY,
                original        TEXT NOT NULL,
                translation     TEXT NOT NULL DEFAULT '',
                tier            INTEGER NOT NULL,
                stage           INTEGER NOT NULL DEFAULT 0,
                char_len        INTEGER NOT NULL,
                placeholder_sig TEXT NOT NULL DEFAULT '',
                updated_utc     TEXT NOT NULL DEFAULT ''
            );

            CREATE TABLE IF NOT EXISTS occurrences (
                id           INTEGER PRIMARY KEY AUTOINCREMENT,
                text_hash    TEXT NOT NULL,
                rel_file     TEXT NOT NULL,
                func_name    TEXT NOT NULL,
                line_no      INTEGER NOT NULL,
                span_start   INTEGER NOT NULL,
                span_end     INTEGER NOT NULL,
                command_kind TEXT NOT NULL,
                branch_path  TEXT NOT NULL DEFAULT '[]',
                csv_field    TEXT,
                block_label  TEXT,
                FOREIGN KEY(text_hash) REFERENCES texts(text_hash)
            );

            CREATE TABLE IF NOT EXISTS glossary (
                table_name  TEXT NOT NULL,
                original    TEXT NOT NULL,
                translation TEXT NOT NULL,
                verified    INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY(table_name, original)
            );

            CREATE INDEX IF NOT EXISTS idx_occ_func ON occurrences(func_name);
            CREATE INDEX IF NOT EXISTS idx_occ_file ON occurrences(rel_file);
            CREATE INDEX IF NOT EXISTS idx_texts_tier_stage ON texts(tier, stage);
            """;
        cmd.ExecuteNonQuery();
    }

    public void SaveExtraction(ExtractionBundle bundle)
    {
        using var tx = _conn.BeginTransaction();

        using (var delOcc = _conn.CreateCommand())
        {
            delOcc.Transaction = tx;
            delOcc.CommandText = "DELETE FROM occurrences; DELETE FROM functions;";
            delOcc.ExecuteNonQuery();
        }

        using (var fnCmd = _conn.CreateCommand())
        {
            fnCmd.Transaction = tx;
            fnCmd.CommandText = """
                INSERT INTO functions(func_name, rel_file, reachable, tier, line_count)
                VALUES ($fn, $file, $reach, $tier, $lines)
                ON CONFLICT(func_name) DO UPDATE SET
                    rel_file=excluded.rel_file, reachable=excluded.reachable,
                    tier=excluded.tier, line_count=excluded.line_count;
                """;
            var pFn = fnCmd.Parameters.Add("$fn", SqliteType.Text);
            var pFile = fnCmd.Parameters.Add("$file", SqliteType.Text);
            var pReach = fnCmd.Parameters.Add("$reach", SqliteType.Integer);
            var pTier = fnCmd.Parameters.Add("$tier", SqliteType.Integer);
            var pLines = fnCmd.Parameters.Add("$lines", SqliteType.Integer);

            foreach (var f in bundle.Functions)
            {
                pFn.Value = f.FuncName;
                pFile.Value = f.RelFile;
                pReach.Value = f.IsReachable ? 1 : 0;
                pTier.Value = (int)f.Tier;
                pLines.Value = f.LineCount;
                fnCmd.ExecuteNonQuery();
            }
        }

        using (var txtCmd = _conn.CreateCommand())
        using (var occCmd = _conn.CreateCommand())
        {
            txtCmd.Transaction = tx;
            txtCmd.CommandText = """
                INSERT INTO texts(text_hash, original, tier, stage, char_len, placeholder_sig)
                VALUES ($h, $o, $t, $s, $len, $ps)
                ON CONFLICT(text_hash) DO UPDATE SET
                    tier = MIN(texts.tier, excluded.tier);
                """;
            var pH = txtCmd.Parameters.Add("$h", SqliteType.Text);
            var pO = txtCmd.Parameters.Add("$o", SqliteType.Text);
            var pT = txtCmd.Parameters.Add("$t", SqliteType.Integer);
            var pS = txtCmd.Parameters.Add("$s", SqliteType.Integer);
            var pL = txtCmd.Parameters.Add("$len", SqliteType.Integer);
            var pPs = txtCmd.Parameters.Add("$ps", SqliteType.Text);

            occCmd.Transaction = tx;
            occCmd.CommandText = """
                INSERT INTO occurrences(text_hash, rel_file, func_name, line_no, span_start, span_end, command_kind, branch_path, csv_field, block_label)
                VALUES ($h, $rf, $fn, $ln, $ss, $se, $ck, $bp, $cf, $bl);
                """;
            var oH = occCmd.Parameters.Add("$h", SqliteType.Text);
            var oRf = occCmd.Parameters.Add("$rf", SqliteType.Text);
            var oFn = occCmd.Parameters.Add("$fn", SqliteType.Text);
            var oLn = occCmd.Parameters.Add("$ln", SqliteType.Integer);
            var oSs = occCmd.Parameters.Add("$ss", SqliteType.Integer);
            var oSe = occCmd.Parameters.Add("$se", SqliteType.Integer);
            var oCk = occCmd.Parameters.Add("$ck", SqliteType.Text);
            var oBp = occCmd.Parameters.Add("$bp", SqliteType.Text);
            var oCf = occCmd.Parameters.Add("$cf", SqliteType.Text);
            var oBl = occCmd.Parameters.Add("$bl", SqliteType.Text);

            foreach (var item in bundle.Items)
            {
                pH.Value = item.TextHash;
                pO.Value = item.Original;
                pT.Value = (int)item.Tier;
                pS.Value = (int)item.Stage;
                pL.Value = item.Original.Length;
                pPs.Value = item.PlaceholderSig;
                txtCmd.ExecuteNonQuery();

                oH.Value = item.TextHash;
                oRf.Value = item.RelFile;
                oFn.Value = item.FuncName;
                oLn.Value = item.LineNo;
                oSs.Value = item.SpanStart;
                oSe.Value = item.SpanEnd;
                oCk.Value = item.CommandKind;
                oBp.Value = JsonSerializer.Serialize(item.BranchPath);
                oCf.Value = (object?)item.CsvField ?? DBNull.Value;
                oBl.Value = (object?)item.BlockLabel ?? DBNull.Value;
                occCmd.ExecuteNonQuery();
            }
        }

        tx.Commit();
    }

    public AgentWorkChunk? GetNextWorkChunk(TranslationTier tier, int maxChars = 6000, int maxEntries = 80)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = """
            SELECT t.text_hash, t.original, o.rel_file, o.func_name, o.branch_path, o.csv_field, o.command_kind, o.block_label
            FROM texts t
            JOIN occurrences o ON o.text_hash = t.text_hash
            WHERE t.stage = 0 AND t.tier = $tier
            GROUP BY t.text_hash
            ORDER BY o.rel_file, o.func_name, o.line_no
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$tier", (int)tier);
        cmd.Parameters.AddWithValue("$limit", maxEntries);

        var items = new List<AgentWorkItem>();
        int totalChars = 0;
        string? firstFunc = null;
        string? firstFile = null;
        string? firstBlock = null;

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            string orig = reader.GetString(1);
            if (items.Count > 0 && totalChars + orig.Length > maxChars) break;

            firstFunc ??= reader.GetString(3);
            firstFile ??= reader.GetString(2);
            firstBlock ??= reader.IsDBNull(7) ? null : reader.GetString(7);

            var branch = JsonSerializer.Deserialize<string[]>(reader.GetString(4)) ?? [];
            string? csvField = reader.IsDBNull(5) ? null : reader.GetString(5);

            items.Add(new AgentWorkItem(
                Hash: reader.GetString(0),
                Original: orig,
                BranchPath: branch,
                CsvField: csvField,
                CommandKind: reader.GetString(6)
            ));
            totalChars += orig.Length;
        }

        if (items.Count == 0) return null;

        return new AgentWorkChunk(
            ChunkId: $"{tier}_{Guid.NewGuid():N}"[..16],
            FuncName: firstFunc!,
            RelFile: firstFile!,
            Tier: tier,
            BlockLabel: firstBlock,
            EstimatedTokens: (int)(totalChars * 1.1),
            Items: items,
            GlossaryHints: Array.Empty<GlossaryHint>()
        );
    }

    public CommitReport CommitTranslations(IEnumerable<AgentCommitItem> commits, bool strict = true)
    {
        int accepted = 0;
        int propagated = 0;
        var rejections = new List<CommitRejection>();

        using var tx = _conn.BeginTransaction();
        using var checkCmd = _conn.CreateCommand();
        checkCmd.Transaction = tx;
        checkCmd.CommandText = "SELECT placeholder_sig FROM texts WHERE text_hash = $h;";
        var pCheckH = checkCmd.Parameters.Add("$h", SqliteType.Text);

        using var updCmd = _conn.CreateCommand();
        updCmd.Transaction = tx;
        updCmd.CommandText = """
            UPDATE texts SET translation = $tr, stage = $st, updated_utc = $utc
            WHERE text_hash = $h;
            """;
        var pTr = updCmd.Parameters.Add("$tr", SqliteType.Text);
        var pSt = updCmd.Parameters.Add("$st", SqliteType.Integer);
        var pUtc = updCmd.Parameters.Add("$utc", SqliteType.Text);
        var pH = updCmd.Parameters.Add("$h", SqliteType.Text);

        using var cntCmd = _conn.CreateCommand();
        cntCmd.Transaction = tx;
        cntCmd.CommandText = "SELECT COUNT(*) FROM occurrences WHERE text_hash = $h;";
        var pCntH = cntCmd.Parameters.Add("$h", SqliteType.Text);

        string now = DateTime.UtcNow.ToString("O");
        foreach (var item in commits)
        {
            pCheckH.Value = item.Hash;
            object? sigObj = checkCmd.ExecuteScalar();
            if (sigObj is null)
            {
                rejections.Add(new CommitRejection(item.Hash, "text_hash not found"));
                continue;
            }

            if (strict)
            {
                string expectedSig = (string)sigObj;
                string actualSig = AstExtractor.ExtractPlaceholderSignature(item.Translation);
                if (!string.Equals(expectedSig, actualSig, StringComparison.Ordinal))
                {
                    rejections.Add(new CommitRejection(item.Hash, $"Placeholder mismatch: expected [{expectedSig}], got [{actualSig}]"));
                    continue;
                }
            }

            pTr.Value = item.Translation;
            pSt.Value = (int)item.Stage;
            pUtc.Value = now;
            pH.Value = item.Hash;
            updCmd.ExecuteNonQuery();
            accepted++;

            pCntH.Value = item.Hash;
            propagated += Convert.ToInt32(cntCmd.ExecuteScalar());
        }

        tx.Commit();
        return new CommitReport(accepted, rejections.Count, propagated, rejections);
    }

    public int ExportOverlayPack(string outPath)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = """
            SELECT text_hash, original, translation
            FROM texts
            WHERE stage >= 1 AND translation != ''
            ORDER BY tier, text_hash;
            """;

        var globalStrings = new Dictionary<string, object>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            globalStrings[reader.GetString(0)] = new
            {
                o = reader.GetString(1),
                t = reader.GetString(2)
            };
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        var payload = new
        {
            schemaVersion = 2,
            format = "eratrans-runtime-overlay",
            entryCount = globalStrings.Count,
            globalStrings
        };
        string json = JsonSerializer.Serialize(payload, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
        File.WriteAllText(outPath, json);
        return globalStrings.Count;
    }

    public ProjectStatsReport GetStats()
    {
        int totalFuncs = 0;
        int reachFuncs = 0;
        using (var fcmd = _conn.CreateCommand())
        {
            fcmd.CommandText = "SELECT COUNT(*), COALESCE(SUM(CASE WHEN reachable = 1 THEN 1 ELSE 0 END), 0) FROM functions;";
            using var fr = fcmd.ExecuteReader();
            if (fr.Read())
            {
                totalFuncs = fr.GetInt32(0);
                reachFuncs = fr.GetInt32(1);
            }
        }

        int totalOccurrences = 0;
        using (var ocmd = _conn.CreateCommand())
        {
            ocmd.CommandText = "SELECT COUNT(*) FROM occurrences;";
            totalOccurrences = Convert.ToInt32(ocmd.ExecuteScalar());
        }

        var tierMap = new Dictionary<TranslationTier, (int total, int pending, int translated, int verified, int ignored, int pChars, int dChars)>();
        foreach (TranslationTier t in Enum.GetValues<TranslationTier>())
            tierMap[t] = (0, 0, 0, 0, 0, 0, 0);

        using (var tcmd = _conn.CreateCommand())
        {
            tcmd.CommandText = """
                SELECT tier,
                       COUNT(*),
                       COALESCE(SUM(CASE WHEN stage = 0 THEN 1 ELSE 0 END), 0),
                       COALESCE(SUM(CASE WHEN stage = 1 THEN 1 ELSE 0 END), 0),
                       COALESCE(SUM(CASE WHEN stage = 2 THEN 1 ELSE 0 END), 0),
                       COALESCE(SUM(CASE WHEN stage = -1 THEN 1 ELSE 0 END), 0),
                       COALESCE(SUM(CASE WHEN stage = 0 THEN char_len ELSE 0 END), 0),
                       COALESCE(SUM(CASE WHEN stage >= 1 THEN char_len ELSE 0 END), 0)
                FROM texts
                GROUP BY tier;
                """;
            using var tr = tcmd.ExecuteReader();
            while (tr.Read())
            {
                var tier = (TranslationTier)tr.GetInt32(0);
                tierMap[tier] = (
                    tr.GetInt32(1),
                    tr.GetInt32(2),
                    tr.GetInt32(3),
                    tr.GetInt32(4),
                    tr.GetInt32(5),
                    tr.GetInt32(6),
                    tr.GetInt32(7));
            }
        }

        var tiers = Enum.GetValues<TranslationTier>()
            .OrderBy(t => (int)t)
            .Select(t =>
            {
                var v = tierMap[t];
                return new TierStats(t, v.total, v.pending, v.translated, v.verified, v.ignored, v.pChars, v.dChars);
            })
            .ToArray();

        int totalUnique = tiers.Sum(t => t.TotalUnique);
        int pendingUnique = tiers.Sum(t => t.Pending);
        int doneUnique = tiers.Sum(t => t.Translated + t.Verified);
        int ignoredUnique = tiers.Sum(t => t.Ignored);
        int translatable = pendingUnique + doneUnique;
        double pct = translatable > 0 ? Math.Round(doneUnique * 100.0 / translatable, 2) : 100.0;

        return new ProjectStatsReport(
            TotalFunctions: totalFuncs,
            ReachableFunctions: reachFuncs,
            TotalOccurrences: totalOccurrences,
            TotalUniqueTexts: totalUnique,
            PendingUnique: pendingUnique,
            DoneUnique: doneUnique,
            IgnoredUnique: ignoredUnique,
            CompletionPercent: pct,
            Tiers: tiers
        );
    }

    public IReadOnlyList<WriteBackOccurrence> GetWriteBackOccurrences()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = """
            SELECT o.rel_file, o.line_no, o.span_start, o.span_end, t.original, t.translation
            FROM occurrences o
            JOIN texts t ON t.text_hash = o.text_hash
            WHERE t.stage >= 1 AND t.translation != ''
            ORDER BY o.rel_file, o.line_no, o.span_start DESC;
            """;

        var list = new List<WriteBackOccurrence>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new WriteBackOccurrence(
                RelFile: reader.GetString(0),
                LineNo: reader.GetInt32(1),
                SpanStart: reader.GetInt32(2),
                SpanEnd: reader.GetInt32(3),
                Original: reader.GetString(4),
                Translation: reader.GetString(5)
            ));
        }
        return list;
    }

    public void Dispose() => _conn.Dispose();
}
