using ControlPlane.Host.Services;
using Harness.AI;
using Harness.Core.Policies;
using Harness.GitHub;
using Implementer.Cli;
using NetArchTest.Rules;
using Shouldly;
using Simulator.Cli;
using Xunit;

namespace Harness.Architecture.Tests;

[Trait("Category", "Architecture")]
public sealed class HarnessArchitectureTests
{
    [Fact]
    public void HarnessCoreMustHaveZeroInfrastructureOrHostDependencies()
    {
        var result = Types.InAssembly(typeof(PolicyGateEvaluator).Assembly)
            .ShouldNot()
            .HaveDependencyOnAny(
                "Microsoft.EntityFrameworkCore",
                "Microsoft.AspNetCore",
                "Microsoft.Extensions.AI",
                "ModelContextProtocol",
                "YamlDotNet",
                "Harness.AI",
                "Harness.GitHub",
                "ControlPlane.Host",
                "Simulator.Cli",
                "Implementer.Cli")
            .GetResult();

        result.IsSuccessful.ShouldBeTrue(
            $"Harness.Core violó el aislamiento de dominio: {string.Join(", ", result.FailingTypeNames ?? [])}");
    }

    [Fact]
    public void SharedLibrariesMustNotDependOnControlPlaneOrEfCore()
    {
        var aiResult = Types.InAssembly(typeof(BudgetedChatClient).Assembly)
            .ShouldNot()
            .HaveDependencyOnAny("ControlPlane.Host", "Microsoft.EntityFrameworkCore", "Harness.GitHub")
            .GetResult();

        aiResult.IsSuccessful.ShouldBeTrue();

        var ghResult = Types.InAssembly(typeof(RestGitHubGateway).Assembly)
            .ShouldNot()
            .HaveDependencyOnAny("ControlPlane.Host", "Microsoft.EntityFrameworkCore", "Harness.AI")
            .GetResult();

        ghResult.IsSuccessful.ShouldBeTrue();
    }

    [Fact]
    public void AllHarnessAssembliesMustRemainCompletelyRepoAgnostic()
    {
        var assemblies = new[]
        {
            typeof(PolicyGateEvaluator).Assembly,
            typeof(BudgetedChatClient).Assembly,
            typeof(RestGitHubGateway).Assembly,
            typeof(SentinelService).Assembly,
            typeof(McpSimulatorRunner).Assembly,
            typeof(ImplementerRunner).Assembly,
        };

        foreach (var asm in assemblies)
        {
            var referencedNames = asm.GetReferencedAssemblies().Select(a => a.Name ?? string.Empty).ToList();
            referencedNames.ShouldNotContain(name => name.Contains("Household", StringComparison.OrdinalIgnoreCase));
            referencedNames.ShouldNotContain(name => name.StartsWith("Core.", StringComparison.OrdinalIgnoreCase));
            referencedNames.ShouldNotContain(name => name.StartsWith("Finance.", StringComparison.OrdinalIgnoreCase));
        }
    }
}
