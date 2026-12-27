using Aviationexam.DependencyUpdater.Common;
using Aviationexam.DependencyUpdater.Interfaces;
using Aviationexam.DependencyUpdater.Interfaces.Repository;
using Aviationexam.DependencyUpdater.Nuget.Extensions;
using Aviationexam.DependencyUpdater.Nuget.Models;
using Aviationexam.DependencyUpdater.Nuget.Services;
using Aviationexam.DependencyUpdater.Nuget.Writers;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NuGet.Versioning;
using System.Collections.Generic;
using System.Threading.Tasks;
using Xunit;

namespace Aviationexam.DependencyUpdater.Nuget.Tests;

public sealed class PackageUpdaterTests
{
    [Theory]
    [InlineData("123", true, "123")]
    [InlineData("123", false, "123")]
    [InlineData(null, true, "456")]
    [InlineData(null, false, null)]
    public async Task HandlePullRequestAsync_UpdatesOnceAfterPushOrCreatesOnlyWhenPushed(
        string? existingId,
        bool pushed,
        string? expectedId
    )
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        var repositoryClient = Substitute.For<IRepositoryClient>();
        var workspace = Substitute.For<ISourceVersioningWorkspace>();
        var metadata = new GitMetadataConfig { CommitAuthor = "Updater", CommitAuthorEmail = "updater@example.org", Labels = [], Reviewers = [], UpdateSubmodules = [] };
        workspace.GetBranchName().Returns("updates");
        workspace.Push("main").Returns(pushed);
        repositoryClient.CreatePullRequestAsync("updates", "main", "Title", "Description", null, metadata.Reviewers, metadata.Labels, "src", "nuget", cancellationToken)
            .Returns("456");

        // Act
        var id = await CreateUpdater(repositoryClient).HandlePullRequestAsync(
            workspace, "Commit", "Description", existingId,
            new() { RepositoryPath = "repo", SourceBranchName = "main", SubdirectoryPath = "src" },
            new() { NugetFeedAuthentications = [] },
            metadata, executeRestore: false, restoreDirectory: null, "Title", "nuget", cancellationToken
        );

        // Assert
        Assert.Equal(expectedId, id);
        workspace.Received(1).Push("main");
        if (expectedId is null)
        {
            Assert.Empty(repositoryClient.ReceivedCalls());
            return;
        }

        Assert.Single(repositoryClient.ReceivedCalls());
        Received.InOrder(() =>
        {
            workspace.Push("main");
            if (existingId is not null)
            {
                _ = repositoryClient.UpdatePullRequestAsync(existingId, "Title", "Description", cancellationToken);
            }
            else
            {
                _ = repositoryClient.CreatePullRequestAsync("updates", "main", "Title", "Description", null, metadata.Reviewers, metadata.Labels, "src", "nuget", cancellationToken);
            }
        });
    }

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

        var updater = CreateUpdater(repositoryClient);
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
            new Dictionary<string, IDictionary<string, PackageVersion>>(),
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

    private static PackageUpdater CreateUpdater(IRepositoryClient repositoryClient)
    {
        var fileSystem = Substitute.For<IFileSystem>();
        return new PackageUpdater(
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
    }
}
