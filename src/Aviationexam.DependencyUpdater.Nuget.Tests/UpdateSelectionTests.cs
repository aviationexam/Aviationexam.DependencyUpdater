using Aviationexam.DependencyUpdater.Common;
using Aviationexam.DependencyUpdater.Interfaces;
using Aviationexam.DependencyUpdater.Interfaces.Repository;
using Aviationexam.DependencyUpdater.Nuget.Extensions;
using Aviationexam.DependencyUpdater.Nuget.Factories;
using Aviationexam.DependencyUpdater.Nuget.Filtering;
using Aviationexam.DependencyUpdater.Nuget.Helpers;
using Aviationexam.DependencyUpdater.Nuget.Models;
using Aviationexam.DependencyUpdater.Nuget.Parsers;
using Aviationexam.DependencyUpdater.Nuget.Services;
using Aviationexam.DependencyUpdater.Nuget.Tests.Infrastructure;
using Aviationexam.DependencyUpdater.Nuget.Writers;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Xunit;
using static Aviationexam.DependencyUpdater.Nuget.Tests.Infrastructure.TestPackages;

namespace Aviationexam.DependencyUpdater.Nuget.Tests;

/// <summary>
/// Runs the analyzer, the filter, and the version conflict check against an in-memory feed.
/// </summary>
public sealed class UpdateSelectionTests
{
    private static readonly Package A1 = Package("A", 1, 0, 0);
    private static readonly Package A15 = Package("A", 1, 5, 0);
    private static readonly Package A2 = Package("A", 2, 0, 0);
    private static readonly Package B3 = Package("B", 3, 1, 0);
    private static readonly Package B4 = Package("B", 4, 0, 0);
    private static readonly Package C1 = Package("C", 1, 0, 0);
    private static readonly Package C2 = Package("C", 2, 0, 0);
    private static readonly Package Near = Package("Near", 1, 0, 0);
    private static readonly Package Far = Package("Far", 1, 0, 0);
    private static readonly Package Shared = Package("Shared", 1, 0, 0);

    private static readonly IgnoreEntry IgnoreMajorOfB = new("B", ["version-update:semver-major"]);

    [Fact]
    public async Task PinnedDependencyIsTooLow_BlocksUpdate()
    {
        // Arrange
        var feed = new InMemoryPackageFeed
        {
            { A1, [new DependencySet(NetStandard20, [])] },
            { A2, [new DependencySet(NetStandard20, [AtLeast(B4)])] },
            { B3, [new DependencySet(NetStandard20, []), new DependencySet(Net60, [])] },
            { B4, [new DependencySet(NetStandard20, []), new DependencySet(Net60, [])] },
        };

        // Act
        var updates = await SelectUpdatesAsync(feed, ignoreEntries: [], Uses(A1, Net100), Uses(B3, Net100));

        // Assert
        Assert.Equal([B4], updates);
    }

    [Fact]
    public async Task PinnedDependencyWouldNeedIgnoredMajor_BlocksUpdate()
    {
        // Arrange
        var feed = new InMemoryPackageFeed
        {
            { A1, [new DependencySet(NetStandard20, [])] },
            { A15, [new DependencySet(NetStandard20, [AtLeast(B3)])] },
            { A2, [new DependencySet(NetStandard20, [AtLeast(B4)])] },
            { B3, [new DependencySet(NetStandard20, [])] },
            { B4, [new DependencySet(NetStandard20, [])] },
        };

        // Act
        var updates = await SelectUpdatesAsync(feed, [IgnoreMajorOfB], Uses(A1, Net100), Uses(B3, Net100));

        // Assert
        Assert.Equal([A15], updates);
    }

    [Fact]
    public async Task IgnoredDependencyOnlyInNearestGroup_BlocksUpdate()
    {
        // Arrange
        var feed = new InMemoryPackageFeed
        {
            { A1, [new DependencySet(NetStandard20, [])] },
            { A2, [new DependencySet(NetStandard20, []), new DependencySet(Net80, [AtLeast(B4)])] },
            { B3, [] },
            { B4, [] },
        };

        // Act
        var updates = await SelectUpdatesAsync(feed, [IgnoreMajorOfB], Uses(A1, Net100), Uses(B3, Net100));

        // Assert
        Assert.Empty(updates);
    }

