using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Harness.AI;
using Harness.Core.Scenarios;
using Harness.GitHub;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Shouldly;
using Simulator.Cli;
using Xunit;

namespace Harness.IntegrationTests;

public sealed class SpyGitHubGateway : IGitHubGateway
{
    private int _nextIssue = 100;

    public List<(string Repo, string Title, string Body, IReadOnlyCollection<string> Labels)> CreatedIssues { get; } = [];
    public List<(string Repo, int IssueNumber, string Mode, Guid RunId)> DispatchedWorkflows { get; } = [];
    public List<(string Repo, int IssueNumber, IReadOnlyCollection<string> Labels)> AddedLabels { get; } = [];

    public Task<int> CreateIssueAsync(string repository, string title, string body, IReadOnlyCollection<string> labels, CancellationToken cancellationToken = default)
    {
        CreatedIssues.Add((repository, title, body, labels));
        return Task.FromResult(Interlocked.Increment(ref _nextIssue));
    }

    public Task CommentOnIssueAsync(string repository, int issueNumber, string commentBody, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public Task AddLabelsAsync(string repository, int issueNumber, IReadOnlyCollection<string> labels, CancellationToken cancellationToken = default)
    {
        AddedLabels.Add((repository, issueNumber, labels));
        return Task.CompletedTask;
    }

    public Task RemoveLabelAsync(string repository, int issueNumber, string label, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public Task<GitHubIssueSummary?> GetIssueAsync(string repository, int issueNumber, CancellationToken cancellationToken = default) =>
        Task.FromResult<GitHubIssueSummary?>(new GitHubIssueSummary(issueNumber, "Test", "Body", ["ai-ready"]));

    public Task<int> CreatePullRequestAsync(string repository, string title, string body, string headBranch, string baseBranch, CancellationToken cancellationToken = default) =>
        Task.FromResult(50);

    public Task DispatchImplementerWorkflowAsync(string targetRepository, int issueNumber, string mode, Guid runId, int maxIterations, int tokenBudget, CancellationToken cancellationToken = default)
    {
        DispatchedWorkflows.Add((targetRepository, issueNumber, mode, runId));
        return Task.CompletedTask;
    }
}

public sealed class ControlPlaneWebFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"harness-it-{Guid.NewGuid():N}.db");

    public const string TestIngestToken = "it-ingest-secret";
    public const string TestAdminToken = "it-admin-secret";
    public const string TestWebhookSecret = "it-webhook-secret";

    public SpyGitHubGateway GitHubSpy { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureAppConfiguration((_, cfg) =>
        {
            cfg.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:HarnessDb"] = $"Data Source={_dbPath}",
                ["Sentinel:IngestToken"] = TestIngestToken,
                ["Sentinel:AdminToken"] = TestAdminToken,
                ["Sentinel:DefaultRepository"] = "acme/demo-service",
                ["GitHub:WebhookSecret"] = TestWebhookSecret,
                ["Llm:Provider"] = "Mock",
                ["Policy:AllowedRepositories:0"] = "acme/demo-service",
                ["Policy:AllowedApprovers:0"] = "alice",
                ["Policy:DailyRunLimit"] = "5",
                ["Policy:MinEvalCompletionRate"] = "0.85",
            });
        });

        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IGitHubGateway>();
            services.AddSingleton<IGitHubGateway>(GitHubSpy);
        });
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public new async Task DisposeAsync()
    {
        await base.DisposeAsync();
        TryDelete(_dbPath);
        TryDelete(_dbPath + "-wal");
        TryDelete(_dbPath + "-shm");
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Ignore transient file lock cleanup
        }
    }
}

