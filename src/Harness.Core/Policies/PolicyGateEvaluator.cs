using Harness.Core.Domain;

namespace Harness.Core.Policies;

public sealed class PolicyOptions
{
    public const string SectionName = "Policy";

    public CollectionOfStrings AllowedRepositories { get; } = [];
    public CollectionOfStrings AllowedApprovers { get; } = [];
    public CollectionOfStrings ProtectedPathPrefixes { get; } =
    [
        ".git/",
        ".github/workflows/",
        ".github/CODEOWNERS",
        "AGENTS.md",
        "Directory.Build.props",
        "Directory.Packages.props",
        "tests/Architecture.Tests/",
    ];

    public int DailyRunLimit { get; set; } = 10;
    public int DefaultMaxIterations { get; set; } = 5;
    public int DefaultTokenBudget { get; set; } = 120_000;
    public int IncidentCooldownHours { get; set; } = 6;
    public double MinEvalCompletionRate { get; set; } = 0.85;
}

public sealed class CollectionOfStrings : List<string>;

public sealed record PolicyDecision(bool IsAllowed, string Code, string Reason)
{
    public static PolicyDecision Allow(string reason = "Aprobado por Policy Gate.") =>
        new(true, "ALLOWED", reason);

    public static PolicyDecision Deny(string code, string reason) =>
        new(false, code, reason);
}

public static class PolicyGateEvaluator
{
    public static string ComputeIncidentSignature(
        string repository,
        string serviceName,
        string requestName,
        string exceptionType) =>
        string.Join(
            '|',
            repository.Trim().ToLowerInvariant(),
            serviceName.Trim().ToLowerInvariant(),
            requestName.Trim().ToLowerInvariant(),
            exceptionType.Trim().ToLowerInvariant());

    public static bool ShouldOpenNewGitHubIssue(Incident? existing, DateTimeOffset now)
    {
        if (existing is null)
        {
            return true;
        }

        if (existing.Status != IncidentStatus.Resolved)
        {
            return false;
        }

        return existing.CooldownUntilUtc <= now;
    }

    public static PolicyDecision EvaluateDispatch(
        PolicyOptions options,
        string repository,
        string triggeredByActor,
        string triggerLabel,
        bool killSwitchEnabled,
        int runsDispatchedToday)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (killSwitchEnabled)
        {
            return PolicyDecision.Deny(
                "KILL_SWITCH_ACTIVE",
                "El Kill Switch global está activado. No se despachan ejecuciones de agentes.");
        }

        var normalizedLabel = triggerLabel.Trim().ToLowerInvariant();
        if (normalizedLabel is not ("ai-ready" or "ai-fix"))
        {
            return PolicyDecision.Deny(
                "UNSUPPORTED_LABEL",
                $"La etiqueta '{triggerLabel}' no dispara el Implementador (solo 'ai-ready' o 'ai-fix').");
        }

        if (options.AllowedRepositories.Count > 0 &&
            !options.AllowedRepositories.Any(r => string.Equals(r.Trim(), repository.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            return PolicyDecision.Deny(
                "REPOSITORY_NOT_ALLOWED",
                $"El repositorio '{repository}' no está en la lista blanca AllowedRepositories.");
        }

        if (options.AllowedApprovers.Count > 0 &&
            !options.AllowedApprovers.Any(a => string.Equals(a.Trim().TrimStart('@'), triggeredByActor.Trim().TrimStart('@'), StringComparison.OrdinalIgnoreCase)))
        {
            return PolicyDecision.Deny(
                "APPROVER_NOT_AUTHORIZED",
                $"El usuario '{triggeredByActor}' no está autorizado para aprobar ejecuciones autónomas.");
        }

        if (runsDispatchedToday >= options.DailyRunLimit)
        {
            return PolicyDecision.Deny(
                "DAILY_RUN_LIMIT_REACHED",
                $"Se alcanzó el tope diario de {options.DailyRunLimit} ejecuciones autónomas.");
        }

        return PolicyDecision.Allow($"Despacho autorizado para '{repository}' por '{triggeredByActor}' ({normalizedLabel}).");
    }

    public static PolicyDecision EvaluateChangedFiles(
        PolicyOptions options,
        IEnumerable<string> changedRelativePaths,
        bool allowProtectedPaths = false)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(changedRelativePaths);

        var paths = changedRelativePaths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Replace('\\', '/').Trim().TrimStart('/'))
            .ToList();

        if (paths.Count == 0)
        {
            return PolicyDecision.Deny("NO_CHANGES", "No hay archivos modificados para abrir PR.");
        }

        if (allowProtectedPaths)
        {
            return PolicyDecision.Allow("Cambios permitidos explícitamente por autorización de rutas protegidas.");
        }

        var violations = new List<string>();
        foreach (var path in paths)
        {
            foreach (var prefix in options.ProtectedPathPrefixes)
            {
                var normalizedPrefix = prefix.Replace('\\', '/').Trim().TrimStart('/');
                if (path.Equals(normalizedPrefix, StringComparison.OrdinalIgnoreCase) ||
                    path.StartsWith(normalizedPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    violations.Add(path);
                    break;
                }
            }
        }

        if (violations.Count > 0)
        {
            return PolicyDecision.Deny(
                "PROTECTED_PATHS_MODIFIED",
                $"Se intentó modificar ruta(s) protegida(s) sin autorización explícita: {string.Join(", ", violations)}.");
        }

        return PolicyDecision.Allow($"Todos los archivos ({paths.Count}) cumplen las políticas de rutas editables.");
    }

    public static PolicyDecision EvaluateTddRequirement(
        AgentRunMode mode,
        IEnumerable<string> changedRelativePaths)
    {
        if (mode != AgentRunMode.BugTdd)
        {
            return PolicyDecision.Allow("Modo FEATURE no requiere test de regresión TDD obligatorio.");
        }

        var paths = changedRelativePaths
            .Select(p => p.Replace('\\', '/').Trim())
            .ToList();

        var hasTestChange = paths.Any(p =>
            p.StartsWith("tests/", StringComparison.OrdinalIgnoreCase) ||
            p.Contains("Test", StringComparison.OrdinalIgnoreCase));

        return hasTestChange
            ? PolicyDecision.Allow("Requisito TDD verificado: incluye cambios en tests de regresión.")
            : PolicyDecision.Deny(
                "TDD_REGRESSION_TEST_MISSING",
                "En modo BUG_TDD es obligatorio incluir al menos un test de regresión en tests/ que reproduzca el fallo.");
    }
}
