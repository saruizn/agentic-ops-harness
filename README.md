<div align="center">

# Agentic Ops Harness

**A repo-agnostic .NET 10 control plane for safe autonomous engineering — combining OTLP incident triage, synthetic MCP usage evaluation, a human-in-the-loop Control Center, and a TDD-enforced Implementer.**

[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4?style=flat-square&logo=dotnet)](https://dotnet.microsoft.com/)
[![CI](https://github.com/saruizn/agentic-ops-harness/actions/workflows/ci.yml/badge.svg)](https://github.com/saruizn/agentic-ops-harness/actions/workflows/ci.yml)
[![Repo-Agnostic](https://img.shields.io/badge/Architecture-100%25_Repo--Agnostic-0EA5E9?style=flat-square)](#architecture)
[![Persistence](https://img.shields.io/badge/Storage-SQLite_WAL_(%3C150MB_RAM)-22C55E?style=flat-square)](#quick-start)
[![Target Showcase](https://img.shields.io/badge/Live_Target-agentic--household--mcp-18181B?style=flat-square&logo=github)](https://github.com/saruizn/agentic-household-mcp)

</div>

<p align="center">
  <img src="docs/images/control-center.png" alt="Agentic Ops Control Center — Multi-project switcher, open incident inbox, human triage decision panel, pause switch, and live MCP Tool Interaction Quality metrics" width="100%" />
</p>

---

## Why This Project Exists

Connecting an autonomous coding agent directly to GitHub without observability, cost ceilings, or hard policy gates breaks fast in production. **Agentic Ops Harness** provides the missing operational layer in a lightweight, **€0-infrastructure `.NET 10`** stack that works with **any repository**:

- **100% Repo-Agnostic (enforced by `NetArchTest`):** Zero references to any target application domain. Connect one or many repositories via configuration (`Policy:AllowedRepositories`), webhooks, and per-repo `AGENTS.md`.
- **Synthetic MCP Usage Simulator (`Simulator.Cli`):** Evaluates live `/mcp` servers from the outside using YAML user scenarios and **deterministic Resource JSON oracles** (no subjective LLM-as-a-judge) to catch *Agent-First UX* regressions before real users hit them.
- **Hard Production Guardrails:** HMAC-SHA256 webhook verification, incident deduplication + cooldown, explicit human approval (`ai-ready` / `ai-fix` or Control Center click), instant Pause / Kill Switch, strict token budgets (`BudgetedChatClient`), mandatory regression tests (`BUG_TDD`), protected-path diff blocking, and **zero auto-merge**.

---

## Architecture

```mermaid
flowchart LR
    Sim["Simulator.Cli<br/>(YAML Synthetic Users → /mcp)"] -->|"Live MCP traffic + OTel"| Target["Any Target Environment<br/>(Staging / PR Preview)"]
    Target -->|"OTLP Traces & Logs"| CP["ControlPlane.Host (SQLite WAL)<br/>Sentinel · Policy Gate · Control Center"]
    Sim -->|"Agent-First UX Metrics"| CP
    GH["GitHub Webhooks<br/>(CI Failures · ai-ready / ai-fix)"] -->|"HMAC-SHA256"| CP
    CP -->|"workflow_dispatch (human-approved)"| Impl["Implementer.Cli<br/>(Ephemeral GitHub Actions Runner)"]
    Impl -->|"TDD PR + Policy Diff Gate"| Target
```

---

## Four Core Pillars

| Pillar | Component | What It Does |
|---|---|---|
| **1. Sentinel** | `ControlPlane.Host` | Ingests OTLP (`/otlp/v1/traces`, `/otlp/v1/logs`) and HMAC-SHA256 GitHub webhooks; filters expected domain errors, deduplicates by normalized signature + cooldown, and opens triaged GitHub Issues (`from-sentinel` / `mcp-ux`). |
| **2. MCP Usage Simulator** | `Simulator.Cli` | Discovers tools & resources dynamically over the official `ModelContextProtocol` client, executes multi-actor YAML scenarios, validates deterministic JSONPath assertions on Resources, and computes **Task Completion**, **Context Checked First (Resource-First)**, **1-Turn Error Recovery**, and **Repeated Failed Calls**. |
| **3. Control Center & Policy Gate** | `ControlPlane.Host` | Multi-project web UI (dark & light themes) over SQLite WAL (`< 150 MB RAM`). Enforces repository & approver allow-lists, daily run caps, instant Pause / Kill Switch, and 1-click `Approve automated fix`. |
| **4. Sandboxed Implementer** | `Implementer.Cli` + GitHub Actions | Runs in ephemeral GitHub Actions runners (`run-implementer.yml`), reads the target repo's `AGENTS.md`, enforces `BUG_TDD` regression tests, blocks edits to protected files (`.github/workflows/`, `CODEOWNERS`, `AGENTS.md`, `Directory.*.props`, `Architecture.Tests`), caps token spend, and opens a PR (or escalates `needs-human`). |

---

## Live End-to-End Example

Real cycle executed against **[`saruizn/agentic-household-mcp`](https://github.com/saruizn/agentic-household-mcp)**:

1. **Detection (`from-sentinel`, `mcp-ux`):** [Issue #1](https://github.com/saruizn/agentic-household-mcp/issues/1) — MCP Simulator UX regression on `configure_finance_workspace` rejecting whitespace-padded codes (`" eur "`) while allowing non-letter 3-char strings (`"€€€"`, `"123"`).
2. **Human Approval (`ai-fix`) → TDD Pull Request:** [PR #2](https://github.com/saruizn/agentic-household-mcp/pull/2) — 10 TDD regression tests + ISO-4217 validation with self-correcting guidance, Policy Gate passed (0 protected files modified), and left open for human review (*zero auto-merge*).

---

## Provider-Agnostic AI Layer (`Harness.AI`)

Built on `Microsoft.Extensions.AI` (`IChatClient`) with an OpenAI-compatible HTTP adapter (`OpenAiCompatibleChatClient`), a hard-ceiling wrapper (`BudgetedChatClient`), and a zero-cost `DeterministicMockChatClient` for CI:

- Works out of the box with **OpenAI**, **Google Gemini (OpenAI-compatible endpoint)**, **OpenRouter**, **Groq**, or local **Ollama** by setting `LLM_BASE_URL`, `LLM_API_KEY`, and `LLM_*_MODEL`.
- No API keys, target `appsettings.json`, or private `scenarios/` are committed to Git (ignored via [`.gitignore`](.gitignore); templates provided in [`appsettings.example.json`](src/ControlPlane.Host/appsettings.example.json) and [`docs/scenario.example.yaml`](docs/scenario.example.yaml)).

---

## Quick Start

```bash
# 1. Create local configuration from template (gitignored)
cp src/ControlPlane.Host/appsettings.example.json src/ControlPlane.Host/appsettings.json

# 2. Build (TreatWarningsAsErrors=true) and run all 3 test layers (32 tests)
dotnet build AgenticOpsHarness.sln --configuration Release
dotnet test AgenticOpsHarness.sln --configuration Release --no-build

# 3. Run Control Center locally (< 150 MB RAM, SQLite WAL auto-migrated)
dotnet run --project src/ControlPlane.Host
# or via Docker Compose:
docker compose -f deploy/compose.yml up --build

# 4. Author target MCP scenarios locally (gitignored) from template
mkdir -p scenarios/my-mcp
cp docs/scenario.example.yaml scenarios/my-mcp/01-sample.yaml

# 5. Run synthetic MCP evaluation with per-turn/per-tool latency telemetry against any live /mcp server
dotnet run --project src/Simulator.Cli -- \
  --target http://localhost:8080 \
  --scenarios scenarios/my-mcp \
  --provider OpenAiCompatible \
  --base-url https://generativelanguage.googleapis.com/v1beta/openai \
  --api-key "$LLM_API_KEY" \
  --model gemini-2.5-flash \
  --reasoning-effort low \
  --control-plane http://localhost:8090 \
  --output-telemetry ./telemetry/eval-run.json
```

---

## Proven in Live LLM Testing

When pointed at its first live MCP target ([`saruizn/agentic-household-mcp`](https://github.com/saruizn/agentic-household-mcp)) using `google/gemini-4-hydrogen` on Vertex AI, `Simulator.Cli` caught real defects that standard unit and E2E suites missed:
- **Cross-tenant `idempotencyKey` collision:** real LLM agents reused deterministic UUIDs across distinct actors, revealing missing `ActorUserId` scoping in the target's idempotency cache (fixed + locked down with a permanent unit test).
- **MCP tool semantics ambiguity (`SHARED_POOL`):** natural-language prompting uncovered an ambiguous `splitMode` distinction, leading to clearer tool schemas, an actionable Part-3 warning, and a new regression test.
- **Per-span latency profiling:** `--output-telemetry` separated LLM inference latency (`97.1%` of wall-clock time) from warm MCP server execution (`13–150 ms` per operation).

See the full chronological evaluation and test-growth log in **[`agentic-household-mcp/docs/testing-evolution.md`](https://github.com/saruizn/agentic-household-mcp/blob/main/docs/testing-evolution.md)**.

---

## Testing & Architecture Enforcement

| Test Project | Category | Tests | What It Verifies |
|---|---|---:|---|
| `Harness.UnitTests` | `Unit` | **21** | Policy Gate (Kill Switch, approvers, allow-lists, daily cap, protected paths, TDD), HMAC-SHA256 verification, repository slug validation, `BudgetedChatClient` ceilings, HTTP `429`/`503` exponential backoff + `Retry-After`, YAML loader, JSONPath oracles, `ImplementerRunner` sandbox (symlink & `.git` isolation, secret scrubbing, verification invalidation, iteration caps). |
| `Harness.Architecture.Tests` | `Architecture` | **3** | Strict zero-dependency domain (`Harness.Core`) and automated proof that zero harness assemblies couple to any target repo. |
| `Harness.IntegrationTests` | `Integration` | **8** | Real SQLite WAL + EF Core migrations over `WebApplicationFactory` (fail-closed/fail-fast OTLP & admin auth on reads/writes, defensive 400 JSON parsing, Sentinel repo allow-lists, GitHub HMAC webhooks, active-run dispatch deduplication, Kill Switch, Eval ingest, 1-click approve) + live `McpSimulatorRunner` against an in-process MCP server verifying 1-turn error self-correction. |

---

## Documentation
- [Technical Specification & Design Decisions](docs/project-spec.md)
- [AI Agent Operational Guide (`AGENTS.md`)](AGENTS.md)
- [Sample MCP Scenario Template](docs/scenario.example.yaml)
