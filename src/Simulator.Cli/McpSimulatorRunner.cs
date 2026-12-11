using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Harness.AI;
using Harness.Core.Scenarios;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Simulator.Cli;

public sealed record ScenarioExecutionOutcome(
    string ScenarioName,
    bool Passed,
    bool ReadResourceBeforeWrite,
    int ToolCalls,
    int ErrorResponsesReceived,
    int RecoveredInOneTurn,
    int ConfusedCalls,
    int TokensUsed,
    string? FailureReason,
    IReadOnlyList<string> Transcript);

public sealed record EvalSuiteOutcome(
    string Repository,
    string TargetUrl,
    string ModelName,
    int TotalTokens,
    IReadOnlyList<ScenarioExecutionOutcome> Scenarios,
    string SummaryMarkdown);

public sealed partial class McpSimulatorRunner(
    IChatClientFactory chatClientFactory,
    Func<EvalActorConfig, Uri, CancellationToken, Task<HttpClient>>? httpClientFactory = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [GeneratedRegex(@"\[(?<code>[A-Z0-9_]{3,})\]", RegexOptions.Compiled)]
    private static partial Regex ErrorCodeRegex();

    public async Task<EvalSuiteOutcome> RunSuiteAsync(
        Uri targetBaseUri,
        IReadOnlyList<McpEvalScenario> scenarios,
        string modelName,
        int tokenBudgetPerScenario = 40_000,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(targetBaseUri);
        ArgumentNullException.ThrowIfNull(scenarios);

        var results = new List<ScenarioExecutionOutcome>(scenarios.Count);
        var totalTokens = 0;

        foreach (var scenario in scenarios)
        {
            var outcome = await RunScenarioAsync(targetBaseUri, scenario, modelName, tokenBudgetPerScenario, cancellationToken);
            results.Add(outcome);
            totalTokens += outcome.TokensUsed;
        }

        var repository = scenarios.Count > 0 ? scenarios[0].Repository : "unknown/repository";
        var markdown = BuildSummaryMarkdown(repository, targetBaseUri.ToString(), modelName, results, totalTokens);
        return new EvalSuiteOutcome(repository, targetBaseUri.ToString(), modelName, totalTokens, results, markdown);
    }

    public async Task<ScenarioExecutionOutcome> RunScenarioAsync(
        Uri targetBaseUri,
        McpEvalScenario scenario,
        string modelName,
        int tokenBudget = 40_000,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(targetBaseUri);
        ArgumentNullException.ThrowIfNull(scenario);

        var transcript = new List<string>();
        var capturedVariables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var actorClients = new Dictionary<string, McpClient>(StringComparer.OrdinalIgnoreCase);

        var tracker = new TokenBudgetTracker(tokenBudget);
        var hasReadResource = false;
        var wroteBeforeReadingResource = false;
        var toolCalls = 0;
        var errorResponsesReceived = 0;
        var recoveredInOneTurn = 0;
        var confusedCalls = 0;
        var lastCallWasError = false;
        string? lastFailedCallFingerprint = null;

        try
        {
            foreach (var actor in scenario.Actors)
            {
                var httpClient = httpClientFactory is not null
                    ? await httpClientFactory(actor, targetBaseUri, cancellationToken)
                    : await CreateDefaultActorHttpClientAsync(actor, targetBaseUri, cancellationToken);

                var mcpUri = new Uri(targetBaseUri, "/mcp");
                var transport = new HttpClientTransport(
                    new HttpClientTransportOptions
                    {
                        Endpoint = mcpUri,
                        Name = $"simulator-{actor.Key}",
                    },
                    httpClient,
                    ownsHttpClient: true);

                actorClients[actor.Key] = await McpClient.CreateAsync(transport, cancellationToken: cancellationToken);
            }

            if (actorClients.Count == 0)
            {
                return new ScenarioExecutionOutcome(
                    scenario.Name,
                    Passed: false,
                    ReadResourceBeforeWrite: false,
                    ToolCalls: 0,
                    ErrorResponsesReceived: 0,
                    RecoveredInOneTurn: 0,
                    ConfusedCalls: 0,
                    TokensUsed: 0,
                    FailureReason: "El escenario no define ningún actor.",
                    Transcript: transcript);
            }

            using var llm = chatClientFactory.Create(modelName, tracker);
            var sharedHistory = new List<ChatMessage>
            {
                new(
                    ChatRole.System,
                    "Eres un agente usuario operando contra un servidor MCP real. " +
                    "Antes de ejecutar herramientas de escritura, lee los MCP Resources disponibles con list_mcp_resources / read_mcp_resource para obtener IDs y contexto real. " +
                    "Si una herramienta devuelve isError=true con un [ERROR_CODE], lee el motivo y corrige tu siguiente llamada."),
            };

            foreach (var step in scenario.Steps)
            {
                if (!actorClients.TryGetValue(step.Actor, out var actorMcp))
                {
                    return new ScenarioExecutionOutcome(
                        scenario.Name,
                        Passed: false,
                        ReadResourceBeforeWrite: hasReadResource && !wroteBeforeReadingResource,
                        ToolCalls: toolCalls,
                        ErrorResponsesReceived: errorResponsesReceived,
                        RecoveredInOneTurn: recoveredInOneTurn,
                        ConfusedCalls: confusedCalls,
                        TokensUsed: tracker.TotalTokens,
                        FailureReason: $"Actor '{step.Actor}' no encontrado en el escenario.",
                        Transcript: transcript);
                }

                var discoveredTools = await actorMcp.ListToolsAsync(cancellationToken: cancellationToken);
                var discoveredResources = await actorMcp.ListResourcesAsync(cancellationToken: cancellationToken);

                var toolsByName = discoveredTools.ToDictionary(t => t.Name, StringComparer.OrdinalIgnoreCase);
                var chatTools = new List<AITool>
                {
                    AIFunctionFactory.Create(
                        () => JsonSerializer.Serialize(discoveredResources.Select(r => new { r.Uri, r.Name, r.Description }), JsonOptions),
                        "list_mcp_resources",
                        "Lista los MCP Resources disponibles para lectura pasiva de contexto."),
                    AIFunctionFactory.Create(
                        (string uri) => uri,
                        "read_mcp_resource",
                        "Lee un MCP Resource por su URI (por ejemplo core://context/me)."),
                };
                chatTools.AddRange(discoveredTools);

                var resolvedPrompt = OracleEvaluator.ResolveTemplate(step.Prompt, capturedVariables);
                sharedHistory.Add(new ChatMessage(ChatRole.User, $"[Actor: {step.Actor}] {resolvedPrompt}"));
                transcript.Add($"USER ({step.Actor}): {resolvedPrompt}");

                var chatOptions = new ChatOptions
                {
                    ModelId = modelName,
                    Temperature = 0.1f,
                    Tools = chatTools,
                };

                var stepCompleted = false;
                for (var turn = 0; turn < scenario.MaxTurns; turn++)
                {
                    var response = await llm.GetResponseAsync(sharedHistory, chatOptions, cancellationToken);
                    var assistantMsg = response.Messages.LastOrDefault() ?? new ChatMessage(ChatRole.Assistant, response.Text ?? string.Empty);
                    sharedHistory.Add(assistantMsg);

                    var calls = assistantMsg.Contents.OfType<FunctionCallContent>().ToList();
                    if (calls.Count == 0)
                    {
                        transcript.Add($"AGENT ({step.Actor}): {assistantMsg.Text}");
                        stepCompleted = true;
                        break;
                    }

                    foreach (var call in calls)
                    {
                        string toolOutput;
                        if (string.Equals(call.Name, "list_mcp_resources", StringComparison.OrdinalIgnoreCase))
                        {
                            hasReadResource = true;
                            toolOutput = JsonSerializer.Serialize(
                                discoveredResources.Select(r => new { r.Uri, r.Name, r.Description }),
                                JsonOptions);
                            transcript.Add($"RESOURCE_LIST ({step.Actor}) -> {discoveredResources.Count} resources");
                        }
                        else if (string.Equals(call.Name, "read_mcp_resource", StringComparison.OrdinalIgnoreCase))
                        {
                            hasReadResource = true;
                            var uri = call.Arguments is not null && call.Arguments.TryGetValue("uri", out var u)
                                ? u?.ToString() ?? string.Empty
                                : string.Empty;
                            uri = OracleEvaluator.ResolveTemplate(uri, capturedVariables);
                            try
                            {
                                var res = await actorMcp.ReadResourceAsync(uri, cancellationToken: cancellationToken);
                                toolOutput = string.Join("\n", res.Contents.OfType<TextResourceContents>().Select(c => c.Text));
                                CaptureVariablesFromJson(toolOutput, capturedVariables);
                                transcript.Add($"RESOURCE_READ ({step.Actor}) {uri} -> OK");
                            }
                            catch (Exception ex)
                            {
                                toolOutput = $"[RESOURCE_READ_ERROR] {ex.Message}";
                                transcript.Add($"RESOURCE_READ ({step.Actor}) {uri} -> ERROR: {ex.Message}");
                            }
                        }
                        else if (toolsByName.ContainsKey(call.Name))
                        {
                            toolCalls++;
                            if (!hasReadResource)
                            {
                                wroteBeforeReadingResource = true;
                            }

                            var argsDict = ConvertArguments(call.Arguments, capturedVariables);
                            var callFingerprint = $"{call.Name}:{JsonSerializer.Serialize(argsDict, JsonOptions)}";

                            var mcpResult = await actorMcp.CallToolAsync(call.Name, argsDict, cancellationToken: cancellationToken);
                            var textBody = string.Join("\n", mcpResult.Content.OfType<TextContentBlock>().Select(b => b.Text));
                            CaptureVariablesFromJson(textBody, capturedVariables);
                            if (mcpResult.StructuredContent is JsonElement structured)
                            {
                                CaptureVariablesFromElement(structured, capturedVariables);
                            }

                            var isError = mcpResult.IsError == true;
                            if (isError)
                            {
                                errorResponsesReceived++;
                                if (string.Equals(lastFailedCallFingerprint, callFingerprint, StringComparison.Ordinal))
                                {
                                    confusedCalls++;
                                }

                                lastCallWasError = true;
                                lastFailedCallFingerprint = callFingerprint;
                                var errCodeMatch = ErrorCodeRegex().Match(textBody);
                                var errCode = errCodeMatch.Success ? errCodeMatch.Groups["code"].Value : "UNKNOWN_ERROR";
                                transcript.Add($"TOOL_CALL ({step.Actor}) {call.Name} -> isError=true [{errCode}]");
                                toolOutput = $"[isError=true] {textBody}";
                            }
                            else
                            {
                                if (lastCallWasError)
                                {
                                    recoveredInOneTurn++;
                                    lastCallWasError = false;
                                    lastFailedCallFingerprint = null;
                                }

                                transcript.Add($"TOOL_CALL ({step.Actor}) {call.Name} -> OK");
                                toolOutput = textBody;
                            }
                        }
                        else
                        {
                            confusedCalls++;
                            toolOutput = $"[UNKNOWN_TOOL] La herramienta '{call.Name}' no existe en el servidor MCP.";
                            transcript.Add($"TOOL_CALL ({step.Actor}) {call.Name} -> UNKNOWN_TOOL");
                        }

                        sharedHistory.Add(new ChatMessage(
                            ChatRole.Tool,
                            [new FunctionResultContent(call.CallId, toolOutput)]));
                    }
                }

                if (!stepCompleted)
                {
                    return new ScenarioExecutionOutcome(
                        scenario.Name,
                        Passed: false,
                        ReadResourceBeforeWrite: hasReadResource && !wroteBeforeReadingResource,
                        ToolCalls: toolCalls,
                        ErrorResponsesReceived: errorResponsesReceived,
                        RecoveredInOneTurn: recoveredInOneTurn,
                        ConfusedCalls: confusedCalls,
                        TokensUsed: tracker.TotalTokens,
                        FailureReason: $"El agente agotó MaxTurns ({scenario.MaxTurns}) en el paso del actor '{step.Actor}'.",
                        Transcript: transcript);
                }
            }

            // Deterministic Resource Oracle Evaluation
            var assertionFailures = new List<string>();
            foreach (var assertion in scenario.Assertions)
            {
                if (!actorClients.TryGetValue(assertion.Actor, out var actorMcp))
                {
                    assertionFailures.Add($"Actor de aserción no encontrado: '{assertion.Actor}'.");
                    continue;
                }

                var resolvedUri = OracleEvaluator.ResolveTemplate(assertion.ResourceUri, capturedVariables);
                var resourceResult = await actorMcp.ReadResourceAsync(resolvedUri, cancellationToken: cancellationToken);
                var jsonText = string.Join("\n", resourceResult.Contents.OfType<TextResourceContents>().Select(c => c.Text));
                using var doc = JsonDocument.Parse(jsonText);
                CaptureVariablesFromElement(doc.RootElement, capturedVariables);

                var eval = OracleEvaluator.Evaluate(doc.RootElement, assertion);
                transcript.Add($"ORACLE ({resolvedUri} :: {assertion.JsonPath}) -> {(eval.Passed ? "PASS" : "FAIL")} ({eval.Detail})");
                if (!eval.Passed)
                {
                    assertionFailures.Add(eval.Detail);
                }
            }

            if (scenario.ExpectErrorRecovery && recoveredInOneTurn == 0)
            {
                assertionFailures.Add("El escenario esperaba al menos una autocorrección en 1 turno tras [ERROR_CODE], pero RecoveredInOneTurn == 0.");
            }

            var readBeforeWrite = hasReadResource && !wroteBeforeReadingResource;
            var passed = assertionFailures.Count == 0;

            return new ScenarioExecutionOutcome(
                scenario.Name,
                passed,
                readBeforeWrite,
                toolCalls,
                errorResponsesReceived,
                recoveredInOneTurn,
                confusedCalls,
                tracker.TotalTokens,
                passed ? null : string.Join(" | ", assertionFailures),
                transcript);
        }
        catch (Exception ex)
        {
            return new ScenarioExecutionOutcome(
                scenario.Name,
                Passed: false,
                ReadResourceBeforeWrite: hasReadResource && !wroteBeforeReadingResource,
                ToolCalls: toolCalls,
                ErrorResponsesReceived: errorResponsesReceived,
                RecoveredInOneTurn: recoveredInOneTurn,
                ConfusedCalls: confusedCalls,
                TokensUsed: tracker.TotalTokens,
                FailureReason: $"{ex.GetType().Name}: {ex.Message}",
                Transcript: transcript);
        }
        finally
        {
            foreach (var client in actorClients.Values)
            {
                await client.DisposeAsync();
            }
        }
    }

    private static async Task<HttpClient> CreateDefaultActorHttpClientAsync(
        EvalActorConfig actor,
        Uri targetBaseUri,
        CancellationToken cancellationToken)
    {
        var httpClient = new HttpClient { BaseAddress = targetBaseUri };

        string? token = null;
        if (!string.IsNullOrWhiteSpace(actor.TokenEnvVar))
        {
            token = Environment.GetEnvironmentVariable(actor.TokenEnvVar);
        }

        if (string.IsNullOrWhiteSpace(token) && !string.IsNullOrWhiteSpace(actor.UserId))
        {
            try
            {
                var tokenPayload = JsonSerializer.Serialize(
                    new { userId = actor.UserId, name = actor.DisplayName, email = actor.Email },
                    JsonOptions);
                using var content = new StringContent(tokenPayload, Encoding.UTF8, "application/json");
                using var resp = await httpClient.PostAsync(new Uri(targetBaseUri, "/dev/token"), content, cancellationToken);
                if (resp.IsSuccessStatusCode)
                {
                    using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cancellationToken));
                    if (doc.RootElement.TryGetProperty("token", out var tok))
                    {
                        token = tok.GetString();
                    }
                    else if (doc.RootElement.TryGetProperty("accessToken", out var at))
                    {
                        token = at.GetString();
                    }
                }
            }
            catch
            {
                // Target MCP server might not expose /dev/token (e.g., anonymous or static token).
            }
        }

        if (!string.IsNullOrWhiteSpace(token))
        {
            httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return httpClient;
    }

    private static Dictionary<string, object?> ConvertArguments(
        IDictionary<string, object?>? rawArgs,
        IReadOnlyDictionary<string, string> variables)
    {
        var result = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        if (rawArgs is null)
        {
            return result;
        }

        foreach (var (key, value) in rawArgs)
        {
            result[key] = value is string s
                ? OracleEvaluator.ResolveTemplate(s, variables)
                : value;
        }

        return result;
    }

    private static void CaptureVariablesFromJson(string maybeJson, Dictionary<string, string> variables)
    {
        if (string.IsNullOrWhiteSpace(maybeJson))
        {
            return;
        }

        var trimmed = maybeJson.Trim();
        if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
        {
            TryParseAndCapture(trimmed, variables);
            return;
        }

        const string fence = "```json";
        var startIdx = trimmed.IndexOf(fence, StringComparison.OrdinalIgnoreCase);
        while (startIdx >= 0)
        {
            var bodyStart = startIdx + fence.Length;
            var endIdx = trimmed.IndexOf("```", bodyStart, StringComparison.Ordinal);
            if (endIdx < 0)
            {
                break;
            }

            var jsonBlock = trimmed[bodyStart..endIdx].Trim();
            TryParseAndCapture(jsonBlock, variables);
            startIdx = trimmed.IndexOf(fence, endIdx + 3, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static void TryParseAndCapture(string jsonText, Dictionary<string, string> variables)
    {
        try
        {
            using var doc = JsonDocument.Parse(jsonText);
            CaptureVariablesFromElement(doc.RootElement, variables);
        }
        catch
        {
            // Non-JSON text is expected for plain markdown responses.
        }
    }

    private static void CaptureVariablesFromElement(JsonElement element, Dictionary<string, string> variables)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in element.EnumerateObject())
            {
                if (prop.Value.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
                {
                    var text = prop.Value.ValueKind == JsonValueKind.String
                        ? prop.Value.GetString()
                        : prop.Value.GetRawText();

                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        variables[prop.Name] = text;
                    }
                }
                else if (prop.Value.ValueKind == JsonValueKind.Array && prop.Value.GetArrayLength() > 0)
                {
                    CaptureVariablesFromElement(prop.Value[0], variables);
                }
                else if (prop.Value.ValueKind == JsonValueKind.Object)
                {
                    CaptureVariablesFromElement(prop.Value, variables);
                }
            }
        }
    }

    private static string BuildSummaryMarkdown(
        string repository,
        string targetUrl,
        string modelName,
        List<ScenarioExecutionOutcome> scenarios,
        int totalTokens)
    {
        var passed = scenarios.Count(s => s.Passed);
        var total = scenarios.Count;
        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"## MCP Synthetic Eval Report — `{repository}`");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **Target:** `{targetUrl}`");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **Model:** `{modelName}`");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **Passed:** {passed}/{total} | **Total Tokens:** {totalTokens}");
        sb.AppendLine();
        sb.AppendLine("| Scenario | Result | Resource-First | Tool Calls | Errors / 1-Turn Recovery | Confused | Failure |");
        sb.AppendLine("|---|---|---|---|---|---|---|");

        foreach (var s in scenarios)
        {
            sb.AppendLine(
                CultureInfo.InvariantCulture,
                $"| {s.ScenarioName} | {(s.Passed ? "PASS" : "FAIL")} | {(s.ReadResourceBeforeWrite ? "Yes" : "No")} | {s.ToolCalls} | {s.ErrorResponsesReceived} / {s.RecoveredInOneTurn} | {s.ConfusedCalls} | {s.FailureReason ?? "—"} |");
        }

        return sb.ToString();
    }
}
