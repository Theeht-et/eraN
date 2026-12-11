# eraN (EraTrans v2 — AI-Agent Native ERA Localization)

专为 AI Agent 设计的全新一代 ERA (Emuera) 游戏汉化框架，基于 .NET 10 + SQLite + `Emuera.Core` AST 架构：

- **`EraTrans.Core`**：Agent 原生数据模型（`TextHash` 内容指纹、`TranslationTier (L0–L3)`、`BranchPath` 折叠条件栈、`CsvField` 语义）。
- **`EraTrans.Emuera`**：基于 `Emuera.Core` AST 与调用图的可达性分层提取器及写回器（原生支持 UTF-8 / Shift-JIS / UTF-16 LE & BE）。
- **`EraTrans.Store`**：单一 SQLite WAL 存储引擎（入库自动去重、写回自动传播、CSV 术语表自动同步与注入、占位符签名强校验）。
- **`EraTrans.Host`**：CLI + Stdio MCP Server（`init` / `stats` / `next` / `commit` / `translate` / `export` / `apply` / `glossary-list` / `glossary-set` / `mcp`），支持 CSV 先行锁定术语、并发批量机翻与实时进度输出。
- **`EraTrans.v2.Tests`**：核心哈希、AA 噪点过滤、占位符校验、UTF-16 解码写回、CSV 先行与并发调度单元测试。

## 快速开始

- **外部 AI Agent（Cursor / Claude Code / Codex / Gemini CLI）**：仓库根目录已内置 `.mcp.json` 与 `AGENTS.md`，打开仓库即可通过 `eratrans` MCP 服务按“CSV 术语先行 → L1/L2/L3 分层翻译 → `apply` 导出校验”流程开箱即用。
- **无人值守批量翻译**：使用 `eratrans translate --db eratrans.db --tier L1_CoreSkeleton --api-base ... --api-key ... --model ... --concurrency 4`（支持 `--dry-run` 与 `--no-csv-first`）。
