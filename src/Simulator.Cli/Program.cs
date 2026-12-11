using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Harness.AI;
using Microsoft.Extensions.Options;
using Simulator.Cli;

var parsed = ParseArgs(args);

var target = parsed.GetValueOrDefault("target")
    ?? Environment.GetEnvironmentVariable("SIMULATOR_TARGET_URL")
    ?? "http://localhost:8080";
var scenariosPath = parsed.GetValueOrDefault("scenarios")
    ?? Environment.GetEnvironmentVariable("SIMULATOR_SCENARIOS_PATH")
    ?? "scenarios";
var provider = parsed.GetValueOrDefault("provider")
    ?? Environment.GetEnvironmentVariable("LLM_PROVIDER")
    ?? "Mock";
var baseUrl = parsed.GetValueOrDefault("base-url")
    ?? Environment.GetEnvironmentVariable("LLM_BASE_URL")
    ?? "https://api.openai.com/v1";
var apiKey = parsed.GetValueOrDefault("api-key")
    ?? Environment.GetEnvironmentVariable("LLM_API_KEY")
    ?? string.Empty;
var model = parsed.GetValueOrDefault("model")
    ?? Environment.GetEnvironmentVariable("LLM_SIMULATOR_MODEL")
    ?? "gpt-4.1-mini";
var reasoningEffort = parsed.GetValueOrDefault("reasoning-effort")
    ?? Environment.GetEnvironmentVariable("LLM_REASONING_EFFORT");
var controlPlaneUrl = parsed.GetValueOrDefault("control-plane")
    ?? Environment.GetEnvironmentVariable("CONTROL_PLANE_URL");
var ingestToken = parsed.GetValueOrDefault("ingest-token")
    ?? Environment.GetEnvironmentVariable("CONTROL_PLANE_INGEST_TOKEN")
    ?? string.Empty;
var outputMarkdown = parsed.GetValueOrDefault("output-markdown");
var outputTelemetry = parsed.GetValueOrDefault("output-telemetry");
var tokenBudget = int.TryParse(parsed.GetValueOrDefault("token-budget"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var tb)
    ? tb
    : 40_000;

var scenarios = ScenarioLoader.LoadFromPath(scenariosPath);
Console.WriteLine($"Cargados {scenarios.Count} escenario(s) desde '{scenariosPath}'. Target: {target} | Provider: {provider} | Model: {model}");

var llmOptions = Options.Create(new LlmProviderOptions
{
    Provider = provider,
    BaseUrl = baseUrl,
    ApiKey = apiKey,
    SimulatorModel = model,
    ReasoningEffort = reasoningEffort,
});

using var sharedHttp = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
var chatFactory = new ConfiguredChatClientFactory(llmOptions, new SimpleHttpClientFactory(sharedHttp));
var runner = new McpSimulatorRunner(chatFactory);

var suiteOutcome = await runner.RunSuiteAsync(new Uri(target), scenarios, model, tokenBudget);

Console.WriteLine();
Console.WriteLine(suiteOutcome.SummaryMarkdown);

if (!string.IsNullOrWhiteSpace(outputMarkdown))
{
    var dir = Path.GetDirectoryName(outputMarkdown);
    if (!string.IsNullOrWhiteSpace(dir))
    {
        Directory.CreateDirectory(dir);
    }

    await File.WriteAllTextAsync(outputMarkdown, suiteOutcome.SummaryMarkdown);
}

if (!string.IsNullOrWhiteSpace(outputTelemetry))
{
    var dir = Path.GetDirectoryName(outputTelemetry);
    if (!string.IsNullOrWhiteSpace(dir))
    {
        Directory.CreateDirectory(dir);
    }

    var telemetryJson = JsonSerializer.Serialize(suiteOutcome, SimulatorJson.Indented);
    await File.WriteAllTextAsync(outputTelemetry, telemetryJson);
    Console.WriteLine($"Telemetría detallada guardada en '{outputTelemetry}'.");
}

if (!string.IsNullOrWhiteSpace(controlPlaneUrl))
{
    var reportPayload = new
    {
        repository = suiteOutcome.Repository,
        targetEnvironmentUrl = suiteOutcome.TargetUrl,
        modelName = suiteOutcome.ModelName,
        totalTokens = suiteOutcome.TotalTokens,
        summaryMarkdown = suiteOutcome.SummaryMarkdown,
        scenarios = suiteOutcome.Scenarios.Select(s => new
        {
            scenarioName = s.ScenarioName,
            passed = s.Passed,
            readResourceBeforeWrite = s.ReadResourceBeforeWrite,
            toolCalls = s.ToolCalls,
            errorResponsesReceived = s.ErrorResponsesReceived,
            recoveredInOneTurn = s.RecoveredInOneTurn,
            confusedCalls = s.ConfusedCalls,
            failureReason = s.FailureReason,
        }).ToArray(),
    };

    var endpoint = new Uri(new Uri(controlPlaneUrl), "/api/evals/reports");
    using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
    {
        Content = new StringContent(JsonSerializer.Serialize(reportPayload), Encoding.UTF8, "application/json"),
    };
    if (!string.IsNullOrWhiteSpace(ingestToken))
    {
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ingestToken);
    }

    using var resp = await sharedHttp.SendAsync(req);
    Console.WriteLine($"Reporte enviado a ControlPlane ({endpoint}): HTTP {(int)resp.StatusCode}");
}

var failedCount = suiteOutcome.Scenarios.Count(s => !s.Passed);
return failedCount == 0 ? 0 : 1;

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

namespace Simulator.Cli
{
    internal static class SimulatorJson
    {
        public static readonly JsonSerializerOptions Indented = new(JsonSerializerDefaults.Web)
        {
            WriteIndented = true,
        };
    }

    internal sealed class SimpleHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }
}
