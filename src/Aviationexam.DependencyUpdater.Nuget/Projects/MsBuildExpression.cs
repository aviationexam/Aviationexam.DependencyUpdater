using NuGet.Frameworks;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Aviationexam.DependencyUpdater.Nuget.Projects;

/// <summary>
/// Evaluates the MSBuild expressions that commonly decide which packages a project uses.
/// </summary>
public static partial class MsBuildExpression
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture | RegexOptions.CultureInvariant;

    [GeneratedRegex(@"\$\((?<name>[a-z_][\w\-]*)\)", Options, matchTimeoutMilliseconds: 100)]
    private static partial Regex PropertyRegex();

    [GeneratedRegex(@"\$\(\[MSBuild\]::IsTargetFrameworkCompatible\(\s*'(?<target>[^']*)'\s*,\s*'(?<candidate>[^']*)'\s*\)\)", Options, matchTimeoutMilliseconds: 100)]
    private static partial Regex IsTargetFrameworkCompatibleRegex();

    [GeneratedRegex(@"\$\((?<name>[a-z_][\w\-]*)\.(?<method>StartsWith|EndsWith|Contains)\(\s*(?<quote>['""`])(?<value>[^'""`$]*)\k<quote>\s*\)\)", Options, matchTimeoutMilliseconds: 100)]
    private static partial Regex StringMethodRegex();

    [GeneratedRegex(@"\bExists\(\s*'(?<path>[^']*)'\s*\)", Options, matchTimeoutMilliseconds: 100)]
    private static partial Regex ExistsRegex();

    [GeneratedRegex(@"\G\s*(?<token>'[^']*'|\$\([a-z_][\w\-]*\)|==|!=|[()!]|[\w.\-]+)\s*", Options, matchTimeoutMilliseconds: 100)]
    private static partial Regex TokenRegex();

    /// <summary>
    /// Replaces property references by their values. Like in MSBuild, an undefined property is empty.
    /// </summary>
    public static string Expand(string value, IReadOnlyDictionary<string, string> properties) => PropertyRegex().Replace(
        value,
        x => properties.GetValueOrDefault(x.Groups["name"].Value, string.Empty)
    );

    /// <param name="condition">The condition</param>
    /// <param name="properties">The property values</param>
    /// <param name="fileExists">Checks a path relative to the file that contains the condition</param>
    /// <returns>Null when the condition uses an unsupported expression.</returns>
    public static bool? EvaluateCondition(
        string? condition,
        IReadOnlyDictionary<string, string> properties,
        Func<string, bool> fileExists
    )
    {
        if (string.IsNullOrWhiteSpace(condition))
        {
            return true;
        }

        condition = IsTargetFrameworkCompatibleRegex().Replace(condition, x => IsCompatible(
            Expand(x.Groups["target"].Value, properties),
            Expand(x.Groups["candidate"].Value, properties)
        ).ToString());

        condition = StringMethodRegex().Replace(condition, x => EvaluateStringMethod(
            x.Groups["method"].Value,
            properties.GetValueOrDefault(x.Groups["name"].Value, string.Empty),
            x.Groups["value"].Value
        ).ToString());

        condition = ExistsRegex().Replace(condition, x => Expand(x.Groups["path"].Value, properties) is var path && path.Contains("$(", StringComparison.Ordinal)
            ? x.Value
            : fileExists(path).ToString()
        );

        var tokens = new Queue<string>();
        var position = 0;
        while (position < condition.Length)
        {
            var match = TokenRegex().Match(condition, position);
            if (!match.Success)
            {
                return null;
            }

            tokens.Enqueue(match.Groups["token"].Value);
            position += match.Length;
        }

        var result = ParseOr(tokens, properties);

        return tokens.Count == 0 ? result : null;
    }

    private static bool IsCompatible(string target, string candidate) => DefaultCompatibilityProvider.Instance.IsCompatible(
        NuGetFramework.Parse(target),
        NuGetFramework.Parse(candidate)
    );

    private static bool EvaluateStringMethod(string method, string text, string value) => method.ToUpperInvariant() switch
    {
        "STARTSWITH" => text.StartsWith(value, StringComparison.Ordinal),
        "ENDSWITH" => text.EndsWith(value, StringComparison.Ordinal),
        _ => text.Contains(value, StringComparison.Ordinal),
    };

    private static bool? ParseOr(Queue<string> tokens, IReadOnlyDictionary<string, string> properties)
    {
        var result = ParseAnd(tokens, properties);
        while (TryTake(tokens, "or"))
        {
            result |= ParseAnd(tokens, properties);
        }

        return result;
    }

    private static bool? ParseAnd(Queue<string> tokens, IReadOnlyDictionary<string, string> properties)
    {
        var result = ParseTerm(tokens, properties);
        while (TryTake(tokens, "and"))
        {
            result &= ParseTerm(tokens, properties);
        }

        return result;
    }

    private static bool? ParseTerm(Queue<string> tokens, IReadOnlyDictionary<string, string> properties)
    {
        if (TryTake(tokens, "!"))
        {
            return !ParseTerm(tokens, properties);
        }

        if (TryTake(tokens, "("))
        {
            var result = ParseOr(tokens, properties);

            return TryTake(tokens, ")") ? result : null;
        }

        if (ParseOperand(tokens, properties) is not { } left)
        {
            return null;
        }

        var isEqual = TryTake(tokens, "==");
        if (!isEqual && !TryTake(tokens, "!="))
        {
            return bool.TryParse(left, out var value) ? value : null;
        }

        return ParseOperand(tokens, properties) is { } right
            ? string.Equals(left, right, StringComparison.OrdinalIgnoreCase) == isEqual
            : null;
    }

    private static string? ParseOperand(Queue<string> tokens, IReadOnlyDictionary<string, string> properties)
    {
        if (!tokens.TryPeek(out var token) || token is "(" or ")" or "!" or "==" or "!=")
        {
            return null;
        }

        var operand = Expand(tokens.Dequeue().Trim('\''), properties);

        return operand.Contains("$(", StringComparison.Ordinal) ? null : operand;
    }

    private static bool TryTake(Queue<string> tokens, string token)
    {
        if (!tokens.TryPeek(out var next) || !string.Equals(next, token, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        tokens.Dequeue();

        return true;
    }
}
