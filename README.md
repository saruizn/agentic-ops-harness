# Agentic Ops Harness

Control Plane autónomo en **.NET 10** (*Sentinel + Policy Gate + MCP Usage Simulator + Sandboxed Implementer*) diseñado para vigilar, evaluar con agentes sintéticos y mantener repositorios *AI-First* como [`saruizn/agentic-household-mcp`](https://github.com/saruizn/agentic-household-mcp).

```mermaid
flowchart LR
    Sim["Simulator.Cli<br/>(Agentes sintéticos YAML -> /mcp)"] -->|"Tráfico real + OTel"| Target["Entorno Test / PR Preview<br/>(Gateway /mcp)"]
    Target -->|"OTLP Traces/Logs"| Sentinel["ControlPlane.Host (SQLite WAL)<br/>Centinela + Policy Gate + Dashboard"]
    Sim -->|"Métricas UX MCP"| Sentinel
    GH["GitHub Webhooks<br/>(CI failures, ai-ready / ai-fix)"] -->|"HMAC SHA-256"| Sentinel
    Sentinel -->|"workflow_dispatch (aprobado por humano)"| Impl["Implementer.Cli<br/>(Runner efímero GitHub Actions)"]
    Impl -->|"PR TDD + Policy Diff Gate"| Target
```

## Pilares del Sistema

1. **Centinela (`ControlPlane.Host`):** Ingesta OTLP (`/otlp/v1/traces`, `/otlp/v1/logs`), webhooks GitHub firmados (`X-Hub-Signature-256`), deduplicación por firma + *cooldown* y apertura automática de Issues (`from-sentinel` / `mcp-ux`).
2. **Policy Gate & Dashboard (`ControlPlane.Host`):** Autonomía controlada (el Implementador solo arranca cuando un aprobador humano añade `ai-ready`/`ai-fix` o pulsa aprobar en el Dashboard), tope diario de ejecuciones, presupuesto de tokens y *Kill Switch* global.
3. **Simulador de Uso MCP (`Simulator.Cli`):** Ejecuta escenarios conversacionales YAML con agentes reales conectados únicamente a `/mcp` (sin ver código fuente), valida oráculos deterministas sobre Resources y calcula métricas *Agent-First UX* (*Task Completion*, *Resource-First Discipline*, *Self-Correction Rate*, *Tool Confusion*).
4. **Implementador (`Implementer.Cli`):** Corre en runners efímeros de GitHub Actions leyendo el `AGENTS.md` del repo destino, aplicando TDD en bugs y bloqueando cambios no autorizados en rutas protegidas (`CODEOWNERS`, workflows, `Architecture.Tests`).

## Arranque Rápido

```bash
# 1. Copiar configuración local (no se versiona en Git)
cp src/ControlPlane.Host/appsettings.example.json src/ControlPlane.Host/appsettings.json

# 2. Compilar y pasar tests (Unit + Architecture + Integration)
dotnet build AgenticOpsHarness.sln
dotnet test AgenticOpsHarness.sln

# 3. Levantar Control Plane + Dashboard Web (< 150 MB RAM, SQLite WAL)
docker compose -f deploy/compose.yml up --build

# 4. Crear tus escenarios en scenarios/ (no se versiona en Git) a partir de docs/scenario.example.yaml
mkdir -p scenarios/my-mcp
cp docs/scenario.example.yaml scenarios/my-mcp/01-sample.yaml

# 5. Ejecutar Simulador MCP contra cualquier servidor MCP
dotnet run --project src/Simulator.Cli -- \
  --target http://localhost:8080 \
  --scenarios scenarios/my-mcp \
  --provider Mock
```
