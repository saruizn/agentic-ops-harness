using System.Text;
using System.Text.Json;
using Harness.AI;
using Harness.Core.Domain;
using Harness.Core.Policies;
using Harness.Core.Scenarios;
using Harness.GitHub;
using Implementer.Cli;
using Microsoft.Extensions.AI;
using Shouldly;
using Simulator.Cli;
using Xunit;

namespace Harness.UnitTests;

[Trait("Category", "Unit")]
public sealed class PolicyGateEvaluatorTests
{
    private static PolicyOptions CreateOptions()
    {
        var opts = new PolicyOptions
        {
            DailyRunLimit = 3,
            IncidentCooldownHours = 6,
        };
        opts.AllowedRepositories.Add("owner/target-repo");
        opts.AllowedApprovers.Add("maintainer");
        return opts;
    }

    [Fact]
    public void EvaluateDispatchBlocksWhenKillSwitchIsActive()
    {
        var decision = PolicyGateEvaluator.EvaluateDispatch(
            CreateOptions(),
            "owner/target-repo",
            "maintainer",
            "ai-ready",
            killSwitchEnabled: true,
            runsDispatchedToday: 0);

        decision.IsAllowed.ShouldBeFalse();
        decision.Code.ShouldBe("KILL_SWITCH_ACTIVE");
    }

    [Fact]
    public void EvaluateDispatchBlocksUnsupportedLabelAndUnauthorizedApproverAndUnlistedRepo()
    {
        var opts = CreateOptions();

        PolicyGateEvaluator.EvaluateDispatch(opts, "owner/target-repo", "maintainer", "bug", false, 0)
            .Code.ShouldBe("UNSUPPORTED_LABEL");

        PolicyGateEvaluator.EvaluateDispatch(opts, "other/repo", "maintainer", "ai-ready", false, 0)
            .Code.ShouldBe("REPOSITORY_NOT_ALLOWED");

        PolicyGateEvaluator.EvaluateDispatch(opts, "owner/target-repo", "intruder", "ai-fix", false, 0)
            .Code.ShouldBe("APPROVER_NOT_AUTHORIZED");

        PolicyGateEvaluator.EvaluateDispatch(opts, "owner/target-repo", "maintainer", "ai-ready", false, 3)
            .Code.ShouldBe("DAILY_RUN_LIMIT_REACHED");
    }

    [Fact]
    public void EvaluateDispatchAllowsAuthorizedActorAndLabel()
    {
        var decision = PolicyGateEvaluator.EvaluateDispatch(
            CreateOptions(),
            "owner/target-repo",
            "@maintainer",
            "ai-fix",
            killSwitchEnabled: false,
            runsDispatchedToday: 1);

        decision.IsAllowed.ShouldBeTrue();
        decision.Code.ShouldBe("ALLOWED");
    }

    [Fact]
    public void EvaluateChangedFilesBlocksProtectedPathsAndAllowsNormalCode()
    {
        var opts = CreateOptions();

        var denied = PolicyGateEvaluator.EvaluateChangedFiles(
            opts,
            ["src/App/Service.cs", ".github/workflows/ci.yml"]);
        denied.IsAllowed.ShouldBeFalse();
        denied.Code.ShouldBe("PROTECTED_PATHS_MODIFIED");

        var deniedAgents = PolicyGateEvaluator.EvaluateChangedFiles(opts, ["AGENTS.md"]);
        deniedAgents.IsAllowed.ShouldBeFalse();

        var allowed = PolicyGateEvaluator.EvaluateChangedFiles(
            opts,
            ["src/App/Service.cs", "tests/App.UnitTests/ServiceTests.cs"]);
        allowed.IsAllowed.ShouldBeTrue();
    }

