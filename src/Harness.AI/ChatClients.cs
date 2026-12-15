using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Harness.AI;

public sealed class LlmProviderOptions
{
    public const string SectionName = "Llm";

    public string Provider { get; set; } = "Mock";
    public string BaseUrl { get; set; } = "https://api.openai.com/v1";
    public string ApiKey { get; set; } = string.Empty;
    public string SentinelModel { get; set; } = "gpt-4.1-mini";
    public string SimulatorModel { get; set; } = "gpt-4.1-mini";
    public string ImplementerModel { get; set; } = "gpt-4.1";
    public string? ReasoningEffort { get; set; }
    public int MaxTokensPerRun { get; set; } = 120_000;
}

public sealed class TokenBudgetExceededException(int usedTokens, int maxTokens)
    : InvalidOperationException($"Presupuesto de tokens excedido: usados {usedTokens} > límite {maxTokens}.")
{
    public int UsedTokens { get; } = usedTokens;
    public int MaxTokens { get; } = maxTokens;
}

public sealed class TokenBudgetTracker(int maxTokens)
{
    private int _promptTokens;
    private int _completionTokens;

    public int MaxTokens { get; } = maxTokens;
    public int PromptTokens => _promptTokens;
    public int CompletionTokens => _completionTokens;
    public int TotalTokens => _promptTokens + _completionTokens;

    public void EnsureWithinBudget()
    {
        if (TotalTokens >= MaxTokens)
        {
            throw new TokenBudgetExceededException(TotalTokens, MaxTokens);
        }
    }

    public void Record(UsageDetails? usage)
    {
        if (usage is null)
        {
            return;
        }

        Interlocked.Add(ref _promptTokens, (int)(usage.InputTokenCount ?? 0));
        Interlocked.Add(ref _completionTokens, (int)(usage.OutputTokenCount ?? 0));
    }
}

public sealed class BudgetedChatClient(IChatClient innerClient, TokenBudgetTracker budget) : IChatClient
{
    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        budget.EnsureWithinBudget();
        var response = await innerClient.GetResponseAsync(messages, options, cancellationToken);
        budget.Record(response.Usage);
        return response;
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        budget.EnsureWithinBudget();
        await foreach (var update in innerClient.GetStreamingResponseAsync(messages, options, cancellationToken))
        {
            yield return update;
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        innerClient.GetService(serviceType, serviceKey);

    public void Dispose() => innerClient.Dispose();
}

/// <summary>
/// Provider-agnostic OpenAI-compatible IChatClient supporting OpenAI, Gemini OpenAI-compatible API,
/// OpenRouter, Groq, and local Ollama (/v1/chat/completions) with function calling.
/// </summary>
public sealed class OpenAiCompatibleChatClient(
    HttpClient httpClient,
    string baseUrl,
    string apiKey,
    string defaultModel,
    string? reasoningEffort = null,
    Func<TimeSpan, CancellationToken, Task>? delayAsync = null) : IChatClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var model = string.IsNullOrWhiteSpace(options?.ModelId) ? defaultModel : options.ModelId;
        var openAiMessages = new List<object>();

        foreach (var msg in messages)
        {
            var role = msg.Role == ChatRole.System ? "system"
                : msg.Role == ChatRole.Assistant ? "assistant"
                : msg.Role == ChatRole.Tool ? "tool"
                : "user";

            var toolResults = msg.Contents.OfType<FunctionResultContent>().ToList();
            if (toolResults.Count > 0)
            {
                foreach (var tr in toolResults)
                {
                    openAiMessages.Add(new
                    {
                        role = "tool",
                        tool_call_id = tr.CallId,
                        content = tr.Result?.ToString() ?? string.Empty,
                    });
                }

                continue;
            }

            var toolCalls = msg.Contents.OfType<FunctionCallContent>().ToList();
            if (toolCalls.Count > 0)
            {
                var serializedCalls = toolCalls.Select(tc =>
                {
                    var callObj = new Dictionary<string, object?>
                    {
                        ["id"] = tc.CallId,
                        ["type"] = "function",
                        ["function"] = new Dictionary<string, object?>
                        {
                            ["name"] = tc.Name,
                            ["arguments"] = JsonSerializer.Serialize(tc.Arguments ?? new Dictionary<string, object?>(), JsonOptions),
                        },
                    };
                    if (tc.AdditionalProperties is not null &&
                        tc.AdditionalProperties.TryGetValue("extra_content", out var extra) &&
                        extra is not null)
                    {
                        callObj["extra_content"] = extra;
                    }

                    return callObj;
                }).ToArray();

                openAiMessages.Add(new
                {
                    role = "assistant",
                    content = msg.Text,
                    tool_calls = serializedCalls,
                });
                continue;
            }

            openAiMessages.Add(new { role, content = msg.Text ?? string.Empty });
        }

