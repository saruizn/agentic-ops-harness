using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ControlPlane.Host.Contracts;
using ControlPlane.Host.Persistence;
using ControlPlane.Host.Services;
using Harness.AI;
using Harness.Core.Domain;
using Harness.Core.Policies;
using Harness.GitHub;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

if (args.Length >= 1 && string.Equals(args[0], "--healthcheck", StringComparison.OrdinalIgnoreCase))
{
    var url = args.Length >= 2 ? args[1] : "http://localhost:8090/health";
    try
    {
        using var hcClient = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        using var resp = await hcClient.GetAsync(new Uri(url));
        Environment.ExitCode = resp.IsSuccessStatusCode ? 0 : 1;
    }
    catch
    {
        Environment.ExitCode = 1;
    }

    return;
}

var webRoot = Path.Combine(Directory.GetCurrentDirectory(), "wwwroot");
if (!Directory.Exists(webRoot))
{
    var fallback = Path.Combine(AppContext.BaseDirectory, "wwwroot");
    if (Directory.Exists(fallback))
    {
        webRoot = fallback;
    }
}

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    WebRootPath = webRoot,
});

builder.Services.Configure<SentinelOptions>(builder.Configuration.GetSection(SentinelOptions.SectionName));
builder.Services.Configure<GitHubOptions>(builder.Configuration.GetSection(GitHubOptions.SectionName));
builder.Services.Configure<LlmProviderOptions>(builder.Configuration.GetSection(LlmProviderOptions.SectionName));
builder.Services.Configure<PolicyOptions>(builder.Configuration.GetSection(PolicyOptions.SectionName));

builder.Services.AddDbContext<HarnessDbContext>((sp, options) =>
{
    var config = sp.GetRequiredService<IConfiguration>();
    var connectionString = config.GetConnectionString("HarnessDb") ?? "Data Source=data/harness.db";
    EnsureSqliteDirectoryExists(connectionString);
    options.UseSqlite(connectionString)
        .AddInterceptors(SqliteBusyTimeoutInterceptor.Instance);
});

builder.Services.AddHealthChecks()
    .AddDbContextCheck<HarnessDbContext>("sqlite");

builder.Services.AddHttpClient("llm-client", client =>
{
    client.Timeout = TimeSpan.FromMinutes(3);
});
builder.Services.AddHttpClient<IGitHubGateway, RestGitHubGateway>();
builder.Services.AddSingleton<IChatClientFactory, ConfiguredChatClientFactory>();
builder.Services.AddScoped<SentinelService>();
builder.Services.AddScoped<OrchestratorService>();

builder.Services.AddOpenTelemetry()
    .ConfigureResource(r => r.AddService("agentic-ops-control-plane"))
    .WithTracing(tracing =>
    {
        tracing
            .AddAspNetCoreInstrumentation()
            .AddHttpClientInstrumentation();

        var otlpEndpoint = builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"];
        if (!string.IsNullOrWhiteSpace(otlpEndpoint))
        {
            tracing.AddOtlpExporter();
        }
    });

var app = builder.Build();

ValidateProductionSecurityTokens(
    app.Services.GetRequiredService<IOptions<SentinelOptions>>().Value,
    app.Services.GetRequiredService<IOptions<GitHubOptions>>().Value,
    app.Environment);

await using (var scope = app.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetRequiredService<HarnessDbContext>();
    await db.Database.MigrateAsync();
    await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;");
    await db.Database.ExecuteSqlRawAsync("PRAGMA busy_timeout=5000;");
    var orchestrator = scope.ServiceProvider.GetRequiredService<OrchestratorService>();
    await orchestrator.GetOrCreateStateAsync();
}

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapHealthChecks("/health");

// 1. OTLP HTTP/JSON Trace ingest (Sentinel)
app.MapPost("/otlp/v1/traces", async (
    HttpRequest request,
    SentinelService sentinel,
    IOptions<SentinelOptions> sentinelOptions,
    CancellationToken ct) =>
{
    if (!IsAuthorizedIngest(request, sentinelOptions.Value.IngestToken))
    {
        return Results.Unauthorized();
    }

    JsonDocument doc;
    try
    {
        doc = await JsonDocument.ParseAsync(request.Body, cancellationToken: ct);
    }
    catch (JsonException)
    {
        return Results.BadRequest(new { error = "Invalid OTLP JSON payload." });
    }

    using (doc)
    {
        var outcomes = await sentinel.IngestOtlpTracesJsonAsync(
            doc.RootElement,
            sentinelOptions.Value.DefaultRepository,
            ct);

        return Results.Ok(new { ingestedCount = outcomes.Count, outcomes });
    }
});

