using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using ControlPlane.Host.Persistence;
using Harness.AI;
using Harness.Core.Domain;
using Harness.Core.Policies;
using Harness.GitHub;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace ControlPlane.Host.Services;

public sealed class SentinelOptions
{
    public const string SectionName = "Sentinel";

    public string IngestToken { get; set; } = string.Empty;
    public string AdminToken { get; set; } = string.Empty;
    public string DefaultRepository { get; set; } = string.Empty;
}

public sealed record IncidentIngestInput(
    string Repository,
    IncidentSource Source,
    string ServiceName,
    string RequestName,
    string ExceptionType,
    string RawErrorMessage,
    string? TraceId,
    string? ExtraContext = null);

public sealed record IncidentIngestOutcome(
    Guid IncidentId,
    string Signature,
    bool IsNewIncident,
    int OccurrenceCount,
    int? GitHubIssueNumber);

public sealed record EvalScenarioSubmission(
    string ScenarioName,
    bool Passed,
    bool ReadResourceBeforeWrite,
    int ToolCalls,
    int ErrorResponsesReceived,
    int RecoveredInOneTurn,
    int ConfusedCalls,
    string? FailureReason);

public sealed record EvalReportSubmission(
    string Repository,
    string TargetEnvironmentUrl,
    string ModelName,
    int TotalTokens,
    string SummaryMarkdown,
    IReadOnlyCollection<EvalScenarioSubmission> Scenarios);

