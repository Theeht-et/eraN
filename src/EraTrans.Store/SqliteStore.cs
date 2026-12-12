using System.Text.Encodings.Web;
using System.Text.Json;
using EraTrans.Core.Models;
using EraTrans.Core.Text;
using EraTrans.Core.Validation;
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

        using (var glosCmd = _conn.CreateCommand())
        {
            glosCmd.Transaction = tx;
            glosCmd.CommandText = """
                INSERT INTO glossary(table_name, original, translation, verified)
                VALUES ($tbl, $orig, '', 0)
                ON CONFLICT(table_name, original) DO NOTHING;
                """;
            var gTbl = glosCmd.Parameters.Add("$tbl", SqliteType.Text);
            var gOrig = glosCmd.Parameters.Add("$orig", SqliteType.Text);

            foreach (var item in bundle.Items)
            {
                if (item.Stage == TextStage.Ignored || item.CommandKind != "CSV" || string.IsNullOrWhiteSpace(item.CsvField))
                    continue;
                if (TryExtractGlossaryTable(item.CsvField, item.Original, out string tableName))
                {
                    gTbl.Value = tableName;
                    gOrig.Value = item.Original;
                    glosCmd.ExecuteNonQuery();
                }
            }
        }

        tx.Commit();
    }

    private static bool TryExtractGlossaryTable(string csvField, string original, out string tableName)
    {
        tableName = string.Empty;
        if (string.IsNullOrWhiteSpace(original) || original.Length > 24)
            return false;

        int colon = csvField.IndexOf(':');
        string prefix = (colon >= 0 ? csvField[..colon] : csvField).ToUpperInvariant();
        if (prefix == "GAMEBASE")
            return false;

        if (prefix == "CHARA")
        {
            if (!csvField.EndsWith(":NAME", StringComparison.OrdinalIgnoreCase) &&
                !csvField.EndsWith(":CALLNAME", StringComparison.OrdinalIgnoreCase))
                return false;
        }

        tableName = prefix;
        return true;
    }

    public AgentWorkChunk? GetNextWorkChunk(
        TranslationTier tier,
        int maxChars = 6000,
        int maxEntries = 80,
        bool? csvOnly = null,
        IReadOnlySet<string>? excludeHashes = null)
    {
        string csvFilter = csvOnly switch
        {
            true => "AND o.command_kind = 'CSV'",
            false => "AND o.command_kind != 'CSV'",
            null => ""
        };
        int fetchLimit = excludeHashes is { Count: > 0 }
            ? maxEntries + excludeHashes.Count
            : maxEntries;

        using var cmd = _conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT t.text_hash, t.original, o.rel_file, o.func_name, o.branch_path, o.csv_field, o.command_kind, o.block_label
            FROM texts t
            JOIN occurrences o ON o.text_hash = t.text_hash
            WHERE t.stage = 0 AND t.tier = $tier {csvFilter}
            GROUP BY t.text_hash
            ORDER BY o.rel_file, o.func_name, o.line_no
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$tier", (int)tier);
        cmd.Parameters.AddWithValue("$limit", fetchLimit);

        var items = new List<AgentWorkItem>();
        int totalChars = 0;
        string? firstFunc = null;
        string? firstFile = null;
        string? firstBlock = null;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            string hash = reader.GetString(0);
            if (excludeHashes is not null && excludeHashes.Contains(hash)) continue;

            string orig = reader.GetString(1);
            string relFile = reader.GetString(2);
            string funcName = reader.GetString(3);
            string commandKind = reader.GetString(6);

            if (items.Count >= maxEntries) break;
            if (items.Count > 0 && totalChars + orig.Length > maxChars) break;
            firstFunc ??= funcName;
            firstFile ??= relFile;
            firstBlock ??= reader.IsDBNull(7) ? null : reader.GetString(7);

            var branch = JsonSerializer.Deserialize<string[]>(reader.GetString(4)) ?? [];
            string? csvField = reader.IsDBNull(5) ? null : reader.GetString(5);

            items.Add(new AgentWorkItem(
                Hash: hash,
                Original: orig,
                BranchPath: branch,
                CsvField: csvField,
                CommandKind: commandKind,
                RelFile: relFile,
                FuncName: funcName
            ));
            totalChars += orig.Length;
        }

        if (items.Count == 0) return null;

        var hints = MatchGlossaryHints(items);

        return new AgentWorkChunk(
            ChunkId: $"{tier}_{Guid.NewGuid():N}"[..16],
            FuncName: firstFunc!,
            RelFile: firstFile!,
            Tier: tier,
            BlockLabel: firstBlock,
            EstimatedTokens: (int)(totalChars * 1.1),
            Items: items,
            GlossaryHints: hints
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
        checkCmd.CommandText = """
            SELECT t.original, t.placeholder_sig,
                   COALESCE((SELECT o.command_kind FROM occurrences o WHERE o.text_hash = t.text_hash LIMIT 1), '')
            FROM texts t
            WHERE t.text_hash = $h;
            """;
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

        using var syncGlosCmd = _conn.CreateCommand();
        syncGlosCmd.Transaction = tx;
        syncGlosCmd.CommandText = """
            UPDATE glossary
            SET translation = $tr
            WHERE original = (SELECT original FROM texts WHERE text_hash = $h)
              AND (translation = '' OR verified = 0);
            """;
        var sgTr = syncGlosCmd.Parameters.Add("$tr", SqliteType.Text);
        var sgH = syncGlosCmd.Parameters.Add("$h", SqliteType.Text);

        string now = DateTime.UtcNow.ToString("O");
        foreach (var item in commits)
        {
            pCheckH.Value = item.Hash;
            string? origText = null;
            string expectedSig = string.Empty;
            string cmdKind = string.Empty;
            using (var r = checkCmd.ExecuteReader())
            {
                if (r.Read())
                {
                    origText = r.GetString(0);
                    expectedSig = r.GetString(1);
                    cmdKind = r.GetString(2);
                }
            }
            if (origText is null)
            {
                rejections.Add(new CommitRejection(item.Hash, "text_hash not found"));
                continue;
            }

            if (strict)
            {
                bool checkFormPlaceholders = TranslationLinter.IsFormLikeCommand(cmdKind)
                    || cmdKind.Equals("PRINTBUTTON", StringComparison.OrdinalIgnoreCase)
                    || (EraFormParser.Parse(origText).HasDynamicSegments && origText.Contains("\\@", StringComparison.Ordinal));

                if (checkFormPlaceholders)
                {
                    string actualSig = EraTextUtils.ExtractPlaceholderSignature(item.Translation);
                    if (!string.Equals(expectedSig, actualSig, StringComparison.Ordinal))
                    {
                        rejections.Add(new CommitRejection(item.Hash, $"Placeholder mismatch: expected [{expectedSig}], got [{actualSig}]"));
                        continue;
                    }
                }

                var formatIssues = TranslationLinter.ValidateFormat(origText, item.Translation, cmdKind, item.Hash);
                var firstError = formatIssues.FirstOrDefault(i => i.Severity == LintSeverity.Error);
                if (firstError is not null)
                {
                    rejections.Add(new CommitRejection(item.Hash, $"{firstError.Code}: {firstError.Message}"));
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

            if (item.Stage >= TextStage.Translated && !string.IsNullOrWhiteSpace(item.Translation))
            {
                sgTr.Value = item.Translation;
                sgH.Value = item.Hash;
                syncGlosCmd.ExecuteNonQuery();
            }
        }

        tx.Commit();
        return new CommitReport(accepted, rejections.Count, propagated, rejections);
    }

    public HashSet<string> GetTranslatedHashes(IEnumerable<string> hashes)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        var distinct = hashes.Where(h => !string.IsNullOrWhiteSpace(h)).Distinct(StringComparer.Ordinal).ToList();
        if (distinct.Count == 0)
            return result;

        for (int i = 0; i < distinct.Count; i += 500)
        {
            var batch = distinct.Skip(i).Take(500).ToList();
            using var cmd = _conn.CreateCommand();
            var paramNames = new List<string>(batch.Count);
            for (int j = 0; j < batch.Count; j++)
            {
                string pName = $"@h{j}";
                paramNames.Add(pName);
                cmd.Parameters.AddWithValue(pName, batch[j]);
            }
            cmd.CommandText = $"SELECT text_hash FROM texts WHERE stage >= {(int)TextStage.Translated} AND text_hash IN ({string.Join(",", paramNames)});";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                result.Add(reader.GetString(0));
            }
        }

        return result;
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

    public int UpsertGlossaryEntries(IEnumerable<GlossaryEntry> entries)
    {
        int count = 0;
        using var tx = _conn.BeginTransaction();
        using var cmd = _conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO glossary(table_name, original, translation, verified)
            VALUES ($tbl, $orig, $tr, $ver)
            ON CONFLICT(table_name, original) DO UPDATE SET
                translation = excluded.translation,
                verified = MAX(glossary.verified, excluded.verified);
            """;
        var pTbl = cmd.Parameters.Add("$tbl", SqliteType.Text);
        var pOrig = cmd.Parameters.Add("$orig", SqliteType.Text);
        var pTr = cmd.Parameters.Add("$tr", SqliteType.Text);
        var pVer = cmd.Parameters.Add("$ver", SqliteType.Integer);

        foreach (var e in entries)
        {
            if (string.IsNullOrWhiteSpace(e.Table) || string.IsNullOrWhiteSpace(e.Original))
                continue;
            pTbl.Value = e.Table.Trim().ToUpperInvariant();
            pOrig.Value = e.Original.Trim();
            pTr.Value = e.Translation.Trim();
            pVer.Value = e.Verified ? 1 : 0;
            cmd.ExecuteNonQuery();
            count++;
        }

        tx.Commit();
        return count;
    }

    public IReadOnlyList<GlossaryEntry> GetGlossaryEntries(string? tableFilter = null, bool onlyTranslated = false, int limit = 200)
    {
        using var cmd = _conn.CreateCommand();
        var conditions = new List<string>();
        if (!string.IsNullOrWhiteSpace(tableFilter))
        {
            conditions.Add("table_name = $tbl");
            cmd.Parameters.AddWithValue("$tbl", tableFilter.Trim().ToUpperInvariant());
        }
        if (onlyTranslated)
        {
            conditions.Add("translation != ''");
        }

        string where = conditions.Count > 0 ? "WHERE " + string.Join(" AND ", conditions) : "";
        cmd.CommandText = $"""
            SELECT table_name, original, translation, verified
            FROM glossary
            {where}
            ORDER BY verified DESC, table_name, LENGTH(original) DESC, original
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 2000));

        var list = new List<GlossaryEntry>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new GlossaryEntry(
                Table: reader.GetString(0),
                Original: reader.GetString(1),
                Translation: reader.GetString(2),
                Verified: reader.GetInt32(3) != 0
            ));
        }
        return list;
    }

    private IReadOnlyList<GlossaryHint> MatchGlossaryHints(IReadOnlyList<AgentWorkItem> items, int maxHints = 40)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = """
            SELECT table_name, original, translation
            FROM glossary
            WHERE translation != ''
            ORDER BY verified DESC, LENGTH(original) DESC, table_name;
            """;

        var corpus = new List<string>(items.Count * 2);
        foreach (var item in items)
        {
            corpus.Add(item.Original);
            if (item.BranchPath.Count > 0)
                corpus.Add(string.Join(" ", item.BranchPath));
        }

        var hints = new List<GlossaryHint>();
        var seen = new HashSet<(string, string)>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read() && hints.Count < maxHints)
        {
            string tbl = reader.GetString(0);
            string orig = reader.GetString(1);
            string tr = reader.GetString(2);

            if (!seen.Add((tbl, orig)))
                continue;

            bool matched = false;
            for (int i = 0; i < corpus.Count; i++)
            {
                if (corpus[i].Contains(orig, StringComparison.Ordinal))
                {
                    matched = true;
                    break;
                }
            }

            if (matched)
                hints.Add(new GlossaryHint(tbl, orig, tr));
        }

        return hints;
    }


    public LintReport LintTranslations(
        int maxPrintCWidth = TranslationLinter.DefaultMaxPrintCWidth,
        int maxIssues = 200)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = """
            SELECT t.text_hash, t.original, t.translation,
                   o.rel_file, o.func_name, o.line_no, o.command_kind
            FROM occurrences o
            JOIN texts t ON t.text_hash = o.text_hash
            WHERE t.stage >= 1 AND t.translation != ''
            ORDER BY t.tier, o.rel_file, o.line_no, o.span_start;
            """;

        int checkedCount = 0;
        int errorCount = 0;
        int warningCount = 0;
        var issues = new List<LintIssue>();

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            checkedCount++;
            string hash = reader.GetString(0);
            string orig = reader.GetString(1);
            string trans = reader.GetString(2);
            string relFile = reader.GetString(3);
            string funcName = reader.GetString(4);
            int lineNo = reader.GetInt32(5);
            string cmdKind = reader.GetString(6);

            var found = TranslationLinter.LintOccurrence(
                orig, trans, cmdKind, maxPrintCWidth, hash, relFile, funcName, lineNo);

            foreach (var issue in found)
            {
                if (issue.Severity == LintSeverity.Error) errorCount++;
                else warningCount++;

                if (issues.Count < maxIssues)
                    issues.Add(issue);
            }
        }

        return new LintReport(checkedCount, errorCount, warningCount, issues);
    }

    public void Dispose() => _conn.Dispose();
}
