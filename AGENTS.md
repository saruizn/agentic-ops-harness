# AGENTS.md — Guía Operativa (`agentic-ops-harness`)

## Mapa del Repositorio
- `src/Harness.Core`: Dominio puro (entidades `Incident`, `AgentRun`, `EvalRunReport`, `ControlPlaneState`, `PolicyGateEvaluator` y modelos YAML de escenarios). **Cero dependencias externas.**
- `src/Harness.AI`: Abstracción `Microsoft.Extensions.AI` (`IChatClient`), `BudgetedChatClient`, proveedor `OpenAiCompatibleChatClient` y `DeterministicMockChatClient`.
- `src/Harness.GitHub`: Verificación HMAC `X-Hub-Signature-256` y cliente REST GitHub (`IGitHubClient`).
- `src/ControlPlane.Host`: ASP.NET Core + SQLite Code-First (WAL), ingesta OTLP, webhooks GitHub, ingesta de evals, Policy Gate y Dashboard Web.
- `src/Simulator.Cli`: Simulador de usuarios sintéticos con `McpClient` real contra `/mcp`, escenarios YAML, oráculos deterministas y métricas UX.
- `src/Implementer.Cli`: Worker CLI para runners efímeros de GitHub Actions con Policy Gate de diff, modo TDD y apertura de PR.
- `scenarios/`: Escenarios YAML declarativos por repositorio objetivo.
- `tests/`: `Harness.UnitTests`, `Harness.Architecture.Tests` (`NetArchTest`) y `Harness.IntegrationTests` (SQLite real + MCP real).

## Comandos
```bash
dotnet build AgenticOpsHarness.sln
dotnet test --filter "Category=Unit|Category=Architecture"
dotnet test --filter Category=Integration
```

## Reglas Inviolables
1. `Harness.Core` nunca referencia EF Core, ASP.NET, `ModelContextProtocol`, `YamlDotNet` ni `HttpClient`.
2. Ningún agente hace `push` a `main` ni auto-mergea PRs; el `PolicyGateEvaluator` bloquea rutas protegidas por defecto.
3. Toda prueba de CI usa `DeterministicMockChatClient` (0 costes de API) y SQLite real (nunca `InMemoryDatabase`).
4. `TreatWarningsAsErrors=true` y `Nullable=enable` siempre activos.
