using Aviationexam.DependencyUpdater.Common;
using Aviationexam.DependencyUpdater.Nuget.Extensions;
using Aviationexam.DependencyUpdater.Nuget.Factories;
using Aviationexam.DependencyUpdater.Nuget.Helpers;
using Aviationexam.DependencyUpdater.Nuget.Models;
using Aviationexam.DependencyUpdater.Nuget.Parsers;
using Aviationexam.DependencyUpdater.Nuget.Projects;
using Aviationexam.DependencyUpdater.Nuget.Services;
using Aviationexam.DependencyUpdater.Nuget.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using System.Collections.Generic;
using System.Linq;
using Xunit;
using static Aviationexam.DependencyUpdater.Nuget.Tests.Projects.ProjectEvaluatorTests;

namespace Aviationexam.DependencyUpdater.Nuget.Tests;

public sealed class NugetContextFactoryTests
{
    [Fact]
    public void CreateContext_CentralVersions_UseTargetFrameworksOfTheirOwnProjects()
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            ["legacy/Directory.Packages.props"] = CentralVersions("""<PackageVersion Include="A" Version="1.0.0" />"""),
            ["legacy/Legacy.csproj"] = Project("netstandard2.0", """<PackageReference Include="A" />"""),
            ["modern/Directory.Packages.props"] = CentralVersions("""<PackageVersion Include="A" Version="2.0.0" />"""),
            ["modern/Modern.csproj"] = Project("net10.0", """<PackageReference Include="A" />"""),
        };

        // Act
        var dependencies = GetDependencies(fileSystem);

        // Assert
        Assert.Equal(["A 1.0.0: netstandard2.0", "A 2.0.0: net10.0"], dependencies);
    }

    [Fact]
    public void CreateContext_ConditionOnProjectName_SeparatesDeclarations()
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            ["Directory.Packages.props"] = CentralVersions(
                """
                <PackageVersion Include="A" Version="10.0.0" Condition="'$(MSBuildProjectName)' != 'Legacy'" />
                <PackageVersion Include="A" Version="8.0.0" Condition="'$(MSBuildProjectName)' == 'Legacy'" />
                """
            ),
            ["Legacy.csproj"] = Project("netstandard2.0", """<PackageReference Include="A" />"""),
            ["Modern.csproj"] = Project("net8.0;net10.0", """<PackageReference Include="A" />"""),
        };

        // Act
        var dependencies = GetDependencies(fileSystem);

        // Assert
        Assert.Equal(["A 10.0.0: net10.0;net8.0", "A 8.0.0: netstandard2.0"], dependencies);
    }

    [Fact]
    public void CreateContext_UnreferencedCentralVersion_AllowsEveryTargetFramework()
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            ["used/Directory.Packages.props"] = CentralVersions("""<PackageVersion Include="A" Version="1.0.0" />"""),
            ["used/App.csproj"] = Project("net10.0", """<PackageReference Include="A" />"""),
            ["unused/Directory.Packages.props"] = CentralVersions("""<PackageVersion Include="A" Version="2.0.0" />"""),
        };

        // Act
        var dependencies = GetDependencies(fileSystem);

        // Assert
        Assert.Equal(["A 2.0.0: any", "A 1.0.0: net10.0"], dependencies);
    }

    [Theory]
    [InlineData("HasTrailingSlash('shared')", "net10.0", "net10.0")]
    [InlineData("'$(Configuration)' == 'Release'", "net10.0", "net10.0")]
    [InlineData("'$(TargetFramework)' == 'net10.0'", "net10.0", "any")]
    [InlineData("'$(TargetFramework)' == 'net8.0'", "net8.0", "net10.0")]
    public void CreateContext_AlternativeDeclarations_UseTargetFrameworksOfPossibleOnes(string condition, string firstTargetFramework, string secondTargetFramework)
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            ["Directory.Packages.props"] = $"""
                <Project>
                  <PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup>
                  <Choose>
                    <When Condition="{condition}"><ItemGroup><PackageVersion Include="A" Version="1.0.0" /></ItemGroup></When>
                    <Otherwise><ItemGroup><PackageVersion Include="A" Version="2.0.0" /></ItemGroup></Otherwise>
                  </Choose>
                </Project>
                """,
            ["App.csproj"] = Project("net10.0", """<PackageReference Include="A" />"""),
        };

        // Act
        var dependencies = GetDependencies(fileSystem);

        // Assert
        Assert.Equal([$"A 1.0.0: {firstTargetFramework}", $"A 2.0.0: {secondTargetFramework}"], dependencies);
    }

    [Fact]
    public void CreateContext_VersionFromProperty_IsSkipped()
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            ["App.csproj"] = Project("net10.0", """<PackageReference Include="A" Version="$(AVersion)" /><PackageReference Include="B" Version="1.0.0" />"""),
        };

        // Act
        var dependencies = GetDependencies(fileSystem);

        // Assert
        Assert.Equal(["B 1.0.0: net10.0"], dependencies);
    }

    private static IEnumerable<string> GetDependencies(InMemoryFileSystem fileSystem)
    {
        var conditionResolver = new ConditionalTargetFrameworkResolver(NullLogger<ConditionalTargetFrameworkResolver>.Instance);
        var factory = new NugetContextFactory(
            new NugetFinder(fileSystem),
            new NugetConfigParser(fileSystem, NullLogger<NugetConfigParser>.Instance),
            new NugetDirectoryPackagesPropsParser(fileSystem, NullLogger<NugetDirectoryPackagesPropsParser>.Instance, conditionResolver),
            new NugetCsprojParser(fileSystem, NullLogger<NugetCsprojParser>.Instance, conditionResolver),
            new DotnetToolsParser(fileSystem, NullLogger<DotnetToolsParser>.Instance),
            fileSystem,
            NullLogger<ProjectEvaluator>.Instance
        );

        return factory
            .CreateContext(
                new RepositoryConfig { RepositoryPath = InMemoryFileSystem.RepositoryPath, SubdirectoryPath = null, SourceBranchName = "main" },
                [new NugetTargetFramework("net9.0")]
            )
            .Dependencies
            .Select(x => $"{x.NugetPackage.GetPackageName()} {x.NugetPackage.GetVersion()!.GetSerializedVersion()}: {string.Join(';', x.TargetFrameworks.Select(targetFramework => targetFramework.TargetFramework))}");
    }
}
