using Aviationexam.DependencyUpdater.Common;
using Aviationexam.DependencyUpdater.Nuget.Extensions;
using Aviationexam.DependencyUpdater.Nuget.Models;
using Aviationexam.DependencyUpdater.Nuget.Projects;
using Aviationexam.DependencyUpdater.Nuget.Services;
using Aviationexam.DependencyUpdater.Nuget.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Xunit;
using static Aviationexam.DependencyUpdater.Nuget.Tests.Infrastructure.TestPackages;
using static Aviationexam.DependencyUpdater.Nuget.Tests.Projects.ProjectEvaluatorTests;

namespace Aviationexam.DependencyUpdater.Nuget.Tests.Projects;

/// <summary>
/// The expected results match what <c>dotnet restore</c> does with the same projects and packages when it uses the legacy dependency resolver.
/// An update that breaks an upper version limit is also blocked where NuGet reports only a warning.
/// </summary>
public sealed class UpdateSelectorTests
{
    private const string AppPath = "App/App.csproj";
    private const string LibraryPath = "Library/Library.csproj";
    private const string CorePath = "Core/Core.csproj";
    private const string PropsPath = "Directory.Packages.props";

    private const string LibraryReference = """<ProjectReference Include="..\Library\Library.csproj" />""";
    private const string CoreReference = """<ProjectReference Include="..\Core\Core.csproj" />""";

    private static readonly Package A1 = Package("A", 1, 0, 0);
    private static readonly Package A2 = Package("A", 2, 0, 0);
    private static readonly Package B1 = Package("B", 1, 0, 0);
    private static readonly Package B2 = Package("B", 2, 0, 0);
    private static readonly Package B3 = Package("B", 3, 0, 0);
    private static readonly Package C1 = Package("C", 1, 0, 0);
    private static readonly Package C2 = Package("C", 2, 0, 0);
    private static readonly Package X1 = Package("X", 1, 0, 0);
    private static readonly Package X2 = Package("X", 2, 0, 0);
    private static readonly Package Y1 = Package("Y", 1, 0, 0);

