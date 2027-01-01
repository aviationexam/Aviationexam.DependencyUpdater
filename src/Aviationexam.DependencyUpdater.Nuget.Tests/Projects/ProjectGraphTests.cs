using Aviationexam.DependencyUpdater.Common;
using Aviationexam.DependencyUpdater.Nuget.Models;
using Aviationexam.DependencyUpdater.Nuget.Projects;
using Aviationexam.DependencyUpdater.Nuget.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;
using static Aviationexam.DependencyUpdater.Nuget.Tests.Infrastructure.TestPackages;
using static Aviationexam.DependencyUpdater.Nuget.Tests.Projects.ProjectEvaluatorTests;

namespace Aviationexam.DependencyUpdater.Nuget.Tests.Projects;

public sealed class ProjectGraphTests
{
    private const string AppPath = "App/App.csproj";
    private const string LibraryPath = "Library/Library.csproj";
    private const string CorePath = "Core/Core.csproj";

    private static readonly Package B9 = Package("B", 9, 0, 0);
    private static readonly Package B10 = Package("B", 10, 0, 0);

    private const string LibraryReference = """<ProjectReference Include="..\Library\Library.csproj" />""";
    private const string CoreReference = """<ProjectReference Include="..\Core\Core.csproj" />""";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GetVersion_SiblingProjects_UsesHighestVersion(bool libraryFirst)
    {
        // Arrange
        var graph = CreateGraph(new InMemoryFileSystem
        {
            [AppPath] = Project("net10.0", $"""{(libraryFirst ? LibraryReference + CoreReference : CoreReference + LibraryReference)}"""),
            [LibraryPath] = Project("net10.0", """<PackageReference Include="B" Version="9.0.0" />"""),
            [CorePath] = Project("net10.0", """<PackageReference Include="B" Version="10.0.0" />"""),
        });
        var app = Assert.Single(graph.Nodes, x => x.Context.ProjectPath == AppPath);

        // Act
        var version = app.Packages["B"].GetVersion(x => x.Version);

        // Assert
        Assert.Equal(B10.Version, version);
    }

    [Fact]
    public void GetVersion_SiblingProjects_UsesLowestAlternativePerProject()
    {
        // Arrange
        var graph = CreateGraph(new InMemoryFileSystem
        {
            [AppPath] = Project("net10.0", LibraryReference + CoreReference),
            [LibraryPath] = Project("net10.0", """<PackageReference Include="B" Version="9.0.0" />"""),
            [CorePath] = Project("net10.0", """<PackageReference Include="B" Version="10.0.0" /><PackageReference Update="B" Version="9.0.0" Condition="'$(Configuration)' == 'Release'" />"""),
        });
        var app = Assert.Single(graph.Nodes, x => x.Context.ProjectPath == AppPath);

        // Act
        var version = app.Packages["B"].GetVersion(x => x.Version);

        // Assert
        Assert.Equal(B9.Version, version);
    }

    [Fact]
    public void GetTargetFrameworks_WindowsDefaultPlatformVersion_UsesNearest()
    {
        // Arrange
        var graph = CreateGraph(new InMemoryFileSystem
        {
            [AppPath] = Project("net8.0-windows", LibraryReference),
            [LibraryPath] = Project("net8.0-windows7.0", """<PackageReference Include="A" Version="1.0.0" />"""),
        });

        // Act
        var targetFrameworks = GetTargetFrameworks(graph, LibraryPath, "A");

        // Assert
        Assert.Contains("net8.0-windows", targetFrameworks);
    }

    [Fact]
    public void GetTargetFrameworks_ConditionalProjectReferenceRemove_IsIgnored()
    {
        // Arrange
        var graph = CreateGraph(new InMemoryFileSystem
        {
            [AppPath] = Project("net10.0", $"""{LibraryReference}<ProjectReference Remove="..\Library\Library.csproj" Condition="'$(Configuration)' == 'Release'" />"""),
            [LibraryPath] = Project("net8.0", """<PackageReference Include="A" Version="1.0.0" />"""),
        });

        // Act
        var targetFrameworks = GetTargetFrameworks(graph, LibraryPath, "A");

        // Assert
        Assert.Contains("net10.0", targetFrameworks);
    }