// 2. OTLP HTTP/JSON Log ingest (Sentinel)
app.MapPost("/otlp/v1/logs", async (
    HttpRequest request,
    SentinelService sentinel,
    IOptions<SentinelOptions> sentinelOptions,
    CancellationToken ct) =>
{
    if (!IsAuthorizedIngest(request, sentinelOptions.Value.IngestToken))
    {
        return Results.Unauthorized();
    }

    JsonDocument doc;
    try
    {
        doc = await JsonDocument.ParseAsync(request.Body, cancellationToken: ct);
    }
    catch (JsonException)
    {
        return Results.BadRequest(new { error = "Invalid OTLP JSON payload." });
    }

    using (doc)
    {
        var outcomes = await sentinel.IngestOtlpLogsJsonAsync(
            doc.RootElement,
            sentinelOptions.Value.DefaultRepository,
            ct);

        return Results.Ok(new { ingestedCount = outcomes.Count, outcomes });
    }
});

// 3. GitHub Webhook receiver (HMAC-SHA256 verified)
app.MapPost("/webhooks/github", async (
    HttpRequest request,
    SentinelService sentinel,
    OrchestratorService orchestrator,
    IOptions<GitHubOptions> gitHubOptions,
    CancellationToken ct) =>
{
    using var ms = new MemoryStream();
    await request.Body.CopyToAsync(ms, ct);
    var rawBytes = ms.ToArray();

    var signature = request.Headers["X-Hub-Signature-256"].FirstOrDefault();
    if (!GitHubWebhookSignatureVerifier.VerifySha256Signature(gitHubOptions.Value.WebhookSecret, rawBytes, signature))
    {
        return Results.Unauthorized();
    }

    var eventType = request.Headers["X-GitHub-Event"].FirstOrDefault() ?? string.Empty;
    JsonDocument doc;
    try
    {
        doc = JsonDocument.Parse(rawBytes);
    }
    catch (JsonException)
    {
        return Results.BadRequest(new { error = "Invalid GitHub webhook JSON payload." });
    }

    using (doc)
    {
        var root = doc.RootElement;

        var repository = root.TryGetProperty("repository", out var repoProp) &&
                         repoProp.ValueKind == JsonValueKind.Object &&
                         repoProp.TryGetProperty("full_name", out var fullName)
            ? fullName.GetString() ?? string.Empty
            : string.Empty;

        if (string.Equals(eventType, "workflow_run", StringComparison.OrdinalIgnoreCase))
        {
            var action = root.TryGetProperty("action", out var act) ? act.GetString() : null;
            if (string.Equals(action, "completed", StringComparison.OrdinalIgnoreCase) &&
                root.TryGetProperty("workflow_run", out var wf) &&
                wf.ValueKind == JsonValueKind.Object)
            {
                var conclusion = wf.TryGetProperty("conclusion", out var conc) ? conc.GetString() : null;
                if (string.Equals(conclusion, "failure", StringComparison.OrdinalIgnoreCase))
                {
                    var wfName = wf.TryGetProperty("name", out var n) ? n.GetString() ?? "CI" : "CI";
                    var htmlUrl = wf.TryGetProperty("html_url", out var u) ? u.GetString() ?? string.Empty : string.Empty;
                    var headBranch = wf.TryGetProperty("head_branch", out var b) ? b.GetString() ?? "main" : "main";
                    var outcome = await sentinel.IngestIncidentAsync(
                        new IncidentIngestInput(
                            repository,
                            IncidentSource.GitHubCi,
                            "GitHubActions",
                            wfName,
                            "WorkflowFailure",
                            $"Workflow '{wfName}' failed on branch '{headBranch}'.",
                            TraceId: null,
                            ExtraContext: htmlUrl),
                        ct);

                    return Results.Ok(new { handled = "workflow_run", outcome });
                }
            }

            return Results.Ok(new { handled = "workflow_run_ignored" });
        }

        if (string.Equals(eventType, "issues", StringComparison.OrdinalIgnoreCase))
        {
            var action = root.TryGetProperty("action", out var act) ? act.GetString() : null;
            if (string.Equals(action, "labeled", StringComparison.OrdinalIgnoreCase) &&
                root.TryGetProperty("label", out var lbl) &&
                lbl.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("issue", out var issue) &&
                issue.ValueKind == JsonValueKind.Object)
            {
                if (!issue.TryGetProperty("number", out var issueNumProp) || !issueNumProp.TryGetInt32(out var issueNumber))
                {
                    return Results.BadRequest(new { error = "Missing or invalid issue.number in webhook payload." });
                }

                var labelName = lbl.TryGetProperty("name", out var ln) ? ln.GetString() ?? string.Empty : string.Empty;
                var sender = root.TryGetProperty("sender", out var s) &&
                             s.ValueKind == JsonValueKind.Object &&
                             s.TryGetProperty("login", out var sl)
                    ? sl.GetString() ?? string.Empty
                    : string.Empty;

                if (labelName.Equals("ai-ready", StringComparison.OrdinalIgnoreCase) ||
                    labelName.Equals("ai-fix", StringComparison.OrdinalIgnoreCase))
                {
                    var outcome = await orchestrator.TryDispatchImplementerAsync(
                        repository,
                        issueNumber,
                        labelName,
                        sender,
                        ct);

                    return Results.Ok(new { handled = "issues.labeled", outcome });
                }
            }

            return Results.Ok(new { handled = "issues_ignored" });
        }

        if (string.Equals(eventType, "pull_request", StringComparison.OrdinalIgnoreCase))
        {
            var action = root.TryGetProperty("action", out var act) ? act.GetString() : null;
            if (string.Equals(action, "closed", StringComparison.OrdinalIgnoreCase) &&
                root.TryGetProperty("pull_request", out var pr) &&
                pr.ValueKind == JsonValueKind.Object &&
                pr.TryGetProperty("merged", out var merged) &&
                merged.ValueKind == JsonValueKind.True)
            {
                if (!pr.TryGetProperty("number", out var prNumProp) || !prNumProp.TryGetInt32(out var prNumber))
                {
                    return Results.BadRequest(new { error = "Missing or invalid pull_request.number in webhook payload." });
                }

                await orchestrator.MarkPullRequestMergedAsync(repository, prNumber, ct);
                return Results.Ok(new { handled = "pull_request.merged", prNumber });
            }

            return Results.Ok(new { handled = "pull_request_ignored" });
        }

        return Results.Ok(new { handled = "ignored", eventType });
    }
});