        var payload = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["messages"] = openAiMessages,
            ["temperature"] = options?.Temperature ?? 0.1f,
        };

        if (!string.IsNullOrWhiteSpace(reasoningEffort))
        {
            payload["reasoning_effort"] = reasoningEffort.Trim();
        }

        if (options?.Tools is { Count: > 0 })
        {
            payload["tools"] = options.Tools.OfType<AIFunction>().Select(fn => new
            {
                type = "function",
                function = new
                {
                    name = fn.Name,
                    description = fn.Description,
                    parameters = fn.JsonSchema,
                },
            }).ToArray();
        }

        var endpoint = new Uri($"{baseUrl.TrimEnd('/')}/chat/completions");
        var serializedPayload = JsonSerializer.Serialize(payload, JsonOptions);

        using var resp = await LlmHttpRetry.SendWithRetryAsync(
            httpClient,
            () =>
            {
                var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
                {
                    Content = new StringContent(serializedPayload, Encoding.UTF8, "application/json"),
                };
                if (!string.IsNullOrWhiteSpace(apiKey))
                {
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                }

                return req;
            },
            delayAsync,
            cancellationToken);

        var raw = await resp.Content.ReadAsStringAsync(cancellationToken);
        if (!resp.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"LLM endpoint returned {(int)resp.StatusCode}: {raw}");
        }

        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;
        var contents = new List<AIContent>();

        if (root.TryGetProperty("choices", out var choicesProp) &&
            choicesProp.ValueKind == JsonValueKind.Array &&
            choicesProp.GetArrayLength() > 0 &&
            choicesProp[0].TryGetProperty("message", out var choice) &&
            choice.ValueKind == JsonValueKind.Object)
        {
            if (choice.TryGetProperty("content", out var contentProp) && contentProp.ValueKind == JsonValueKind.String)
            {
                var text = contentProp.GetString();
                if (!string.IsNullOrEmpty(text))
                {
                    contents.Add(new TextContent(text));
                }
            }

            if (choice.TryGetProperty("tool_calls", out var callsProp) && callsProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var call in callsProp.EnumerateArray())
                {
                    var callId = call.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String
                        ? idProp.GetString() ?? Guid.NewGuid().ToString("N")
                        : Guid.NewGuid().ToString("N");
                    if (!call.TryGetProperty("function", out var fn) || fn.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var fnName = fn.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String
                        ? nameProp.GetString() ?? string.Empty
                        : string.Empty;
                    var argsRaw = fn.TryGetProperty("arguments", out var argsProp) && argsProp.ValueKind == JsonValueKind.String
                        ? argsProp.GetString() ?? "{}"
                        : "{}";

                    Dictionary<string, object?> argsDict;
                    try
                    {
                        argsDict = JsonSerializer.Deserialize<Dictionary<string, object?>>(argsRaw, JsonOptions)
                            ?? new Dictionary<string, object?>();
                    }
                    catch (JsonException)
                    {
                        argsDict = new Dictionary<string, object?>();
                    }

                    var functionCall = new FunctionCallContent(callId, fnName, argsDict);
                    if (call.TryGetProperty("extra_content", out var extraContent))
                    {
                        functionCall.AdditionalProperties = new AdditionalPropertiesDictionary
                        {
                            ["extra_content"] = extraContent.Clone(),
                        };
                    }

                    contents.Add(functionCall);
                }
            }
        }

        UsageDetails? usage = null;
        if (root.TryGetProperty("usage", out var usageProp) && usageProp.ValueKind == JsonValueKind.Object)
        {
            usage = new UsageDetails
            {
                InputTokenCount = LlmHttpRetry.TryGetInt64Property(usageProp, "prompt_tokens"),
                OutputTokenCount = LlmHttpRetry.TryGetInt64Property(usageProp, "completion_tokens"),
                TotalTokenCount = LlmHttpRetry.TryGetInt64Property(usageProp, "total_tokens"),
            };
        }

        return new ChatResponse(new ChatMessage(ChatRole.Assistant, contents))
        {
            ModelId = model,
            Usage = usage,
        };
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var response = await GetResponseAsync(messages, options, cancellationToken);
        yield return new ChatResponseUpdate(ChatRole.Assistant, response.Text);
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}

