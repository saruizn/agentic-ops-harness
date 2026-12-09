using Harness.Core.Scenarios;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Simulator.Cli;

public static class ScenarioLoader
{
    private static readonly IDeserializer Deserializer = new DeserializerBuilder()
        .WithNamingConvention(CamelCaseNamingConvention.Instance)
        .IgnoreUnmatchedProperties()
        .Build();

    public static McpEvalScenario LoadFromYaml(string yamlContent)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(yamlContent);
        var dto = Deserializer.Deserialize<YamlScenarioDto>(yamlContent)
            ?? throw new InvalidOperationException("No se pudo deserializar el escenario YAML.");

        if (string.IsNullOrWhiteSpace(dto.Name))
        {
            throw new InvalidOperationException("El escenario YAML debe incluir el campo 'name'.");
        }

        var scenario = new McpEvalScenario
        {
            Name = dto.Name,
            Repository = dto.Repository ?? string.Empty,
            Description = dto.Description ?? string.Empty,
            MaxTurns = dto.MaxTurns > 0 ? dto.MaxTurns : 12,
            ExpectResourceReadBeforeWrite = dto.ExpectResourceReadBeforeWrite ?? true,
            ExpectErrorRecovery = dto.ExpectErrorRecovery ?? false,
        };

        if (dto.Actors is not null)
        {
            scenario.Actors.AddRange(dto.Actors);
        }

        if (dto.Steps is not null)
        {
            scenario.Steps.AddRange(dto.Steps);
        }

        if (dto.Assertions is not null)
        {
            scenario.Assertions.AddRange(dto.Assertions);
        }

        return scenario;
    }

    public static IReadOnlyList<McpEvalScenario> LoadFromPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        if (File.Exists(path))
        {
            return [LoadFromYaml(File.ReadAllText(path))];
        }

        if (!Directory.Exists(path))
        {
            throw new DirectoryNotFoundException($"No se encontró la ruta de escenarios: {path}");
        }

        var files = Directory.GetFiles(path, "*.yaml", SearchOption.AllDirectories)
            .Concat(Directory.GetFiles(path, "*.yml", SearchOption.AllDirectories))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return files.Select(f => LoadFromYaml(File.ReadAllText(f))).ToList();
    }

    private sealed class YamlScenarioDto
    {
        public string? Name { get; set; }
        public string? Repository { get; set; }
        public string? Description { get; set; }
        public int MaxTurns { get; set; }
        public bool? ExpectResourceReadBeforeWrite { get; set; }
        public bool? ExpectErrorRecovery { get; set; }
        public List<EvalActorConfig>? Actors { get; set; }
        public List<EvalStepConfig>? Steps { get; set; }
        public List<EvalAssertionConfig>? Assertions { get; set; }
    }
}
