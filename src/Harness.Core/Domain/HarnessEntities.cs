namespace Harness.Core.Domain;

public enum IncidentSource
{
    Otlp = 0,
    GitHubCi = 1,
    McpSimulator = 2,
}

public enum IncidentStatus
{
    Open = 0,
    IssueCreated = 1,
    Resolved = 2,
}

public enum AgentRunMode
{
    Feature = 0,
    BugTdd = 1,
}

public enum AgentRunStatus
{
    Queued = 0,
    Dispatched = 1,
    Running = 2,
    WaitingHumanReview = 3,
    Merged = 4,
    NeedsHuman = 5,
    BlockedByPolicy = 6,
}

public sealed class Incident
{
    private Incident()
    {
    }

    public Incident(
        string repository,
        string signature,
        IncidentSource source,
        string serviceName,
        string requestName,
        string exceptionType,
        string title,
        string summary,
        string? sampleTraceId,
        DateTimeOffset now,
        TimeSpan cooldown)
    {
        Id = Guid.NewGuid();
        Repository = repository.Trim();
        Signature = signature;
        Source = source;
        ServiceName = serviceName.Trim();
        RequestName = requestName.Trim();
        ExceptionType = exceptionType.Trim();
        Title = title.Trim();
        Summary = summary.Trim();
        SampleTraceId = string.IsNullOrWhiteSpace(sampleTraceId) ? null : sampleTraceId.Trim();
        Status = IncidentStatus.Open;
        OccurrenceCount = 1;
        FirstSeenAtUtc = now;
        LastSeenAtUtc = now;
        CooldownUntilUtc = now.Add(cooldown);
    }

    public Guid Id { get; private set; }
    public string Repository { get; private set; } = string.Empty;
    public string Signature { get; private set; } = string.Empty;
    public IncidentSource Source { get; private set; }
    public string ServiceName { get; private set; } = string.Empty;
    public string RequestName { get; private set; } = string.Empty;
    public string ExceptionType { get; private set; } = string.Empty;
    public string Title { get; private set; } = string.Empty;
    public string Summary { get; private set; } = string.Empty;
    public string? SampleTraceId { get; private set; }
    public IncidentStatus Status { get; private set; }
    public int OccurrenceCount { get; private set; }
    public int? GitHubIssueNumber { get; private set; }
    public DateTimeOffset FirstSeenAtUtc { get; private set; }
    public DateTimeOffset LastSeenAtUtc { get; private set; }
    public DateTimeOffset CooldownUntilUtc { get; private set; }

    public void RecordOccurrence(string? traceId, DateTimeOffset now, TimeSpan cooldown)
    {
        OccurrenceCount++;
        LastSeenAtUtc = now;
        CooldownUntilUtc = now.Add(cooldown);
        if (!string.IsNullOrWhiteSpace(traceId))
        {
            SampleTraceId = traceId.Trim();
        }
    }

    public void AttachGitHubIssue(int issueNumber)
    {
        GitHubIssueNumber = issueNumber;
        Status = IncidentStatus.IssueCreated;
    }

    public void MarkResolved() => Status = IncidentStatus.Resolved;
}

public sealed class AgentRun
{
    private AgentRun()
    {
    }

    public AgentRun(
        string repository,
        int issueNumber,
        AgentRunMode mode,
        string triggeredBy,
        string modelUsed,
        int tokenBudget,
        int maxIterations,
        DateTimeOffset now)
    {
        Id = Guid.NewGuid();
        Repository = repository.Trim();
        IssueNumber = issueNumber;
        Mode = mode;
        TriggeredBy = triggeredBy.Trim();
        ModelUsed = modelUsed.Trim();
        TokenBudget = tokenBudget;
        MaxIterations = maxIterations;
        Status = AgentRunStatus.Queued;
        CreatedAtUtc = now;
    }

    public Guid Id { get; private set; }
    public string Repository { get; private set; } = string.Empty;
    public int IssueNumber { get; private set; }
    public AgentRunMode Mode { get; private set; }
    public string TriggeredBy { get; private set; } = string.Empty;
    public AgentRunStatus Status { get; private set; }
    public string? BranchName { get; private set; }
    public int? PullRequestNumber { get; private set; }
    public string ModelUsed { get; private set; } = string.Empty;
    public int TokenBudget { get; private set; }
    public int MaxIterations { get; private set; }
    public int PromptTokens { get; private set; }
    public int CompletionTokens { get; private set; }
    public int IterationsUsed { get; private set; }
    public string? DiagnosticSummary { get; private set; }
    public DateTimeOffset CreatedAtUtc { get; private set; }
    public DateTimeOffset? CompletedAtUtc { get; private set; }

    public void MarkDispatched() => Status = AgentRunStatus.Dispatched;

