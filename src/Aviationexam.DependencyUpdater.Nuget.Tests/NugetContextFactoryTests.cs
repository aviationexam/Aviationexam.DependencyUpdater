using Aviationexam.DependencyUpdater.Common;
using Aviationexam.DependencyUpdater.Nuget.Factories;
using Aviationexam.DependencyUpdater.Nuget.Helpers;
using Aviationexam.DependencyUpdater.Nuget.Models;
using Aviationexam.DependencyUpdater.Nuget.Parsers;
using Aviationexam.DependencyUpdater.Nuget.Projects;
using Aviationexam.DependencyUpdater.Nuget.Services;
using Aviationexam.DependencyUpdater.Nuget.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using NuGet.Versioning;
using System.Collections.Generic;
using Xunit;
using static Aviationexam.DependencyUpdater.Nuget.Tests.Infrastructure.TestPackages;
using static Aviationexam.DependencyUpdater.Nuget.Tests.Projects.ProjectEvaluatorTests;

namespace Aviationexam.DependencyUpdater.Nuget.Tests;

public sealed class NugetContextFactoryTests
{
    [Fact]
    public void CreateContext_ExistingDirectory_KeepsConditionalReference()
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            ["Directory.Packages.props"] = CentralVersions("""<PackageVersion Include="A" Version="1.0.0" />"""),
            ["legacy/shared/data.txt"] = "",
            ["legacy/App.csproj"] = Project(Net80, """<PackageReference Include="A" Condition="Exists('$(MSBuildProjectDirectory)/shared')" />"""),
            ["modern/App.csproj"] = Project(Net100, """<PackageReference Include="A" />"""),
        };

        // Act
        var dependency = Assert.Single(GetDependencies(fileSystem));

        // Assert
        Assert.Equal([new NugetTargetFramework(Net100), new NugetTargetFramework(Net80)], dependency.TargetFrameworks);
    }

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
        Assert.Equal(
            [
                new(CentralVersionsFile("legacy/Directory.Packages.props"), new NugetPackageVersion("A", "1.0.0"), [new(NetStandard20)]),
                new(CentralVersionsFile("modern/Directory.Packages.props"), new NugetPackageVersion("A", "2.0.0"), [new(Net100)]),
            ],
            dependencies
        );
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
        Assert.Equal(
            [
                new(CentralVersionsFile("Directory.Packages.props"), new NugetPackageVersion("A", "10.0.0"), [new(Net100), new(Net80)]),
                new(CentralVersionsFile("Directory.Packages.props"), new NugetPackageVersion("A", "8.0.0"), [new(NetStandard20)]) { DeclarationIndex = 1 },
            ],
            dependencies
        );
    }

    [Fact]
    public void CreateContext_ConditionalCentralUpdate_TracksItsOwnDeclaration()
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            ["Directory.Packages.props"] = CentralVersions(
                """
                <PackageVersion Include="A" Version="1.0.0" />
                <PackageVersion Update="A" Version="2.0.0" Condition="'$(MSBuildProjectName)' == 'Legacy'" />
                """
            ),
            ["Legacy.csproj"] = Project("netstandard2.0", """<PackageReference Include="A" />"""),
            ["Modern.csproj"] = Project("net10.0", """<PackageReference Include="A" />"""),
        };

        // Act
        var dependencies = GetDependencies(fileSystem);

        // Assert
        Assert.Equal(
            [
                new(CentralVersionsFile("Directory.Packages.props"), new NugetPackageVersion("A", "1.0.0"), [new(Net100)]),
                new(CentralVersionsFile("Directory.Packages.props"), new NugetPackageVersion("A", "2.0.0"), [new(NetStandard20)]) { DeclarationIndex = 1 },
            ],
            dependencies
        );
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
        Assert.Equal(
            [
                new(CentralVersionsFile("unused/Directory.Packages.props"), new NugetPackageVersion("A", "2.0.0"), [NugetTargetFramework.Any]),
                new(CentralVersionsFile("used/Directory.Packages.props"), new NugetPackageVersion("A", "1.0.0"), [new(Net100)]),
            ],
            dependencies
        );
    }

    [Theory]
    [InlineData("HasTrailingSlash('shared')", null, "net10.0", "net10.0")]
    [InlineData("'$(Configuration)' == 'Release'", null, "net10.0", "net10.0")]
    [InlineData("'$(TargetFramework)' == 'net10.0'", "net10.0", "net10.0", "any")]
    [InlineData("'$(TargetFramework)' == 'net8.0'", "net8.0", "net8.0", "net10.0")]
    public void CreateContext_AlternativeDeclarations_UseTargetFrameworksOfPossibleOnes(
        string condition, string? firstCondition, string firstTargetFramework, string secondTargetFramework
    )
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
        Assert.Equal(
            [
                new(CentralVersionsFile("Directory.Packages.props"), new NugetPackageVersion("A", "1.0.0", firstCondition), [new(firstTargetFramework)]),
                new(CentralVersionsFile("Directory.Packages.props"), new NugetPackageVersion("A", "2.0.0"), [new(secondTargetFramework)]) { DeclarationIndex = 1 },
            ],
            dependencies
        );
    }

    [Fact]
    public void CreateContext_CombinedGroupAndItemConditions_UsesEvaluatedFramework()
    {
        const string groupCondition = "'$(TargetFramework)' == 'net8.0' Or '$(TargetFramework)' == 'net10.0'";
        const string itemCondition = "'$(TargetFramework)' == 'net10.0'";
        var fileSystem = new InMemoryFileSystem
        {
            ["Directory.Packages.props"] = $"""
                <Project>
                  <PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup>
                  <ItemGroup Condition="{groupCondition}">
                    <PackageVersion Include="A" Version="1.0.0" Condition="{itemCondition}" />
                  </ItemGroup>
                </Project>
                """,
            ["App.csproj"] = Project("net8.0;net10.0", """<PackageReference Include="A" />"""),
        };

        var dependency = Assert.Single(GetDependencies(fileSystem));

        Assert.Equal(new NugetPackageVersion("A", "1.0.0"), dependency.NugetPackage);
        Assert.Equal([new NugetTargetFramework(Net100)], dependency.TargetFrameworks);
        Assert.Equal([itemCondition, groupCondition], dependency.DeclarationConditions);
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
        Assert.Equal(
            [
                new(new NugetFile("App.csproj", ENugetFileType.Csproj), new NugetPackageReference("B", VersionRange.Parse("1.0.0")), [new(Net100)]),
            ],
            dependencies
        );
    }

    private static NugetFile CentralVersionsFile(string path) => new(path, ENugetFileType.DirectoryPackagesProps);

    private static IReadOnlyCollection<NugetDependency> GetDependencies(InMemoryFileSystem fileSystem)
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
            .Dependencies;
    }
}
