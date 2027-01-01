using Aviationexam.DependencyUpdater.Nuget.Projects;
using System;
using System.Collections.Generic;
using Xunit;

namespace Aviationexam.DependencyUpdater.Nuget.Tests.Projects;

public sealed class MsBuildExpressionTests
{
    private static readonly Dictionary<string, string> Properties = new(StringComparer.OrdinalIgnoreCase)
    {
        ["TargetFramework"] = "net8.0",
        ["MSBuildProjectName"] = "Library",
        ["Enabled"] = "true",
    };

    [Theory]
    [InlineData(null, true)]
    [InlineData("'$(TargetFramework)' == 'net8.0'", true)]
    [InlineData("'$(TargetFramework)'=='NET8.0'", true)]
    [InlineData("$(TargetFramework) == 'net8.0'", true)]
    [InlineData("'$(TargetFramework)' != 'net8.0'", false)]
    [InlineData("'$(TargetFramework)' == 'net10.0' or '$(TargetFramework)' == 'net8.0'", true)]
    [InlineData("'$(TargetFramework)' == 'net8.0' and '$(MSBuildProjectName)' != 'Library'", false)]
    [InlineData("!('$(TargetFramework)' == 'net10.0')", true)]
    [InlineData("'$(TargetFramework)|$(MSBuildProjectName)' == 'net8.0|Library'", true)]
    [InlineData("'$(Undefined)' == ''", true)]
    [InlineData("'$(Undefined)' == 'true'", false)]
    [InlineData("'$(Unknown)' == ''", null)]
    [InlineData("'$(Unknown)' == 'true'", null)]
    [InlineData("'true' == '$(Unknown)'", null)]
    [InlineData("'$(Unknown)' != 'true'", null)]
    [InlineData("'$(Unknown)' == 'true' and '$(TargetFramework)' == 'net10.0'", false)]
    [InlineData("'$(Unknown)' == 'true' or '$(TargetFramework)' == 'net8.0'", true)]
    [InlineData("!('$(Unknown)' == 'true')", null)]
    [InlineData("!('$(Unknown)' != 'true' and '$(TargetFramework)' == 'net8.0')", null)]
    [InlineData("!('$(Unknown)' != 'true' and '$(TargetFramework)' == 'net10.0')", true)]
    [InlineData("Exists('$(Unknown)/file.props')", null)]
    [InlineData("Exists('$(Unknown)/file.props') and '$(TargetFramework)' == 'net10.0'", false)]
    [InlineData("$([MSBuild]::IsTargetFrameworkCompatible('$(TargetFramework)', '$(Unknown)'))", null)]
    [InlineData("$([MSBuild]::IsTargetFrameworkCompatible('$(TargetFramework)', '$(Unknown)')) and '$(TargetFramework)' == 'net10.0'", false)]
    [InlineData("$(Unknown.StartsWith('net8'))", null)]
    [InlineData("$(Unknown.StartsWith('net8')) and '$(TargetFramework)' == 'net10.0'", false)]
    [InlineData("'$(Unknown.StartsWith('net8'))' == 'true' and '$(TargetFramework)' == 'net10.0'", false)]
    [InlineData("!$(Unknown.StartsWith('net8')) and '$(TargetFramework)' == 'net8.0'", null)]
    [InlineData("$(Enabled)", true)]
    [InlineData("$([MSBuild]::IsTargetFrameworkCompatible('$(TargetFramework)', 'net6.0'))", true)]
    [InlineData("!$([MSBuild]::IsTargetFrameworkCompatible('$(TargetFramework)', 'net9.0'))", true)]
    [InlineData("Exists('file.props')", true)]
    [InlineData("!Exists('missing.props')", true)]
    [InlineData("Exists('$([MSBuild]::Unsupported())')", null)]
    [InlineData("$(TargetFramework.StartsWith('net8'))", true)]
    [InlineData("$(TargetFramework.EndsWith('-windows'))", false)]
    [InlineData("!$(MSBuildProjectName.Contains(`Tests`))", true)]
    [InlineData("'$([System.String]::Copy('x'))' == 'x'", null)]
    [InlineData("'$(TargetFramework)' ==", null)]
    [InlineData("HasTrailingSlash('file') or '$(TargetFramework)' == 'net8.0'", null)]
    public void EvaluateCondition_ReturnsExpectedResult(string? condition, bool? expected)
    {
        // Act
        var result = MsBuildExpression.EvaluateCondition(condition, Properties, path => path is "file.props", name => name is "Unknown");

        // Assert
        Assert.Equal(expected, result);
    }
}
