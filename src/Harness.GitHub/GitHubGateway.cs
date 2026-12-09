using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Harness.GitHub;

public sealed class GitHubOptions
{
    public const string SectionName = "GitHub";

    public string ApiBaseUrl { get; set; } = "https://api.github.com";
    public string Token { get; set; } = string.Empty;
    public string WebhookSecret { get; set; } = string.Empty;
    public string ImplementerWorkflowFile { get; set; } = "run-implementer.yml";
    public string HarnessRepository { get; set; } = string.Empty;
    public string DefaultRef { get; set; } = "main";
}

public static class GitHubWebhookSignatureVerifier
{
    public static bool VerifySha256Signature(string secret, ReadOnlySpan<byte> rawBody, string? signatureHeader)
    {
        if (string.IsNullOrWhiteSpace(secret) || string.IsNullOrWhiteSpace(signatureHeader))
        {
            return false;
        }

        const string prefix = "sha256=";
        if (!signatureHeader.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var providedHex = signatureHeader[prefix.Length..].Trim();
        byte[] providedBytes;
        try
        {
            providedBytes = Convert.FromHexString(providedHex);
        }
        catch (FormatException)
        {
            return false;
        }

        var keyBytes = Encoding.UTF8.GetBytes(secret);
        var computed = HMACSHA256.HashData(keyBytes, rawBody);
        return CryptographicOperations.FixedTimeEquals(computed, providedBytes);
    }

    public static string ComputeSha256Header(string secret, ReadOnlySpan<byte> rawBody)
    {
        var keyBytes = Encoding.UTF8.GetBytes(secret);
        var hash = HMACSHA256.HashData(keyBytes, rawBody);
        return "sha256=" + Convert.ToHexString(hash).ToLowerInvariant();
    }
}

public sealed record GitHubIssueSummary(int Number, string Title, string Body, IReadOnlyCollection<string> Labels);

public interface IGitHubGateway
{
    Task<int> CreateIssueAsync(
        string repository,
        string title,
        string body,
        IReadOnlyCollection<string> labels,
        CancellationToken cancellationToken = default);

    Task CommentOnIssueAsync(
        string repository,
        int issueNumber,
        string commentBody,
        CancellationToken cancellationToken = default);

    Task AddLabelsAsync(
        string repository,
        int issueNumber,
        IReadOnlyCollection<string> labels,
        CancellationToken cancellationToken = default);

    Task RemoveLabelAsync(
        string repository,
        int issueNumber,
        string label,
        CancellationToken cancellationToken = default);

    Task<GitHubIssueSummary?> GetIssueAsync(
        string repository,
        int issueNumber,
        CancellationToken cancellationToken = default);

    Task<int> CreatePullRequestAsync(
        string repository,
        string title,
        string body,
        string headBranch,
        string baseBranch,
        CancellationToken cancellationToken = default);

    Task DispatchImplementerWorkflowAsync(
        string targetRepository,
        int issueNumber,
        string mode,
        Guid runId,
        int maxIterations,
        int tokenBudget,
        CancellationToken cancellationToken = default);
}

public sealed class RestGitHubGateway(
    HttpClient httpClient,
    IOptions<GitHubOptions> options,
    ILogger<RestGitHubGateway> logger) : IGitHubGateway
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<int> CreateIssueAsync(
        string repository,
        string title,
        string body,
        IReadOnlyCollection<string> labels,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(options.Value.Token))
        {
            LogDryRun(logger, "CreateIssue", repository, null);
            return RandomNumberGenerator.GetInt32(1000, 9999);
        }