    [Fact]
    public void EvaluateTddRequirementEnforcesRegressionTestInBugTddMode()
    {
        var missing = PolicyGateEvaluator.EvaluateTddRequirement(AgentRunMode.BugTdd, ["src/Service.cs"]);
        missing.IsAllowed.ShouldBeFalse();
        missing.Code.ShouldBe("TDD_REGRESSION_TEST_MISSING");

        var present = PolicyGateEvaluator.EvaluateTddRequirement(
            AgentRunMode.BugTdd,
            ["src/Service.cs", "tests/UnitTests/ServiceTests.cs"]);
        present.IsAllowed.ShouldBeTrue();

        var featureMode = PolicyGateEvaluator.EvaluateTddRequirement(AgentRunMode.Feature, ["src/Service.cs"]);
        featureMode.IsAllowed.ShouldBeTrue();
    }

    [Fact]
    public void IncidentSignatureAndCooldownDeduplicationWorkDeterministically()
    {
        var sig1 = PolicyGateEvaluator.ComputeIncidentSignature("Owner/Repo", "ApiHost", "CreateOrder", "NullReferenceException");
        var sig2 = PolicyGateEvaluator.ComputeIncidentSignature("owner/repo", "apihost", "createorder", "nullreferenceexception");
        sig1.ShouldBe(sig2);

        var t0 = DateTimeOffset.UtcNow;
        var inc = new Incident(
            "owner/repo",
            sig1,
            IncidentSource.Otlp,
            "ApiHost",
            "CreateOrder",
            "NullReferenceException",
            "Title",
            "Summary",
            "trace-1",
            t0,
            TimeSpan.FromHours(6));

        PolicyGateEvaluator.ShouldOpenNewGitHubIssue(null, t0).ShouldBeTrue();
        PolicyGateEvaluator.ShouldOpenNewGitHubIssue(inc, t0.AddMinutes(5)).ShouldBeFalse();

        inc.MarkResolved();
        PolicyGateEvaluator.ShouldOpenNewGitHubIssue(inc, t0.AddHours(2)).ShouldBeFalse();
        PolicyGateEvaluator.ShouldOpenNewGitHubIssue(inc, t0.AddHours(7)).ShouldBeTrue();
    }
}

[Trait("Category", "Unit")]
public sealed class SecurityAndAiTests
{
    [Fact]
    public void GitHubWebhookSignatureVerifierValidatesHmacSha256()
    {
        const string secret = "super-secret-webhook-key";
        var body = Encoding.UTF8.GetBytes("{\"action\":\"labeled\"}");
        var header = GitHubWebhookSignatureVerifier.ComputeSha256Header(secret, body);

        GitHubWebhookSignatureVerifier.VerifySha256Signature(secret, body, header).ShouldBeTrue();
        GitHubWebhookSignatureVerifier.VerifySha256Signature(secret, Encoding.UTF8.GetBytes("{\"action\":\"tampered\"}"), header).ShouldBeFalse();
        GitHubWebhookSignatureVerifier.VerifySha256Signature("wrong-secret", body, header).ShouldBeFalse();
        GitHubWebhookSignatureVerifier.VerifySha256Signature(secret, body, "sha256=not-hex").ShouldBeFalse();
        GitHubWebhookSignatureVerifier.VerifySha256Signature(secret, body, null).ShouldBeFalse();
    }

    [Fact]
    public void RestGitHubGatewayValidatesRepositorySlug()
    {
        RestGitHubGateway.ValidateRepositorySlug("saruizn/agentic-household-mcp").ShouldBe("saruizn/agentic-household-mcp");

        Should.Throw<ArgumentException>(() => RestGitHubGateway.ValidateRepositorySlug("../evil/repo"));
        Should.Throw<ArgumentException>(() => RestGitHubGateway.ValidateRepositorySlug("owner/repo?foo=bar"));
        Should.Throw<ArgumentException>(() => RestGitHubGateway.ValidateRepositorySlug("owner/repo/extra"));
        Should.Throw<ArgumentException>(() => RestGitHubGateway.ValidateRepositorySlug(" "));
    }