[Trait("Category", "Integration")]
public sealed class ControlPlaneIntegrationTests(ControlPlaneWebFactory factory) : IClassFixture<ControlPlaneWebFactory>
{
    [Fact]
    public async Task HealthDashboardAndStaticUiWorkOverRealSqliteDb()
    {
        using var client = factory.CreateClient();

        var health = await client.GetAsync(new Uri("/health", UriKind.Relative));
        health.StatusCode.ShouldBe(HttpStatusCode.OK);

        var ui = await client.GetAsync(new Uri("/", UriKind.Relative));
        ui.StatusCode.ShouldBe(HttpStatusCode.OK);
        var html = await ui.Content.ReadAsStringAsync();
        html.ShouldContain("Agentic Ops Harness");

        var dash = await client.GetAsync(new Uri("/api/dashboard", UriKind.Relative));
        dash.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task OtlpIngestEnforcesAuthDeduplicatesErrorsAndIgnoresExpectedDomainErrors()
    {
        using var client = factory.CreateClient();
        var initialIssueCount = factory.GitHubSpy.CreatedIssues.Count;

        const string otlpPayload = """
        {
          "resourceSpans": [
            {
              "resource": {
                "attributes": [
                  { "key": "service.name", "value": { "stringValue": "BillingHost" } },
                  { "key": "vcs.repository", "value": { "stringValue": "acme/demo-service" } }
                ]
              },
              "scopeSpans": [
                {
                  "spans": [
                    {
                      "traceId": "abc123",
                      "name": "POST /charge",
                      "status": { "code": 2, "message": "NullReferenceException in ChargeHandler" },
                      "attributes": [
                        { "key": "request.name", "value": { "stringValue": "ChargeCommand" } },
                        { "key": "exception.type", "value": { "stringValue": "NullReferenceException" } }
                      ]
                    },
                    {
                      "traceId": "def456",
                      "name": "POST /validate",
                      "status": { "code": 2, "message": "Expected validation error" },
                      "attributes": [
                        { "key": "domain.error.code", "value": { "stringValue": "AMOUNT_MISMATCH" } }
                      ]
                    }
                  ]
                }
              ]
            }
          ]
        }
        """;

        // 1. Missing bearer token -> 401
        using var unauthResp = await client.PostAsync(
            new Uri("/otlp/v1/traces", UriKind.Relative),
            new StringContent(otlpPayload, Encoding.UTF8, "application/json"));
        unauthResp.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        // 2. Authorized first ingest -> opens 1 issue (domain error span ignored)
        using var req1 = new HttpRequestMessage(HttpMethod.Post, "/otlp/v1/traces")
        {
            Content = new StringContent(otlpPayload, Encoding.UTF8, "application/json"),
        };
        req1.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ControlPlaneWebFactory.TestIngestToken);
        using var resp1 = await client.SendAsync(req1);
        resp1.StatusCode.ShouldBe(HttpStatusCode.OK);
        var doc1 = JsonDocument.Parse(await resp1.Content.ReadAsStringAsync());
        doc1.RootElement.GetProperty("ingestedCount").GetInt32().ShouldBe(1);
        doc1.RootElement.GetProperty("outcomes")[0].GetProperty("isNewIncident").GetBoolean().ShouldBeTrue();
        factory.GitHubSpy.CreatedIssues.Count.ShouldBe(initialIssueCount + 1);

        // 3. Second ingest with same signature -> deduplicated, no new issue
        using var req2 = new HttpRequestMessage(HttpMethod.Post, "/otlp/v1/traces")
        {
            Content = new StringContent(otlpPayload, Encoding.UTF8, "application/json"),
        };
        req2.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ControlPlaneWebFactory.TestIngestToken);
        using var resp2 = await client.SendAsync(req2);
        resp2.StatusCode.ShouldBe(HttpStatusCode.OK);
        var doc2 = JsonDocument.Parse(await resp2.Content.ReadAsStringAsync());
        doc2.RootElement.GetProperty("outcomes")[0].GetProperty("isNewIncident").GetBoolean().ShouldBeFalse();
        doc2.RootElement.GetProperty("outcomes")[0].GetProperty("occurrenceCount").GetInt32().ShouldBe(2);
        factory.GitHubSpy.CreatedIssues.Count.ShouldBe(initialIssueCount + 1);
    }

    [Fact]
    public async Task GitHubWebhookPolicyGateKillSwitchAndRunLifecycleWorkEndToEnd()
    {
        using var client = factory.CreateClient();
        var initialDispatches = factory.GitHubSpy.DispatchedWorkflows.Count;

        // 1. Invalid HMAC signature -> 401
        using var badReq = new HttpRequestMessage(HttpMethod.Post, "/webhooks/github")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        };
        badReq.Headers.Add("X-GitHub-Event", "issues");
        badReq.Headers.Add("X-Hub-Signature-256", "sha256=deadbeef");
        using var badResp = await client.SendAsync(badReq);
        badResp.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        // 2. Authorized actor adds ai-ready -> dispatched
        var labeledJson = """
        {
          "action": "labeled",
          "repository": { "full_name": "acme/demo-service" },
          "label": { "name": "ai-ready" },
          "issue": { "number": 42 },
          "sender": { "login": "alice" }
        }
        """;
        using var okResp = await SendSignedWebhookAsync(client, "issues", labeledJson);
        okResp.StatusCode.ShouldBe(HttpStatusCode.OK);
        var okDoc = JsonDocument.Parse(await okResp.Content.ReadAsStringAsync());
        okDoc.RootElement.GetProperty("outcome").GetProperty("decision").GetProperty("isAllowed").GetBoolean().ShouldBeTrue();
        var runId = okDoc.RootElement.GetProperty("outcome").GetProperty("runId").GetGuid();
        factory.GitHubSpy.DispatchedWorkflows.Count.ShouldBe(initialDispatches + 1);

        // 3. Unauthorized actor adds ai-ready -> blocked by policy
        var unauthActorJson = labeledJson.Replace("\"alice\"", "\"stranger\"", StringComparison.Ordinal);
        using var blockedResp = await SendSignedWebhookAsync(client, "issues", unauthActorJson);
        blockedResp.StatusCode.ShouldBe(HttpStatusCode.OK);
        var blockedDoc = JsonDocument.Parse(await blockedResp.Content.ReadAsStringAsync());
        blockedDoc.RootElement.GetProperty("outcome").GetProperty("decision").GetProperty("code").GetString().ShouldBe("APPROVER_NOT_AUTHORIZED");

        // 4. Implementer callback reports PR #88 ready for review
        using var completeReq = new HttpRequestMessage(HttpMethod.Post, $"/api/runs/{runId:D}/complete")
        {
            Content = JsonContent.Create(new
            {
                finalStatus = "WaitingHumanReview",
                branchName = "ai/issue-42",
                pullRequestNumber = 88,
                promptTokens = 1200,
                completionTokens = 450,
                iterationsUsed = 2,
                diagnosticSummary = "All tests green.",
            }),
        };
        completeReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ControlPlaneWebFactory.TestIngestToken);
        using var completeResp = await client.SendAsync(completeReq);
        completeResp.StatusCode.ShouldBe(HttpStatusCode.OK);

        // 5. Pull request merged webhook marks run Merged
        const string prMergedJson = """
        {
          "action": "closed",
          "repository": { "full_name": "acme/demo-service" },
          "pull_request": { "number": 88, "merged": true }
        }
        """;
        using var prResp = await SendSignedWebhookAsync(client, "pull_request", prMergedJson);
        prResp.StatusCode.ShouldBe(HttpStatusCode.OK);

        // 6. Kill Switch requires AdminToken, blocks dispatch when enabled, then turns off again
        using var ksUnauth = await client.PostAsJsonAsync(
            "/api/control/kill-switch",
            new { enabled = true, reason = "Unauthorized attempt", updatedBy = "stranger" });
        ksUnauth.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        using var ksOnReq = new HttpRequestMessage(HttpMethod.Post, "/api/control/kill-switch")
        {
            Content = JsonContent.Create(new { enabled = true, reason = "Emergency test", updatedBy = "alice" }),
        };
        ksOnReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ControlPlaneWebFactory.TestAdminToken);
        using var ksOn = await client.SendAsync(ksOnReq);
        ksOn.StatusCode.ShouldBe(HttpStatusCode.OK);

        using var ksBlocked = await SendSignedWebhookAsync(client, "issues", labeledJson);
        var ksDoc = JsonDocument.Parse(await ksBlocked.Content.ReadAsStringAsync());
        ksDoc.RootElement.GetProperty("outcome").GetProperty("decision").GetProperty("code").GetString().ShouldBe("KILL_SWITCH_ACTIVE");

        using var ksOffReq = new HttpRequestMessage(HttpMethod.Post, "/api/control/kill-switch")
        {
            Content = JsonContent.Create(new { enabled = false, reason = (string?)null, updatedBy = "alice" }),
        };
        ksOffReq.Headers.Add("X-Admin-Token", ControlPlaneWebFactory.TestAdminToken);
        using var ksOff = await client.SendAsync(ksOffReq);
        ksOff.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task EvalReportFailureOpensMcpUxIssueAndDashboardApproveFixDispatchesImplementer()
    {
        using var client = factory.CreateClient();
        var initialIssues = factory.GitHubSpy.CreatedIssues.Count;
        var initialDispatches = factory.GitHubSpy.DispatchedWorkflows.Count;

        var evalSubmission = new
        {
            repository = "acme/demo-service",
            targetEnvironmentUrl = "https://staging.acme.local",
            modelName = "gpt-4.1-mini",
            totalTokens = 3200,
            summaryMarkdown = "## Eval Summary\n1/2 passed",
            scenarios = new object[]
            {
                new
                {
                    scenarioName = "scenario-ok",
                    passed = true,
                    readResourceBeforeWrite = true,
                    toolCalls = 2,
                    errorResponsesReceived = 0,
                    recoveredInOneTurn = 0,
                    confusedCalls = 0,
                    failureReason = (string?)null,
                },
                new
                {
                    scenarioName = "scenario-ux-friction",
                    passed = false,
                    readResourceBeforeWrite = false,
                    toolCalls = 4,
                    errorResponsesReceived = 2,
                    recoveredInOneTurn = 0,
                    confusedCalls = 1,
                    failureReason = "Repeated failing tool call",
                },
            },
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/evals/reports")
        {
            Content = JsonContent.Create(evalSubmission),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ControlPlaneWebFactory.TestIngestToken);
        using var resp = await client.SendAsync(req);
        resp.StatusCode.ShouldBe(HttpStatusCode.OK);

        var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("taskCompletionRate").GetDouble().ShouldBe(0.5);
        var incidentId = doc.RootElement.GetProperty("uxIncident").GetProperty("incidentId").GetGuid();

        factory.GitHubSpy.CreatedIssues.Count.ShouldBe(initialIssues + 1);
        factory.GitHubSpy.CreatedIssues[^1].Labels.ShouldContain("mcp-ux");

        // Approve ai-fix from Dashboard requires AdminToken
        using var unauthApprove = await client.PostAsJsonAsync(
            $"/api/incidents/{incidentId:D}/approve-fix",
            new { approver = "alice" });
        unauthApprove.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        using var approveReq = new HttpRequestMessage(HttpMethod.Post, $"/api/incidents/{incidentId:D}/approve-fix")
        {
            Content = JsonContent.Create(new { approver = "alice" }),
        };
        approveReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ControlPlaneWebFactory.TestAdminToken);
        using var approveResp = await client.SendAsync(approveReq);
        approveResp.StatusCode.ShouldBe(HttpStatusCode.OK);
        factory.GitHubSpy.DispatchedWorkflows.Count.ShouldBe(initialDispatches + 1);
    }

    [Fact]
    public async Task IngestAndAdminEndpointsFailClosedInProductionWhenTokensAreUnset()
    {
        using var prodFactory = factory.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.ConfigureAppConfiguration((_, cfg) =>
            {
                cfg.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Sentinel:IngestToken"] = string.Empty,
                    ["Sentinel:AdminToken"] = string.Empty,
                });
            });
        });

        using var client = prodFactory.CreateClient();

        using var ingestResp = await client.PostAsync(
            new Uri("/otlp/v1/traces", UriKind.Relative),
            new StringContent("{}", Encoding.UTF8, "application/json"));
        ingestResp.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        using var ksResp = await client.PostAsJsonAsync(
            "/api/control/kill-switch",
            new { enabled = true, reason = "Should be denied", updatedBy = "stranger" });
        ksResp.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    private static async Task<HttpResponseMessage> SendSignedWebhookAsync(HttpClient client, string eventName, string jsonBody)
    {
        var bytes = Encoding.UTF8.GetBytes(jsonBody);
        var sig = GitHubWebhookSignatureVerifier.ComputeSha256Header(ControlPlaneWebFactory.TestWebhookSecret, bytes);

        using var req = new HttpRequestMessage(HttpMethod.Post, "/webhooks/github")
        {
            Content = new ByteArrayContent(bytes),
        };
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        req.Headers.Add("X-GitHub-Event", eventName);
        req.Headers.Add("X-Hub-Signature-256", sig);
        return await client.SendAsync(req);
    }
}

