# AGENTS.md — EraTrans v2 Localization Workflow

This repository provides **EraTrans v2** (`eratrans`), an AI-Agent-native localization engine for ERA (Emuera) games built on `.NET 10 + SQLite + Emuera.Core AST`.

When acting as a localization agent via the `eratrans` MCP server (configured in `.mcp.json`) or CLI, follow the workflow below.

---

## 1. Setup & Initialization

1. Build or verify the project once if needed:
   ```bash
   dotnet test EraTrans.v2.sln --configuration Release
   ```
2. Initialize (or refresh) the SQLite localization database from the target game directory:
   - MCP: `eratrans_init` with `{"gameDir": "<path-to-game>", "dbPath": "eratrans.db"}`
   - CLI: `dotnet run --project src/EraTrans.Host -- init --game "<path-to-game>" --db eratrans.db`
3. Inspect progress and existing glossary terms:
   - `eratrans_stats` (`dbPath`)
   - `eratrans_glossary_list` (`dbPath`, `onlyTranslated: true`)

---

## 2. Standard 3-Phase Translation Protocol

### Phase 1: Translate CSV Glossary Terms First
CSV tables (`Abl.csv`, `Talent.csv`, `Train.csv`, `Item.csv`, `Flag.csv`, `Chara*.csv`, etc.) define core game terminology. Translating them first locks terminology before ERB dialogue/UI translation begins.

1. Fetch CSV-only chunks:
   - Call `eratrans_next` with `{"tier": "L1_CoreSkeleton", "csvOnly": true, "maxEntries": 80}` (repeat for `L2_ReachableGameplay` if any CSV items remain there).
2. Translate concisely and consistently (keep UI/stat labels short and natural).
3. Commit with `eratrans_commit` (`strict: true`). Committed CSV terms automatically sync into the `glossary` table and are injected as `glossaryHints` in subsequent ERB chunks.
4. Optionally pin or adjust critical terms via `eratrans_glossary_upsert`.

### Phase 2: Translate ERB Scripts by Tier (`L1` -> `L2` -> `L3`)
Work through tiers in priority order:
1. `L1_CoreSkeleton` — Titles, main menus, system UI, core gameplay loops.
2. `L2_ReachableGameplay` — Reachable commands, shops, training, events.
3. `L3_BulkContentAndKojo` — Character dialogue (`KOJO`) and bulk flavor text.

For each chunk:
1. Call `eratrans_next` with `{"tier": "<Tier>", "csvOnly": false, "maxChars": 6000, "maxEntries": 80}`.
2. Translate every `original` string into natural target-language prose while honoring `glossaryHints` and `branchPath` / `funcName` context.
3. Commit via `eratrans_commit` with `items: [{"hash": "...", "translation": "..."}]` and `strict: true`.
4. If `eratrans_commit` rejects any item (`rejectedCount > 0`), fix the placeholder mismatch and re-commit only the rejected hashes before moving on.

### Strict Rules (Never Violate)
- **Preserve all placeholders verbatim**: `%...%` (e.g. `%CALLNAME:TARGET%`, `%TOSTR(LOCAL)%`), `{...}` (e.g. `{LOCAL}`, `{0}`), and `\@...\@` inline conditionals. Never translate variable names, alter delimiter counts, or invent new placeholders.
- **Keep formatting & escapes intact**: Preserve line structure, ERA escape sequences, and whitespace semantics expected by `Emuera.Core`.
- **Use `glossaryHints`**: Always match established CSV terminology for abilities, talents, items, and character names.

---

## 3. Phase 3: Export & Verification

1. **Compatible Standalone Export (Recommended)**:
   - MCP: `eratrans_apply` with `{"gameDir": "<source-game>", "outDir": "<output-dir>", "dbPath": "eratrans.db"}`
   - CLI: `dotnet run --project src/EraTrans.Host -- apply --game "<source-game>" --out "<output-dir>" --db eratrans.db`
   - Produces a complete playable copy of the game with translated ERB/CSV files written back (preserving original encodings including UTF-16 LE/BE and Shift-JIS/UTF-8).
2. **Overlay Pack Export (Optional)**:
   - MCP: `eratrans_export` (`outPath: "overlay.json"`).
3. **Re-parse Verification**:
   - Run `eratrans_init` against `<output-dir>` using a temporary DB (e.g. `/tmp/verify.db`) to confirm `Emuera.Core` parses the exported game cleanly without syntax regressions.

---

## 4. Unattended Batch Mode (Optional)

For large games (`L3_BulkContentAndKojo` with tens of thousands of lines), you can run the built-in concurrent batch translator against any OpenAI-compatible endpoint:

```bash
dotnet run --project src/EraTrans.Host --configuration Release -- translate \
  --db eratrans.db \
  --tier L1_CoreSkeleton \
  --api-base https://api.openai.com/v1 \
  --api-key "$OPENAI_API_KEY" \
  --model gpt-4o-mini \
  --concurrency 4
```

Useful flags: `--dry-run`, `--no-csv-first`, `--max-chunks <N>`, `--max-chars <N>`, `--max-entries <N>`.