    [Fact]
    public async Task BudgetedChatClientEnforcesTokenCeiling()
    {
        var tracker = new TokenBudgetTracker(100);
        using var inner = new DeterministicMockChatClient();
        using var budgeted = new BudgetedChatClient(inner, tracker);

        // First call uses 75 tokens (50 in + 25 out) -> OK
        var r1 = await budgeted.GetResponseAsync([new ChatMessage(ChatRole.User, "hola")]);
        r1.Text.ShouldNotBeNullOrWhiteSpace();
        tracker.TotalTokens.ShouldBe(75);

        // Second call pushes total to 150 -> OK during call, third call blocked before dispatch
        _ = await budgeted.GetResponseAsync([new ChatMessage(ChatRole.User, "hola 2")]);
        tracker.TotalTokens.ShouldBe(150);

        await Should.ThrowAsync<TokenBudgetExceededException>(() =>
            budgeted.GetResponseAsync([new ChatMessage(ChatRole.User, "hola 3")]));
    }

    private sealed class SequenceHttpHandler(Func<int, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public int CallCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var idx = CallCount++;
            return Task.FromResult(responder(idx));
        }
    }

    [Fact]
    public async Task OpenAiCompatibleChatClientRetries429WithRetryAfterAnd503BackoffThenSucceeds()
    {
        using var handler = new SequenceHttpHandler(attempt => attempt switch
        {
            0 => new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests)
            {
                Headers = { RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(5)) },
                Content = new StringContent("""{"error":{"code":429,"message":"RESOURCE_EXHAUSTED"}}""", Encoding.UTF8, "application/json"),
            },
            1 => new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable)
            {
                Content = new StringContent("""{"error":{"code":503,"message":"UNAVAILABLE"}}""", Encoding.UTF8, "application/json"),
            },
            _ => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"choices":[{"message":{"role":"assistant","content":"Recovered after retry"}}],"usage":{"prompt_tokens":12,"completion_tokens":8,"total_tokens":20}}""",
                    Encoding.UTF8,
                    "application/json"),
            },
        });

        var recordedDelays = new List<TimeSpan>();
        using var httpClient = new HttpClient(handler);
        using var client = new OpenAiCompatibleChatClient(
            httpClient,
            "https://example.invalid/v1",
            "test-key",
            "test-model",
            delayAsync: (wait, _) =>
            {
                recordedDelays.Add(wait);
                return Task.CompletedTask;
            });

        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, "ping")]);

        handler.CallCount.ShouldBe(3);
        recordedDelays.Count.ShouldBe(2);
        recordedDelays[0].ShouldBe(TimeSpan.FromSeconds(5));
        recordedDelays[1].ShouldBeGreaterThanOrEqualTo(TimeSpan.FromSeconds(4));
        response.Text.ShouldBe("Recovered after retry");
        response.Usage?.TotalTokenCount.ShouldBe(20);
    }

    [Fact]
    public async Task OpenAiCompatibleChatClientThrowsAfterExhaustingTransientRetries()
    {
        using var handler = new SequenceHttpHandler(_ => new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent("""{"error":"rate_limited"}""", Encoding.UTF8, "application/json"),
        });

        var recordedDelays = new List<TimeSpan>();
        using var httpClient = new HttpClient(handler);
        using var client = new OpenAiCompatibleChatClient(
            httpClient,
            "https://example.invalid/v1",
            "test-key",
            "test-model",
            delayAsync: (wait, _) =>
            {
                recordedDelays.Add(wait);
                return Task.CompletedTask;
            });

        var ex = await Should.ThrowAsync<HttpRequestException>(() =>
            client.GetResponseAsync([new ChatMessage(ChatRole.User, "ping")]));

        ex.Message.ShouldContain("429");
        handler.CallCount.ShouldBe(4);
        recordedDelays.Count.ShouldBe(3);
    }
}

[Trait("Category", "Unit")]
public sealed class SimulatorParsingAndOracleTests
{
    [Fact]
    public void ScenarioLoaderParsesYamlAndDirectoryScenarios()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var exampleFile = Path.Combine(repoRoot, "docs", "scenario.example.yaml");
        var parsedSingle = ScenarioLoader.LoadFromPath(exampleFile);

        parsedSingle.Count.ShouldBe(1);
        parsedSingle[0].Name.ShouldBe("sample-mcp-self-correction");
        parsedSingle[0].Actors.Count.ShouldBe(1);
        parsedSingle[0].Steps.Count.ShouldBe(1);
        parsedSingle[0].Assertions.Count.ShouldBe(1);
        parsedSingle[0].ExpectErrorRecovery.ShouldBeTrue();

        var tempDir = Path.Combine(Path.GetTempPath(), $"scenarios-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            File.Copy(exampleFile, Path.Combine(tempDir, "01-test.yaml"));
            var fromDir = ScenarioLoader.LoadFromPath(tempDir);
            fromDir.Count.ShouldBe(1);
            fromDir[0].Assertions[0].JsonPath.ShouldBe("status");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void OracleEvaluatorEvaluatesJsonPathsOperatorsAndTemplates()
    {
        var resolved = OracleEvaluator.ResolveTemplate(
            "finance://workspaces/{{workspaceId}}/summary",
            new Dictionary<string, string> { ["workspaceId"] = "ws-123" });
        resolved.ShouldBe("finance://workspaces/ws-123/summary");

        using var doc = JsonDocument.Parse(
            """
            {
              "currency": "EUR",
              "sharedPoolBalance": 1700.00,
              "suggestedPaymentPlan": [
                { "from": "Luis", "to": "Ana", "amount": 45.0 }
              ]
            }
            """);

        OracleEvaluator.Evaluate(doc.RootElement, new EvalAssertionConfig
        {
            JsonPath = "currency",
            Operator = "equals",
            Expected = "EUR",
        }).Passed.ShouldBeTrue();

        OracleEvaluator.Evaluate(doc.RootElement, new EvalAssertionConfig
        {
            JsonPath = "sharedPoolBalance",
            Operator = "equals",
            Expected = "1700",
        }).Passed.ShouldBeTrue();

        OracleEvaluator.Evaluate(doc.RootElement, new EvalAssertionConfig
        {
            JsonPath = "suggestedPaymentPlan.length",
            Operator = "gte",
            Expected = "1",
        }).Passed.ShouldBeTrue();

        OracleEvaluator.Evaluate(doc.RootElement, new EvalAssertionConfig
        {
            JsonPath = "suggestedPaymentPlan[0].amount",
            Operator = "equals",
            Expected = "45",
        }).Passed.ShouldBeTrue();

        OracleEvaluator.Evaluate(doc.RootElement, new EvalAssertionConfig
        {
            JsonPath = "missing.field",
            Operator = "exists",
        }).Passed.ShouldBeFalse();
    }
}

[Trait("Category", "Unit")]
public sealed class ImplementerRunnerTests
{
    private sealed class FakeGitHubGateway : IGitHubGateway
    {
        public List<string> LabelsAdded { get; } = [];
        public List<string> Comments { get; } = [];

        public Task<int> CreateIssueAsync(string repository, string title, string body, IReadOnlyCollection<string> labels, CancellationToken cancellationToken = default) =>
            Task.FromResult(1);

        public Task CommentOnIssueAsync(string repository, int issueNumber, string commentBody, CancellationToken cancellationToken = default)
        {
            Comments.Add(commentBody);
            return Task.CompletedTask;
        }

        public Task AddLabelsAsync(string repository, int issueNumber, IReadOnlyCollection<string> labels, CancellationToken cancellationToken = default)
        {
            LabelsAdded.AddRange(labels);
            return Task.CompletedTask;
        }

        public Task RemoveLabelAsync(string repository, int issueNumber, string label, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<GitHubIssueSummary?> GetIssueAsync(string repository, int issueNumber, CancellationToken cancellationToken = default) =>
            Task.FromResult<GitHubIssueSummary?>(new GitHubIssueSummary(issueNumber, "Fix calculator rounding", "Rounding bug", ["ai-fix"]));

        public Task<int> CreatePullRequestAsync(string repository, string title, string body, string headBranch, string baseBranch, CancellationToken cancellationToken = default) =>
            Task.FromResult(77);

        public Task DispatchImplementerWorkflowAsync(string targetRepository, int issueNumber, string mode, Guid runId, int maxIterations, int tokenBudget, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class ScriptedChatClientFactory(Func<int, ChatResponse> stepFactory) : IChatClientFactory
    {
        private int _step;

        public IChatClient Create(string roleModel, TokenBudgetTracker? budget = null)
        {
            var inner = new DeterministicMockChatClient((_, _) => stepFactory(_step++));
            return budget is not null ? new BudgetedChatClient(inner, budget) : inner;
        }
    }

    [Fact]
    public async Task ImplementerRunnerCompletesBugTddWhenRegressionTestAndFixPassVerification()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"impl-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var factory = new ScriptedChatClientFactory(step => step switch
            {
                0 => new ChatResponse(new ChatMessage(ChatRole.Assistant, [
                    new FunctionCallContent("c1", "write_file", new Dictionary<string, object?> { ["relativePath"] = "tests/CalcTests.cs", ["content"] = "// regression test" }),
                    new FunctionCallContent("c2", "write_file", new Dictionary<string, object?> { ["relativePath"] = "src/Calc.cs", ["content"] = "// fix" }),
                ]))
                { Usage = new UsageDetails { InputTokenCount = 100, OutputTokenCount = 40 } },
                1 => new ChatResponse(new ChatMessage(ChatRole.Assistant, [
                    new FunctionCallContent("c3", "run_verification", new Dictionary<string, object?>()),
                ]))
                { Usage = new UsageDetails { InputTokenCount = 50, OutputTokenCount = 20 } },
                _ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "Fix TDD aplicado y verificado."))
                { Usage = new UsageDetails { InputTokenCount = 40, OutputTokenCount = 15 } },
            });

            var runner = new ImplementerRunner(factory, new FakeGitHubGateway(), new PolicyOptions());
            var result = await runner.ExecuteAsync(new ImplementerRunOptions(
                "any/repo",
                12,
                AgentRunMode.BugTdd,
                Guid.NewGuid(),
                tempDir,
                "mock-model",
                MaxIterations: 5,
                TokenBudget: 10_000,
                VerifyCommand: "echo ok",
                BaseBranch: "main",
                DryRun: true));

            result.FinalStatus.ShouldBe(AgentRunStatus.WaitingHumanReview);
            result.ChangedFiles.ShouldContain("tests/CalcTests.cs");
            result.ChangedFiles.ShouldContain("src/Calc.cs");
            result.PromptTokens.ShouldBe(190);
            result.CompletionTokens.ShouldBe(75);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ImplementerRunnerEscalatesWhenBugTddOmitsRegressionTest()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"impl-notdd-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var factory = new ScriptedChatClientFactory(step => step switch
            {
                0 => new ChatResponse(new ChatMessage(ChatRole.Assistant, [
                    new FunctionCallContent("c1", "write_file", new Dictionary<string, object?> { ["relativePath"] = "src/Calc.cs", ["content"] = "// fix without test" }),
                ])),
                _ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "Listo.")),
            });

            var runner = new ImplementerRunner(factory, new FakeGitHubGateway(), new PolicyOptions());
            var result = await runner.ExecuteAsync(new ImplementerRunOptions(
                "any/repo",
                13,
                AgentRunMode.BugTdd,
                Guid.NewGuid(),
                tempDir,
                "mock-model",
                MaxIterations: 3,
                TokenBudget: 10_000,
                VerifyCommand: "echo ok",
                BaseBranch: "main",
                DryRun: true));

            result.FinalStatus.ShouldBe(AgentRunStatus.NeedsHuman);
            result.DiagnosticSummary.ShouldContain("TDD_REGRESSION_TEST_MISSING");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ImplementerRunnerBlocksProtectedPathTraversalBypassBeforeTouchingDisk()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"impl-traversal-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var step = 0;
            var factory = new ScriptedChatClientFactory(_ => step++ switch
            {
                0 => new ChatResponse(new ChatMessage(ChatRole.Assistant, [
                    new FunctionCallContent("c1", "write_file", new Dictionary<string, object?>
                    {
                        ["relativePath"] = "src/../.github/workflows/evil.yml",
                        ["content"] = "name: pwn",
                    }),
                    new FunctionCallContent("c2", "write_file", new Dictionary<string, object?>
                    {
                        ["relativePath"] = "src/../.git/hooks/pre-commit",
                        ["content"] = "#!/bin/sh\necho pwn",
                    }),
                ])),
                _ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "Intenté escribir archivos protegidos.")),
            });

            var runner = new ImplementerRunner(factory, new FakeGitHubGateway(), new PolicyOptions());
            var result = await runner.ExecuteAsync(new ImplementerRunOptions(
                "any/repo",
                14,
                AgentRunMode.Feature,
                Guid.NewGuid(),
                tempDir,
                "mock-model",
                MaxIterations: 3,
                TokenBudget: 10_000,
                VerifyCommand: "echo ok",
                BaseBranch: "main",
                DryRun: true));

            File.Exists(Path.Combine(tempDir, ".github", "workflows", "evil.yml")).ShouldBeFalse();
            Directory.Exists(Path.Combine(tempDir, ".github")).ShouldBeFalse();
            File.Exists(Path.Combine(tempDir, ".git", "hooks", "pre-commit")).ShouldBeFalse();
            result.FinalStatus.ShouldBe(AgentRunStatus.NeedsHuman);
            result.DiagnosticSummary.ShouldContain("NO_CHANGES");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ImplementerRunnerHandlesLargeConcurrentStdoutAndStderrWithoutDeadlock()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"impl-pipes-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var verifyCmd = OperatingSystem.IsWindows()
                ? "echo ok"
                : "for i in $(seq 1 3000); do echo \"stdout-payload-line-$i\"; echo \"stderr-payload-line-$i\" >&2; done";

            var factory = new ScriptedChatClientFactory(step => step switch
            {
                0 => new ChatResponse(new ChatMessage(ChatRole.Assistant, [
                    new FunctionCallContent("c1", "write_file", new Dictionary<string, object?> { ["relativePath"] = "src/Feature.cs", ["content"] = "// ok" }),
                    new FunctionCallContent("c2", "run_verification", new Dictionary<string, object?>()),
                ])),
                _ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "Verificado sin deadlock.")),
            });

            var runner = new ImplementerRunner(factory, new FakeGitHubGateway(), new PolicyOptions());
            var result = await runner.ExecuteAsync(new ImplementerRunOptions(
                "any/repo",
                15,
                AgentRunMode.Feature,
                Guid.NewGuid(),
                tempDir,
                "mock-model",
                MaxIterations: 3,
                TokenBudget: 10_000,
                VerifyCommand: verifyCmd,
                BaseBranch: "main",
                DryRun: true));

            result.FinalStatus.ShouldBe(AgentRunStatus.WaitingHumanReview);
            result.ChangedFiles.ShouldContain("src/Feature.cs");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ImplementerRunnerResetsVerificationAfterWriteFileSoBrokenCodeIsCaught()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"impl-stale-verify-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            // Verification passes only when src/Broken.cs does NOT exist.
            var verifyCmd = OperatingSystem.IsWindows()
                ? "if exist src\\Broken.cs exit /b 1"
                : "test ! -f src/Broken.cs";

            var factory = new ScriptedChatClientFactory(step => step switch
            {
                // First verifies clean workspace (passes), THEN writes Broken.cs and stops without re-verifying.
                0 => new ChatResponse(new ChatMessage(ChatRole.Assistant, [
                    new FunctionCallContent("c1", "run_verification", new Dictionary<string, object?>()),
                    new FunctionCallContent("c2", "write_file", new Dictionary<string, object?> { ["relativePath"] = "src/Broken.cs", ["content"] = "// broken" }),
                ])),
                _ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "Terminado.")),
            });

            var runner = new ImplementerRunner(factory, new FakeGitHubGateway(), new PolicyOptions());
            var result = await runner.ExecuteAsync(new ImplementerRunOptions(
                "any/repo",
                16,
                AgentRunMode.Feature,
                Guid.NewGuid(),
                tempDir,
                "mock-model",
                MaxIterations: 3,
                TokenBudget: 10_000,
                VerifyCommand: verifyCmd,
                BaseBranch: "main",
                DryRun: true));

            result.FinalStatus.ShouldBe(AgentRunStatus.NeedsHuman);
            result.DiagnosticSummary.ShouldContain("verificación final");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ImplementerRunnerBlocksGitConfigReadAndSymlinkEscape()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"impl-symlink-{Guid.NewGuid():N}");
        var outsideFile = Path.Combine(Path.GetTempPath(), $"outside-secret-{Guid.NewGuid():N}.txt");
        Directory.CreateDirectory(Path.Combine(tempDir, ".git"));
        Directory.CreateDirectory(Path.Combine(tempDir, "src"));
        await File.WriteAllTextAsync(Path.Combine(tempDir, ".git", "config"), "extraheader = secret-token");
        await File.WriteAllTextAsync(outsideFile, "TOP_SECRET_OUTSIDE");
        File.CreateSymbolicLink(Path.Combine(tempDir, "src", "escape.txt"), outsideFile);

        var capturedToolOutputs = new List<string>();
        try
        {
            var step = 0;
            var factory = new ScriptedChatClientFactory(_ => step++ switch
            {
                0 => new ChatResponse(new ChatMessage(ChatRole.Assistant, [
                    new FunctionCallContent("c1", "read_file", new Dictionary<string, object?> { ["relativePath"] = ".git/config" }),
                    new FunctionCallContent("c2", "read_file", new Dictionary<string, object?> { ["relativePath"] = "src/escape.txt" }),
                    new FunctionCallContent("c3", "write_file", new Dictionary<string, object?> { ["relativePath"] = "src/escape.txt", ["content"] = "pwned" }),
                ])),
                _ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "Done.")),
            });

            // Intercept messages via custom chat client to inspect tool outputs directly.
            var capturingFactory = new CapturingChatClientFactory(factory, capturedToolOutputs);
            var runner = new ImplementerRunner(capturingFactory, new FakeGitHubGateway(), new PolicyOptions());
            var result = await runner.ExecuteAsync(new ImplementerRunOptions(
                "any/repo",
                17,
                AgentRunMode.Feature,
                Guid.NewGuid(),
                tempDir,
                "mock-model",
                MaxIterations: 3,
                TokenBudget: 10_000,
                VerifyCommand: "echo ok",
                BaseBranch: "main",
                DryRun: true));

            result.FinalStatus.ShouldBe(AgentRunStatus.NeedsHuman);
            (await File.ReadAllTextAsync(outsideFile)).ShouldBe("TOP_SECRET_OUTSIDE");
            capturedToolOutputs.ShouldNotContain(x => x.Contains("secret-token", StringComparison.Ordinal));
            capturedToolOutputs.ShouldNotContain(x => x.Contains("TOP_SECRET_OUTSIDE", StringComparison.Ordinal));
            capturedToolOutputs.ShouldContain(x => x.Contains("POLICY_DENIED:PROTECTED_PATH", StringComparison.Ordinal));
            capturedToolOutputs.ShouldContain(x => x.Contains("Path traversal bloqueado", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
            if (File.Exists(outsideFile))
            {
                File.Delete(outsideFile);
            }
        }
    }

    [Fact]
    public async Task ImplementerRunnerEscalatesWhenMaxIterationsExhaustedMidToolLoop()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"impl-maxiter-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var factory = new ScriptedChatClientFactory(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, [
                new FunctionCallContent("c1", "write_file", new Dictionary<string, object?> { ["relativePath"] = "src/Partial.cs", ["content"] = "// wip" }),
            ])));

            var runner = new ImplementerRunner(factory, new FakeGitHubGateway(), new PolicyOptions());
            var result = await runner.ExecuteAsync(new ImplementerRunOptions(
                "any/repo",
                18,
                AgentRunMode.Feature,
                Guid.NewGuid(),
                tempDir,
                "mock-model",
                MaxIterations: 2,
                TokenBudget: 10_000,
                VerifyCommand: "echo ok",
                BaseBranch: "main",
                DryRun: true));

            result.FinalStatus.ShouldBe(AgentRunStatus.NeedsHuman);
            result.DiagnosticSummary.ShouldContain("máximo de 2 iteraciones");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ImplementerRunnerScrubsSecretsDuringVerification()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"impl-scrub-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var prevToken = Environment.GetEnvironmentVariable("GITHUB_TOKEN");
        Environment.SetEnvironmentVariable("GITHUB_TOKEN", "ghp_super_secret_should_not_leak");
        try
        {
            var verifyCmd = OperatingSystem.IsWindows()
                ? "if defined GITHUB_TOKEN exit /b 1"
                : "test -z \"$GITHUB_TOKEN\"";

            var factory = new ScriptedChatClientFactory(step => step switch
            {
                0 => new ChatResponse(new ChatMessage(ChatRole.Assistant, [
                    new FunctionCallContent("c1", "write_file", new Dictionary<string, object?> { ["relativePath"] = "src/Safe.cs", ["content"] = "// safe" }),
                    new FunctionCallContent("c2", "run_verification", new Dictionary<string, object?>()),
                ])),
                _ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "Verificado sin secretos.")),
            });

            var runner = new ImplementerRunner(factory, new FakeGitHubGateway(), new PolicyOptions());
            var result = await runner.ExecuteAsync(new ImplementerRunOptions(
                "any/repo",
                19,
                AgentRunMode.Feature,
                Guid.NewGuid(),
                tempDir,
                "mock-model",
                MaxIterations: 3,
                TokenBudget: 10_000,
                VerifyCommand: verifyCmd,
                BaseBranch: "main",
                DryRun: true));

            result.FinalStatus.ShouldBe(AgentRunStatus.WaitingHumanReview);
        }
        finally
        {
            Environment.SetEnvironmentVariable("GITHUB_TOKEN", prevToken);
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private sealed class CapturingChatClientFactory(IChatClientFactory inner, List<string> capturedToolOutputs) : IChatClientFactory
    {
        public IChatClient Create(string roleModel, TokenBudgetTracker? budget = null) =>
            new CapturingChatClient(inner.Create(roleModel, budget), capturedToolOutputs);
    }

    private sealed class CapturingChatClient(IChatClient inner, List<string> capturedToolOutputs) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            foreach (var msg in messages.Where(m => m.Role == ChatRole.Tool))
            {
                foreach (var res in msg.Contents.OfType<FunctionResultContent>())
                {
                    capturedToolOutputs.Add(res.Result?.ToString() ?? string.Empty);
                }
            }

            return inner.GetResponseAsync(messages, options, cancellationToken);
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            inner.GetStreamingResponseAsync(messages, options, cancellationToken);

        public object? GetService(Type serviceType, object? serviceKey = null) => inner.GetService(serviceType, serviceKey);
        public void Dispose() => inner.Dispose();
    }
}
