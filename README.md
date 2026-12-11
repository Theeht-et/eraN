# eraN (EraTrans v2 — AI-Agent Native ERA Localization)

专为 AI Agent 设计的全新一代 ERA (Emuera) 游戏汉化框架，基于 .NET 10 + SQLite + `Emuera.Core` AST 架构：

- **`EraTrans.Core`**：Agent 原生数据模型（`TextHash` 内容指纹、`TranslationTier (L0–L3)`、`BranchPath` 折叠条件栈、`CsvField` 语义）。
- **`EraTrans.Emuera`**：基于 `Emuera.Core` AST 与调用图的可达性分层提取器骨架。
- **`EraTrans.Store`**：单一 SQLite WAL 存储引擎（入库自动去重、写回自动传播、占位符签名强校验）。
- **`EraTrans.Host`**：极简 4 命令 CLI（`init` / `next` / `commit` / `export`），可直接扩展为 MCP Server。
- **`EraTrans.v2.Tests`**：核心哈希、AA 噪点过滤、占位符校验与 SQLite 去重传播单元测试。