[Trait("Category", "Integration")]
public sealed class McpSimulatorIntegrationTests
{
    private sealed class DemoMcpState
    {
        public int Total { get; set; }
    }

    private sealed class ScriptedSimulatorChatFactory(Func<int, ChatResponse> stepFactory) : IChatClientFactory
    {
        private int _turn;

        public IChatClient Create(string roleModel, TokenBudgetTracker? budget = null)
        {
            var inner = new DeterministicMockChatClient((_, _) => stepFactory(_turn++));
            return budget is not null ? new BudgetedChatClient(inner, budget) : inner;
        }
    }

    [Fact]
    public async Task McpSimulatorRunsAgainstLiveMcpServerTracksSelfCorrectionAndEvaluatesOracles()
    {
        var state = new DemoMcpState();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        builder.Services
            .AddMcpServer(options =>
            {
                options.ServerInfo = new Implementation { Name = "demo-mcp", Version = "1.0.0" };
            })
            .WithHttpTransport(http => http.Stateless = true)
            .WithListResourcesHandler((_, _) => ValueTask.FromResult(new ListResourcesResult
            {
                Resources =
                [
                    new Resource { Uri = "demo://state", Name = "Demo State", MimeType = "application/json" },
                ],
            }))
            .WithReadResourceHandler((ctx, _) =>
            {
                var json = JsonSerializer.Serialize(new { total = state.Total, status = "READY" });
                return ValueTask.FromResult(new ReadResourceResult
                {
                    Contents = [new TextResourceContents { Uri = ctx.Params?.Uri ?? "demo://state", MimeType = "application/json", Text = json }],
                });
            })
            .WithListToolsHandler((_, _) => ValueTask.FromResult(new ListToolsResult
            {
                Tools =
                [
                    new Tool
                    {
                        Name = "demo_add_amount",
                        Description = "Adds a positive amount to demo state.",
                        InputSchema = JsonDocument.Parse("""{"type":"object","properties":{"amount":{"type":"integer"}},"required":["amount"]}""").RootElement.Clone(),
                    },
                ],
            }))
            .WithCallToolHandler((ctx, _) =>
            {
                var amount = 0;
                if (ctx.Params?.Arguments is not null && ctx.Params.Arguments.TryGetValue("amount", out var raw))
                {
                    amount = raw.ValueKind == JsonValueKind.Number ? raw.GetInt32() : int.Parse(raw.GetString()!, System.Globalization.CultureInfo.InvariantCulture);
                }

                if (amount <= 0)
                {
                    return ValueTask.FromResult(new CallToolResult
                    {
                        IsError = true,
                        Content = [new TextContentBlock { Text = "[INVALID_AMOUNT] El importe debe ser positivo. Siguiente paso sugerido: envía un importe > 0." }],
                    });
                }

                state.Total += amount;
                return ValueTask.FromResult(new CallToolResult
                {
                    IsError = false,
                    Content = [new TextContentBlock { Text = JsonSerializer.Serialize(new { total = state.Total }) }],
                });
            });

        await using var app = builder.Build();
        app.MapMcp("/mcp");
        await app.StartAsync();

        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();

            var scenario = new McpEvalScenario
            {
                Name = "demo-self-correction-mcp",
                Repository = "acme/demo-mcp",
                MaxTurns = 6,
                ExpectResourceReadBeforeWrite = true,
                ExpectErrorRecovery = true,
            };
            scenario.Actors.Add(new EvalActorConfig { Key = "user1", UserId = "u1", DisplayName = "User 1" });
            scenario.Steps.Add(new EvalStepConfig { Actor = "user1", Prompt = "Consulta el estado y suma 42." });
            scenario.Assertions.Add(new EvalAssertionConfig
            {
                Actor = "user1",
                ResourceUri = "demo://state",
                JsonPath = "total",
                Operator = "equals",
                Expected = "42",
            });

            var chatFactory = new ScriptedSimulatorChatFactory(turn => turn switch
            {
                0 => new ChatResponse(new ChatMessage(ChatRole.Assistant, [
                    new FunctionCallContent("r1", "read_mcp_resource", new Dictionary<string, object?> { ["uri"] = "demo://state" }),
                ]))
                { Usage = new UsageDetails { InputTokenCount = 40, OutputTokenCount = 15 } },
                1 => new ChatResponse(new ChatMessage(ChatRole.Assistant, [
                    new FunctionCallContent("t1", "demo_add_amount", new Dictionary<string, object?> { ["amount"] = -5 }),
                ]))
                { Usage = new UsageDetails { InputTokenCount = 50, OutputTokenCount = 20 } },
                2 => new ChatResponse(new ChatMessage(ChatRole.Assistant, [
                    new FunctionCallContent("t2", "demo_add_amount", new Dictionary<string, object?> { ["amount"] = 42 }),
                ]))
                { Usage = new UsageDetails { InputTokenCount = 60, OutputTokenCount = 20 } },
                _ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "He sumado 42 correctamente tras corregir el error."))
                { Usage = new UsageDetails { InputTokenCount = 30, OutputTokenCount = 15 } },
            });

            var runner = new McpSimulatorRunner(chatFactory);
            var suite = await runner.RunSuiteAsync(new Uri(address), [scenario], "mock-sim");

            suite.Scenarios.Count.ShouldBe(1);
            var result = suite.Scenarios[0];
            result.Passed.ShouldBeTrue(result.FailureReason);
            result.ReadResourceBeforeWrite.ShouldBeTrue();
            result.ToolCalls.ShouldBe(2);
            result.ErrorResponsesReceived.ShouldBe(1);
            result.RecoveredInOneTurn.ShouldBe(1);
            result.ConfusedCalls.ShouldBe(0);
            result.TokensUsed.ShouldBe(250);
            suite.SummaryMarkdown.ShouldContain("demo-self-correction-mcp");
        }
        finally
        {
            await app.StopAsync();
        }
    }
}