public sealed class DeterministicMockChatClient(Func<IReadOnlyList<ChatMessage>, ChatOptions?, ChatResponse>? responder = null)
    : IChatClient
{
    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var list = messages.ToList();
        if (responder is not null)
        {
            return Task.FromResult(responder(list, options));
        }

        var lastUser = list.LastOrDefault(m => m.Role == ChatRole.User)?.Text ?? string.Empty;
        var reply = $"Preliminary triage summary: {(lastUser.Length > 180 ? lastUser[..180] : lastUser)}";
        return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, reply))
        {
            ModelId = "mock-deterministic",
            Usage = new UsageDetails { InputTokenCount = 50, OutputTokenCount = 25, TotalTokenCount = 75 },
        });
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var response = await GetResponseAsync(messages, options, cancellationToken);
        yield return new ChatResponseUpdate(ChatRole.Assistant, response.Text);
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}

/// <summary>
/// Anthropic Messages API client for Google Cloud Vertex AI (:rawPredict),
/// supporting Claude Haiku / Sonnet / Opus models with native tool_use / tool_result blocks.
/// </summary>
public sealed class VertexAnthropicChatClient(
    HttpClient httpClient,
    string baseUrl,
    string accessToken,
    string defaultModel,
    Func<TimeSpan, CancellationToken, Task>? delayAsync = null) : IChatClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var model = string.IsNullOrWhiteSpace(options?.ModelId) ? defaultModel : options.ModelId;
        var systemParts = new List<string>();
        var anthropicMessages = new List<Dictionary<string, object?>>();

        foreach (var msg in messages)
        {
            if (msg.Role == ChatRole.System)
            {
                if (!string.IsNullOrWhiteSpace(msg.Text))
                {
                    systemParts.Add(msg.Text);
                }

                continue;
            }

            var toolResults = msg.Contents.OfType<FunctionResultContent>().ToList();
            if (toolResults.Count > 0)
            {
                var blocks = toolResults.Select(tr => new Dictionary<string, object?>
                {
                    ["type"] = "tool_result",
                    ["tool_use_id"] = tr.CallId,
                    ["content"] = tr.Result?.ToString() ?? string.Empty,
                }).ToList<object>();

                AppendOrMergeMessage(anthropicMessages, "user", blocks);
                continue;
            }

            var toolCalls = msg.Contents.OfType<FunctionCallContent>().ToList();
            if (toolCalls.Count > 0)
            {
                var blocks = new List<object>();
                if (!string.IsNullOrWhiteSpace(msg.Text))
                {
                    blocks.Add(new Dictionary<string, object?> { ["type"] = "text", ["text"] = msg.Text });
                }

                foreach (var tc in toolCalls)
                {
                    blocks.Add(new Dictionary<string, object?>
                    {
                        ["type"] = "tool_use",
                        ["id"] = tc.CallId,
                        ["name"] = tc.Name,
                        ["input"] = tc.Arguments ?? new Dictionary<string, object?>(),
                    });
                }

                AppendOrMergeMessage(anthropicMessages, "assistant", blocks);
                continue;
            }

            var role = msg.Role == ChatRole.Assistant ? "assistant" : "user";
            var textBlock = new List<object>
            {
                new Dictionary<string, object?> { ["type"] = "text", ["text"] = msg.Text ?? string.Empty },
            };
            AppendOrMergeMessage(anthropicMessages, role, textBlock);
        }

        var payload = new Dictionary<string, object?>
        {
            ["anthropic_version"] = "vertex-2023-10-16",
            ["max_tokens"] = options?.MaxOutputTokens ?? 4096,
            ["messages"] = anthropicMessages,
        };

        if (systemParts.Count > 0)
        {
            payload["system"] = string.Join("\n\n", systemParts);
        }

        if (options?.Tools is { Count: > 0 })
        {
            payload["tools"] = options.Tools.OfType<AIFunction>().Select(fn => new Dictionary<string, object?>
            {
                ["name"] = fn.Name,
                ["description"] = fn.Description,
                ["input_schema"] = fn.JsonSchema,
            }).ToArray();
        }

        var normalizedBase = baseUrl.TrimEnd('/');
        var endpointUrl = normalizedBase.EndsWith(":rawPredict", StringComparison.OrdinalIgnoreCase)
            ? normalizedBase
            : $"{normalizedBase}/{model}:rawPredict";
        var endpointUri = new Uri(endpointUrl);
        var serializedPayload = JsonSerializer.Serialize(payload, JsonOptions);

        using var resp = await LlmHttpRetry.SendWithRetryAsync(
            httpClient,
            () =>
            {
                var req = new HttpRequestMessage(HttpMethod.Post, endpointUri)
                {
                    Content = new StringContent(serializedPayload, Encoding.UTF8, "application/json"),
                };
                if (!string.IsNullOrWhiteSpace(accessToken))
                {
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                }

                return req;
            },
            delayAsync,
            cancellationToken);

        var raw = await resp.Content.ReadAsStringAsync(cancellationToken);
        if (!resp.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Vertex Anthropic endpoint returned {(int)resp.StatusCode}: {raw}");
        }

        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;
        var contents = new List<AIContent>();

        if (root.TryGetProperty("content", out var blocksProp) && blocksProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in blocksProp.EnumerateArray())
            {
                var blockType = block.TryGetProperty("type", out var tp) ? tp.GetString() : null;
                if (string.Equals(blockType, "text", StringComparison.OrdinalIgnoreCase) &&
                    block.TryGetProperty("text", out var txt))
                {
                    var text = txt.GetString();
                    if (!string.IsNullOrEmpty(text))
                    {
                        contents.Add(new TextContent(text));
                    }
                }
                else if (string.Equals(blockType, "tool_use", StringComparison.OrdinalIgnoreCase))
                {
                    var callId = block.TryGetProperty("id", out var idp) ? idp.GetString() ?? Guid.NewGuid().ToString("N") : Guid.NewGuid().ToString("N");
                    var fnName = block.TryGetProperty("name", out var np) ? np.GetString() ?? string.Empty : string.Empty;
                    var argsDict = block.TryGetProperty("input", out var inp) && inp.ValueKind == JsonValueKind.Object
                        ? JsonSerializer.Deserialize<Dictionary<string, object?>>(inp.GetRawText(), JsonOptions) ?? new Dictionary<string, object?>()
                        : new Dictionary<string, object?>();
                    contents.Add(new FunctionCallContent(callId, fnName, argsDict));
                }
            }
        }

        UsageDetails? usage = null;
        if (root.TryGetProperty("usage", out var usageProp) && usageProp.ValueKind == JsonValueKind.Object)
        {
            var inputToks = LlmHttpRetry.TryGetInt64Property(usageProp, "input_tokens");
            var outputToks = LlmHttpRetry.TryGetInt64Property(usageProp, "output_tokens");
            usage = new UsageDetails
            {
                InputTokenCount = inputToks,
                OutputTokenCount = outputToks,
                TotalTokenCount = inputToks + outputToks,
            };
        }

        return new ChatResponse(new ChatMessage(ChatRole.Assistant, contents))
        {
            ModelId = model,
            Usage = usage,
        };
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var response = await GetResponseAsync(messages, options, cancellationToken);
        yield return new ChatResponseUpdate(ChatRole.Assistant, response.Text);
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }

    private static void AppendOrMergeMessage(
        List<Dictionary<string, object?>> messages,
        string role,
        List<object> blocks)
    {
        if (messages.Count > 0 &&
            string.Equals(messages[^1]["role"] as string, role, StringComparison.Ordinal) &&
            messages[^1]["content"] is List<object> existing)
        {
            existing.AddRange(blocks);
            return;
        }

        messages.Add(new Dictionary<string, object?>
        {
            ["role"] = role,
            ["content"] = blocks,
        });
    }
}

