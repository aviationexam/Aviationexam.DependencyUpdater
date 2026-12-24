using Aviationexam.DependencyUpdater.Nuget.Models;
using Aviationexam.DependencyUpdater.Nuget.Projects;
using Aviationexam.DependencyUpdater.Nuget.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace Aviationexam.DependencyUpdater.Nuget.Tests.Projects;

public sealed class ProjectEvaluatorTests
{
    private const string ProjectPath = "src/App/App.csproj";

    [Fact]
    public void Evaluate_TargetFrameworkFromDirectoryBuildProps_IsInherited()
    {
        var fileSystem = new InMemoryFileSystem
        {
            ["Directory.Build.props"] = "<Project><PropertyGroup><LibraryFramework>netstandard2.0</LibraryFramework></PropertyGroup></Project>",
            ["src/Directory.Build.props"] = """
                <Project>
                  <Import Project="$([MSBuild]::GetPathOfFileAbove('Directory.Build.props', '$(MSBuildThisFileDirectory)../'))" />
                  <PropertyGroup><TargetFrameworks>$(LibraryFramework);net10.0</TargetFrameworks></PropertyGroup>
                </Project>
                """,
            [ProjectPath] = """<Project><ItemGroup><PackageReference Include="A" Version="1.0.0" /></ItemGroup></Project>""",
        };

        Assert.Equal(["netstandard2.0: A 1.0.0", "net10.0: A 1.0.0"], Evaluate(fileSystem));
    }

    [Fact]
    public void Evaluate_WithoutTargetFramework_UsesConfiguredTargetFrameworks()
    {
        var fileSystem = new InMemoryFileSystem
        {
            [ProjectPath] = """<Project><ItemGroup><PackageReference Include="A" Version="1.0.0" /></ItemGroup></Project>""",
        };

        Assert.Equal(["net9.0: A 1.0.0"], Evaluate(fileSystem));
    }

    [Fact]
    public void Evaluate_CentralVersions_ComeFromNearestFile()
    {
        var fileSystem = new InMemoryFileSystem
        {
            ["Directory.Packages.props"] = CentralVersions("""<PackageVersion Include="A" Version="1.0.0" />"""),
            ["src/Directory.Packages.props"] = CentralVersions("""<PackageVersion Include="A" Version="2.0.0" />"""),
            [ProjectPath] = Project("net10.0", """<PackageReference Include="A" />"""),
        };

        Assert.Equal(["net10.0: A 2.0.0"], Evaluate(fileSystem));
    }

    [Fact]
    public void Evaluate_ConditionalCentralVersions_SelectsOneForEachTargetFramework()
    {
        var fileSystem = new InMemoryFileSystem
        {
            ["Directory.Packages.props"] = CentralVersions(
                """
                <PackageVersion Include="A" Version="8.0.0" Condition="'$(TargetFramework)' == 'net8.0'" />
                <PackageVersion Include="A" Version="10.0.0" Condition="'$(TargetFramework)' != 'net8.0'" />
                """
            ),
            [ProjectPath] = Project("net8.0;net9.0;net10.0", """<PackageReference Include="A" />"""),
        };

        Assert.Equal(["net8.0: A 8.0.0", "net9.0: A 10.0.0", "net10.0: A 10.0.0"], Evaluate(fileSystem));
    }

    [Fact]
    public void Evaluate_UpdatedCentralVersion_IsNotEditable()
    {
        var fileSystem = new InMemoryFileSystem
        {
            ["Directory.Packages.props"] = CentralVersions(
                """
                <PackageVersion Include="A" Version="10.0.0" />
                <PackageVersion Update="A" Version="8.0.0" Condition="'$(TargetFramework)' == 'net8.0'" />
                """
            ),
            [ProjectPath] = Project("net8.0;net10.0", """<PackageReference Include="A" />"""),
        };

        Assert.Equal(["net8.0: A 8.0.0 (fixed)", "net10.0: A 10.0.0"], Evaluate(fileSystem));
    }

    [Fact]
    public void Evaluate_VersionOverride_ReplacesCentralVersion()
    {
        var fileSystem = new InMemoryFileSystem
        {
            ["Directory.Packages.props"] = CentralVersions("""<PackageVersion Include="A" Version="1.0.0" />"""),
            [ProjectPath] = Project("net10.0", """<PackageReference Include="A" VersionOverride="2.0.0" />"""),
        };

        Assert.Equal(["net10.0: A 2.0.0 (fixed)"], Evaluate(fileSystem));
    }

    [Theory]
    [InlineData("true", new[] { "net10.0: A 1.0.0", "net10.0: B 1.0.0 (transitive)" })]
    [InlineData("false", new[] { "net10.0: A 1.0.0" })]
    public void Evaluate_UnreferencedCentralVersion_AppliesOnlyWithTransitivePinning(string transitivePinning, string[] expected)
    {
        var fileSystem = new InMemoryFileSystem
        {
            ["Directory.Build.props"] = $"<Project><PropertyGroup><CentralPackageTransitivePinningEnabled>{transitivePinning}</CentralPackageTransitivePinningEnabled></PropertyGroup></Project>",
            ["Directory.Packages.props"] = CentralVersions(
                """
                <PackageVersion Include="A" Version="1.0.0" />
                <PackageVersion Include="B" Version="1.0.0" />
                """
            ),
            [ProjectPath] = Project("net10.0", """<PackageReference Include="A" />"""),
        };

        Assert.Equal(expected, Evaluate(fileSystem));
    }

    [Fact]
    public void Evaluate_ImportedFile_AddsItsPackages()
    {
        var fileSystem = new InMemoryFileSystem
        {
            ["src/Shared.targets"] = """<Project><ItemGroup><PackageReference Include="A" Version="1.0.0" /></ItemGroup></Project>""",
            [ProjectPath] = """
                <Project>
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <Import Project="..\Shared.targets" />
                </Project>
                """,
        };

        Assert.Equal(["net10.0: A 1.0.0"], Evaluate(fileSystem));
    }

    internal static string Project(string targetFrameworks, string items) =>
        $"<Project><PropertyGroup><TargetFrameworks>{targetFrameworks}</TargetFrameworks></PropertyGroup><ItemGroup>{items}</ItemGroup></Project>";

    internal static string CentralVersions(string items) =>
        $"<Project><PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup><ItemGroup>{items}</ItemGroup></Project>";

    private static IEnumerable<string> Evaluate(InMemoryFileSystem fileSystem) => new ProjectEvaluator(
            fileSystem, NullLogger.Instance, InMemoryFileSystem.RepositoryPath
        )
        .Evaluate(ProjectPath, [new NugetTargetFramework("net9.0")])
        .SelectMany(x => x.Packages.Values.Select(package =>
            $"{x.Context.TargetFramework}: {package.Name} {package.Version.GetSerializedVersion()}{(package.IsReferenced ? "" : " (transitive)")}{(package.Declaration is null ? " (fixed)" : "")}"
        ));
}
