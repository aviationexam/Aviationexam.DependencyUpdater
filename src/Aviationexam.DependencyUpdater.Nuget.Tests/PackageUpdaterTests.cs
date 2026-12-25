using Aviationexam.DependencyUpdater.Common;
using Aviationexam.DependencyUpdater.Interfaces;
using Aviationexam.DependencyUpdater.Interfaces.Repository;
using Aviationexam.DependencyUpdater.Nuget.Extensions;
using Aviationexam.DependencyUpdater.Nuget.Models;
using Aviationexam.DependencyUpdater.Nuget.Services;
using Aviationexam.DependencyUpdater.Nuget.Tests.Infrastructure;
using Aviationexam.DependencyUpdater.Nuget.Writers;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NuGet.Versioning;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Xunit;
using static Aviationexam.DependencyUpdater.Nuget.Tests.Infrastructure.TestPackages;
using static Aviationexam.DependencyUpdater.Nuget.Tests.Projects.ProjectEvaluatorTests;

namespace Aviationexam.DependencyUpdater.Nuget.Tests;

public sealed class PackageUpdaterTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("123")]
    public async Task ProcessPackageUpdatesAsync_AllCandidatesOutsideRepository_SkipsPublishingAndKeepsExistingPullRequest(
        string? existingPullRequestId
    )
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var repositoryClient = Substitute.For<IRepositoryClient>();
        var sourceVersioning = Substitute.For<ISourceVersioning>();
        var workspace = Substitute.For<ISourceVersioningWorkspace>();
        sourceVersioning.CreateWorkspace(Arg.Any<GitCredentialsConfiguration>(), Arg.Any<string>(), "main", Arg.Any<string>(), Arg.Any<string>()).Returns(workspace);
        workspace.GetBranchName().Returns("dependency-updater/nuget/src/package-Example/2.0.0");
        workspace.GetWorkspaceDirectory().Returns("workspace");
        workspace.IsPathInsideRepository(Arg.Any<string>()).Returns(false);
        workspace.HasUncommitedChanges().Returns(existingPullRequestId is not null);
        workspace.Push("main").Returns(true);
        repositoryClient.GetPullRequestForBranchAsync(workspace.GetBranchName(), cancellationToken).Returns(existingPullRequestId);

        var fileSystem = Substitute.For<IFileSystem>();
        var updater = new PackageUpdater(
            new NugetVersionWriter(
                new NugetDirectoryPackagesPropsVersionWriter(fileSystem),
                new NugetCsprojVersionWriter(fileSystem),
                new DotnetToolsVersionWriter(fileSystem, NullLogger<DotnetToolsVersionWriter>.Instance),
                new Optional<IPackageFeedClient>(null)
            ),
            new NugetCli(NullLogger<NugetCli>.Instance),
            repositoryClient,
            new ReleaseNotesCollector(Substitute.For<INugetReleaseNotesFetcher>(), NullLogger<ReleaseNotesCollector>.Instance),
            NullLogger<PackageUpdater>.Instance
        );
        var dependency = new NugetDependency(
            new NugetFile("submodule/Test.csproj", ENugetFileType.Csproj),
            new NugetPackageReference("Example", VersionRange.Parse("1.0.0")),
            [new NugetTargetFramework("net10.0")]
        );
        var version = new PackageVersionWithDependencySets(new NuGetVersion("2.0.0").MapToPackageVersion())
        {
            DependencySets = new Dictionary<EPackageSource, IReadOnlyCollection<DependencySet>>(),
        };
        var candidate = new NugetUpdateCandidate(dependency, new PossiblePackageVersion(version, []));
        var groups = new Queue<(IReadOnlyCollection<NugetUpdateCandidate>, GroupEntry)>();
        groups.Enqueue(([candidate], new GroupEntry("Example/2.0.0", [])));

        var trackedIds = await updater.ProcessPackageUpdatesAsync(
            sourceVersioning,
            new() { RepositoryPath = "repo", SourceBranchName = "main", SubdirectoryPath = "src" },
            new() { NugetFeedAuthentications = [] },
            new(),
            new() { CommitAuthor = "Updater", CommitAuthorEmail = "updater@example.org", Labels = [], Reviewers = [], UpdateSubmodules = [] },
            executeRestore: true,
            restoreDirectory: null,
            groups,
            new PackageCatalog(new TargetFrameworksResolver()),
            new NugetUpdaterContext([], [dependency]),
            new Dictionary<NugetSource, NugetSourceRepository>(),
            new() { MaxCacheAge = null },
            "nuget",
            cancellationToken
        );

        workspace.Received(1).IsPathInsideRepository(Arg.Any<string>());
        workspace.DidNotReceive().CommitChanges(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>());
        workspace.DidNotReceive().Push(Arg.Any<string?>());
        Assert.Equal(nameof(IRepositoryClient.GetPullRequestForBranchAsync), Assert.Single(repositoryClient.ReceivedCalls()).GetMethodInfo().Name);
        Assert.Equal(existingPullRequestId is null ? [] : new[] { existingPullRequestId }, trackedIds);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProcessPackageUpdatesAsync_DeclarationIsMissingOnBranch_PublishesNothing(bool isMissing)
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        const string propsFile = "Directory.Packages.props";
        var fileSystem = new InMemoryFileSystem
        {
            [propsFile] = $"""
                <Project>
                  <ItemGroup>
                    <PackageVersion Include="A" Version="1.0.0" />
                    {(isMissing ? "" : """<PackageVersion Include="B" Version="1.0.0" />""")}
                  </ItemGroup>
                </Project>
                """,
        };
        var workspace = Substitute.For<ISourceVersioningWorkspace>();
        workspace.GetBranchName().Returns("dependency-updater/nuget/group");
        workspace.GetWorkspaceDirectory().Returns(InMemoryFileSystem.RepositoryPath);
        workspace.IsPathInsideRepository(Arg.Any<string>()).Returns(true);
        workspace.HasUncommitedChanges().Returns(true);
        var sourceVersioning = Substitute.For<ISourceVersioning>();
        sourceVersioning.CreateWorkspace(Arg.Any<GitCredentialsConfiguration>(), Arg.Any<string>(), "main", Arg.Any<string>(), Arg.Any<string>()).Returns(workspace);

        var updater = new PackageUpdater(
            new NugetVersionWriter(
                new NugetDirectoryPackagesPropsVersionWriter(fileSystem),
                new NugetCsprojVersionWriter(fileSystem),
                new DotnetToolsVersionWriter(fileSystem, NullLogger<DotnetToolsVersionWriter>.Instance),
                new Optional<IPackageFeedClient>(null)
            ),
            new NugetCli(NullLogger<NugetCli>.Instance),
            Substitute.For<IRepositoryClient>(),
            new ReleaseNotesCollector(Substitute.For<INugetReleaseNotesFetcher>(), NullLogger<ReleaseNotesCollector>.Instance),
            NullLogger<PackageUpdater>.Instance
        );
        NugetUpdateCandidate[] candidates =
        [
            .. new[] { Package("A", 2, 0, 0), Package("B", 2, 0, 0) }.Select(x => new NugetUpdateCandidate(
                Uses(Package(x.Name, 1, 0, 0), Net100),
                new PossiblePackageVersion(
                    new PackageVersionWithDependencySets(x.Version)
                    {
                        DependencySets = new Dictionary<EPackageSource, IReadOnlyCollection<DependencySet>>(),
                    },
                    []
                )
            )),
        ];
        var groups = new Queue<(IReadOnlyCollection<NugetUpdateCandidate>, GroupEntry)>();
        groups.Enqueue((candidates, new GroupEntry("group", [])));

        // Act
        await updater.ProcessPackageUpdatesAsync(
            sourceVersioning,
            new() { RepositoryPath = "repo", SourceBranchName = "main", SubdirectoryPath = null },
            new() { NugetFeedAuthentications = [] },
            new(),
            new() { CommitAuthor = "Updater", CommitAuthorEmail = "updater@example.org", Labels = [], Reviewers = [], UpdateSubmodules = [] },
            executeRestore: false,
            restoreDirectory: null,
            groups,
            new PackageCatalog(new TargetFrameworksResolver()),
            new NugetUpdaterContext([], [.. candidates.Select(x => x.NugetDependency)]),
            new Dictionary<NugetSource, NugetSourceRepository>(),
            new() { MaxCacheAge = null },
            "nuget",
            cancellationToken
        );

        // Assert
        var expectedCalls = isMissing ? 0 : 1;
        workspace.Received(expectedCalls).CommitChanges(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>());
        workspace.Received(expectedCalls).Push(Arg.Any<string?>());
    }

    [Fact]
    public async Task ProcessPackageUpdatesAsync_BranchContainsRejectedUpdate_RevertsIt()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        var b3 = Package("B", 3, 0, 0);
        const string propsFile = "Directory.Packages.props";
        var fileSystem = new InMemoryFileSystem
        {
            [propsFile] = """
                <Project>
                  <ItemGroup>
                    <PackageVersion Include="A" Version="2.0.0" />
                    <PackageVersion Include="B" Version="2.0.0" />
                  </ItemGroup>
                </Project>
                """,
        };
        var workspace = Substitute.For<ISourceVersioningWorkspace>();
        workspace.GetBranchName().Returns("dependency-updater/nuget/group");
        workspace.GetWorkspaceDirectory().Returns(InMemoryFileSystem.RepositoryPath);
        workspace.IsPathInsideRepository(Arg.Any<string>()).Returns(true);
        workspace.HasUncommitedChanges().Returns(true);
        var sourceVersioning = Substitute.For<ISourceVersioning>();
        sourceVersioning.CreateWorkspace(Arg.Any<GitCredentialsConfiguration>(), Arg.Any<string>(), "main", Arg.Any<string>(), Arg.Any<string>()).Returns(workspace);

        var updater = new PackageUpdater(
            new NugetVersionWriter(
                new NugetDirectoryPackagesPropsVersionWriter(fileSystem),
                new NugetCsprojVersionWriter(fileSystem),
                new DotnetToolsVersionWriter(fileSystem, NullLogger<DotnetToolsVersionWriter>.Instance),
                new Optional<IPackageFeedClient>(null)
            ),
            new NugetCli(NullLogger<NugetCli>.Instance),
            Substitute.For<IRepositoryClient>(),
            new ReleaseNotesCollector(Substitute.For<INugetReleaseNotesFetcher>(), NullLogger<ReleaseNotesCollector>.Instance),
            NullLogger<PackageUpdater>.Instance
        );
        NugetUpdateCandidate[] candidates =
        [
            .. new[] { Package("A", 2, 0, 0), b3 }.Select(x => new NugetUpdateCandidate(
                Uses(Package(x.Name, 1, 0, 0), Net100),
                new PossiblePackageVersion(
                    new PackageVersionWithDependencySets(x.Version)
                    {
                        DependencySets = new Dictionary<EPackageSource, IReadOnlyCollection<DependencySet>>(),
                    },
                    []
                )
            )),
        ];
        var groups = new Queue<(IReadOnlyCollection<NugetUpdateCandidate>, GroupEntry)>();
        groups.Enqueue((candidates, new GroupEntry("group", [])));

        var packageCatalog = new PackageCatalog(new TargetFrameworksResolver());
        packageCatalog.Add("A", Package("A", 2, 0, 0).Version, new PackageVersionWithDependencySets(Package("A", 2, 0, 0).Version)
        {
            DependencySets = new Dictionary<EPackageSource, IReadOnlyCollection<DependencySet>>
            {
                [EPackageSource.Default] = [new DependencySet(Net80, [Exactly(Package("B", 2, 0, 0))])],
            },
        });

        // Act
        await updater.ProcessPackageUpdatesAsync(
            sourceVersioning,
            new() { RepositoryPath = "repo", SourceBranchName = "main", SubdirectoryPath = null },
            new() { NugetFeedAuthentications = [] },
            new(),
            new() { CommitAuthor = "Updater", CommitAuthorEmail = "updater@example.org", Labels = [], Reviewers = [], UpdateSubmodules = [] },
            executeRestore: false,
            restoreDirectory: null,
            groups,
            packageCatalog,
            new NugetUpdaterContext([], [.. candidates.Select(x => x.NugetDependency)])
            {
                ProjectGraph = Projects.ProjectGraphTests.CreateGraph(new InMemoryFileSystem
                {
                    [propsFile] = CentralVersions("""<PackageVersion Include="A" Version="1.0.0" /><PackageVersion Include="B" Version="1.0.0" />"""),
                    ["App.csproj"] = Project(Net100, """<PackageReference Include="A" /><PackageReference Include="B" />"""),
                }),
            },
            new Dictionary<NugetSource, NugetSourceRepository>(),
            new() { MaxCacheAge = null },
            "nuget",
            cancellationToken
        );

        // Assert
        var content = fileSystem[propsFile];
        Assert.Contains("""Include="A" Version="1.0.0" """, content);
        Assert.Contains("""Include="B" Version="3.0.0" """, content);
    }
}