internal static class LlmHttpRetry
{
    private const int MaxRetries = 3;
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(30);

    public static long TryGetInt64Property(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out var prop) &&
        prop.ValueKind == JsonValueKind.Number &&
        prop.TryGetInt64(out var value)
            ? value
            : 0;

    public static async Task<HttpResponseMessage> SendWithRetryAsync(
        HttpClient httpClient,
        Func<HttpRequestMessage> requestFactory,
        Func<TimeSpan, CancellationToken, Task>? delayAsync,
        CancellationToken cancellationToken)
    {
        var delay = delayAsync ?? Task.Delay;

        for (var attempt = 0; ; attempt++)
        {
            using var req = requestFactory();
            HttpResponseMessage resp;
            try
            {
                resp = await httpClient.SendAsync(req, cancellationToken);
            }
            catch (HttpRequestException) when (attempt < MaxRetries)
            {
                var waitOnError = ComputeRetryDelay(null, attempt);
                await delay(waitOnError, cancellationToken);
                continue;
            }

            if (!IsTransientStatusCode(resp.StatusCode) || attempt >= MaxRetries)
            {
                return resp;
            }

            var wait = ComputeRetryDelay(resp.Headers.RetryAfter, attempt);
            resp.Dispose();
            await delay(wait, cancellationToken);
        }
    }