        using var resp = await SendAsync(
            HttpMethod.Post,
            $"/repos/{repository}/issues",
            new { title, body, labels },
            cancellationToken);

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cancellationToken));
        return doc.RootElement.GetProperty("number").GetInt32();
    }

    public async Task CommentOnIssueAsync(
        string repository,
        int issueNumber,
        string commentBody,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(options.Value.Token))
        {
            LogDryRun(logger, "CommentOnIssue", $"{repository}#{issueNumber}", null);
            return;
        }

        using var _ = await SendAsync(
            HttpMethod.Post,
            $"/repos/{repository}/issues/{issueNumber}/comments",
            new { body = commentBody },
            cancellationToken);
    }

    public async Task AddLabelsAsync(
        string repository,
        int issueNumber,
        IReadOnlyCollection<string> labels,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(options.Value.Token))
        {
            LogDryRun(logger, "AddLabels", $"{repository}#{issueNumber}", null);
            return;
        }

        using var _ = await SendAsync(
            HttpMethod.Post,
            $"/repos/{repository}/issues/{issueNumber}/labels",
            new { labels },
            cancellationToken);
    }

    public async Task RemoveLabelAsync(
        string repository,
        int issueNumber,
        string label,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(options.Value.Token))
        {
            LogDryRun(logger, "RemoveLabel", $"{repository}#{issueNumber}", null);
            return;
        }

        using var _ = await SendAsync(
            HttpMethod.Delete,
            $"/repos/{repository}/issues/{issueNumber}/labels/{Uri.EscapeDataString(label)}",
            payload: null,
            cancellationToken);
    }

    public async Task<GitHubIssueSummary?> GetIssueAsync(
        string repository,
        int issueNumber,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(options.Value.Token))
        {
            return new GitHubIssueSummary(issueNumber, $"DryRun Issue #{issueNumber}", "DryRun body", ["ai-ready"]);
        }

        using var resp = await SendAsync(
            HttpMethod.Get,
            $"/repos/{repository}/issues/{issueNumber}",
            payload: null,
            cancellationToken);

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cancellationToken));
        var root = doc.RootElement;
        var labels = root.TryGetProperty("labels", out var lbls) && lbls.ValueKind == JsonValueKind.Array
            ? lbls.EnumerateArray().Select(l => l.GetProperty("name").GetString() ?? string.Empty).ToArray()
            : [];

        return new GitHubIssueSummary(
            root.GetProperty("number").GetInt32(),
            root.GetProperty("title").GetString() ?? string.Empty,
            root.GetProperty("body").GetString() ?? string.Empty,
            labels);
    }

    public async Task<int> CreatePullRequestAsync(
        string repository,
        string title,
        string body,
        string headBranch,
        string baseBranch,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(options.Value.Token))
        {
            LogDryRun(logger, "CreatePullRequest", repository, null);
            return RandomNumberGenerator.GetInt32(100, 999);
        }

        using var resp = await SendAsync(
            HttpMethod.Post,
            $"/repos/{repository}/pulls",
            new { title, body, head = headBranch, @base = baseBranch },
            cancellationToken);

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cancellationToken));
        return doc.RootElement.GetProperty("number").GetInt32();
    }

    public async Task DispatchImplementerWorkflowAsync(
        string targetRepository,
        int issueNumber,
        string mode,
        Guid runId,
        int maxIterations,
        int tokenBudget,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(options.Value.Token))
        {
            LogDryRun(logger, "DispatchImplementerWorkflow", $"{targetRepository}#{issueNumber}", null);
            return;
        }

        var harnessRepo = options.Value.HarnessRepository;
        var workflowFile = options.Value.ImplementerWorkflowFile;
        using var _ = await SendAsync(
            HttpMethod.Post,
            $"/repos/{harnessRepo}/actions/workflows/{workflowFile}/dispatches",
            new
            {
                @ref = options.Value.DefaultRef,
                inputs = new Dictionary<string, string>
                {
                    ["target_repository"] = targetRepository,
                    ["issue_number"] = issueNumber.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["mode"] = mode,
                    ["run_id"] = runId.ToString("D"),
                    ["max_iterations"] = maxIterations.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["token_budget"] = tokenBudget.ToString(System.Globalization.CultureInfo.InvariantCulture),
                },
            },
            cancellationToken);
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string relativePath,
        object? payload,
        CancellationToken cancellationToken)
    {
        var uri = new Uri($"{options.Value.ApiBaseUrl.TrimEnd('/')}{relativePath}");
        using var req = new HttpRequestMessage(method, uri);
        req.Headers.UserAgent.Add(new ProductInfoHeaderValue("agentic-ops-harness", "1.0"));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.Value.Token);

        if (payload is not null)
        {
            req.Content = new StringContent(JsonSerializer.Serialize(payload, JsonOptions), Encoding.UTF8, "application/json");
        }

        var resp = await httpClient.SendAsync(req, cancellationToken);
        resp.EnsureSuccessStatusCode();
        return resp;
    }

    private static readonly Action<ILogger, string, string, Exception?> LogDryRun =
        LoggerMessage.Define<string, string>(
            LogLevel.Information,
            new EventId(4001, nameof(RestGitHubGateway)),
            "GitHub token not configured; dry-run {Operation} on {Target}");
}
