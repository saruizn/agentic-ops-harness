namespace ControlPlane.Host.Contracts;

public sealed record KillSwitchUpdateRequest(bool Enabled, string? Reason, string? UpdatedBy);

public sealed record ApproveIncidentFixRequest(string? Approver);

public sealed record DashboardSnapshot(
    ControlPlaneStateDto State,
    int RunsToday,
    int DailyRunLimit,
    IReadOnlyCollection<IncidentDto> Incidents,
    IReadOnlyCollection<AgentRunDto> Runs,
    IReadOnlyCollection<EvalRunReportDto> EvalReports);

public sealed record ControlPlaneStateDto(
    bool KillSwitchEnabled,
    string? KillSwitchReason,
    string UpdatedBy,
    DateTimeOffset UpdatedAtUtc);

public sealed record IncidentDto(
    Guid Id,
    string Repository,
    string Source,
    string ServiceName,
    string RequestName,
    string ExceptionType,
    string Title,
    string Status,
    int OccurrenceCount,
    int? GitHubIssueNumber,
    string? SampleTraceId,
    DateTimeOffset FirstSeenAtUtc,
    DateTimeOffset LastSeenAtUtc);

public sealed record AgentRunDto(
    Guid Id,
    string Repository,
    int IssueNumber,
    string Mode,
    string Status,
    string TriggeredBy,
    string ModelUsed,
    string? BranchName,
    int? PullRequestNumber,
    int PromptTokens,
    int CompletionTokens,
    int IterationsUsed,
    string? DiagnosticSummary,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? CompletedAtUtc);

public sealed record EvalRunReportDto(
    Guid Id,
    string Repository,
    string TargetEnvironmentUrl,
    string ModelName,
    int TotalScenarios,
    int PassedScenarios,
    double TaskCompletionRate,
    double ResourceFirstRate,
    double SelfCorrectionRate,
    int TotalToolCalls,
    int ConfusedToolCalls,
    int TotalTokens,
    DateTimeOffset CreatedAtUtc);