    private static bool IsTransientStatusCode(System.Net.HttpStatusCode statusCode) =>
        statusCode is System.Net.HttpStatusCode.RequestTimeout
            or System.Net.HttpStatusCode.TooManyRequests
            or System.Net.HttpStatusCode.InternalServerError
            or System.Net.HttpStatusCode.BadGateway
            or System.Net.HttpStatusCode.ServiceUnavailable
            or System.Net.HttpStatusCode.GatewayTimeout
            or (System.Net.HttpStatusCode)529;

    private static TimeSpan ComputeRetryDelay(RetryConditionHeaderValue? retryAfter, int attempt)
    {
        if (retryAfter is not null)
        {
            if (retryAfter.Delta is { } delta && delta > TimeSpan.Zero)
            {
                return delta > MaxRetryDelay ? MaxRetryDelay : delta;
            }

            if (retryAfter.Date is { } date)
            {
                var remaining = date - DateTimeOffset.UtcNow;
                if (remaining > TimeSpan.Zero)
                {
                    return remaining > MaxRetryDelay ? MaxRetryDelay : remaining;
                }
            }
        }

        // Exponential backoff: 2s -> 4s -> 8s (+ small jitter to avoid thundering herd)
        var baseSeconds = Math.Pow(2, attempt + 1);
        var jitterMs = Random.Shared.Next(100, 500);
        var computed = TimeSpan.FromSeconds(baseSeconds) + TimeSpan.FromMilliseconds(jitterMs);
        return computed > MaxRetryDelay ? MaxRetryDelay : computed;
    }
}

public interface IChatClientFactory
{
    IChatClient Create(string roleModel, TokenBudgetTracker? budget = null);
}

public sealed class ConfiguredChatClientFactory(
    Microsoft.Extensions.Options.IOptions<LlmProviderOptions> options,
    IHttpClientFactory httpClientFactory) : IChatClientFactory
{
    public IChatClient Create(string roleModel, TokenBudgetTracker? budget = null)
    {
        var opts = options.Value;
        IChatClient inner;
        if (string.Equals(opts.Provider, "OpenAiCompatible", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(opts.BaseUrl))
        {
            inner = new OpenAiCompatibleChatClient(
                httpClientFactory.CreateClient("llm-client"),
                opts.BaseUrl,
                opts.ApiKey,
                roleModel,
                opts.ReasoningEffort);
        }
        else if (string.Equals(opts.Provider, "VertexAnthropic", StringComparison.OrdinalIgnoreCase) &&
                 !string.IsNullOrWhiteSpace(opts.BaseUrl))
        {
            inner = new VertexAnthropicChatClient(
                httpClientFactory.CreateClient("llm-client"),
                opts.BaseUrl,
                opts.ApiKey,
                roleModel);
        }
        else
        {
            inner = new DeterministicMockChatClient();
        }

        return budget is not null ? new BudgetedChatClient(inner, budget) : inner;
    }
}
