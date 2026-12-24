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

    private static readonly Package A2 = Package("A", 2, 0, 0);
    private static readonly Package B9 = Package("B", 9, 0, 0);
    private static readonly Package B10 = Package("B", 10, 0, 0);

    private const string LibraryReference = """<ProjectReference Include="..\Library\Library.csproj" />""";
    private const string CoreReference = """<ProjectReference Include="..\Core\Core.csproj" />""";

    [Fact]
    public void FindConflict_ReferencingProjectUsesLowerVersion_ReportsThatProject()
    {
        // Arrange
        var graph = CreateGraph(new InMemoryFileSystem
        {
            [AppPath] = Project("net10.0", $"""<PackageReference Include="B" Version="9.0.0" />{LibraryReference}"""),
            [LibraryPath] = Project("netstandard2.0", """<PackageReference Include="A" Version="1.0.0" />"""),
        });

        // Act
        var conflict = CreateVersionSet(graph).FindConflict(Update(graph, LibraryPath, A2, AtLeast(B10)));

        // Assert
        Assert.NotNull(conflict);
        Assert.Equal(new ProjectContext(AppPath, "net10.0"), conflict.Context);
        Assert.Equal("9.0.0", conflict.CurrentVersion.GetSerializedVersion());
    }

    [Fact]
    public void FindConflict_UnrelatedProjectUsesLowerVersion_AllowsUpdate()
    {
        // Act
        var graph = CreateGraph(new InMemoryFileSystem
        {
            [AppPath] = Project("net10.0", """<PackageReference Include="B" Version="9.0.0" />"""),
            [LibraryPath] = Project("net10.0", """<PackageReference Include="A" Version="1.0.0" />"""),
        });

        // Act
        var conflict = CreateVersionSet(graph).FindConflict(Update(graph, LibraryPath, A2, AtLeast(B10)));

        // Assert
        Assert.Null(conflict);
    }

    [Theory]
    [InlineData("""<PackageReference Include="A" Version="1.0.0" PrivateAssets="all" />""")]
    [InlineData("""<PackageReference Include="A" Version="1.0.0"><PrivateAssets>all</PrivateAssets></PackageReference>""")]
    public void FindConflict_PrivatePackage_DoesNotReachReferencingProject(string packageReference)
    {
        // Act
        var graph = CreateGraph(new InMemoryFileSystem
        {
            [AppPath] = Project("net10.0", $"""<PackageReference Include="B" Version="9.0.0" />{LibraryReference}"""),
            [LibraryPath] = Project("netstandard2.0", packageReference),
        });

        // Act
        var conflict = CreateVersionSet(graph).FindConflict(Update(graph, LibraryPath, A2, AtLeast(B10)));

        // Assert
        Assert.Null(conflict);
    }

    [Fact]
    public void FindConflict_DependencyIsUpdatedFirst_AllowsUpdate()
    {
        // Arrange
        var graph = CreateGraph(new InMemoryFileSystem
        {
            [AppPath] = Project("net10.0", """<PackageReference Include="A" Version="1.0.0" /><PackageReference Include="B" Version="9.0.0" />"""),
        });
        var packageVersions = CreateVersionSet(graph);
        var updateOfA = Update(graph, AppPath, A2, AtLeast(B10));
        var conflictBeforeUpdateOfB = packageVersions.FindConflict(updateOfA);

        packageVersions.SetVersion(Update(graph, AppPath, B10));

        // Act
        var conflictAfterUpdateOfB = packageVersions.FindConflict(updateOfA);

        // Assert
        Assert.NotNull(conflictBeforeUpdateOfB);
        Assert.Null(conflictAfterUpdateOfB);
    }

    [Fact]
    public void FindConflict_VersionReplacedForOneTargetFramework_ReportsThatTargetFramework()
    {
        // Arrange
        var graph = CreateGraph(new InMemoryFileSystem
        {
            ["Directory.Packages.props"] = CentralVersions(
                """
                <PackageVersion Include="A" Version="1.0.0" />
                <PackageVersion Include="B" Version="10.0.0" />
                <PackageVersion Update="B" Version="8.0.0" Condition="'$(TargetFramework)' == 'net8.0'" />
                """
            ),
            [AppPath] = Project("net8.0;net10.0", """<PackageReference Include="A" /><PackageReference Include="B" />"""),
        });

        // Act
        var conflict = CreateVersionSet(graph).FindConflict(Update(graph, "Directory.Packages.props", A2, AtLeast(B9)));

        // Assert
        Assert.Equal("net8.0", conflict?.Context.TargetFramework);
    }

    [Fact]
    public void FindConflict_TransitivelyPinnedVersionIsTooLow_BlocksUpdate()
    {
        // Act
        var graph = CreateGraph(new InMemoryFileSystem
        {
            ["Directory.Build.props"] = "<Project><PropertyGroup><CentralPackageTransitivePinningEnabled>true</CentralPackageTransitivePinningEnabled></PropertyGroup></Project>",
            ["Directory.Packages.props"] = CentralVersions("""<PackageVersion Include="A" Version="1.0.0" /><PackageVersion Include="B" Version="9.0.0" />"""),
            [AppPath] = Project("net10.0", """<PackageReference Include="A" />"""),
        });

        // Act
        var conflict = CreateVersionSet(graph).FindConflict(Update(graph, "Directory.Packages.props", A2, AtLeast(B10)));

        // Assert
        Assert.NotNull(conflict);
    }

    [Theory]
    [InlineData("A", false)] // A is referenced by the application, so its dependency is as near as B
    [InlineData("C", true)] // C comes from a library, so B from the other library is nearer than the dependency of C
    public void FindConflict_VersionFromReferencedProject_CountsOnlyWhenItIsNearer(string packageName, bool isConflict)
    {
        // Arrange
        var graph = CreateGraph(new InMemoryFileSystem
        {
            [AppPath] = Project("net10.0", $"""<PackageReference Include="A" Version="1.0.0" />{LibraryReference}{CoreReference}"""),
            [LibraryPath] = Project("net10.0", """<PackageReference Include="B" Version="9.0.0" />"""),
            [CorePath] = Project("net10.0", """<PackageReference Include="C" Version="1.0.0" />"""),
        });

        // Act
        var conflict = CreateVersionSet(graph).FindConflict(Update(graph, packageName is "A" ? AppPath : CorePath, Package(packageName, 2, 0, 0), AtLeast(B10)));

        // Assert
        Assert.Equal(isConflict, conflict is not null);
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

    private static PackageVersionSet CreateVersionSet(ProjectGraph graph) => new(
        graph, new Dictionary<(Package, NugetTargetFramework), IReadOnlyCollection<PackageDependencyInfo>>()
    );

    /// <summary>
    /// Creates an update that has the same dependencies in every target framework.
    /// </summary>
    private static NugetUpdateCandidate Update(
        ProjectGraph graph, string filePath, Package package, params PackageDependencyInfo[] dependencies
    )
    {
        var targetFrameworks = graph.GetTargetFrameworks(new PackageDeclaration(filePath, package.Name, 0));

        return new NugetUpdateCandidate(
            new NugetDependency(
                new NugetFile(filePath, ENugetFileType.Csproj),
                new NugetPackageVersion(package.Name, "1.0.0"),
                targetFrameworks
            ),
            new PossiblePackageVersion(
                new PackageVersionWithDependencySets(package.Version)
                {
                    DependencySets = new Dictionary<EPackageSource, IReadOnlyCollection<DependencySet>>(),
                },
                [
                    .. targetFrameworks.Select(x => new DependencySet(x.TargetFramework, dependencies)),
                ]
            )
        );
    }
}
