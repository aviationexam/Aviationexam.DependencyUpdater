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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FindConflict_SiblingDeclarations_ReportsConsumerForEitherOrder(bool libraryFirst)
    {
        // Arrange
        var graph = CreateGraph(new InMemoryFileSystem
        {
            [AppPath] = Project("net10.0", $"""<PackageReference Include="B" Version="9.0.0" />{(libraryFirst ? LibraryReference + CoreReference : CoreReference + LibraryReference)}"""),
            [LibraryPath] = Project("net10.0", """<PackageReference Include="A" Version="1.0.0" />"""),
            [CorePath] = Project("net10.0", """<PackageReference Include="A" Version="1.0.0" />"""),
        });

        // Act
        var libraryConflict = CreateVersionSet(graph).FindConflict(Update(graph, LibraryPath, A2, AtLeast(B10)));
        var coreConflict = CreateVersionSet(graph).FindConflict(Update(graph, CorePath, A2, AtLeast(B10)));

        // Assert
        Assert.Equal(AppPath, libraryConflict?.Context.ProjectPath);
        Assert.Equal(AppPath, coreConflict?.Context.ProjectPath);
    }

    [Fact]
    public void FindConflict_AlternativeDependencyVersions_ChecksEachAndItsUpdate()
    {
        // Arrange
        var graph = CreateGraph(new InMemoryFileSystem
        {
            [AppPath] = Project("net10.0", """
                <PackageReference Include="A" Version="1.0.0" />
                <PackageReference Include="B" Version="10.0.0" />
                <PackageReference Update="B" Version="9.0.0" Condition="'$(Configuration)' == 'Release'" />
                """),
        });
        var versions = CreateVersionSet(graph);
        var update = Update(graph, AppPath, A2, AtLeast(B10));

        // Act
        var conflict = versions.FindConflict(update);
        versions.SetVersion(Update(graph, AppPath, B10) with { NugetDependency = Update(graph, AppPath, B10).NugetDependency with { DeclarationIndex = 1 } });
        var conflictAfterUpdate = versions.FindConflict(update);

        // Assert
        Assert.NotNull(conflict);
        Assert.Null(conflictAfterUpdate);
    }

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
    public void FindConflict_NearerDirectVersionWinsOverSiblingHigherVersion()
    {
        // Arrange
        var graph = CreateGraph(new InMemoryFileSystem
        {
            [AppPath] = Project("net10.0", $"""<PackageReference Include="B" Version="9.0.0" />{LibraryReference}{CoreReference}"""),
            [LibraryPath] = Project("net10.0", """<PackageReference Include="A" Version="1.0.0" />"""),
            [CorePath] = Project("net10.0", """<PackageReference Include="B" Version="10.0.0" />"""),
        });

        // Act
        var conflict = CreateVersionSet(graph).FindConflict(Update(graph, LibraryPath, A2, AtLeast(B10)));

        // Assert
        Assert.Equal(AppPath, conflict?.Context.ProjectPath);
    }

    [Fact]
    public void FindConflict_ConditionalPublicAlternative_FlowsWithoutPrivateAlternative()
    {
        // Arrange
        var graph = CreateGraph(new InMemoryFileSystem
        {
            [AppPath] = Project("net10.0", $"""<PackageReference Include="B" Version="9.0.0" />{LibraryReference}"""),
            [LibraryPath] = Project("net10.0", """
                <PackageReference Include="A" Version="1.0.0" PrivateAssets="all" />
                <PackageReference Update="A" PrivateAssets="none" Condition="'$(Configuration)' == 'Release'" />
                """),
        });
        var declaration = new PackageDeclaration(LibraryPath, "A", 0);

        // Act
        var conflict = CreateVersionSet(graph).FindConflict(Update(graph, LibraryPath, A2, AtLeast(B10)));

        // Assert
        var app = Assert.Single(graph.GetNodes(declaration), x => x.Context.ProjectPath == AppPath);
        Assert.All(app.Packages["A"].Package.PossiblePackages, package => Assert.False(package.IsPrivate));
        Assert.Equal(AppPath, conflict?.Context.ProjectPath);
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
        // Arrange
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
        // Arrange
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
        // Arrange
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
    [InlineData(true)]
    [InlineData(false)]
    public void FindConflict_GroupIntroducesPin_ChecksNewConsumer(bool pinFirst)
    {
        // Arrange
        const string props = "Directory.Packages.props";
        var graph = CreateGraph(new InMemoryFileSystem
        {
            ["Directory.Build.props"] = "<Project><PropertyGroup><CentralPackageTransitivePinningEnabled>true</CentralPackageTransitivePinningEnabled></PropertyGroup></Project>",
            [props] = CentralVersions("""<PackageVersion Include="A" Version="1.0.0" />"""),
            [LibraryPath] = Project("net10.0", """<PackageReference Include="A" />"""),
            [AppPath] = Project("net10.0", """<PackageReference Include="B" VersionOverride="1.0.0" /><PackageReference Include="C" VersionOverride="9.0.0" />"""),
        });
        graph.SetReachedPins(new HashSet<(ProjectContext, PackageDeclaration)>());
        var versions = CreateVersionSet(graph);
        var pin = Update(graph, props, A2, AtLeast(Package("C", 10, 0, 0)));
        var parent = Update(graph, AppPath, Package("B", 2, 0, 0), AtLeast(pinFirst ? A2 : Package("A", 1, 0, 0)));
        var first = pinFirst ? pin : parent;
        var second = pinFirst ? parent : pin;

        // Act
        Assert.Null(versions.FindConflict(first));
        versions.SetVersion(first);
        var conflict = versions.FindConflict(second);

        // Assert
        Assert.Equal(new ProjectContext(AppPath, "net10.0"), conflict?.Context);
        Assert.Equal("C", conflict?.Required.Name);
    }

    [Theory]
    [InlineData("A")]
    [InlineData("C")]
    public void FindConflict_SiblingProjectUsesLowerVersion_AllowsUpdate(string packageName)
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
        Assert.Null(conflict);
    }

    [Theory]
    [InlineData("A", false)] // the update of A raises only A, so B from the same list keeps its version
    [InlineData("B", true)]
    public void FindConflict_ListOfPackages_ChecksOnlyTheUpdatedPackage(string packageName, bool isConflict)
    {
        // Arrange
        var graph = CreateGraph(new InMemoryFileSystem
        {
            [AppPath] = Project("net10.0", $"""<PackageReference Include="B" Version="9.0.0" />{LibraryReference}"""),
            [LibraryPath] = Project("net10.0", """<PackageReference Include="A;B" Version="9.0.0" />"""),
        });

        // Act
        var conflict = CreateVersionSet(graph).FindConflict(Update(graph, LibraryPath, Package(packageName, 10, 0, 0)));

        // Assert
        Assert.Equal(isConflict ? AppPath : null, conflict?.Context.ProjectPath);
    }

    [Fact]
    public void FindConflict_ProjectAboveUsesLowerVersion_ReportsThatProject()
    {
        // Arrange
        var graph = CreateGraph(new InMemoryFileSystem
        {
            [AppPath] = Project("net10.0", LibraryReference),
            [LibraryPath] = Project("net10.0", $"""<PackageReference Include="B" Version="9.0.0" />{CoreReference}"""),
            [CorePath] = Project("net10.0", """<PackageReference Include="A" Version="1.0.0" />"""),
        });

        // Act
        var conflict = CreateVersionSet(graph).FindConflict(Update(graph, CorePath, A2, AtLeast(B10)));

        // Assert
        Assert.Equal(LibraryPath, conflict?.Context.ProjectPath);
    }

    [Fact]
    public void FindConflict_ReferencingProjectDeclaresSamePackage_NeedsUpdateOfBoth()
    {
        // Arrange
        var graph = CreateGraph(new InMemoryFileSystem
        {
            [AppPath] = Project("net10.0", $"""<PackageReference Include="A" Version="1.0.0" />{LibraryReference}"""),
            [LibraryPath] = Project("net10.0", """<PackageReference Include="A" Version="1.0.0" />"""),
        });
        var versions = CreateVersionSet(graph);
        var libraryUpdate = Update(graph, LibraryPath, A2);

        // Act
        var conflict = versions.FindConflict(libraryUpdate);
        versions.SetVersion(Update(graph, AppPath, A2));
        var conflictAfterUpdate = versions.FindConflict(libraryUpdate);

        // Assert
        Assert.Equal(AppPath, conflict?.Context.ProjectPath);
        Assert.Null(conflictAfterUpdate);
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("""<PackageReference Update="A" VersionOverride="1.0.0" Condition="'$(Configuration)' == 'Release'" />""", true)]
    public void FindConflict_CentralVersionUsedByBothProjects_ReportsOnlyLowerOverride(string versionOverride, bool isConflict)
    {
        // Arrange
        const string props = "Directory.Packages.props";
        var graph = CreateGraph(new InMemoryFileSystem
        {
            [props] = CentralVersions("""<PackageVersion Include="A" Version="1.0.0" />"""),
            [AppPath] = Project("net10.0", $"""<PackageReference Include="A" />{versionOverride}{LibraryReference}"""),
            [LibraryPath] = Project("net10.0", """<PackageReference Include="A" />"""),
        });

        // Act
        var conflict = CreateVersionSet(graph).FindConflict(Update(graph, props, A2));

        // Assert
        Assert.Equal(isConflict ? AppPath : null, conflict?.Context.ProjectPath);
    }

    [Theory]
    [InlineData("""<PackageReference Include="A" Version="1.0.0"><PrivateAssets Condition="'$(Configuration)' == 'Debug'">all</PrivateAssets></PackageReference>""", "")]
    [InlineData("""<PackageReference Include="A" Version="1.0.0" />""", """<ReferenceOutputAssembly Condition="'$(Configuration)' == 'Debug'">false</ReferenceOutputAssembly>""")]
    [InlineData("""<PackageReference Include="A" Version="1.0.0" />""", """<PrivateAssets Condition="'$(Configuration)' == 'Debug'">all</PrivateAssets>""")]
    public void FindConflict_HiddenInOneConfiguration_ReportsReferencingProject(string packageReference, string projectReferenceMetadata)
    {
        // Arrange
        var graph = CreateGraph(new InMemoryFileSystem
        {
            [AppPath] = Project("net10.0", $"""<PackageReference Include="B" Version="9.0.0" />{LibraryReference}"""),
            [LibraryPath] = Project("net10.0", $"""<ProjectReference Include="..\Core\Core.csproj">{projectReferenceMetadata}</ProjectReference>"""),
            [CorePath] = Project("net10.0", packageReference),
        });

        // Act
        var conflict = CreateVersionSet(graph).FindConflict(Update(graph, CorePath, A2, AtLeast(B10)));

        // Assert
        Assert.Equal(AppPath, conflict?.Context.ProjectPath);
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

    private static PackageVersionSet CreateVersionSet(
        ProjectGraph graph
    ) => new(graph, new Dictionary<Package, PackageVersionWithDependencySets?>());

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
