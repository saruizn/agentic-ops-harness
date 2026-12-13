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
            var (exitCode, verifyOut) = RunShellCommandRaw(workspaceFullPath, options.VerifyCommand);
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

            var gitSteps = new (string Label, string Command)[]
            {
                ("git checkout", $"git checkout -B {branchName}"),
                ("git add", "git add -A"),
                ("git commit", $"git commit -m \"{commitMsg}\""),
                ("git push", $"git push -u origin {branchName}"),
            };

            foreach (var (label, cmd) in gitSteps)
            {
                var (gitExit, gitOutput) = RunShellCommandRaw(workspaceFullPath, cmd);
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
                return WriteWorkspaceFile(workspaceRoot, rel, content, modifiedFiles);
            }

            if (string.Equals(call.Name, "run_verification", StringComparison.OrdinalIgnoreCase))
            {
                var (exitCode, output) = RunShellCommandRaw(workspaceRoot, verifyCommand);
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
        var canonicalRelative = Path.GetRelativePath(workspaceRoot, fullPath).Replace('\\', '/');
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
        var target = string.IsNullOrWhiteSpace(relativePath) || relativePath == "."
            ? workspaceRoot
            : ResolveSafePath(workspaceRoot, relativePath);

        if (!Directory.Exists(target))
        {
            return $"[NOT_FOUND] Directorio no existe: '{relativePath}'.";
        }

        var entries = Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(workspaceRoot, f).Replace('\\', '/'))
            .Where(p => !p.StartsWith(".git/", StringComparison.OrdinalIgnoreCase) &&
                        !p.Contains("/bin/", StringComparison.OrdinalIgnoreCase) &&
                        !p.Contains("/obj/", StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .Take(200)
            .ToList();

        return string.Join('\n', entries);
    }

    private static string ReadWorkspaceFile(string workspaceRoot, string relativePath)
    {
        var fullPath = ResolveSafePath(workspaceRoot, relativePath);
        if (!File.Exists(fullPath))
        {
            return $"[NOT_FOUND] Archivo no existe: '{relativePath}'.";
        }

        return Truncate(File.ReadAllText(fullPath, Encoding.UTF8), 16_000);
    }

    private static string ResolveSafePath(string workspaceRoot, string relativePath)
    {
        var combined = Path.GetFullPath(Path.Combine(workspaceRoot, relativePath));
        var rootWithSep = workspaceRoot.EndsWith(Path.DirectorySeparatorChar)
            ? workspaceRoot
            : workspaceRoot + Path.DirectorySeparatorChar;

        if (!combined.StartsWith(rootWithSep, StringComparison.Ordinal) &&
            !string.Equals(combined, workspaceRoot, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Path traversal bloqueado fuera del workspace: '{relativePath}'.");
        }

        return combined;
    }

    private static List<string> CollectChangedFiles(string workspaceRoot, HashSet<string> trackedWrites)
    {
        var set = new HashSet<string>(trackedWrites, StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(Path.Combine(workspaceRoot, ".git")))
        {
            var (exit, output) = RunShellCommandRaw(workspaceRoot, "git status --porcelain");
            if (exit == 0)
            {
                foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (line.Length > 3)
                    {
                        var file = line[3..].Trim().Trim('"');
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
        var (exit, output) = RunShellCommandRaw(workspaceRoot, command);
        return $"EXIT_CODE={exit}\n{Truncate(output, 4000)}";
    }

    private static (int ExitCode, string Output) RunShellCommandRaw(string workspaceRoot, string command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return (0, "No verification command configured.");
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

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("No se pudo iniciar el proceso de verificación.");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();

        if (!proc.WaitForExit((int)TimeSpan.FromMinutes(5).TotalMilliseconds))
        {
            try
            {
                proc.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // Process already exited.
            }

            return (-1, $"Command timed out after 5 minutes: '{command}'.");
        }

        var outputs = Task.WhenAll(stdoutTask, stderrTask).GetAwaiter().GetResult();
        var stdout = outputs[0];
        var stderr = outputs[1];

        var combined = string.IsNullOrWhiteSpace(stderr) ? stdout : $"{stdout}\n{stderr}";
        return (proc.ExitCode, combined);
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
