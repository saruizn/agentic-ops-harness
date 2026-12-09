namespace Harness.Core.Scenarios;

public sealed class McpEvalScenario
{
    public string Name { get; set; } = string.Empty;
    public string Repository { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public int MaxTurns { get; set; } = 12;
    public bool ExpectResourceReadBeforeWrite { get; set; } = true;
    public bool ExpectErrorRecovery { get; set; }
    public List<EvalActorConfig> Actors { get; } = [];
    public List<EvalStepConfig> Steps { get; } = [];
    public List<EvalAssertionConfig> Assertions { get; } = [];
}

public sealed class EvalActorConfig
{
    public string Key { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string? Email { get; set; }
    public string? TokenEnvVar { get; set; }
}

public sealed class EvalStepConfig
{
    public string Actor { get; set; } = string.Empty;
    public string Prompt { get; set; } = string.Empty;
    public string? ExpectedErrorCode { get; set; }
}

public sealed class EvalAssertionConfig
{
    public string Actor { get; set; } = string.Empty;
    public string ResourceUri { get; set; } = string.Empty;
    public string JsonPath { get; set; } = string.Empty;
    public string Operator { get; set; } = "equals";
    public string Expected { get; set; } = string.Empty;
}
