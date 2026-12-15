using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Harness.AI;
using Harness.Core.Domain;
using Harness.Core.Policies;
using Harness.GitHub;
using Implementer.Cli;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

var parsed = ParseArgs(args);

var repo = parsed.GetValueOrDefault("repo") ?? throw new InvalidOperationException("Falta parámetro --repo <owner/repo>.");
var issueNumber = int.Parse(
    parsed.GetValueOrDefault("issue") ?? throw new InvalidOperationException("Falta parámetro --issue <numero>."),
    CultureInfo.InvariantCulture);
var modeRaw = parsed.GetValueOrDefault("mode") ?? "FEATURE";
var mode = string.Equals(modeRaw, "BUG_TDD", StringComparison.OrdinalIgnoreCase)
    ? AgentRunMode.BugTdd
    : AgentRunMode.Feature;
var runId = Guid.TryParse(parsed.GetValueOrDefault("run-id"), out var parsedRunId) ? parsedRunId : Guid.NewGuid();
var workspace = parsed.GetValueOrDefault("workspace") ?? Directory.GetCurrentDirectory();
var maxIterations = int.TryParse(parsed.GetValueOrDefault("max-iterations"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var mi)
    ? mi
    : 5;
var tokenBudget = int.TryParse(parsed.GetValueOrDefault("token-budget"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var tb)
    ? tb
    : 120_000;
var verifyCmd = parsed.GetValueOrDefault("verify-cmd")
    ?? Environment.GetEnvironmentVariable("IMPLEMENTER_VERIFY_CMD")
    ?? "dotnet build && dotnet test --filter \"Category=Unit|Category=Architecture\"";
var baseBranch = parsed.GetValueOrDefault("base-branch") ?? "main";
var dryRun = string.Equals(parsed.GetValueOrDefault("dry-run"), "true", StringComparison.OrdinalIgnoreCase);

var provider = parsed.GetValueOrDefault("provider") ?? Environment.GetEnvironmentVariable("LLM_PROVIDER") ?? "Mock";
var llmBaseUrl = parsed.GetValueOrDefault("base-url") ?? Environment.GetEnvironmentVariable("LLM_BASE_URL") ?? "https://api.openai.com/v1";
var llmApiKey = parsed.GetValueOrDefault("api-key") ?? Environment.GetEnvironmentVariable("LLM_API_KEY") ?? string.Empty;
var model = parsed.GetValueOrDefault("model") ?? Environment.GetEnvironmentVariable("LLM_IMPLEMENTER_MODEL") ?? "gpt-4.1";
var reasoningEffort = parsed.GetValueOrDefault("reasoning-effort") ?? Environment.GetEnvironmentVariable("LLM_REASONING_EFFORT");
var gitHubToken = Environment.GetEnvironmentVariable("GITHUB_TOKEN") ?? string.Empty;
var controlPlaneUrl = parsed.GetValueOrDefault("control-plane") ?? Environment.GetEnvironmentVariable("CONTROL_PLANE_URL");
var ingestToken = parsed.GetValueOrDefault("ingest-token") ?? Environment.GetEnvironmentVariable("CONTROL_PLANE_INGEST_TOKEN") ?? string.Empty;

using var sharedHttp = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
var llmOptions = Options.Create(new LlmProviderOptions
{
    Provider = provider,
    BaseUrl = llmBaseUrl,
    ApiKey = llmApiKey,
    ImplementerModel = model,
    ReasoningEffort = reasoningEffort,
    MaxTokensPerRun = tokenBudget,
});

var ghOptions = Options.Create(new GitHubOptions
{
    Token = gitHubToken,
});

var chatFactory = new ConfiguredChatClientFactory(llmOptions, new SingleHttpClientFactory(sharedHttp));
var gitHubGateway = new RestGitHubGateway(sharedHttp, ghOptions, NullLogger<RestGitHubGateway>.Instance);
var runner = new ImplementerRunner(chatFactory, gitHubGateway, new PolicyOptions());

var runOptions = new ImplementerRunOptions(
    repo,
    issueNumber,
    mode,
    runId,
    workspace,
    model,
    maxIterations,
    tokenBudget,
    verifyCmd,
    baseBranch,
    dryRun);

ImplementerRunResult result;
try
{
    result = await runner.ExecuteAsync(runOptions);
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Implementer falló con excepción no controlada: {ex}");
    result = new ImplementerRunResult(
        AgentRunStatus.NeedsHuman,
        null,
        null,
        0,
        0,
        0,
        $"Error inesperado en Implementer.Cli ({ex.GetType().Name}): {ex.Message}",
        []);
}

Console.WriteLine($"Implementer finalizado -> Status={result.FinalStatus}, PR={result.PullRequestNumber?.ToString(CultureInfo.InvariantCulture) ?? "N/A"}, Tokens={result.PromptTokens}/{result.CompletionTokens}");
Console.WriteLine(result.DiagnosticSummary);

if (!string.IsNullOrWhiteSpace(controlPlaneUrl))
{
    var callbackUri = new Uri(new Uri(controlPlaneUrl), $"/api/runs/{runId:D}/complete");
    var body = new
    {
        finalStatus = result.FinalStatus.ToString(),
        branchName = result.BranchName,
        pullRequestNumber = result.PullRequestNumber,
        promptTokens = result.PromptTokens,
        completionTokens = result.CompletionTokens,
        iterationsUsed = result.IterationsUsed,
        diagnosticSummary = result.DiagnosticSummary,
    };

    using var req = new HttpRequestMessage(HttpMethod.Post, callbackUri)
    {
        Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
    };
    if (!string.IsNullOrWhiteSpace(ingestToken))
    {
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ingestToken);
    }

    try
    {
        using var resp = await sharedHttp.SendAsync(req);
        Console.WriteLine($"Callback enviado a ControlPlane ({callbackUri}): HTTP {(int)resp.StatusCode}");
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"No se pudo enviar callback a ControlPlane ({callbackUri}): {ex.Message}");
    }
}

return result.FinalStatus == AgentRunStatus.WaitingHumanReview ? 0 : 1;

static Dictionary<string, string> ParseArgs(string[] rawArgs)
{
    var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    for (var i = 0; i < rawArgs.Length; i++)
    {
        var arg = rawArgs[i];
        if (!arg.StartsWith("--", StringComparison.Ordinal))
        {
            continue;
        }

        var key = arg[2..];
        if (i + 1 < rawArgs.Length && !rawArgs[i + 1].StartsWith("--", StringComparison.Ordinal))
        {
            dict[key] = rawArgs[++i];
        }
        else
        {
            dict[key] = "true";
        }
    }

    return dict;
}

namespace Implementer.Cli
{
    internal sealed class SingleHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }
}
