# Agentic Ops Harness — Especificación Viva

> Control Plane autónomo en .NET 10 para vigilar, evaluar con agentes sintéticos y mantener repositorios *AI-First* como `agentic-household-mcp`.

---

## 1. Visión y Decisiones Cerradas

- **Propósito:** Separar el *Control Plane* de ingeniería autónoma del repositorio de producto (`agentic-household-mcp`), permitiendo que el mismo harness opere sobre cualquier repositorio con `AGENTS.md`, tests automatizados y OpenTelemetry.
- **Topología (Opción A — Hosting 0 €):**
  - **`ControlPlane.Host` (24/7, < 150 MB RAM):** ASP.NET Core + EF Core Code-First + **SQLite (WAL)**. Aloja el **Centinela** (ingesta OTLP + Webhooks GitHub + ingesta de evals), el **Policy Gate / Orquestador** y un **Dashboard Web ligero**.
  - **`Simulator.Cli` (bajo demanda / nightly / PRs):** Conecta `McpClient` reales contra un entorno de test/preview (`/mcp`), ejecuta escenarios conversacionales YAML sin ver el código fuente, evalúa oráculos deterministas y mide métricas de UX *Agent-First*.
  - **`Implementer.Cli` (runners efímeros de GitHub Actions):** Al recibir una orden aprobada por humano (`ai-ready` / `ai-fix`), lee `AGENTS.md`, implementa en TDD (`BUG_TDD`) o *Vertical Slice* (`FEATURE`), pasa los tests, valida el Policy Gate de archivos y abre una PR (nunca mergea).
- **LLM agnóstico (`Microsoft.Extensions.AI`):** `IChatClient` con proveedor estándar OpenAI-compatible (OpenAI, Gemini OpenAI-compatible, OpenRouter, Groq, Ollama local) y `DeterministicMockChatClient` para tests CI a coste 0.
- **Nivel de autonomía (Semi-autónoma):** Centinela y Simulador abren/actualizan Issues automáticamente (`from-sentinel`, `mcp-ux`), pero el Implementador **solo se dispara cuando un aprobador humano añade `ai-ready` o `ai-fix`** (o aprueba desde el Dashboard).

---

## 2. Casos de Uso

### Pilar 1 — Centinela (`Sentinel`)
- **CU-SEN-01:** Ingesta OTLP (`POST /otlp/v1/traces`, `POST /otlp/v1/logs`) protegida por Bearer token. Detecta spans de error no controlados (`5xx`) y reintentos anómalos de `Outbox`.
- **CU-SEN-02:** Receptor de Webhooks GitHub (`POST /webhooks/github`) validado con `X-Hub-Signature-256` (HMAC-SHA256). Captura fallos de CI en `main`, etiquetas `ai-ready`/`ai-fix` y cierres de PRs.
- **CU-SEN-03:** Deduplicación determinista por firma (`repo | service | request.name | exception.type`) + ventana de *cooldown* + triage LLM ligero + apertura de Issue en GitHub con `from-sentinel`.
- **CU-SEN-04:** Ingesta de reportes del Simulador (`POST /api/evals/reports`) abriendo/actualizando Issues `mcp-ux` cuando cae la tasa de éxito o autocorrección.

### Pilar 2 — Policy Gate & Orquestador (`Orchestrator`)
- **CU-ORC-01:** Evaluación de políticas determinista antes de despachar: *kill switch*, repositorio permitido, aprobador autorizado (`@saruizn`), tope diario de ejecuciones y presupuesto de tokens.
- **CU-ORC-02:** Despacho de `workflow_dispatch` en GitHub Actions para ejecutar `Implementer.Cli` en runner efímero aislado.
- **CU-ORC-03:** Dashboard de control y auditoría (`GET /`, `GET /api/dashboard`, `POST /api/control/kill-switch`, `POST /api/incidents/{id}/approve-fix`).

### Pilar 3 — Implementador (`Implementer.Cli`)
- **CU-IMP-01:** Lectura de `AGENTS.md` + Issue + creación de rama `feat/*` o `fix/*`.
- **CU-IMP-02:** Bucle acotado con presupuesto de tokens (`BudgetedChatClient`) y TDD obligatorio en `BUG_TDD`.
- **CU-IMP-03:** Policy Gate de `git diff --name-only` bloqueando modificaciones no autorizadas en rutas protegidas (`CODEOWNERS`, `.github/workflows/`, `Directory.Build.props`, `tests/Architecture.Tests/`).
- **CU-IMP-04:** Apertura de PR (nunca merge) o escalado con etiqueta `needs-human`.

### Pilar 4 — Simulador de Uso MCP (`Simulator.Cli`)
- **CU-SIM-01:** Carga de escenarios conversacionales declarativos en YAML (`scenarios/<repo>/*.yaml`).
- **CU-SIM-02:** Ejecución real multi-actor (`McpClient` + JWT) contra `<target>/mcp` sin acceso al código fuente.
- **CU-SIM-03:** Oráculos deterministas sobre Resources (`core://`, `finance://`) y métricas *Agent-First UX* (*Task Completion Rate*, *Resource-First Discipline*, *Self-Correction Rate*, *Confused Tool Calls*).