    public void MarkBlocked(string reason, DateTimeOffset now)
    {
        Status = AgentRunStatus.BlockedByPolicy;
        DiagnosticSummary = reason;
        CompletedAtUtc = now;
    }

    public void Complete(
        AgentRunStatus finalStatus,
        string? branchName,
        int? pullRequestNumber,
        int promptTokens,
        int completionTokens,
        int iterationsUsed,
        string? diagnosticSummary,
        DateTimeOffset now)
    {
        Status = finalStatus;
        BranchName = branchName;
        PullRequestNumber = pullRequestNumber;
        PromptTokens = promptTokens;
        CompletionTokens = completionTokens;
        IterationsUsed = iterationsUsed;
        DiagnosticSummary = diagnosticSummary;
        CompletedAtUtc = now;
    }

    public void MarkMerged(DateTimeOffset now)
    {
        Status = AgentRunStatus.Merged;
        CompletedAtUtc ??= now;
    }
}

public sealed class EvalRunReport
{
    private readonly List<EvalScenarioResult> _scenarios = [];

    private EvalRunReport()
    {
    }

    public EvalRunReport(
        string repository,
        string targetEnvironmentUrl,
        string modelName,
        int totalScenarios,
        int passedScenarios,
        double resourceFirstRate,
        double selfCorrectionRate,
        int totalToolCalls,
        int confusedToolCalls,
        int totalTokens,
        string summaryMarkdown,
        DateTimeOffset now)
    {
        Id = Guid.NewGuid();
        Repository = repository.Trim();
        TargetEnvironmentUrl = targetEnvironmentUrl.Trim();
        ModelName = modelName.Trim();
        TotalScenarios = totalScenarios;
        PassedScenarios = passedScenarios;
        TaskCompletionRate = totalScenarios == 0 ? 0d : Math.Round((double)passedScenarios / totalScenarios, 4);
        ResourceFirstRate = Math.Round(resourceFirstRate, 4);
        SelfCorrectionRate = Math.Round(selfCorrectionRate, 4);
        TotalToolCalls = totalToolCalls;
        ConfusedToolCalls = confusedToolCalls;
        TotalTokens = totalTokens;
        SummaryMarkdown = summaryMarkdown;
        CreatedAtUtc = now;
    }

    public Guid Id { get; private set; }
    public string Repository { get; private set; } = string.Empty;
    public string TargetEnvironmentUrl { get; private set; } = string.Empty;
    public string ModelName { get; private set; } = string.Empty;
    public int TotalScenarios { get; private set; }
    public int PassedScenarios { get; private set; }
    public double TaskCompletionRate { get; private set; }
    public double ResourceFirstRate { get; private set; }
    public double SelfCorrectionRate { get; private set; }
    public int TotalToolCalls { get; private set; }
    public int ConfusedToolCalls { get; private set; }
    public int TotalTokens { get; private set; }
    public string SummaryMarkdown { get; private set; } = string.Empty;
    public DateTimeOffset CreatedAtUtc { get; private set; }

    public IReadOnlyCollection<EvalScenarioResult> Scenarios => _scenarios.AsReadOnly();

    public void AddScenario(EvalScenarioResult scenario) => _scenarios.Add(scenario);
}

public sealed class EvalScenarioResult
{
    private EvalScenarioResult()
    {
    }

    public EvalScenarioResult(
        Guid evalRunReportId,
        string scenarioName,
        bool passed,
        bool readResourceBeforeWrite,
        int toolCalls,
        int errorResponsesReceived,
        int recoveredInOneTurn,
        int confusedCalls,
        string? failureReason)
    {
        Id = Guid.NewGuid();
        EvalRunReportId = evalRunReportId;
        ScenarioName = scenarioName.Trim();
        Passed = passed;
        ReadResourceBeforeWrite = readResourceBeforeWrite;
        ToolCalls = toolCalls;
        ErrorResponsesReceived = errorResponsesReceived;
        RecoveredInOneTurn = recoveredInOneTurn;
        ConfusedCalls = confusedCalls;
        FailureReason = failureReason;
    }

    public Guid Id { get; private set; }
    public Guid EvalRunReportId { get; private set; }
    public string ScenarioName { get; private set; } = string.Empty;
    public bool Passed { get; private set; }
    public bool ReadResourceBeforeWrite { get; private set; }
    public int ToolCalls { get; private set; }
    public int ErrorResponsesReceived { get; private set; }
    public int RecoveredInOneTurn { get; private set; }
    public int ConfusedCalls { get; private set; }
    public string? FailureReason { get; private set; }
}

public sealed class ControlPlaneState
{
    public const int SingletonId = 1;

    public int Id { get; set; } = SingletonId;
    public bool KillSwitchEnabled { get; set; }
    public string? KillSwitchReason { get; set; }
    public string UpdatedBy { get; set; } = "system";
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
}