    [Fact]
    public async Task IgnoredDependencyBehindTwoPaths_BlocksUpdate()
    {
        // Arrange
        var feed = new InMemoryPackageFeed
        {
            { A1, [] },
            { A2, [new DependencySet(Net80, [AtLeast(Near), AtLeast(Far)])] },
            { C1, [] },
            { C2, [new DependencySet(Net80, [AtLeast(Far)])] },
            { Near, [new DependencySet(Net80, [AtLeast(B4)])] },
            { Far, [new DependencySet(Net80, [AtLeast(Near)])] },
            { B3, [] },
            { B4, [] },
        };

        // Act
        var updates = await SelectUpdatesAsync(
            feed, [IgnoreMajorOfB],
            Uses(A1, Net100),
            Uses(B3, Net100),
            Uses(C1, Net100)
        );

        // Assert
        Assert.Empty(updates);
    }

    [Fact]
    public async Task IgnoredDependencyInOneTargetFramework_DoesNotAffectOtherTargetFramework()
    {
        // Arrange
        var feed = new InMemoryPackageFeed
        {
            { A1, [] },
            { A2, [new DependencySet(Net80, [AtLeast(Shared)]), new DependencySet(Net100, [AtLeast(Shared)])] },
            { Shared, [new DependencySet(Net80, [AtLeast(B4)]), new DependencySet(Net100, [])] },
            { B3, [] },
            { B4, [] },
        };

        // Act
        var candidates = await SelectCandidatesAsync(
            feed, [IgnoreMajorOfB],
            Uses(A1, Net80),
            Uses(A1, Net100),
            Uses(B3, Net80)
        );

        // Assert
        Assert.Equal([new NugetTargetFramework(Net100)], Assert.Single(candidates).NugetDependency.TargetFrameworks);
    }

    [Fact]
    public async Task SeparateGroupsForEachTargetFramework_AllowsUpdate()
    {
        // Arrange
        var feed = new InMemoryPackageFeed
        {
            { A1, [new DependencySet(Net462, []), new DependencySet(Net80, [])] },
            { A2, [new DependencySet(Net462, []), new DependencySet(Net80, [])] },
        };

        // Act
        var updates = await SelectUpdatesAsync(feed, ignoreEntries: [], Uses(A1, Net48, Net100));

        // Assert
        Assert.Equal([A2], updates);
    }

    [Fact]
    public async Task OneTargetFrameworkIsNotSupported_SelectsLastSupportedVersion()
    {
        // Arrange
        var feed = new InMemoryPackageFeed
        {
            { A1, [new DependencySet(NetStandard20, [])] },
            { A15, [new DependencySet(NetStandard20, []), new DependencySet(Net80, [])] },
            { A2, [new DependencySet(Net80, [])] },
        };

        // Act
        var updates = await SelectUpdatesAsync(feed, ignoreEntries: [], Uses(A1, NetStandard20, Net100));

        // Assert
        Assert.Equal([A15], updates);
    }

    [Fact]
    public async Task DependencyWithoutMinimumVersion_AllowsUpdate()
    {
        // Arrange
        var feed = new InMemoryPackageFeed
        {
            { A1, [] },
            { A2, [new DependencySet(Net80, [AnyVersion("B")])] },
        };

        // Act
        var updates = await SelectUpdatesAsync(feed, ignoreEntries: [], Uses(A1, Net100));

        // Assert
        Assert.Equal([A2], updates);
    }

    [Fact]
    public async Task DeclarationsDisagree_ChecksLowestVersion()
    {
        // Arrange
        var feed = new InMemoryPackageFeed
        {
            { A1, [] },
            { A2, [new DependencySet(Net80, [AtLeast(B4)])] },
            { B3, [] },
            { B4, [] },
        };

        // Act
        var updates = await SelectUpdatesAsync(
            feed, [IgnoreMajorOfB],
            Uses(A1, Net100),
            Uses(B3, Net100),
            Uses(B4, Net100)
        );

        // Assert
        Assert.Empty(updates);
    }

    [Fact]
    public async Task CentralVersionWithoutPackageReference_BlocksUpdateThatNeedsIgnoredMajor()
    {
        // Arrange
        var feed = new InMemoryPackageFeed
        {
            { A1, [new DependencySet(NetStandard20, [AtLeast(B3)])] },
            { A2, [new DependencySet(Net80, [AtLeast(B4)])] },
            { B3, [] },
            { B4, [] },
        };
        var context = ReadCentrallyManagedProject([A1], A1, B3);

        // Act
        var updates = await SelectUpdatesAsync(feed, [IgnoreMajorOfB], context);

        // Assert
        Assert.Empty(updates);
    }