    private static readonly InMemoryPackageFeed FeedWithA2RequiringB2 = new()
    {
        { A1, [] },
        { A2, [new DependencySet(NetStandard20, [AtLeast(B2)])] },
        { B1, [] },
        { B2, [] },
    };

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public async Task ReferencingProjectUsesLowerVersion_BlocksUpdate(int versionInApplication, bool isUpdated)
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            [AppPath] = Project(Net100, $"""<PackageReference Include="B" Version="{versionInApplication}.0.0" />{LibraryReference}"""),
            [LibraryPath] = Project(NetStandard20, """<PackageReference Include="A" Version="1.0.0" />"""),
        };

        // Act
        var updates = await SelectAsync(fileSystem, FeedWithA2RequiringB2, new Update(LibraryPath, A2));

        // Assert
        Assert.Equal(isUpdated ? [new Update(LibraryPath, A2)] : [], updates);
    }

    [Fact]
    public async Task UnrelatedProjectUsesLowerVersion_AllowsUpdate()
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            [AppPath] = Project(Net100, """<PackageReference Include="B" Version="1.0.0" />"""),
            [LibraryPath] = Project(Net100, """<PackageReference Include="A" Version="1.0.0" />"""),
        };

        // Act
        var updates = await SelectAsync(fileSystem, FeedWithA2RequiringB2, new Update(LibraryPath, A2));

        // Assert
        Assert.Equal([new Update(LibraryPath, A2)], updates);
    }

    [Theory]
    [InlineData("""<PackageReference Include="A" Version="1.0.0" PrivateAssets="all" />""", LibraryReference)]
    [InlineData("""<PackageReference Include="A" Version="1.0.0"><PrivateAssets>all</PrivateAssets></PackageReference>""", LibraryReference)]
    [InlineData("""<PackageReference Include="A" Version="1.0.0" />""", """<ProjectReference Include="..\Library\Library.csproj" ReferenceOutputAssembly="false" />""")]
    public async Task PackageDoesNotReachReferencingProject_AllowsUpdate(string packageReference, string projectReference)
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            [AppPath] = Project(Net100, $"""<PackageReference Include="B" Version="1.0.0" />{projectReference}"""),
            [LibraryPath] = Project(NetStandard20, packageReference),
        };

        // Act
        var updates = await SelectAsync(fileSystem, FeedWithA2RequiringB2, new Update(LibraryPath, A2));

        // Assert
        Assert.Equal([new Update(LibraryPath, A2)], updates);
    }

    [Fact]
    public async Task ReferencingProjectDeclaresTheSamePackage_KeepsBothDeclarations()
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            [AppPath] = Project(Net100, $"""<PackageReference Include="A" Version="1.0.0" /><PackageReference Include="B" Version="1.0.0" />{LibraryReference}"""),
            [LibraryPath] = Project(Net100, """<PackageReference Include="A" Version="1.0.0" />"""),
        };

        // Act
        var updates = await SelectAsync(fileSystem, FeedWithA2RequiringB2, new Update(AppPath, A2), new Update(LibraryPath, A2));

        // Assert
        Assert.Empty(updates);
    }

    [Theory]
    [InlineData(LibraryReference, CoreReference)]
    [InlineData(CoreReference, LibraryReference)]
    public async Task TwoReferencedProjectsDeclareTheSamePackage_ChecksBoth(string firstReference, string secondReference)
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            [AppPath] = Project(Net100, $"""<PackageReference Include="B" Version="1.0.0" />{firstReference}{secondReference}"""),
            [LibraryPath] = Project(Net100, """<PackageReference Include="A" Version="1.0.0" />"""),
            [CorePath] = Project(Net100, """<PackageReference Include="A" Version="1.0.0" />"""),
        };

        // Act
        var updates = await SelectAsync(fileSystem, FeedWithA2RequiringB2, new Update(LibraryPath, A2), new Update(CorePath, A2));

        // Assert
        Assert.Empty(updates);
    }

    [Theory]
    [InlineData(LibraryPath, false)] // B is declared next to A, so it replaces the version A requires
    [InlineData(CorePath, true)] // B is declared in another branch, so NuGet restores the higher version
    public async Task ReferencedProjectUsesLowerVersion_BlocksOnlyPackagesOfThatProject(string projectWithA, bool isUpdated)
    {
        // Arrange
        const string referenceToA = """<PackageReference Include="A" Version="1.0.0" />""";
        const string referenceToB = """<PackageReference Include="B" Version="1.0.0" />""";
        var fileSystem = new InMemoryFileSystem
        {
            [AppPath] = Project(Net100, $"{LibraryReference}{CoreReference}"),
            [LibraryPath] = Project(Net100, projectWithA is LibraryPath ? $"{referenceToA}{referenceToB}" : referenceToB),
            [CorePath] = Project(Net100, projectWithA is CorePath ? referenceToA : ""),
        };

        // Act
        var updates = await SelectAsync(fileSystem, FeedWithA2RequiringB2, new Update(projectWithA, A2));

        // Assert
        Assert.Equal(isUpdated ? [new Update(projectWithA, A2)] : [], updates);
    }

    [Theory]
    [InlineData(NetStandard20, true)] // NuGet selects net8.0 of Core for the application, although Library uses netstandard2.0
    [InlineData(Net80, false)]
    public async Task ReferencedProjectHasMoreTargetFrameworks_UsesNearestToRestoredProject(string targetFrameworkOfA, bool isUpdated)
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            [AppPath] = Project(Net100, $"""<PackageReference Include="B" Version="1.0.0" />{LibraryReference}"""),
            [LibraryPath] = Project(NetStandard20, CoreReference),
            [CorePath] = Project(
                $"{NetStandard20};{Net80}",
                $"""<PackageReference Include="A" Version="1.0.0" Condition="'$(TargetFramework)' == '{targetFrameworkOfA}'" />"""
            ),
        };

        // Act
        var updates = await SelectAsync(fileSystem, FeedWithA2RequiringB2, new Update(CorePath, A2));

        // Assert
        Assert.Equal(isUpdated ? [new Update(CorePath, A2)] : [], updates);
    }

    [Fact]
    public async Task VersionReplacedForOneTargetFramework_BlocksUpdate()
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            [PropsPath] = CentralVersions(
                """
                <PackageVersion Include="A" Version="1.0.0" />
                <PackageVersion Include="B" Version="2.0.0" />
                <PackageVersion Update="B" Version="1.0.0" Condition="'$(TargetFramework)' == 'net8.0'" />
                """
            ),
            [AppPath] = Project($"{Net80};{Net100}", """<PackageReference Include="A" /><PackageReference Include="B" />"""),
        };

        // Act
        var updates = await SelectAsync(fileSystem, FeedWithA2RequiringB2, new Update(PropsPath, A2));

        // Assert
        Assert.Empty(updates);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public async Task TransitivelyPinnedVersion_BlocksUpdateThatRequiresHigherOne(int pinnedVersion, bool isUpdated)
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            [PropsPath] = PinnedVersions($"""<PackageVersion Include="A" Version="1.0.0" /><PackageVersion Include="B" Version="{pinnedVersion}.0.0" />"""),
            [AppPath] = Project(Net100, """<PackageReference Include="A" />"""),
        };

        // Act
        var updates = await SelectAsync(fileSystem, FeedWithA2RequiringB2, new Update(PropsPath, A2));

        // Assert
        Assert.Equal(isUpdated ? [new Update(PropsPath, A2)] : [], updates);
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("""<PackageReference Include="A" />""", false)]
    public async Task PinnedPackageRequiresExactVersion_BlocksUpdateOnlyWhenItIsRestored(string referenceToPinnedPackage, bool isUpdated)
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            [PropsPath] = PinnedVersions("""<PackageVersion Include="A" Version="1.0.0" /><PackageVersion Include="B" Version="1.0.0" />"""),
            [AppPath] = Project(Net100, $"""<PackageReference Include="B" />{referenceToPinnedPackage}"""),
        };
        var feed = new InMemoryPackageFeed
        {
            { A1, [new DependencySet(Net80, [Exactly(B1)])] },
            { B1, [] },
            { B2, [] },
        };

        // Act
        var updates = await SelectAsync(fileSystem, feed, new Update(PropsPath, B2));

        // Assert
        Assert.Equal(isUpdated ? [new Update(PropsPath, B2)] : [], updates);
    }

    [Fact]
    public async Task UpdateActivatesPinnedPackage_ChecksDependenciesOfPinnedVersion()
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            [PropsPath] = PinnedVersions(
                """<PackageVersion Include="A" Version="1.0.0" /><PackageVersion Include="B" Version="2.0.0" /><PackageVersion Include="C" Version="1.0.0" />"""
            ),
            [AppPath] = Project(Net100, """<PackageReference Include="A" /><PackageReference Include="C" />"""),
        };
        var feed = new InMemoryPackageFeed
        {
            { A1, [] },
            { A2, [new DependencySet(Net80, [AtLeast(B1)])] },
            { B1, [] },
            { B2, [new DependencySet(Net80, [AtLeast(C2)])] },
            { C1, [] },
            { C2, [] },
        };

        // Act
        var updates = await SelectAsync(fileSystem, feed, new Update(PropsPath, A2));

        // Assert
        Assert.Empty(updates);
    }

    [Theory]
    [InlineData(NetStandard20, true)]
    [InlineData(Net80, false)]
    public async Task PinnedPackageIsRestored_MustSupportTargetFramework(string supportedTargetFramework, bool isUpdated)
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            [PropsPath] = PinnedVersions("""<PackageVersion Include="A" Version="1.0.0" /><PackageVersion Include="B" Version="1.0.0" />"""),
            [AppPath] = Project(NetStandard20, """<PackageReference Include="A" />"""),
        };
        var feed = new InMemoryPackageFeed
        {
            { A1, [new DependencySet(NetStandard20, [AtLeast(B1)])] },
            { B1, [new DependencySet(NetStandard20, [])] },
            { B2, [new DependencySet(supportedTargetFramework, [])] },
        };

        // Act
        var updates = await SelectAsync(fileSystem, feed, new Update(PropsPath, B2));

        // Assert
        Assert.Equal(isUpdated ? [new Update(PropsPath, B2)] : [], updates);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UndeclaredPackageIsRequiredTwice_ChecksOnlyRestoredVersion(bool isHigherVersionRequiredFirst)
    {
        // Arrange
        var requiresLower = Package(isHigherVersionRequiredFirst ? "Second" : "First", 1, 0, 0);
        var requiresHigher = Package(isHigherVersionRequiredFirst ? "First" : "Second", 1, 0, 0);
        var fileSystem = new InMemoryFileSystem
        {
            [AppPath] = Project(Net100, """<PackageReference Include="A" Version="1.0.0" /><PackageReference Include="B" Version="1.0.0" />"""),
        };
        var feed = new InMemoryPackageFeed
        {
            { A1, [] },
            { A2, [new DependencySet(Net80, [AtLeast(Package("First", 1, 0, 0)), AtLeast(Package("Second", 1, 0, 0))])] },
            { requiresLower, [new DependencySet(Net80, [AtLeast(X1)])] },
            { requiresHigher, [new DependencySet(Net80, [AtLeast(X2)])] },
            { X1, [new DependencySet(Net80, [AtLeast(B2)])] },
            { X2, [new DependencySet(Net80, [AtLeast(B1)])] },
            { B1, [] },
            { B2, [] },
        };

        // Act
        var updates = await SelectAsync(fileSystem, feed, new Update(AppPath, A2));

        // Assert
        Assert.Equal([new Update(AppPath, A2)], updates);
    }

    [Fact]
    public async Task VersionIsReplacedByHigherOne_IgnoresItsDependencies()
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            [AppPath] = Project(Net100, $"""<PackageReference Include="A" Version="1.0.0" />{LibraryReference}"""),
            [LibraryPath] = Project(Net100, """<PackageReference Include="X" Version="1.0.0" />"""),
        };
        var feed = new InMemoryPackageFeed
        {
            { A1, [] },
            { A2, [new DependencySet(Net80, [AtLeast(B1), AtLeast(X2)])] },
            { X1, [new DependencySet(Net80, [AtLeast(B2)])] },
            { X2, [new DependencySet(Net80, [AtLeast(B2)])] },
            { B1, [] },
            { B2, [] },
        };

        // Act
        var updates = await SelectAsync(fileSystem, feed, new Update(AppPath, A2));

        // Assert
        Assert.Empty(updates);
    }

    [Fact]
    public async Task UpdateRequiresLowerExactVersion_IsBlocked()
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            [AppPath] = Project(Net100, """<PackageReference Include="A" Version="1.0.0" /><PackageReference Include="B" Version="2.0.0" />"""),
        };
        var feed = new InMemoryPackageFeed
        {
            { A1, [new DependencySet(Net80, [AtLeast(B1)])] },
            { A2, [new DependencySet(Net80, [Exactly(B1)])] },
            { B1, [] },
            { B2, [] },
        };

        // Act
        var updates = await SelectAsync(fileSystem, feed, new Update(AppPath, A2));

        // Assert
        Assert.Empty(updates);
    }

    [Fact]
    public async Task UndeclaredPackageRequiresExactVersion_BlocksUpdateOfThatVersion()
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            [AppPath] = Project(Net100, """<PackageReference Include="A" Version="1.0.0" /><PackageReference Include="b" Version="1.0.0" />"""),
        };
        var feed = new InMemoryPackageFeed
        {
            { A1, [new DependencySet(Net80, [AtLeast(X1)])] },
            { X1, [new DependencySet(Net80, [Exactly(B1)])] },
            { B1, [] },
            { B2, [] },
        };

        // Act
        var updates = await SelectAsync(fileSystem, feed, new Update(AppPath, B2));

        // Assert
        Assert.Empty(updates);
    }

    [Fact]
    public async Task TwoPackagesRequireExactVersionOfUndeclaredOne_AreUpdatedTogether()
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            [AppPath] = Project(Net100, """<PackageReference Include="A" Version="1.0.0" /><PackageReference Include="B" Version="1.0.0" />"""),
        };
        var feed = new InMemoryPackageFeed
        {
            { A1, [new DependencySet(Net80, [Exactly(X1)])] },
            { A2, [new DependencySet(Net80, [Exactly(X2)])] },
            { B1, [new DependencySet(Net80, [Exactly(X1)])] },
            { B2, [new DependencySet(Net80, [Exactly(X2)])] },
            { X1, [] },
            { X2, [] },
        };

        // Act
        var separateUpdates = await SelectAsync(fileSystem, feed, new Update(AppPath, A2));
        var groupUpdates = await SelectAsync(fileSystem, feed, new Update(AppPath, A2), new Update(AppPath, B2));

        // Assert
        Assert.Empty(separateUpdates);
        Assert.Equal([new Update(AppPath, A2), new Update(AppPath, B2)], groupUpdates);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BlockingUpdateIsRejected_KeepsUpdateItBlocked(bool isBlockingUpdateFirst)
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            [AppPath] = Project(Net100, """<PackageReference Include="A" Version="1.0.0" /><PackageReference Include="B" Version="1.0.0" />"""),
        };
        var feed = new InMemoryPackageFeed
        {
            { A1, [new DependencySet(Net80, [AtLeast(B1)])] },
            { A2, [new DependencySet(Net80, [Exactly(B2)])] },
            { B1, [] },
            { B2, [] },
            { B3, [] },
        };
        Update[] candidates = [new Update(AppPath, A2), new Update(AppPath, B3)];

        // Act
        var updates = await SelectAsync(fileSystem, feed, isBlockingUpdateFirst ? candidates : [.. candidates.Reverse()]);

        // Assert
        Assert.Equal([new Update(AppPath, B3)], updates);
    }

    [Fact]
    public async Task ProjectAlreadyHasTheProblem_AllowsUpdate()
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            [AppPath] = Project(Net100, """<PackageReference Include="A" Version="1.0.0" /><PackageReference Include="B" Version="2.0.0" />"""),
        };
        var feed = new InMemoryPackageFeed
        {
            { A1, [new DependencySet(Net80, [Exactly(B1)])] },
            { B1, [] },
            { B2, [] },
            { B3, [] },
        };

        // Act
        var updates = await SelectAsync(fileSystem, feed, new Update(AppPath, B3));

        // Assert
        Assert.Equal([new Update(AppPath, B3)], updates);
    }

    [Fact]
    public async Task ProjectsAndPinnedPackagesDependOnEachOther_Terminates()
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            [PropsPath] = PinnedVersions(
                """<PackageVersion Include="A" Version="1.0.0" /><PackageVersion Include="X" Version="1.0.0" /><PackageVersion Include="Y" Version="1.0.0" />"""
            ),
            [AppPath] = Project(Net100, $"""<PackageReference Include="A" />{LibraryReference}"""),
            [LibraryPath] = Project(Net100, """<ProjectReference Include="..\App\App.csproj" />"""),
        };
        var feed = new InMemoryPackageFeed
        {
            { A1, [new DependencySet(Net80, [AtLeast(X1)])] },
            { A2, [new DependencySet(Net80, [AtLeast(X1)])] },
            { X1, [new DependencySet(Net80, [AtLeast(Y1)])] },
            { Y1, [new DependencySet(Net80, [AtLeast(X1)])] },
        };

        // Act
        var updates = await SelectAsync(fileSystem, feed, new Update(PropsPath, A2));

        // Assert
        Assert.Equal([new Update(PropsPath, A2)], updates);
    }

    [Fact]
    public async Task RestoredVersionsDoNotSettle_BlocksUpdate()
    {
        // Arrange
        var y2 = Package("Y", 2, 0, 0);
        var fileSystem = new InMemoryFileSystem
        {
            [AppPath] = Project(Net100, """<PackageReference Include="A" Version="1.0.0" />"""),
        };
        var feed = new InMemoryPackageFeed
        {
            { A1, [] },
            { A2, [new DependencySet(Net80, [AtLeast(B1), AtLeast(C1)])] },
            { B1, [new DependencySet(Net80, [AtLeast(X1)])] },
            { C1, [new DependencySet(Net80, [AtLeast(Y1)])] },
            { X1, [new DependencySet(Net80, [AtLeast(Package("RequiresY", 1, 0, 0))])] },
            { Y1, [new DependencySet(Net80, [AtLeast(Package("RequiresX", 1, 0, 0))])] },
            { Package("RequiresY", 1, 0, 0), [new DependencySet(Net80, [AtLeast(y2)])] },
            { Package("RequiresX", 1, 0, 0), [new DependencySet(Net80, [AtLeast(X2)])] },
            { X2, [] },
            { y2, [] },
        };

        // Act
        var selection = await GetSelectionAsync(fileSystem, feed, new Update(AppPath, A2));

        // Assert
        Assert.Empty(selection.Updates);
        Assert.Equal("The restored package versions cannot be worked out", Assert.Single(selection.RejectedUpdates).Reason);
    }

    [Fact(Timeout = 60_000)]
    public async Task ManyPathsToTheSamePackage_AllowsUpdate()
    {
        // Arrange
        const int levels = 40;
        var fileSystem = new InMemoryFileSystem
        {
            [AppPath] = Project(Net100, """<PackageReference Include="A" Version="1.0.0" /><PackageReference Include="Level0" Version="1.0.0" />"""),
        };
        var feed = new InMemoryPackageFeed { { A1, [] }, { A2, [] }, { Level("Level", levels), [] } };
        for (var i = 0; i < levels; i++)
        {
            feed.Add(Level("Level", i), [new DependencySet(Net80, [AtLeast(Level("Left", i)), AtLeast(Level("Right", i))])]);
            feed.Add(Level("Left", i), [new DependencySet(Net80, [AtLeast(Level("Level", i + 1)), AtLeast(Level("OnlyLeft", i))])]);
            feed.Add(Level("Right", i), [new DependencySet(Net80, [AtLeast(Level("Level", i + 1)), AtLeast(Level("OnlyRight", i))])]);
            feed.Add(Level("OnlyLeft", i), []);
            feed.Add(Level("OnlyRight", i), []);
        }

        // Act
        var updates = await SelectAsync(fileSystem, feed, new Update(AppPath, A2));

        // Assert
        Assert.Equal([new Update(AppPath, A2)], updates);

        static Package Level(string name, int level) => Package($"{name}{level}", 1, 0, 0);
    }

    [Theory]
    [InlineData(2, 1, false)]
    [InlineData(3, 1, true)]
    public async Task DependencyHasOnlyUpperLimit_BlocksHigherVersion(int limit, int currentVersion, bool isUpdated)
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            [AppPath] = Project(Net100, $"""<PackageReference Include="A" Version="1.0.0" /><PackageReference Include="B" Version="{currentVersion}.0.0" />"""),
        };
        var feed = new InMemoryPackageFeed
        {
            { A1, [new DependencySet(Net80, [Below(Package("B", limit, 0, 0))])] },
            { B1, [] },
            { B2, [] },
        };

        // Act
        var updates = await SelectAsync(fileSystem, feed, new Update(AppPath, B2));

        // Assert
        Assert.Equal(isUpdated ? [new Update(AppPath, B2)] : [], updates);
    }

    [Theory]
    [InlineData(Net80, Net462, true)] // NuGet restores a .NET Framework package for modern .NET with a warning
    [InlineData(Net80, Net100, false)]
    [InlineData(Net462, Net48, false)]
    public async Task UpdateRequiresPackageForOtherTargetFramework_BlocksUnsupportedOne(string targetFramework, string supportedTargetFramework, bool isUpdated)
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            [AppPath] = Project(targetFramework, """<PackageReference Include="A" Version="1.0.0" />"""),
        };
        var feed = new InMemoryPackageFeed
        {
            { A1, [] },
            { A2, [new DependencySet(targetFramework, [AtLeast(X1)])] },
            { X1, [new DependencySet(supportedTargetFramework, [])] },
        };

        // Act
        var updates = await SelectAsync(fileSystem, feed, new Update(AppPath, A2));

        // Assert
        Assert.Equal(isUpdated ? [new Update(AppPath, A2)] : [], updates);
    }

    [Theory]
    [InlineData(new[] { 0, 1, 2 })]
    [InlineData(new[] { 0, 2, 1 })]
    [InlineData(new[] { 1, 0, 2 })]
    [InlineData(new[] { 1, 2, 0 })]
    [InlineData(new[] { 2, 0, 1 })]
    [InlineData(new[] { 2, 1, 0 })]
    public async Task BlockingUpdateIsRejected_KeepsUpdatesThatNeedEachOther(int[] order)
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            [AppPath] = Project(
                Net100,
                """
                <PackageReference Include="C" Version="1.0.0" />
                <PackageReference Include="A" Version="1.0.0" />
                <PackageReference Include="B" Version="1.0.0" />
                <PackageReference Include="X" Version="1.0.0" />
                """
            ),
        };
        var feed = new InMemoryPackageFeed
        {
            { A1, [new DependencySet(Net80, [Exactly(B1)])] },
            { A2, [new DependencySet(Net80, [Exactly(B2)])] },
            { B1, [] },
            { B2, [] },
            { C1, [] },
            { C2, [new DependencySet(Net80, [Exactly(B1), AtLeast(X2)])] },
            { X1, [] },
            { X2, [] },
        };
        Update[] candidates = [new Update(AppPath, C2), new Update(AppPath, A2), new Update(AppPath, B2)];

        // Act
        var selection = await GetSelectionAsync(fileSystem, feed, [.. order.Select(x => candidates[x])]);

        // Assert
        Assert.Equal([new Update(AppPath, A2), new Update(AppPath, B2)], GetUpdates(selection).OrderBy(x => x.Package.Name));
        var rejectedUpdate = Assert.Single(selection.RejectedUpdates);
        Assert.Equal(new ProjectContext(AppPath, Net100), rejectedUpdate.Context);
        Assert.Contains("'C'", rejectedUpdate.Reason);
    }

    [Theory]
    [InlineData(0, "1.0.0", false)]
    [InlineData(1, "1.0.0", false)]
    [InlineData(0, "2.0.0", true)]
    [InlineData(1, "2.0.0", true)]
    public async Task PackageIsDeclaredForEachConfiguration_ChecksUpdateOfEachDeclaration(int updatedDeclaration, string versionOfB, bool isUpdated)
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            [AppPath] = Project(
                Net100,
                $"""
                <PackageReference Include="A" Version="1.0.0" Condition="'$(Configuration)' == 'Debug'" />
                <PackageReference Include="A" Version="1.0.0" Condition="'$(Configuration)' == 'Release'" />
                <PackageReference Include="B" Version="{versionOfB}" />
                """
            ),
        };
        var update = new Update(AppPath, A2, updatedDeclaration);

        // Act
        var updates = await SelectAsync(fileSystem, FeedWithA2RequiringB2, update);

        // Assert
        Assert.Equal(isUpdated ? [update] : [], updates);
    }

    private static string PinnedVersions(string items) => CentralVersions(items).Replace(
        "</PropertyGroup>", "<CentralPackageTransitivePinningEnabled>true</CentralPackageTransitivePinningEnabled></PropertyGroup>"
    );

    private static async Task<IReadOnlyCollection<Update>> SelectAsync(InMemoryFileSystem fileSystem, InMemoryPackageFeed feed, params Update[] updates) =>
        GetUpdates(await GetSelectionAsync(fileSystem, feed, updates));

    private static IReadOnlyCollection<Update> GetUpdates(UpdateSelection selection) =>
    [
        .. selection.Updates.Select(x => new Update(
            x.NugetDependency.NugetFile.RelativePath,
            new Package(x.NugetDependency.NugetPackage.GetPackageName(), new PackageVersion(x.PossiblePackageVersion.PackageVersion)),
            x.NugetDependency.DeclarationIndex
        )),
    ];

    /// <summary>
    /// Selects from updates of declarations that have version 1.0.0 in the given files.
    /// </summary>
    private static async Task<UpdateSelection> GetSelectionAsync(InMemoryFileSystem fileSystem, InMemoryPackageFeed feed, params Update[] updates)
    {
        var context = new NugetUpdaterContext([], [])
        {
            ProjectGraph = ProjectGraphTests.CreateGraph(fileSystem),
        };
        var candidates = updates
            .Select(x => new NugetUpdateCandidate(
                new NugetDependency(new NugetFile(x.FilePath, ENugetFileType.Csproj), new NugetPackageVersion(x.Package.Name, "1.0.0"), [NugetTargetFramework.Any]) { DeclarationIndex = x.DeclarationIndex },
                new PossiblePackageVersion(
                    new PackageVersionWithDependencySets(x.Package.Version)
                    {
                        DependencySets = new Dictionary<EPackageSource, IReadOnlyCollection<DependencySet>>(),
                    },
                    []
                )
            ))
            .ToList();
        var packageCatalog = new PackageCatalog(new TargetFrameworksResolver());

        await new PackageCatalogLoader(feed, NullLogger<PackageCatalogLoader>.Instance).LoadAsync(
            packageCatalog, candidates, context, new Dictionary<NugetSource, NugetSourceRepository>(), new CachingConfiguration { MaxCacheAge = null }, TestContext.Current.CancellationToken
        );

        return new UpdateSelector(context.ProjectGraph, packageCatalog).Select(candidates);
    }

    private sealed record Update(
        string FilePath,
        Package Package,
        int DeclarationIndex = 0
    );
}
