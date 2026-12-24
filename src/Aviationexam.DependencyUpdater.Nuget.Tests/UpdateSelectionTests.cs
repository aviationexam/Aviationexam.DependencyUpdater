using Aviationexam.DependencyUpdater.Common;
using Aviationexam.DependencyUpdater.Interfaces;
using Aviationexam.DependencyUpdater.Interfaces.Repository;
using Aviationexam.DependencyUpdater.Nuget.Filtering;
using Aviationexam.DependencyUpdater.Nuget.Models;
using Aviationexam.DependencyUpdater.Nuget.Services;
using Aviationexam.DependencyUpdater.Nuget.Tests.Infrastructure;
using Aviationexam.DependencyUpdater.Nuget.Writers;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace Aviationexam.DependencyUpdater.Nuget.Tests;

/// <summary>
/// Runs the analyzer, the filter, and the version conflict check against an in-memory feed.
/// </summary>
public sealed class UpdateSelectionTests
{
    private static readonly IgnoreEntry IgnoreMajorOfB = new("B", ["version-update:semver-major"]);

    [Fact]
    public async Task PinnedDependencyIsTooLow_BlocksUpdate()
    {
        // Arrange
        var feed = new InMemoryPackageFeed()
            .Add("A", "1.0.0", "netstandard2.0:")
            .Add("A", "2.0.0", "netstandard2.0: B 4.0.0")
            .Add("B", "3.1.0", "netstandard2.0:", "net6.0:")
            .Add("B", "4.0.0", "netstandard2.0:", "net6.0:");

        // Act
        var updates = await SelectUpdatesAsync(feed, [], Dependency("A", "1.0.0", "net10.0"), Dependency("B", "3.1.0", "net10.0"));

        // Assert
        Assert.Equal(["B 4.0.0"], updates);
    }

    [Fact]
    public async Task PinnedDependencyWouldNeedIgnoredMajor_BlocksUpdate()
    {
        // Arrange
        var feed = new InMemoryPackageFeed()
            .Add("A", "1.0.0", "netstandard2.0:")
            .Add("A", "1.5.0", "netstandard2.0: B 3.1.0")
            .Add("A", "2.0.0", "netstandard2.0: B 4.0.0")
            .Add("B", "3.1.0", "netstandard2.0:")
            .Add("B", "4.0.0", "netstandard2.0:");

        // Act
        var updates = await SelectUpdatesAsync(feed, [IgnoreMajorOfB], Dependency("A", "1.0.0", "net10.0"), Dependency("B", "3.1.0", "net10.0"));

        // Assert
        Assert.Equal(["A 1.5.0"], updates);
    }

    [Fact]
    public async Task IgnoredDependencyOnlyInNearestGroup_BlocksUpdate()
    {
        // Arrange
        var feed = new InMemoryPackageFeed()
            .Add("A", "1.0.0", "netstandard2.0:")
            .Add("A", "2.0.0", "netstandard2.0:", "net8.0: B 4.0.0")
            .Add("B", "3.1.0")
            .Add("B", "4.0.0");

        // Act
        var updates = await SelectUpdatesAsync(feed, [IgnoreMajorOfB], Dependency("A", "1.0.0", "net10.0"), Dependency("B", "3.1.0", "net10.0"));

        // Assert
        Assert.Empty(updates);
    }

    [Fact]
    public async Task IgnoredDependencyBehindTwoPaths_BlocksEveryDependent()
    {
        // Arrange
        var feed = new InMemoryPackageFeed()
            .Add("A", "1.0.0")
            .Add("A", "2.0.0", "net8.0: Near 1.0.0, Far 1.0.0")
            .Add("C", "1.0.0")
            .Add("C", "2.0.0", "net8.0: Far 1.0.0")
            .Add("Near", "1.0.0", "net8.0: B 4.0.0")
            .Add("Far", "1.0.0", "net8.0: Near 1.0.0")
            .Add("B", "3.1.0")
            .Add("B", "4.0.0");

        // Act
        var updates = await SelectUpdatesAsync(
            feed, [IgnoreMajorOfB],
            Dependency("A", "1.0.0", "net10.0"),
            Dependency("B", "3.1.0", "net10.0"),
            Dependency("C", "1.0.0", "net10.0")
        );

        // Assert
        Assert.Empty(updates);
    }

    [Fact]
    public async Task IgnoredDependencyInOneTargetFramework_DoesNotAffectOtherTargetFramework()
    {
        // Arrange
        var feed = new InMemoryPackageFeed()
            .Add("A", "1.0.0")
            .Add("A", "2.0.0", "net8.0: Shared 1.0.0", "net10.0: Shared 1.0.0")
            .Add("Shared", "1.0.0", "net8.0: B 4.0.0", "net10.0:")
            .Add("B", "3.1.0")
            .Add("B", "4.0.0");

        // Act
        var candidates = await SelectCandidatesAsync(
            feed, [IgnoreMajorOfB],
            Dependency("A", "1.0.0", "net8.0"),
            Dependency("A", "1.0.0", "net10.0"),
            Dependency("B", "3.1.0", "net8.0")
        );

        // Assert
        Assert.Equal([new NugetTargetFramework("net10.0")], Assert.Single(candidates).NugetDependency.TargetFrameworks);
    }