    [Theory]
    [InlineData("A")]
    [InlineData("B")]
    public void GetNodes_ListOfPackages_FindsProjectOfEachPackage(string packageName)
    {
        // Arrange
        var graph = CreateGraph(new InMemoryFileSystem
        {
            [AppPath] = Project("net10.0", """<PackageReference Include="A;B" Version="1.0.0" />"""),
        });

        // Act
        var node = Assert.Single(graph.GetNodes(new PackageDeclaration(AppPath, packageName, 0)));

        // Assert
        Assert.Equal(["A", "B"], node.Packages.Keys);
        Assert.Equal(["net10.0"], GetTargetFrameworks(graph, AppPath, packageName));
    }

    [Fact]
    public void GetTargetFrameworks_IncludesProjectsThatReferenceTheLibrary()
    {
        // Arrange
        var graph = CreateGraph(new InMemoryFileSystem
        {
            [AppPath] = Project("net10.0", LibraryReference),
            [LibraryPath] = Project("netstandard2.0", CoreReference),
            [CorePath] = Project("netstandard2.0", """<PackageReference Include="A" Version="1.0.0" />"""),
        });

        // Act
        var targetFrameworks = GetTargetFrameworks(graph, CorePath, "A");

        // Assert
        Assert.Equal(["net10.0", "netstandard2.0"], targetFrameworks);
    }

    [Fact]
    public void GetTargetFrameworks_ReferencedProjectHasMoreTargetFrameworks_UsesNearestOne()
    {
        // Arrange
        var graph = CreateGraph(new InMemoryFileSystem
        {
            [AppPath] = Project("net10.0", LibraryReference),
            [LibraryPath] = Project("netstandard2.0;net8.0", """<PackageReference Include="A" Version="1.0.0" Condition="'$(TargetFramework)' == 'netstandard2.0'" />"""),
        });

        // Act
        var targetFrameworks = GetTargetFrameworks(graph, LibraryPath, "A");

        // Assert
        Assert.Equal(["netstandard2.0"], targetFrameworks);
    }

    [Fact]
    public void GetTargetFrameworks_ReferenceOnlyForBuildOrder_IsNotFollowed()
    {
        // Arrange
        var graph = CreateGraph(new InMemoryFileSystem
        {
            [AppPath] = Project("net10.0", """<ProjectReference Include="..\Library\Library.csproj" ReferenceOutputAssembly="false" />"""),
            [LibraryPath] = Project("netstandard2.0", """<PackageReference Include="A" Version="1.0.0" />"""),
        });

        // Act
        var targetFrameworks = GetTargetFrameworks(graph, LibraryPath, "A");

        // Assert
        Assert.Equal(["netstandard2.0"], targetFrameworks);
    }

    [Fact]
    public void GetTargetFrameworks_CircularReference_Terminates()
    {
        // Arrange
        var graph = CreateGraph(new InMemoryFileSystem
        {
            [LibraryPath] = Project("net8.0", CoreReference),
            [CorePath] = Project("net8.0", $"""<PackageReference Include="A" Version="1.0.0" />{LibraryReference}"""),
        });

        // Act
        var targetFrameworks = GetTargetFrameworks(graph, CorePath, "A");

        // Assert
        Assert.Equal(["net8.0"], targetFrameworks);
    }

    private static IEnumerable<string> GetTargetFrameworks(ProjectGraph graph, string filePath, string packageName) => graph
        .GetTargetFrameworks(new PackageDeclaration(filePath, packageName, 0))
        .Select(x => x.TargetFramework);

    private static ProjectGraph CreateGraph(InMemoryFileSystem fileSystem)
    {
        var evaluator = new ProjectEvaluator(fileSystem, NullLogger<ProjectEvaluator>.Instance, InMemoryFileSystem.RepositoryPath);

        return new ProjectGraph([
            .. fileSystem.EnumerateFiles(InMemoryFileSystem.RepositoryPath, "*.csproj", new EnumerationOptions())
                .SelectMany(x => evaluator.Evaluate(Path.GetRelativePath(InMemoryFileSystem.RepositoryPath, x), [])),
        ]);
    }
}
