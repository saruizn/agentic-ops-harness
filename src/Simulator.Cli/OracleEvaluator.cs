using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Harness.Core.Scenarios;

namespace Simulator.Cli;

public sealed record OracleEvaluationResult(bool Passed, string? ActualValue, string Detail);

public static partial class OracleEvaluator
{
    [GeneratedRegex(@"^(?<name>[^\[]+)\[(?<index>\d+)\]$", RegexOptions.Compiled)]
    private static partial Regex ArraySegmentRegex();

    [GeneratedRegex(@"\{\{(?<key>[A-Za-z0-9_.\-]+)\}\}", RegexOptions.Compiled)]
    private static partial Regex TemplateTokenRegex();

    public static string ResolveTemplate(string input, IReadOnlyDictionary<string, string> variables)
    {
        if (string.IsNullOrEmpty(input) || variables.Count == 0)
        {
            return input;
        }

        return TemplateTokenRegex().Replace(input, match =>
        {
            var key = match.Groups["key"].Value;
            return variables.TryGetValue(key, out var val) ? val : match.Value;
        });
    }

    public static OracleEvaluationResult Evaluate(JsonElement root, EvalAssertionConfig assertion)
    {
        ArgumentNullException.ThrowIfNull(assertion);

        var (found, actual) = ResolveJsonPath(root, assertion.JsonPath);
        var op = assertion.Operator.Trim().ToLowerInvariant();

        if (op == "exists")
        {
            return new OracleEvaluationResult(
                found,
                actual,
                found ? $"'{assertion.JsonPath}' existe." : $"'{assertion.JsonPath}' no existe en el recurso.");
        }

        if (!found)
        {
            return new OracleEvaluationResult(false, null, $"No se encontró la ruta JSON '{assertion.JsonPath}'.");
        }

        var expected = assertion.Expected ?? string.Empty;
        var actualText = actual ?? string.Empty;

        return op switch
        {
            "equals" or "eq" => CompareEquals(assertion.JsonPath, actualText, expected),
            "notequals" or "neq" => new OracleEvaluationResult(
                !AreEqualValues(actualText, expected),
                actualText,
                $"'{assertion.JsonPath}': actual='{actualText}' != expected='{expected}'."),
            "contains" => new OracleEvaluationResult(
                actualText.Contains(expected, StringComparison.OrdinalIgnoreCase),
                actualText,
                $"'{assertion.JsonPath}': actual='{actualText}' contains '{expected}'."),
            "notempty" => new OracleEvaluationResult(
                !string.IsNullOrWhiteSpace(actualText) && actualText != "[]" && actualText != "0",
                actualText,
                $"'{assertion.JsonPath}': notEmpty actual='{actualText}'."),
            "gte" => CompareNumeric(assertion.JsonPath, actualText, expected, (a, e) => a >= e, ">="),
            "lte" => CompareNumeric(assertion.JsonPath, actualText, expected, (a, e) => a <= e, "<="),
            "gt" => CompareNumeric(assertion.JsonPath, actualText, expected, (a, e) => a > e, ">"),
            "lt" => CompareNumeric(assertion.JsonPath, actualText, expected, (a, e) => a < e, "<"),
            _ => new OracleEvaluationResult(false, actualText, $"Operador no soportado: '{assertion.Operator}'."),
        };
    }

    public static (bool Found, string? Value) ResolveJsonPath(JsonElement root, string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return (true, ElementToString(root));
        }

        var normalized = path.Trim();
        if (normalized.StartsWith("$.", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }
        else if (normalized.StartsWith('$'))
        {
            normalized = normalized[1..];
        }

        var current = root;
        var segments = normalized.Split('.', StringSplitOptions.RemoveEmptyEntries);

        foreach (var rawSegment in segments)
        {
            if (string.Equals(rawSegment, "length", StringComparison.OrdinalIgnoreCase) &&
                current.ValueKind == JsonValueKind.Array)
            {
                return (true, current.GetArrayLength().ToString(CultureInfo.InvariantCulture));
            }

            var arrayMatch = ArraySegmentRegex().Match(rawSegment);
            if (arrayMatch.Success)
            {
                var propName = arrayMatch.Groups["name"].Value;
                var index = int.Parse(arrayMatch.Groups["index"].Value, CultureInfo.InvariantCulture);

                if (!TryGetPropertyCaseInsensitive(current, propName, out var arrProp) ||
                    arrProp.ValueKind != JsonValueKind.Array ||
                    index < 0 ||
                    index >= arrProp.GetArrayLength())
                {
                    return (false, null);
                }

                current = arrProp[index];
                continue;
            }

            if (!TryGetPropertyCaseInsensitive(current, rawSegment, out var next))
            {
                return (false, null);
            }

            current = next;
        }

        return (true, ElementToString(current));
    }

    private static bool TryGetPropertyCaseInsensitive(JsonElement element, string propertyName, out JsonElement value)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            value = default;
            return false;
        }

        if (element.TryGetProperty(propertyName, out value))
        {
            return true;
        }

        foreach (var prop in element.EnumerateObject())
        {
            if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static OracleEvaluationResult CompareEquals(string path, string actual, string expected)
    {
        var passed = AreEqualValues(actual, expected);
        return new OracleEvaluationResult(
            passed,
            actual,
            passed
                ? $"OK '{path}' == '{expected}'."
                : $"FAIL '{path}': esperado '{expected}', obtenido '{actual}'.");
    }

    private static bool AreEqualValues(string actual, string expected)
    {
        if (string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (decimal.TryParse(actual, NumberStyles.Number, CultureInfo.InvariantCulture, out var aDec) &&
            decimal.TryParse(expected, NumberStyles.Number, CultureInfo.InvariantCulture, out var eDec))
        {
            return aDec == eDec;
        }

        return false;
    }

    private static OracleEvaluationResult CompareNumeric(
        string path,
        string actual,
        string expected,
        Func<decimal, decimal, bool> predicate,
        string symbol)
    {
        if (!decimal.TryParse(actual, NumberStyles.Number, CultureInfo.InvariantCulture, out var aDec) ||
            !decimal.TryParse(expected, NumberStyles.Number, CultureInfo.InvariantCulture, out var eDec))
        {
            return new OracleEvaluationResult(
                false,
                actual,
                $"FAIL '{path}': no se pudo comparar numéricamente actual='{actual}' {symbol} expected='{expected}'.");
        }

        var ok = predicate(aDec, eDec);
        return new OracleEvaluationResult(
            ok,
            actual,
            ok
                ? $"OK '{path}' ({aDec} {symbol} {eDec})."
                : $"FAIL '{path}': {aDec} no cumple {symbol} {eDec}.");
    }

    private static string ElementToString(JsonElement element) =>
        element.ValueKind switch
        {
            JsonValueKind.String => element.GetString() ?? string.Empty,
            JsonValueKind.Number => element.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Null => string.Empty,
            _ => element.GetRawText(),
        };
}