    [Fact]
    public async Task SeparateGroupsForEachTargetFramework_AllowsUpdate()
    {
        // Arrange
        var feed = new InMemoryPackageFeed()
            .Add("A", "1.0.0", "net462:", "net8.0:")
            .Add("A", "2.0.0", "net462:", "net8.0:");

        // Act
        var updates = await SelectUpdatesAsync(feed, [], Dependency("A", "1.0.0", "net48", "net10.0"));

        // Assert
        Assert.Equal(["A 2.0.0"], updates);
    }

    [Fact]
    public async Task OneTargetFrameworkIsNotSupported_SelectsLastSupportedVersion()
    {
        // Arrange
        var feed = new InMemoryPackageFeed()
            .Add("A", "1.0.0", "netstandard2.0:")
            .Add("A", "1.5.0", "netstandard2.0:", "net8.0:")
            .Add("A", "2.0.0", "net8.0:");

        // Act
        var updates = await SelectUpdatesAsync(feed, [], Dependency("A", "1.0.0", "netstandard2.0", "net10.0"));

        // Assert
        Assert.Equal(["A 1.5.0"], updates);
    }

    [Fact]
    public async Task DependencyWithoutMinimumVersion_AllowsUpdate()
    {
        // Arrange
        var feed = new InMemoryPackageFeed()
            .Add("A", "1.0.0")
            .Add("A", "2.0.0", "net8.0: B");

        // Act
        var updates = await SelectUpdatesAsync(feed, [], Dependency("A", "1.0.0", "net10.0"));

        // Assert
        Assert.Equal(["A 2.0.0"], updates);
    }

    [Fact]
    public async Task DeclarationsDisagree_ChecksLowestVersion()
    {
        // Arrange
        var feed = new InMemoryPackageFeed()
            .Add("A", "1.0.0")
            .Add("A", "2.0.0", "net8.0: B 4.0.0")
            .Add("B", "3.1.0")
            .Add("B", "4.0.0");

        // Act
        var updates = await SelectUpdatesAsync(
            feed, [IgnoreMajorOfB],
            Dependency("A", "1.0.0", "net10.0"),
            Dependency("B", "3.1.0", "net10.0"),
            Dependency("B", "4.0.0", "net10.0")
        );

        // Assert
        Assert.Empty(updates);
    }

    private static NugetDependency Dependency(string name, string version, params string[] targetFrameworks) => new(
        new NugetFile("Directory.Packages.props", ENugetFileType.DirectoryPackagesProps),
        new NugetPackageVersion(name, version),
        [.. targetFrameworks.Select(x => new NugetTargetFramework(x))]
    );

    private static async Task<IReadOnlyCollection<string>> SelectUpdatesAsync(
        InMemoryPackageFeed feed,
        IReadOnlyCollection<IgnoreEntry> ignoreEntries,
        params NugetDependency[] dependencies
    ) =>
    [
        .. (await SelectCandidatesAsync(feed, ignoreEntries, dependencies))
            .Select(x => $"{((NugetPackageVersion) x.NugetDependency.NugetPackage).Name} {x.PossiblePackageVersion.PackageVersion.GetSerializedVersion()}"),
    ];

    private static async Task<IReadOnlyCollection<NugetUpdateCandidate>> SelectCandidatesAsync(
        InMemoryPackageFeed feed,
        IReadOnlyCollection<IgnoreEntry> ignoreEntries,
        params NugetDependency[] dependencies
    )
    {
        var analyzer = new DependencyAnalyzer(
            feed,
            new FutureVersionResolver(),
            new TargetFrameworksResolver(),
            new IgnoreResolverFactory(NullLogger<IgnoreResolverFactory>.Instance),
            new DependencyUpdateProcessor(new IgnoredDependenciesResolver()),
            NullLogger<DependencyAnalyzer>.Instance
        );

        var result = await analyzer.AnalyzeDependenciesAsync(
            new NugetUpdaterContext([], dependencies),
            new Dictionary<NugetSource, NugetSourceRepository>(),
            ignoreEntries,
            new CachingConfiguration { MaxCacheAge = null },
            TestContext.Current.CancellationToken
        );

        var fileSystem = Substitute.For<IFileSystem>();
        var writer = new NugetVersionWriter(
            new NugetDirectoryPackagesPropsVersionWriter(fileSystem),
            new NugetCsprojVersionWriter(fileSystem),
            new DotnetToolsVersionWriter(fileSystem, NullLogger<DotnetToolsVersionWriter>.Instance),
            new Optional<IPackageFeedClient>(null)
        );
        var currentVersions = result.CurrentPackageVersions.ToDictionary(x => x.Key, x => x.Value);

        return
        [
            .. new PackageFilterer().FilterPackagesToUpdate(result)
                .Where(x => writer.IsCompatibleWithCurrentVersions(x.PossiblePackageVersion, currentVersions, out _)),
        ];
    }
}