// 4. MCP Simulator Eval Report submission
app.MapPost("/api/evals/reports", async (
    HttpRequest request,
    EvalReportSubmission submission,
    SentinelService sentinel,
    IOptions<SentinelOptions> sentinelOptions,
    CancellationToken ct) =>
{
    if (!IsAuthorizedIngest(request, sentinelOptions.Value.IngestToken))
    {
        return Results.Unauthorized();
    }

    try
    {
        var (report, uxIncident) = await sentinel.IngestEvalReportAsync(submission, ct);
        return Results.Ok(new
        {
            reportId = report.Id,
            taskCompletionRate = report.TaskCompletionRate,
            resourceFirstRate = report.ResourceFirstRate,
            selfCorrectionRate = report.SelfCorrectionRate,
            uxIncident,
        });
    }
    catch (InvalidOperationException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

// 5. Implementer callback when finishing a run
app.MapPost("/api/runs/{runId:guid}/complete", async (
    Guid runId,
    HttpRequest request,
    RunCompletionRequest payload,
    OrchestratorService orchestrator,
    IOptions<SentinelOptions> sentinelOptions,
    CancellationToken ct) =>
{
    if (!IsAuthorizedIngest(request, sentinelOptions.Value.IngestToken))
    {
        return Results.Unauthorized();
    }

    var updated = await orchestrator.CompleteRunAsync(runId, payload, ct);
    return updated is null
        ? Results.NotFound()
        : Results.Ok(new { updated.Id, status = updated.Status.ToString(), updated.PullRequestNumber });
});

// 6. Control Plane Dashboard API
app.MapGet("/api/dashboard", async (
    HttpRequest request,
    HarnessDbContext db,
    OrchestratorService orchestrator,
    IOptions<SentinelOptions> sentinelOptions,
    IOptions<PolicyOptions> policyOptions,
    CancellationToken ct) =>
{
    if (!IsAuthorizedAdmin(request, sentinelOptions.Value.AdminToken, app.Environment))
    {
        return Results.Unauthorized();
    }

    var state = await orchestrator.GetOrCreateStateAsync(ct);
    var now = DateTimeOffset.UtcNow;
    var startOfDay = new DateTimeOffset(now.Year, now.Month, now.Day, 0, 0, 0, TimeSpan.Zero);

    var runsToday = await db.AgentRuns
        .AsNoTracking()
        .CountAsync(r => r.CreatedAtUtc >= startOfDay && r.Status != AgentRunStatus.BlockedByPolicy, ct);

    var incidents = await db.Incidents
        .AsNoTracking()
        .OrderByDescending(i => i.LastSeenAtUtc)
        .Take(50)
        .Select(i => new IncidentDto(
            i.Id,
            i.Repository,
            i.Source.ToString(),
            i.ServiceName,
            i.RequestName,
            i.ExceptionType,
            i.Title,
            i.Summary,
            i.Status.ToString(),
            i.OccurrenceCount,
            i.GitHubIssueNumber,
            i.SampleTraceId,
            i.FirstSeenAtUtc,
            i.LastSeenAtUtc))
        .ToListAsync(ct);

    var runs = await db.AgentRuns
        .AsNoTracking()
        .OrderByDescending(r => r.CreatedAtUtc)
        .Take(50)
        .Select(r => new AgentRunDto(
            r.Id,
            r.Repository,
            r.IssueNumber,
            r.Mode.ToString(),
            r.Status.ToString(),
            r.TriggeredBy,
            r.ModelUsed,
            r.BranchName,
            r.PullRequestNumber,
            r.PromptTokens,
            r.CompletionTokens,
            r.IterationsUsed,
            r.DiagnosticSummary,
            r.CreatedAtUtc,
            r.CompletedAtUtc))
        .ToListAsync(ct);

    var evalEntities = await db.EvalRunReports
        .AsNoTracking()
        .Include(e => e.Scenarios)
        .OrderByDescending(e => e.CreatedAtUtc)
        .Take(20)
        .ToListAsync(ct);

    var evals = evalEntities.Select(e => new EvalRunReportDto(
        e.Id,
        e.Repository,
        e.TargetEnvironmentUrl,
        e.ModelName,
        e.TotalScenarios,
        e.PassedScenarios,
        e.TaskCompletionRate,
        e.ResourceFirstRate,
        e.SelfCorrectionRate,
        e.TotalToolCalls,
        e.ConfusedToolCalls,
        e.TotalTokens,
        e.CreatedAtUtc,
        e.Scenarios.Select(s => new EvalScenarioDto(
            s.ScenarioName,
            s.Passed,
            s.ReadResourceBeforeWrite,
            s.ToolCalls,
            s.ErrorResponsesReceived,
            s.RecoveredInOneTurn,
            s.ConfusedCalls,
            s.FailureReason)).ToList())).ToList();

    var policy = policyOptions.Value;
    var policySummary = new PolicySummaryDto(
        policy.AllowedRepositories.ToList(),
        policy.ProtectedPathPrefixes.ToList(),
        policy.DailyRunLimit,
        policy.DefaultTokenBudget,
        policy.DefaultMaxIterations,
        policy.MinEvalCompletionRate);

    return Results.Ok(new DashboardSnapshot(
        new ControlPlaneStateDto(state.KillSwitchEnabled, state.KillSwitchReason, state.UpdatedBy, state.UpdatedAtUtc),
        runsToday,
        policy.DailyRunLimit,
        policySummary,
        incidents,
        runs,
        evals));
});

// 7. Kill Switch toggle
app.MapPost("/api/control/kill-switch", async (
    HttpRequest request,
    KillSwitchUpdateRequest payload,
    OrchestratorService orchestrator,
    IOptions<SentinelOptions> sentinelOptions,
    CancellationToken ct) =>
{
    if (!IsAuthorizedAdmin(request, sentinelOptions.Value.AdminToken, app.Environment))
    {
        return Results.Unauthorized();
    }

    var state = await orchestrator.SetKillSwitchAsync(
        payload.Enabled,
        payload.Reason,
        payload.UpdatedBy ?? "human-dashboard",
        ct);

    return Results.Ok(new ControlPlaneStateDto(
        state.KillSwitchEnabled,
        state.KillSwitchReason,
        state.UpdatedBy,
        state.UpdatedAtUtc));
});

// 8. One-click approve ai-fix from Dashboard
app.MapPost("/api/incidents/{incidentId:guid}/approve-fix", async (
    Guid incidentId,
    HttpRequest request,
    ApproveIncidentFixRequest? payload,
    OrchestratorService orchestrator,
    IOptions<SentinelOptions> sentinelOptions,
    IOptions<PolicyOptions> policyOptions,
    CancellationToken ct) =>
{
    if (!IsAuthorizedAdmin(request, sentinelOptions.Value.AdminToken, app.Environment))
    {
        return Results.Unauthorized();
    }

    var defaultApprover = policyOptions.Value.AllowedApprovers.FirstOrDefault() ?? "human-dashboard";
    var approver = string.IsNullOrWhiteSpace(payload?.Approver) ? defaultApprover : payload.Approver;

    var outcome = await orchestrator.ApproveIncidentFixAsync(incidentId, approver, ct);
    return outcome is null
        ? Results.NotFound(new { error = "Incidente no encontrado o sin Issue de GitHub asociada." })
        : Results.Ok(outcome);
});

app.Run();

static bool IsAuthorizedIngest(HttpRequest request, string expectedToken)
{
    if (string.IsNullOrWhiteSpace(expectedToken))
    {
        return false;
    }

    var provided = ExtractBearerToken(request);
    return provided is not null && FixedTimeTokenEquals(provided, expectedToken);
}

static bool IsAuthorizedAdmin(HttpRequest request, string expectedToken, IHostEnvironment environment)
{
    if (string.IsNullOrWhiteSpace(expectedToken))
    {
        return environment.IsDevelopment();
    }

    var provided = ExtractBearerToken(request)
        ?? request.Headers["X-Admin-Token"].FirstOrDefault()?.Trim();

    return provided is not null && FixedTimeTokenEquals(provided, expectedToken);
}

static string? ExtractBearerToken(HttpRequest request)
{
    var authHeader = request.Headers.Authorization.FirstOrDefault();
    if (string.IsNullOrWhiteSpace(authHeader) || !authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
    {
        return null;
    }

    return authHeader["Bearer ".Length..].Trim();
}

static bool FixedTimeTokenEquals(string provided, string expected)
{
    var providedBytes = Encoding.UTF8.GetBytes(provided);
    var expectedBytes = Encoding.UTF8.GetBytes(expected);
    return providedBytes.Length == expectedBytes.Length &&
           CryptographicOperations.FixedTimeEquals(providedBytes, expectedBytes);
}

static void ValidateProductionSecurityTokens(
    SentinelOptions options,
    GitHubOptions gitHubOptions,
    IHostEnvironment environment)
{
    if (!environment.IsProduction())
    {
        return;
    }

    static bool IsInvalidProductionToken(string? value) =>
        string.IsNullOrWhiteSpace(value) ||
        string.Equals(value.Trim(), "dev-sentinel-ingest-token", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(value.Trim(), "change-me-ingest-token", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(value.Trim(), "change-me-admin-token", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(value.Trim(), "dev-github-webhook-secret", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(value.Trim(), "change-me-webhook-secret", StringComparison.OrdinalIgnoreCase);

    if (IsInvalidProductionToken(options.IngestToken) ||
        IsInvalidProductionToken(options.AdminToken) ||
        IsInvalidProductionToken(gitHubOptions.WebhookSecret))
    {
        throw new InvalidOperationException(
            "Production startup blocked: Sentinel:IngestToken, Sentinel:AdminToken, and GitHub:WebhookSecret must be explicitly configured with non-placeholder secrets.");
    }
}

static void EnsureSqliteDirectoryExists(string connectionString)
{
    const string key = "Data Source=";
    var idx = connectionString.IndexOf(key, StringComparison.OrdinalIgnoreCase);
    if (idx < 0)
    {
        return;
    }

    var pathPart = connectionString[(idx + key.Length)..].Split(';', StringSplitOptions.RemoveEmptyEntries)[0].Trim();
    if (string.IsNullOrWhiteSpace(pathPart) || pathPart.Equals(":memory:", StringComparison.OrdinalIgnoreCase))
    {
        return;
    }

    var dir = Path.GetDirectoryName(pathPart);
    if (!string.IsNullOrWhiteSpace(dir))
    {
        Directory.CreateDirectory(dir);
    }
}

internal sealed class SqliteBusyTimeoutInterceptor : DbConnectionInterceptor
{
    public static SqliteBusyTimeoutInterceptor Instance { get; } = new();

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA busy_timeout=5000;";
        command.ExecuteNonQuery();
    }

    public override async Task ConnectionOpenedAsync(
        DbConnection connection,
        ConnectionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA busy_timeout=5000;";
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}

public partial class Program;
