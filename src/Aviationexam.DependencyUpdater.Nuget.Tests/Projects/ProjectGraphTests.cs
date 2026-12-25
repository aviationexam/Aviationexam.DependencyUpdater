using Aviationexam.DependencyUpdater.Nuget.Projects;
using Aviationexam.DependencyUpdater.Nuget.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;
using static Aviationexam.DependencyUpdater.Nuget.Tests.Projects.ProjectEvaluatorTests;

namespace Aviationexam.DependencyUpdater.Nuget.Tests.Projects;

public sealed class ProjectGraphTests
{
    private const string AppPath = "App/App.csproj";
    private const string LibraryPath = "Library/Library.csproj";
    private const string CorePath = "Core/Core.csproj";

    private const string LibraryReference = """<ProjectReference Include="..\Library\Library.csproj" />""";
    private const string CoreReference = """<ProjectReference Include="..\Core\Core.csproj" />""";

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
    public void GetTargetFrameworks_WindowsVersionIsOmitted_FindsReferencedProject()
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
        Assert.Equal(["net8.0-windows", "net8.0-windows7.0"], targetFrameworks);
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
    public void GetTargetFrameworks_ReferencingProjectDeclaresTheSamePackage_IsNotIncluded()
    {
        // Arrange
        var graph = CreateGraph(new InMemoryFileSystem
        {
            [AppPath] = Project("net10.0", $"""<PackageReference Include="A" Version="2.0.0" />{LibraryReference}"""),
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

    internal static ProjectGraph CreateGraph(InMemoryFileSystem fileSystem)
    {
        var evaluator = new ProjectEvaluator(fileSystem, NullLogger<ProjectEvaluator>.Instance, InMemoryFileSystem.RepositoryPath);

        return new ProjectGraph([
            .. fileSystem.EnumerateFiles(InMemoryFileSystem.RepositoryPath, "*.csproj", new EnumerationOptions())
                .SelectMany(x => evaluator.Evaluate(Path.GetRelativePath(InMemoryFileSystem.RepositoryPath, x), [])),
        ]);
    }
}