    [Fact]
    public async Task CentralVersionWithoutPackageReference_BlocksUpdateThatNeedsHigherVersion()
    {
        // Arrange
        var feed = new InMemoryPackageFeed
        {
            { A1, [new DependencySet(NetStandard20, [AtLeast(B3)])] },
            { A2, [new DependencySet(Net80, [AtLeast(B4)])] },
            { B3, [] },
            { B4, [] },
        };
        var context = ReadCentrallyManagedProject([A1], A1, B3);

        // Act
        var updates = await SelectUpdatesAsync(feed, ignoreEntries: [], context);

        // Assert
        Assert.Equal([B4], updates);
    }

    [Fact]
    public async Task CentralVersionNewlyReachedByUpdate_BlocksUpdate()
    {
        // Arrange
        var feed = new InMemoryPackageFeed
        {
            { A1, [] },
            { A2, [new DependencySet(Net80, [AtLeast(B4)])] },
            { B3, [] },
            { B4, [] },
        };
        var context = ReadCentrallyManagedProject([A1], A1, B3);

        // Act
        var updates = await SelectUpdatesAsync(feed, [IgnoreMajorOfB], context);

        // Assert
        Assert.Empty(updates);
    }

    private static NugetUpdaterContext ReadCentrallyManagedProject(Package[] referencedPackages, params Package[] centralVersions) => ReadRepository(new InMemoryFileSystem
    {
        ["Directory.Packages.props"] = CentralVersions([.. centralVersions.Select(x => CentralVersion(x))]),
        ["Project.csproj"] = Project($"{Net80};{Net100}", referencedPackages),
    });

    private static string CentralVersion(Package package, string? condition = null) =>
        $"<PackageVersion Include=\"{package.Name}\" Version=\"{package.Version.GetSerializedVersion()}\" Condition=\"{condition}\" />";

    private static string CentralVersions(params string[] versions) => $"<Project><ItemGroup>{string.Concat(versions)}</ItemGroup></Project>";

    private static string Project(string targetFrameworks, params Package[] referencedPackages) => $"""
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFrameworks>{targetFrameworks}</TargetFrameworks>
          </PropertyGroup>
          <ItemGroup>
            {string.Concat(referencedPackages.Select(x => $"<PackageReference Include=\"{x.Name}\" />"))}
          </ItemGroup>
        </Project>
        """;

    private static NugetUpdaterContext ReadRepository(InMemoryFileSystem fileSystem)
    {
        var conditionalTargetFrameworkResolver = new ConditionalTargetFrameworkResolver(NullLogger<ConditionalTargetFrameworkResolver>.Instance);

        return new NugetContextFactory(
            new NugetFinder(fileSystem),
            new NugetConfigParser(fileSystem, NullLogger<NugetConfigParser>.Instance),
            new NugetDirectoryPackagesPropsParser(fileSystem, NullLogger<NugetDirectoryPackagesPropsParser>.Instance, conditionalTargetFrameworkResolver),
            new NugetCsprojParser(fileSystem, NullLogger<NugetCsprojParser>.Instance, conditionalTargetFrameworkResolver),
            new DotnetToolsParser(fileSystem, NullLogger<DotnetToolsParser>.Instance)
        ).CreateContext(
            new RepositoryConfig { RepositoryPath = InMemoryFileSystem.RepositoryPath },
            defaultTargetFrameworks: []
        );
    }

    private static async Task<IReadOnlyCollection<Package>> SelectUpdatesAsync(
        InMemoryPackageFeed feed,
        IReadOnlyCollection<IgnoreEntry> ignoreEntries,
        params NugetDependency[] dependencies
    ) => await SelectUpdatesAsync(feed, ignoreEntries, new NugetUpdaterContext([], dependencies));

    private static async Task<IReadOnlyCollection<Package>> SelectUpdatesAsync(
        InMemoryPackageFeed feed,
        IReadOnlyCollection<IgnoreEntry> ignoreEntries,
        NugetUpdaterContext context
    ) =>
    [
        .. (await SelectCandidatesAsync(feed, ignoreEntries, context))
            .Select(x => new Package(x.NugetDependency.NugetPackage.GetPackageName(), new PackageVersion(x.PossiblePackageVersion.PackageVersion))),
    ];

    private static Task<IReadOnlyCollection<NugetUpdateCandidate>> SelectCandidatesAsync(
        InMemoryPackageFeed feed,
        IReadOnlyCollection<IgnoreEntry> ignoreEntries,
        params NugetDependency[] dependencies
    ) => SelectCandidatesAsync(feed, ignoreEntries, new NugetUpdaterContext([], dependencies));

    private static async Task<IReadOnlyCollection<NugetUpdateCandidate>> SelectCandidatesAsync(
        InMemoryPackageFeed feed,
        IReadOnlyCollection<IgnoreEntry> ignoreEntries,
        NugetUpdaterContext context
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
            context,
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
