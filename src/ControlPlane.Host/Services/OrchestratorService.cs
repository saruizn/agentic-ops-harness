using ControlPlane.Host.Persistence;
using Harness.AI;
using Harness.Core.Domain;
using Harness.Core.Policies;
using Harness.GitHub;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace ControlPlane.Host.Services;

public sealed record DispatchAttemptOutcome(
    Guid RunId,
    PolicyDecision Decision,
    AgentRunStatus RunStatus);

public sealed record RunCompletionRequest(
    string FinalStatus,
    string? BranchName,
    int? PullRequestNumber,
    int PromptTokens,
    int CompletionTokens,
    int IterationsUsed,
    string? DiagnosticSummary);

public sealed class OrchestratorService(
    HarnessDbContext dbContext,
    IGitHubGateway gitHubGateway,
    IOptions<PolicyOptions> policyOptions,
    IOptions<LlmProviderOptions> llmOptions)
{
    public async Task<ControlPlaneState> GetOrCreateStateAsync(CancellationToken cancellationToken = default)
    {
        var state = await dbContext.ControlPlaneStates.FirstOrDefaultAsync(
            x => x.Id == ControlPlaneState.SingletonId,
            cancellationToken);

        if (state is null)
        {
            state = new ControlPlaneState
            {
                Id = ControlPlaneState.SingletonId,
                KillSwitchEnabled = false,
                UpdatedBy = "system",
                UpdatedAtUtc = DateTimeOffset.UtcNow,
            };
            dbContext.ControlPlaneStates.Add(state);
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        return state;
    }

    public async Task<ControlPlaneState> SetKillSwitchAsync(
        bool enabled,
        string? reason,
        string updatedBy,
        CancellationToken cancellationToken = default)
    {
        var state = await GetOrCreateStateAsync(cancellationToken);
        state.KillSwitchEnabled = enabled;
        state.KillSwitchReason = reason;
        state.UpdatedBy = string.IsNullOrWhiteSpace(updatedBy) ? "human" : updatedBy.Trim();
        state.UpdatedAtUtc = DateTimeOffset.UtcNow;
        await dbContext.SaveChangesAsync(cancellationToken);
        return state;
    }

    private static readonly SemaphoreSlim DispatchGate = new(1, 1);
    private static readonly TimeSpan StaleRunThreshold = TimeSpan.FromMinutes(45);

    public async Task<DispatchAttemptOutcome> TryDispatchImplementerAsync(
        string repository,
        int issueNumber,
        string triggerLabel,
        string triggeredByActor,
        CancellationToken cancellationToken = default)
    {
        await DispatchGate.WaitAsync(cancellationToken);
        try
        {
            var now = DateTimeOffset.UtcNow;
            var state = await GetOrCreateStateAsync(cancellationToken);
            var startOfDay = new DateTimeOffset(now.Year, now.Month, now.Day, 0, 0, 0, TimeSpan.Zero);

            // Auto-expire stuck runs older than StaleRunThreshold so crashed/timed-out jobs cannot permanently deadlock an issue.
            var staleCutoff = now - StaleRunThreshold;
            var staleRuns = await dbContext.AgentRuns
                .Where(r => r.Repository == repository &&
                            r.IssueNumber == issueNumber &&
                            (r.Status == AgentRunStatus.Queued ||
                             r.Status == AgentRunStatus.Dispatched ||
                             r.Status == AgentRunStatus.Running) &&
                            r.CreatedAtUtc < staleCutoff)
                .ToListAsync(cancellationToken);

            if (staleRuns.Count > 0)
            {
                foreach (var stale in staleRuns)
                {
                    stale.Complete(
                        AgentRunStatus.NeedsHuman,
                        stale.BranchName,
                        stale.PullRequestNumber,
                        stale.PromptTokens,
                        stale.CompletionTokens,
                        stale.IterationsUsed,
                        "Ejecución expirada automáticamente tras superar el umbral de 45 minutos sin callback.",
                        now);
                }

                await dbContext.SaveChangesAsync(cancellationToken);
            }

            var runsToday = await dbContext.AgentRuns
                .AsNoTracking()
                .CountAsync(
                    r => r.CreatedAtUtc >= startOfDay && r.Status != AgentRunStatus.BlockedByPolicy,
                    cancellationToken);

            var decision = PolicyGateEvaluator.EvaluateDispatch(
                policyOptions.Value,
                repository,
                triggeredByActor,
                triggerLabel,
                state.KillSwitchEnabled,
                runsToday);

            if (decision.IsAllowed)
            {
                var hasActiveRun = await dbContext.AgentRuns
                    .AsNoTracking()
                    .AnyAsync(
                        r => r.Repository == repository &&
                             r.IssueNumber == issueNumber &&
                             (r.Status == AgentRunStatus.Queued ||
                              r.Status == AgentRunStatus.Dispatched ||
                              r.Status == AgentRunStatus.Running),
                        cancellationToken);

                if (hasActiveRun)
                {
                    decision = PolicyDecision.Deny(
                        "ACTIVE_RUN_ALREADY_EXISTS",
                        $"Ya existe una ejecución activa para '{repository}#{issueNumber}'. Se evita un despacho duplicado.");
                }
            }

            var mode = string.Equals(triggerLabel.Trim(), "ai-fix", StringComparison.OrdinalIgnoreCase)
                ? AgentRunMode.BugTdd
                : AgentRunMode.Feature;

            var run = new AgentRun(
                repository,
                issueNumber,
                mode,
                triggeredByActor,
                llmOptions.Value.ImplementerModel,
                policyOptions.Value.DefaultTokenBudget,
                policyOptions.Value.DefaultMaxIterations,
                now);

            if (!decision.IsAllowed)
            {
                run.MarkBlocked($"[{decision.Code}] {decision.Reason}", now);
                dbContext.AgentRuns.Add(run);
                await dbContext.SaveChangesAsync(cancellationToken);
                return new DispatchAttemptOutcome(run.Id, decision, run.Status);
            }

            dbContext.AgentRuns.Add(run);
            await dbContext.SaveChangesAsync(cancellationToken);

            try
            {
                await gitHubGateway.DispatchImplementerWorkflowAsync(
                    repository,
                    issueNumber,
                    mode == AgentRunMode.BugTdd ? "BUG_TDD" : "FEATURE",
                    run.Id,
                    run.MaxIterations,
                    run.TokenBudget,
                    cancellationToken);
            }
            catch (Exception ex)
            {
                run.Complete(
                    AgentRunStatus.NeedsHuman,
                    null,
                    null,
                    0,
                    0,
                    0,
                    $"Error al despachar workflow de GitHub Actions: {ex.Message}",
                    DateTimeOffset.UtcNow);
                await dbContext.SaveChangesAsync(cancellationToken);
                throw;
            }

            run.MarkDispatched();
            await dbContext.SaveChangesAsync(cancellationToken);

            return new DispatchAttemptOutcome(run.Id, decision, run.Status);
        }
        finally
        {
            DispatchGate.Release();
        }
    }

    public async Task<DispatchAttemptOutcome?> ApproveIncidentFixAsync(
        Guid incidentId,
        string approverActor,
        CancellationToken cancellationToken = default)
    {
        var incident = await dbContext.Incidents.FirstOrDefaultAsync(x => x.Id == incidentId, cancellationToken);
        if (incident is null || !incident.GitHubIssueNumber.HasValue)
        {
            return null;
        }

        var outcome = await TryDispatchImplementerAsync(
            incident.Repository,
            incident.GitHubIssueNumber.Value,
            "ai-fix",
            approverActor,
            cancellationToken);

        if (outcome.Decision.IsAllowed)
        {
            await gitHubGateway.AddLabelsAsync(
                incident.Repository,
                incident.GitHubIssueNumber.Value,
                ["ai-fix"],
                cancellationToken);
        }

        return outcome;
    }

    public async Task<AgentRun?> CompleteRunAsync(
        Guid runId,
        RunCompletionRequest request,
        CancellationToken cancellationToken = default)
    {
        var run = await dbContext.AgentRuns.FirstOrDefaultAsync(x => x.Id == runId, cancellationToken);
        if (run is null)
        {
            return null;
        }

        if (run.Status is AgentRunStatus.Merged or AgentRunStatus.BlockedByPolicy)
        {
            return run;
        }

        var status = Enum.TryParse<AgentRunStatus>(request.FinalStatus, ignoreCase: true, out var parsed) &&
                     Enum.IsDefined(parsed) &&
                     parsed is AgentRunStatus.WaitingHumanReview or AgentRunStatus.Merged or AgentRunStatus.NeedsHuman or AgentRunStatus.BlockedByPolicy
            ? parsed
            : AgentRunStatus.NeedsHuman;

        run.Complete(
            status,
            request.BranchName,
            request.PullRequestNumber,
            request.PromptTokens,
            request.CompletionTokens,
            request.IterationsUsed,
            request.DiagnosticSummary,
            DateTimeOffset.UtcNow);

        await dbContext.SaveChangesAsync(cancellationToken);
        return run;
    }

    public async Task MarkPullRequestMergedAsync(
        string repository,
        int pullRequestNumber,
        CancellationToken cancellationToken = default)
    {
        var run = await dbContext.AgentRuns.FirstOrDefaultAsync(
            x => x.Repository == repository && x.PullRequestNumber == pullRequestNumber,
            cancellationToken);

        if (run is not null)
        {
            run.MarkMerged(DateTimeOffset.UtcNow);
            var incident = await dbContext.Incidents.FirstOrDefaultAsync(
                i => i.Repository == repository && i.GitHubIssueNumber == run.IssueNumber,
                cancellationToken);
            incident?.MarkResolved();
            await dbContext.SaveChangesAsync(cancellationToken);
        }
    }
}
