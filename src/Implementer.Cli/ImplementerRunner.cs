using System.Diagnostics;
using System.Globalization;
using System.Text;
using Harness.AI;
using Harness.Core.Domain;
using Harness.Core.Policies;
using Harness.GitHub;
using Microsoft.Extensions.AI;

namespace Implementer.Cli;

public sealed record ImplementerRunOptions(
    string Repository,
    int IssueNumber,
    AgentRunMode Mode,
    Guid RunId,
    string WorkspacePath,
    string ModelName,
    int MaxIterations,
    int TokenBudget,
    string VerifyCommand,
    string BaseBranch,
    bool DryRun);

public sealed record ImplementerRunResult(
    AgentRunStatus FinalStatus,
    string? BranchName,
    int? PullRequestNumber,
    int PromptTokens,
    int CompletionTokens,
    int IterationsUsed,
    string DiagnosticSummary,
    IReadOnlyList<string> ChangedFiles);

public sealed class ImplementerRunner(
    IChatClientFactory chatClientFactory,
    IGitHubGateway gitHubGateway,
    PolicyOptions policyOptions)
{
    private static readonly string[] NeedsHumanLabels = ["needs-human"];

    public async Task<ImplementerRunResult> ExecuteAsync(
        ImplementerRunOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);

        var workspaceFullPath = Path.GetFullPath(options.WorkspacePath);
        if (!Directory.Exists(workspaceFullPath))
        {
            return new ImplementerRunResult(
                AgentRunStatus.NeedsHuman,
                null,
                null,
                0,
                0,
                0,
                $"El directorio de workspace no existe: '{workspaceFullPath}'.",
                []);
        }

        var issue = await gitHubGateway.GetIssueAsync(options.Repository, options.IssueNumber, cancellationToken);
        if (issue is null)
        {
            return new ImplementerRunResult(
                AgentRunStatus.NeedsHuman,
                null,
                null,
                0,
                0,
                0,
                $"No se pudo leer la Issue #{options.IssueNumber} en '{options.Repository}'.",
                []);
        }

        var agentsGuidePath = Path.Combine(workspaceFullPath, "AGENTS.md");
        var agentsGuide = File.Exists(agentsGuidePath)
            ? await File.ReadAllTextAsync(agentsGuidePath, cancellationToken)
            : "(No se encontró AGENTS.md en la raíz del repositorio.)";

        var tracker = new TokenBudgetTracker(options.TokenBudget);
        var modifiedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var iterationsUsed = 0;
        var lastVerificationPassed = false;
        var lastVerificationOutput = string.Empty;

        using var llm = chatClientFactory.Create(options.ModelName, tracker);

        var tools = new List<AITool>
        {
            AIFunctionFactory.Create(
                (string relativePath) => ListWorkspaceFiles(workspaceFullPath, relativePath),
                "list_files",
                "Lista archivos dentro de una carpeta relativa del repositorio."),
            AIFunctionFactory.Create(
                (string relativePath) => ReadWorkspaceFile(workspaceFullPath, relativePath),
                "read_file",
                "Lee el contenido de un archivo relativo dentro del repositorio."),
            AIFunctionFactory.Create(
                (string relativePath, string content) => WriteWorkspaceFile(workspaceFullPath, relativePath, content, modifiedFiles),
                "write_file",
                "Sobrescribe o crea un archivo relativo dentro del repositorio (respetando rutas protegidas)."),
            AIFunctionFactory.Create(
                () => RunShellCommand(workspaceFullPath, options.VerifyCommand),
                "run_verification",
                "Ejecuta la verificación configurada (build + tests) en el workspace."),
        };

        var modeInstructions = options.Mode == AgentRunMode.BugTdd
            ? "MODO BUG_TDD OBLIGATORIO: Primero añade un test de regresión en tests/ que reproduzca el fallo, luego implementa el fix mínimo y verifica con run_verification."
            : "MODO FEATURE: Implementa el cambio respetando arquitectura, convenciones y tests del repositorio y verifica con run_verification.";

        var history = new List<ChatMessage>
        {
            new(
                ChatRole.System,
                $"Eres un ingeniero de software autónomo operando dentro de un harness seguro.\n{modeInstructions}\n\n" +
                $"Guía del repositorio (AGENTS.md):\n{Truncate(agentsGuide, 4000)}"),
            new(
                ChatRole.User,
                $"Repositorio: {options.Repository}\nIssue #{issue.Number}: {issue.Title}\n\n{issue.Body}"),
        };

        var chatOptions = new ChatOptions
        {
            ModelId = options.ModelName,
            Temperature = 0.1f,
            Tools = tools,
        };

        string finalAgentSummary = string.Empty;
        var completedNormally = false;

        try
        {
            for (var i = 0; i < options.MaxIterations; i++)
            {
                iterationsUsed = i + 1;
                var response = await llm.GetResponseAsync(history, chatOptions, cancellationToken);
                var assistantMsg = response.Messages.LastOrDefault() ?? new ChatMessage(ChatRole.Assistant, response.Text ?? string.Empty);
                history.Add(assistantMsg);

                var calls = assistantMsg.Contents.OfType<FunctionCallContent>().ToList();
                if (calls.Count == 0)
                {
                    finalAgentSummary = assistantMsg.Text ?? "Ejecución completada por el agente.";
                    completedNormally = true;
                    break;
                }

                foreach (var call in calls)
                {
                    var output = ExecuteToolCall(
                        call,
                        workspaceFullPath,
                        options.VerifyCommand,
                        modifiedFiles,
                        ref lastVerificationPassed,
                        ref lastVerificationOutput);

                    history.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(call.CallId, output)]));
                }
            }
        }
        catch (TokenBudgetExceededException ex)
        {
            return await EscalateToHumanAsync(
                options,
                tracker,
                iterationsUsed,
                $"Presupuesto de tokens agotado: {ex.Message}",
                modifiedFiles,
                cancellationToken);
        }

        var changedFiles = CollectChangedFiles(workspaceFullPath, modifiedFiles);

        if (!completedNormally)
        {
            return await EscalateToHumanAsync(
                options,
                tracker,
                iterationsUsed,
                $"El agente alcanzó el máximo de {options.MaxIterations} iteraciones sin finalizar la tarea.",
                changedFiles,
                cancellationToken);
        }

        var pathPolicy = PolicyGateEvaluator.EvaluateChangedFiles(policyOptions, changedFiles);
        if (!pathPolicy.IsAllowed)
        {
            return await EscalateToHumanAsync(
                options,
                tracker,
                iterationsUsed,
                $"[{pathPolicy.Code}] {pathPolicy.Reason}",
                changedFiles,
                cancellationToken);
        }

        var tddPolicy = PolicyGateEvaluator.EvaluateTddRequirement(options.Mode, changedFiles);
        if (!tddPolicy.IsAllowed)
        {
            return await EscalateToHumanAsync(
                options,
                tracker,
                iterationsUsed,
                $"[{tddPolicy.Code}] {tddPolicy.Reason}",
                changedFiles,
                cancellationToken);
        }

        if (!lastVerificationPassed && !string.IsNullOrWhiteSpace(options.VerifyCommand))
        {
            var (exitCode, verifyOut, _) = RunShellCommandRaw(workspaceFullPath, options.VerifyCommand, scrubSecrets: true, cancellationToken: cancellationToken);
            lastVerificationPassed = exitCode == 0;
            lastVerificationOutput = verifyOut;
        }

        if (!lastVerificationPassed && !string.IsNullOrWhiteSpace(options.VerifyCommand))
        {
            return await EscalateToHumanAsync(
                options,
                tracker,
                iterationsUsed,
                $"La verificación final ('{options.VerifyCommand}') falló:\n{Truncate(lastVerificationOutput, 1500)}",
                changedFiles,
                cancellationToken);
        }

        var branchName = string.Create(CultureInfo.InvariantCulture, $"ai/issue-{options.IssueNumber}");
        int? prNumber = null;

        if (!options.DryRun)
        {
            var commitMsg = string.Create(
                CultureInfo.InvariantCulture,
                $"feat(ai): resolve issue #{options.IssueNumber} ({options.Mode})");

            var gitSteps = new (string Label, string Command, bool NeedsGitHubPushAuth)[]
            {
                ("git checkout", $"git checkout -B {branchName}", false),
                ("git add", "git add -A", false),
                ("git commit", $"git commit -m \"{commitMsg}\"", false),
                ("git push", $"git push -u origin {branchName}", true),
            };

            foreach (var (label, cmd, needsPushAuth) in gitSteps)
            {
                var (gitExit, gitOutput, _) = RunShellCommandRaw(
                    workspaceFullPath,
                    cmd,
                    scrubSecrets: !needsPushAuth,
                    injectGitHubPushAuth: needsPushAuth,
                    cancellationToken: cancellationToken);
                if (gitExit != 0)
                {
                    return await EscalateToHumanAsync(
                        options,
                        tracker,
                        iterationsUsed,
                        $"Error ejecutando '{label}' (exit {gitExit}):\n{Truncate(gitOutput, 1500)}",
                        changedFiles,
                        cancellationToken);
                }
            }

            var prTitle = string.Create(CultureInfo.InvariantCulture, $"[AI/{options.Mode}] #{options.IssueNumber}: {issue.Title}");
            var prBody = BuildPullRequestBody(options, changedFiles, finalAgentSummary, tracker, iterationsUsed);
            prNumber = await gitHubGateway.CreatePullRequestAsync(
                options.Repository,
                prTitle,
                prBody,
                branchName,
                options.BaseBranch,
                cancellationToken);

            await gitHubGateway.CommentOnIssueAsync(
                options.Repository,
                options.IssueNumber,
                $"PR #{prNumber} abierta en rama `{branchName}` tras pasar la verificación. Pendiente de revisión humana.",
                cancellationToken);
        }

        return new ImplementerRunResult(
            AgentRunStatus.WaitingHumanReview,
            branchName,
            prNumber,
            tracker.PromptTokens,
            tracker.CompletionTokens,
            iterationsUsed,
            string.IsNullOrWhiteSpace(finalAgentSummary) ? "Cambios validados y listos para revisión humana." : finalAgentSummary,
            changedFiles);
    }

    private string ExecuteToolCall(
        FunctionCallContent call,
        string workspaceRoot,
        string verifyCommand,
        HashSet<string> modifiedFiles,
        ref bool lastVerificationPassed,
        ref string lastVerificationOutput)
    {
        try
        {
            if (string.Equals(call.Name, "list_files", StringComparison.OrdinalIgnoreCase))
            {
                var rel = GetArg(call, "relativePath");
                return ListWorkspaceFiles(workspaceRoot, rel);
            }

            if (string.Equals(call.Name, "read_file", StringComparison.OrdinalIgnoreCase))
            {
                var rel = GetArg(call, "relativePath");
                return ReadWorkspaceFile(workspaceRoot, rel);
            }

            if (string.Equals(call.Name, "write_file", StringComparison.OrdinalIgnoreCase))
            {
                var rel = GetArg(call, "relativePath");
                var content = GetArg(call, "content");
                var writeResult = WriteWorkspaceFile(workspaceRoot, rel, content, modifiedFiles);
                if (writeResult.StartsWith("OK:", StringComparison.Ordinal))
                {
                    lastVerificationPassed = false;
                }

                return writeResult;
            }

            if (string.Equals(call.Name, "run_verification", StringComparison.OrdinalIgnoreCase))
            {
                var (exitCode, output, _) = RunShellCommandRaw(workspaceRoot, verifyCommand, scrubSecrets: true);
                lastVerificationPassed = exitCode == 0;
                lastVerificationOutput = output;
                return $"EXIT_CODE={exitCode}\n{Truncate(output, 4000)}";
            }

            return $"[ERROR] Herramienta desconocida: {call.Name}";
        }
        catch (Exception ex)
        {
            return $"[ERROR] {ex.GetType().Name}: {ex.Message}";
        }
    }

    private async Task<ImplementerRunResult> EscalateToHumanAsync(
        ImplementerRunOptions options,
        TokenBudgetTracker tracker,
        int iterationsUsed,
        string reason,
        IEnumerable<string> changedFiles,
        CancellationToken cancellationToken)
    {
        if (!options.DryRun)
        {
            await gitHubGateway.AddLabelsAsync(options.Repository, options.IssueNumber, NeedsHumanLabels, cancellationToken);
            await gitHubGateway.CommentOnIssueAsync(
                options.Repository,
                options.IssueNumber,
                $"### Escalado a revisión humana (`needs-human`)\n\nEl Implementador detuvo la ejecución (`RunId: {options.RunId}`):\n\n> {reason}",
                cancellationToken);
        }

        return new ImplementerRunResult(
            AgentRunStatus.NeedsHuman,
            null,
            null,
            tracker.PromptTokens,
            tracker.CompletionTokens,
            iterationsUsed,
            reason,
            changedFiles.ToList());
    }

    private string WriteWorkspaceFile(
        string workspaceRoot,
        string relativePath,
        string content,
        HashSet<string> modifiedFiles)
    {
        var normalizedInput = relativePath.Replace('\\', '/').Trim().TrimStart('/');
        var fullPath = ResolveSafePath(workspaceRoot, normalizedInput);
        var canonicalRoot = ResolveCanonicalPath(workspaceRoot);
        var canonicalRelative = Path.GetRelativePath(canonicalRoot, fullPath).Replace('\\', '/');
        if (canonicalRelative is "." or "" || canonicalRelative.StartsWith("../", StringComparison.Ordinal))
        {
            return $"[POLICY_DENIED:INVALID_PATH] Ruta inválida o fuera del workspace: '{relativePath}'.";
        }

        var check = PolicyGateEvaluator.EvaluateChangedFiles(policyOptions, [canonicalRelative]);
        if (!check.IsAllowed)
        {
            return $"[POLICY_DENIED:{check.Code}] {check.Reason}";
        }

        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        File.WriteAllText(fullPath, content, Encoding.UTF8);
        modifiedFiles.Add(canonicalRelative);
        return $"OK: archivo '{canonicalRelative}' guardado ({content.Length} chars).";
    }

    private static string ListWorkspaceFiles(string workspaceRoot, string relativePath)
    {
        var canonicalRoot = ResolveCanonicalPath(workspaceRoot);
        var target = string.IsNullOrWhiteSpace(relativePath) || relativePath == "."
            ? canonicalRoot
            : ResolveSafePath(workspaceRoot, relativePath);

        if (!Directory.Exists(target))
        {
            return $"[NOT_FOUND] Directorio no existe: '{relativePath}'.";
        }

        var entries = new List<string>();
        var queue = new Queue<string>();
        queue.Enqueue(target);

        while (queue.Count > 0 && entries.Count < 200)
        {
            var currentDir = queue.Dequeue();
            foreach (var subDir in Directory.EnumerateDirectories(currentDir))
            {
                var dirInfo = new DirectoryInfo(subDir);
                if (dirInfo.LinkTarget is not null)
                {
                    continue;
                }

                var relDir = Path.GetRelativePath(canonicalRoot, subDir).Replace('\\', '/');
                if (IsIgnoredDirectory(relDir))
                {
                    continue;
                }

                queue.Enqueue(subDir);
            }

            foreach (var file in Directory.EnumerateFiles(currentDir))
            {
                var fileInfo = new FileInfo(file);
                if (fileInfo.LinkTarget is not null)
                {
                    continue;
                }

                var relFile = Path.GetRelativePath(canonicalRoot, file).Replace('\\', '/');
                if (!IsIgnoredDirectory(relFile))
                {
                    entries.Add(relFile);
                }
            }
        }

        entries.Sort(StringComparer.OrdinalIgnoreCase);
        return string.Join('\n', entries.Take(200));
    }

    private static bool IsIgnoredDirectory(string relativePath) =>
        relativePath.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
        relativePath.StartsWith(".git/", StringComparison.OrdinalIgnoreCase) ||
        relativePath.Contains("/bin/", StringComparison.OrdinalIgnoreCase) ||
        relativePath.EndsWith("/bin", StringComparison.OrdinalIgnoreCase) ||
        relativePath.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
        relativePath.Contains("/obj/", StringComparison.OrdinalIgnoreCase) ||
        relativePath.EndsWith("/obj", StringComparison.OrdinalIgnoreCase) ||
        relativePath.Equals("obj", StringComparison.OrdinalIgnoreCase);

    private static string ReadWorkspaceFile(string workspaceRoot, string relativePath)
    {
        var fullPath = ResolveSafePath(workspaceRoot, relativePath);
        var canonicalRoot = ResolveCanonicalPath(workspaceRoot);
        var canonicalRelative = Path.GetRelativePath(canonicalRoot, fullPath).Replace('\\', '/');
        if (canonicalRelative.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
            canonicalRelative.StartsWith(".git/", StringComparison.OrdinalIgnoreCase))
        {
            return $"[POLICY_DENIED:PROTECTED_PATH] Lectura bloqueada en metadatos de git: '{relativePath}'.";
        }

        if (!File.Exists(fullPath))
        {
            return $"[NOT_FOUND] Archivo no existe: '{relativePath}'.";
        }

        return Truncate(File.ReadAllText(fullPath, Encoding.UTF8), 16_000);
    }

    private static string ResolveSafePath(string workspaceRoot, string relativePath)
    {
        var canonicalRoot = ResolveCanonicalPath(workspaceRoot);
        var combined = Path.GetFullPath(Path.Combine(canonicalRoot, relativePath));
        EnsureInsideRoot(canonicalRoot, combined, relativePath);

        // Resolve any existing symlink target along the path so symlinks cannot escape workspaceRoot or bypass protected paths.
        var resolvedTarget = ResolveCanonicalPath(combined);
        EnsureInsideRoot(canonicalRoot, resolvedTarget, relativePath);

        return resolvedTarget;
    }

    private static void EnsureInsideRoot(string canonicalRoot, string candidatePath, string originalRelativePath)
    {
        var rootWithSep = canonicalRoot.EndsWith(Path.DirectorySeparatorChar)
            ? canonicalRoot
            : canonicalRoot + Path.DirectorySeparatorChar;

        if (!candidatePath.StartsWith(rootWithSep, StringComparison.Ordinal) &&
            !string.Equals(candidatePath, canonicalRoot, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Path traversal bloqueado fuera del workspace: '{originalRelativePath}'.");
        }
    }

    private static string ResolveCanonicalPath(string fullPath)
    {
        var normalized = Path.GetFullPath(fullPath);

        // Walk up to the deepest existing ancestor, resolving any symlink target there, then re-append remaining segments.
        var trailingSegments = new Stack<string>();
        var current = normalized;
        while (!string.IsNullOrEmpty(current) && !File.Exists(current) && !Directory.Exists(current))
        {
            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.Ordinal))
            {
                break;
            }

            trailingSegments.Push(Path.GetFileName(current));
            current = parent;
        }

        string resolvedBase = current;
        if (File.Exists(current))
        {
            var resolved = new FileInfo(current).ResolveLinkTarget(returnFinalTarget: true);
            if (resolved is not null)
            {
                resolvedBase = resolved.FullName;
            }
        }
        else if (Directory.Exists(current))
        {
            var resolved = new DirectoryInfo(current).ResolveLinkTarget(returnFinalTarget: true);
            if (resolved is not null)
            {
                resolvedBase = resolved.FullName;
            }
        }

        // Also check parent directories of resolvedBase for intermediate directory symlinks
        var parts = new Stack<string>();
        var probe = Path.GetFullPath(resolvedBase);
        while (true)
        {
            if (Directory.Exists(probe))
            {
                var link = new DirectoryInfo(probe).ResolveLinkTarget(returnFinalTarget: true);
                if (link is not null)
                {
                    probe = link.FullName;
                }
            }

            var parent = Path.GetDirectoryName(probe);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, probe, StringComparison.Ordinal))
            {
                break;
            }

            parts.Push(Path.GetFileName(probe));
            probe = parent;
        }

        var rebuilt = probe;
        while (parts.Count > 0)
        {
            rebuilt = Path.Combine(rebuilt, parts.Pop());
        }

        while (trailingSegments.Count > 0)
        {
            rebuilt = Path.Combine(rebuilt, trailingSegments.Pop());
        }

        return Path.GetFullPath(rebuilt);
    }

    private static List<string> CollectChangedFiles(string workspaceRoot, HashSet<string> trackedWrites)
    {
        var set = new HashSet<string>(trackedWrites, StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(Path.Combine(workspaceRoot, ".git")))
        {
            var (exit, _, stdoutOnly) = RunShellCommandRaw(workspaceRoot, "git status --porcelain -uall", scrubSecrets: true);
            if (exit == 0)
            {
                foreach (var rawLine in stdoutOnly.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    var line = rawLine.TrimEnd('\r');
                    if (line.Length <= 3)
                    {
                        continue;
                    }

                    var payload = line[3..].Trim();
                    // Handle renames/copies ("old -> new") so both source and destination are checked by policy.
                    var renameIdx = payload.IndexOf(" -> ", StringComparison.Ordinal);
                    if (renameIdx >= 0)
                    {
                        var from = payload[..renameIdx].Trim().Trim('"');
                        var to = payload[(renameIdx + 4)..].Trim().Trim('"');
                        if (!string.IsNullOrWhiteSpace(from))
                        {
                            set.Add(from.Replace('\\', '/'));
                        }

                        if (!string.IsNullOrWhiteSpace(to))
                        {
                            set.Add(to.Replace('\\', '/'));
                        }
                    }
                    else
                    {
                        var file = payload.Trim('"');
                        if (!string.IsNullOrWhiteSpace(file))
                        {
                            set.Add(file.Replace('\\', '/'));
                        }
                    }
                }
            }
        }

        return set.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string RunShellCommand(string workspaceRoot, string command)
    {
        var (exit, output, _) = RunShellCommandRaw(workspaceRoot, command, scrubSecrets: true);
        return $"EXIT_CODE={exit}\n{Truncate(output, 4000)}";
    }

    private static readonly string[] SecretEnvironmentVariables =
    [
        "GITHUB_TOKEN",
        "TARGET_REPO_TOKEN",
        "LLM_API_KEY",
        "CONTROL_PLANE_INGEST_TOKEN",
        "VERTEX_ACCESS_TOKEN",
        "OPENAI_API_KEY",
        "ANTHROPIC_API_KEY",
    ];

    private const int MaxStreamCaptureChars = 256 * 1024;

    private static (int ExitCode, string CombinedOutput, string StdoutOnly) RunShellCommandRaw(
        string workspaceRoot,
        string command,
        bool scrubSecrets = false,
        bool injectGitHubPushAuth = false,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return (0, "No verification command configured.", string.Empty);
        }

        var isWindows = OperatingSystem.IsWindows();
        var psi = new ProcessStartInfo
        {
            FileName = isWindows ? "cmd.exe" : "/bin/bash",
            WorkingDirectory = workspaceRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add(isWindows ? "/c" : "-lc");
        psi.ArgumentList.Add(command);

        if (scrubSecrets)
        {
            foreach (var secretVar in SecretEnvironmentVariables)
            {
                psi.Environment.Remove(secretVar);
            }
        }

        if (injectGitHubPushAuth)
        {
            var token = Environment.GetEnvironmentVariable("GITHUB_TOKEN");
            if (!string.IsNullOrWhiteSpace(token))
            {
                var basic = Convert.ToBase64String(Encoding.ASCII.GetBytes($"x-access-token:{token}"));
                psi.Environment["GIT_CONFIG_COUNT"] = "1";
                psi.Environment["GIT_CONFIG_KEY_0"] = "http.https://github.com/.extraheader";
                psi.Environment["GIT_CONFIG_VALUE_0"] = $"AUTHORIZATION: basic {basic}";
            }
        }

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("No se pudo iniciar el proceso de verificación.");
        var stdoutTask = ReadBoundedAsync(proc.StandardOutput, MaxStreamCaptureChars);
        var stderrTask = ReadBoundedAsync(proc.StandardError, MaxStreamCaptureChars);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromMinutes(5));

        try
        {
            proc.WaitForExitAsync(timeoutCts.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            try
            {
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(5000);
            }
            catch (InvalidOperationException)
            {
                // Process already exited.
            }

            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            return (-1, $"Command timed out after 5 minutes: '{command}'.", string.Empty);
        }

        var outputs = Task.WhenAll(stdoutTask, stderrTask).GetAwaiter().GetResult();
        var stdout = outputs[0];
        var stderr = outputs[1];

        var combined = string.IsNullOrWhiteSpace(stderr) ? stdout : $"{stdout}\n{stderr}";
        return (proc.ExitCode, combined, stdout);
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, int maxChars)
    {
        var sb = new StringBuilder();
        var buffer = new char[4096];
        var truncated = false;

        while (true)
        {
            var read = await reader.ReadAsync(buffer, 0, buffer.Length);
            if (read == 0)
            {
                break;
            }

            if (sb.Length < maxChars)
            {
                var toAppend = Math.Min(read, maxChars - sb.Length);
                sb.Append(buffer, 0, toAppend);
                if (toAppend < read)
                {
                    truncated = true;
                }
            }
            else
            {
                truncated = true;
            }
        }

        if (truncated)
        {
            sb.Append("\n...[output truncated]");
        }

        return sb.ToString();
    }

    private static string GetArg(FunctionCallContent call, string name) =>
        call.Arguments is not null && call.Arguments.TryGetValue(name, out var value)
            ? value?.ToString() ?? string.Empty
            : string.Empty;

    private static string BuildPullRequestBody(
        ImplementerRunOptions options,
        IReadOnlyList<string> changedFiles,
        string summary,
        TokenBudgetTracker tracker,
        int iterations)
    {
        var filesList = string.Join('\n', changedFiles.Select(f => $"- `{f}`"));
        return $"""
            ### Resumen (Generado por `agentic-ops-harness`)

            Closes #{options.IssueNumber}

            - **RunId:** `{options.RunId}`
            - **Modo:** `{options.Mode}`
            - **Modelo:** `{options.ModelName}`
            - **Iteraciones:** {iterations}/{options.MaxIterations}
            - **Tokens:** {tracker.PromptTokens} prompt / {tracker.CompletionTokens} completion (tope {tracker.MaxTokens})

            #### Diagnóstico del agente
            {summary}

            #### Archivos modificados
            {filesList}

            > **Auto-merge desactivado:** Esta PR requiere revisión y aprobación humana antes de fusionarse.
            """;
    }

    private static string Truncate(string input, int maxLength) =>
        input.Length <= maxLength ? input : input[..maxLength] + "\n... [truncado]";
}