public sealed partial class SentinelService(
    HarnessDbContext dbContext,
    IChatClientFactory chatClientFactory,
    IGitHubGateway gitHubGateway,
    IOptions<PolicyOptions> policyOptions,
    IOptions<LlmProviderOptions> llmOptions)
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> SignatureLocks = new(StringComparer.Ordinal);

    [GeneratedRegex("^[A-Za-z0-9._-]+/[A-Za-z0-9._-]+$", RegexOptions.Compiled)]
    private static partial Regex RepositorySlugRegex();

    public async Task<IncidentIngestOutcome> IngestIncidentAsync(
        IncidentIngestInput input,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);

        var signature = PolicyGateEvaluator.ComputeIncidentSignature(
            input.Repository,
            input.ServiceName,
            input.RequestName,
            input.ExceptionType);

        if (!IsAllowedRepository(input.Repository, policyOptions.Value))
        {
            return new IncidentIngestOutcome(
                Guid.Empty,
                signature,
                IsNewIncident: false,
                OccurrenceCount: 0,
                GitHubIssueNumber: null);
        }

        var gate = SignatureLocks.GetOrAdd(signature, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var now = DateTimeOffset.UtcNow;
            var cooldown = TimeSpan.FromHours(Math.Max(1, policyOptions.Value.IncidentCooldownHours));

            var existing = await dbContext.Incidents
                .OrderByDescending(i => i.LastSeenAtUtc)
                .FirstOrDefaultAsync(i => i.Signature == signature, cancellationToken);

            if (!PolicyGateEvaluator.ShouldOpenNewGitHubIssue(existing, now))
            {
                existing!.RecordOccurrence(input.TraceId, now, cooldown);
                await dbContext.SaveChangesAsync(cancellationToken);
                return new IncidentIngestOutcome(
                    existing.Id,
                    signature,
                    IsNewIncident: false,
                    existing.OccurrenceCount,
                    existing.GitHubIssueNumber);
            }

            var triageHypothesis = await RunLightweightTriageAsync(input, cancellationToken);
            var title = $"[SENTINEL] {input.ServiceName} | {input.RequestName} ({input.ExceptionType})";
            var incident = new Incident(
                input.Repository.Trim(),
                signature,
                input.Source,
                input.ServiceName,
                input.RequestName,
                input.ExceptionType,
                title,
                triageHypothesis,
                input.TraceId,
                now,
                cooldown);

            dbContext.Incidents.Add(incident);
            await dbContext.SaveChangesAsync(cancellationToken);

            var issueLabels = input.Source == IncidentSource.McpSimulator
                ? McpUxIssueLabels
                : StandardIssueLabels;

            var issueBody = BuildIssueBody(input, signature, triageHypothesis);
            var issueNumber = await gitHubGateway.CreateIssueAsync(
                incident.Repository,
                title,
                issueBody,
                issueLabels,
                cancellationToken);

            incident.AttachGitHubIssue(issueNumber);
            await dbContext.SaveChangesAsync(cancellationToken);

            return new IncidentIngestOutcome(
                incident.Id,
                signature,
                IsNewIncident: true,
                incident.OccurrenceCount,
                incident.GitHubIssueNumber);
        }
        finally
        {
            gate.Release();
        }
    }

    private static bool IsAllowedRepository(string repository, PolicyOptions policy)
    {
        if (string.IsNullOrWhiteSpace(repository))
        {
            return false;
        }

        var trimmed = repository.Trim();
        if (!RepositorySlugRegex().IsMatch(trimmed) || trimmed.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        if (policy.AllowedRepositories.Count == 0)
        {
            return true;
        }

        return policy.AllowedRepositories.Any(r =>
            string.Equals(r.Trim(), trimmed, StringComparison.OrdinalIgnoreCase));
    }

    private static readonly string[] StandardIssueLabels = ["bug", "from-sentinel"];
    private static readonly string[] McpUxIssueLabels = ["bug", "from-sentinel", "mcp-ux"];

    public async Task<IReadOnlyList<IncidentIngestOutcome>> IngestOtlpTracesJsonAsync(
        JsonElement otlpRoot,
        string defaultRepo,
        CancellationToken cancellationToken = default)
    {
        var outcomes = new List<IncidentIngestOutcome>();
        if (!otlpRoot.TryGetProperty("resourceSpans", out var resourceSpans) || resourceSpans.ValueKind != JsonValueKind.Array)
        {
            return outcomes;
        }

        foreach (var resourceSpan in resourceSpans.EnumerateArray())
        {
            var serviceName = ExtractResourceAttribute(resourceSpan, "service.name") ?? "unknown-service";
            var repo = ExtractResourceAttribute(resourceSpan, "vcs.repository") ?? defaultRepo;

            if (!resourceSpan.TryGetProperty("scopeSpans", out var scopeSpans) || scopeSpans.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var scopeSpan in scopeSpans.EnumerateArray())
            {
                if (!scopeSpan.TryGetProperty("spans", out var spans) || spans.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var span in spans.EnumerateArray())
                {
                    // OTLP status.code == 2 (STATUS_CODE_ERROR)
                    var isError = span.TryGetProperty("status", out var status) &&
                                  status.TryGetProperty("code", out var codeProp) &&
                                  ((codeProp.ValueKind == JsonValueKind.Number && codeProp.GetInt32() == 2) ||
                                   (codeProp.ValueKind == JsonValueKind.String && string.Equals(codeProp.GetString(), "STATUS_CODE_ERROR", StringComparison.OrdinalIgnoreCase)));

                    if (!isError)
                    {
                        continue;
                    }

                    // Ignore expected self-correcting domain errors (e.g. [EXPENSE_AMOUNT_MISMATCH]) unless unhandled exception
                    var domainErrorCode = ExtractSpanAttribute(span, "domain.error.code");
                    var exceptionType = ExtractSpanAttribute(span, "exception.type");
                    if (!string.IsNullOrWhiteSpace(domainErrorCode) && string.IsNullOrWhiteSpace(exceptionType))
                    {
                        continue;
                    }

                    var requestName = ExtractSpanAttribute(span, "request.name")
                        ?? (span.TryGetProperty("name", out var nameProp) ? nameProp.GetString() : null)
                        ?? "unknown-operation";
                    var traceId = span.TryGetProperty("traceId", out var tid) ? tid.GetString() : null;
                    var statusMsg = status.TryGetProperty("message", out var msgProp) ? msgProp.GetString() : "Unhandled span error";

                    var outcome = await IngestIncidentAsync(
                        new IncidentIngestInput(
                            repo,
                            IncidentSource.Otlp,
                            serviceName,
                            requestName,
                            exceptionType ?? "UnhandledSpanError",
                            statusMsg ?? "Unhandled error",
                            traceId),
                        cancellationToken);

                    outcomes.Add(outcome);
                }
            }
        }

        return outcomes;
    }

    public async Task<IReadOnlyList<IncidentIngestOutcome>> IngestOtlpLogsJsonAsync(
        JsonElement otlpRoot,
        string defaultRepo,
        CancellationToken cancellationToken = default)
    {
        var outcomes = new List<IncidentIngestOutcome>();
        if (!otlpRoot.TryGetProperty("resourceLogs", out var resourceLogs) || resourceLogs.ValueKind != JsonValueKind.Array)
        {
            return outcomes;
        }

        foreach (var resourceLog in resourceLogs.EnumerateArray())
        {
            var serviceName = ExtractResourceAttribute(resourceLog, "service.name") ?? "unknown-service";
            var repo = ExtractResourceAttribute(resourceLog, "vcs.repository") ?? defaultRepo;

            if (!resourceLog.TryGetProperty("scopeLogs", out var scopeLogs) || scopeLogs.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var scopeLog in scopeLogs.EnumerateArray())
            {
                if (!scopeLog.TryGetProperty("logRecords", out var logRecords) || logRecords.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var record in logRecords.EnumerateArray())
                {
                    // OTLP severityNumber >= 17 (ERROR / FATAL)
                    var severity = record.TryGetProperty("severityNumber", out var sev) && sev.ValueKind == JsonValueKind.Number
                        ? sev.GetInt32()
                        : 0;
                    if (severity < 17)
                    {
                        continue;
                    }

                    var bodyText = record.TryGetProperty("body", out var body) && body.TryGetProperty("stringValue", out var sv)
                        ? sv.GetString() ?? "Unhandled error log"
                        : "Unhandled error log";
                    var exceptionType = ExtractSpanAttribute(record, "exception.type") ?? "ErrorLogRecord";
                    var requestName = ExtractSpanAttribute(record, "request.name") ?? "log-event";
                    var traceId = record.TryGetProperty("traceId", out var tid) ? tid.GetString() : null;

                    var outcome = await IngestIncidentAsync(
                        new IncidentIngestInput(
                            repo,
                            IncidentSource.Otlp,
                            serviceName,
                            requestName,
                            exceptionType,
                            bodyText,
                            traceId),
                        cancellationToken);

                    outcomes.Add(outcome);
                }
            }
        }

        return outcomes;
    }

    public async Task<(EvalRunReport Report, IncidentIngestOutcome? UxIncident)> IngestEvalReportAsync(
        EvalReportSubmission submission,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(submission);

        var now = DateTimeOffset.UtcNow;
        var scenarios = submission.Scenarios.ToList();
        var total = scenarios.Count;
        var passed = scenarios.Count(s => s.Passed);
        var resourceFirstRate = total == 0 ? 1d : (double)scenarios.Count(s => s.ReadResourceBeforeWrite) / total;
        var totalErrors = scenarios.Sum(s => s.ErrorResponsesReceived);
        var totalRecovered = scenarios.Sum(s => s.RecoveredInOneTurn);
        var selfCorrectionRate = totalErrors == 0 ? 1d : (double)totalRecovered / totalErrors;
        var totalToolCalls = scenarios.Sum(s => s.ToolCalls);
        var confusedCalls = scenarios.Sum(s => s.ConfusedCalls);

        var report = new EvalRunReport(
            submission.Repository,
            submission.TargetEnvironmentUrl,
            submission.ModelName,
            total,
            passed,
            resourceFirstRate,
            selfCorrectionRate,
            totalToolCalls,
            confusedCalls,
            submission.TotalTokens,
            submission.SummaryMarkdown,
            now);

        foreach (var s in scenarios)
        {
            report.AddScenario(new EvalScenarioResult(
                report.Id,
                s.ScenarioName,
                s.Passed,
                s.ReadResourceBeforeWrite,
                s.ToolCalls,
                s.ErrorResponsesReceived,
                s.RecoveredInOneTurn,
                s.ConfusedCalls,
                s.FailureReason));
        }

        dbContext.EvalRunReports.Add(report);
        await dbContext.SaveChangesAsync(cancellationToken);

        IncidentIngestOutcome? uxIncident = null;
        if (report.TaskCompletionRate < policyOptions.Value.MinEvalCompletionRate || confusedCalls > 0)
        {
            var failedNames = string.Join(", ", scenarios.Where(s => !s.Passed).Select(s => s.ScenarioName));
            var failureSummary = string.Create(
                CultureInfo.InvariantCulture,
                $"Eval MCP ({submission.ModelName}): {passed}/{total} escenarios superados ({report.TaskCompletionRate:P0}), " +
                $"Resource-First={report.ResourceFirstRate:P0}, Autocorrección={report.SelfCorrectionRate:P0}, ConfusedCalls={confusedCalls}. " +
                $"Fallos: {failedNames}");

            uxIncident = await IngestIncidentAsync(
                new IncidentIngestInput(
                    submission.Repository,
                    IncidentSource.McpSimulator,
                    "McpSimulator",
                    string.IsNullOrWhiteSpace(failedNames) ? "McpUxFriction" : failedNames,
                    "McpAgentUxRegression",
                    failureSummary,
                    TraceId: null,
                    ExtraContext: submission.SummaryMarkdown),
                cancellationToken);
        }

        return (report, uxIncident);
    }

    private async Task<string> RunLightweightTriageAsync(IncidentIngestInput input, CancellationToken cancellationToken)
    {
        try
        {
            using var client = chatClientFactory.Create(llmOptions.Value.SentinelModel, new TokenBudgetTracker(4_000));
            var prompt =
                $"Briefly analyze this incident and suggest the likely root cause plus a recommended regression test:\n" +
                $"- Repository: {input.Repository}\n- Service: {input.ServiceName}\n- Operation: {input.RequestName}\n" +
                $"- Error type: {input.ExceptionType}\n- Details: {input.RawErrorMessage}\n- TraceId: {input.TraceId ?? "N/A"}";

            var response = await client.GetResponseAsync(
                [
                    new ChatMessage(ChatRole.System, "You are a concise SRE engineer. Reply in plain English in at most 4 lines."),
                    new ChatMessage(ChatRole.User, prompt),
                ],
                cancellationToken: cancellationToken);

            return response.Text ?? input.RawErrorMessage;
        }
        catch
        {
            return input.RawErrorMessage;
        }
    }

    private static string BuildIssueBody(IncidentIngestInput input, string signature, string triageHypothesis) =>
        $"""
        ### Incidente detectado automáticamente por `agentic-ops-harness` (Centinela)

        - **Firma (deduplicación):** `{signature}`
        - **Origen:** `{input.Source}`
        - **Servicio:** `{input.ServiceName}`
        - **Operación:** `{input.RequestName}`
        - **Excepción / Tipo:** `{input.ExceptionType}`
        - **TraceId OTel:** `{input.TraceId ?? "N/A"}`

        #### Error original
        ```text
        {input.RawErrorMessage}
        ```

        #### Diagnóstico preliminar (Triage)
        {triageHypothesis}

        {(string.IsNullOrWhiteSpace(input.ExtraContext) ? string.Empty : $"#### Contexto adicional\n{input.ExtraContext}\n")}
        ---
        _Para autorizar que el Implementador abra una PR TDD, añade la etiqueta `ai-fix` o apruébalo en el Dashboard._
        """;

    private static string? ExtractResourceAttribute(JsonElement resourceSpan, string key)
    {
        if (!resourceSpan.TryGetProperty("resource", out var resource) ||
            !resource.TryGetProperty("attributes", out var attrs) ||
            attrs.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        return FindAttributeValue(attrs, key);
    }

    private static string? ExtractSpanAttribute(JsonElement span, string key)
    {
        if (!span.TryGetProperty("attributes", out var attrs) || attrs.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        return FindAttributeValue(attrs, key);
    }

    private static string? FindAttributeValue(JsonElement attributesArray, string key)
    {
        foreach (var attr in attributesArray.EnumerateArray())
        {
            if (attr.TryGetProperty("key", out var k) &&
                string.Equals(k.GetString(), key, StringComparison.OrdinalIgnoreCase) &&
                attr.TryGetProperty("value", out var v))
            {
                if (v.TryGetProperty("stringValue", out var sv))
                {
                    return sv.GetString();
                }

                if (v.TryGetProperty("intValue", out var iv))
                {
                    return iv.ToString();
                }
            }
        }

        return null;
    }
}
