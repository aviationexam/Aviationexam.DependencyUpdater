using Aviationexam.DependencyUpdater.Common;
using Aviationexam.DependencyUpdater.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;
using System;
using System.IO;
using System.Linq;
using Xunit;

namespace Aviationexam.DependencyUpdater.Vcs.Git.Tests;

public class GitSourceVersioningWorkspaceSubmoduleTests
{
    private static readonly GitCredentialsConfiguration NoCredentials = new();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CommitChanges_AfterPullingDifferentGitlink_PreservesBranchPointer(bool changePackage)
    {
        // Arrange
        using var root = new TemporaryDirectoryProvider(NullLogger.Instance);
        var fixture = SubmoduleFixture.Create(root.TemporaryDirectory);
        var branchSha = fixture.CommitToSubmodule("Second change");
        var branchTip = fixture.PushGitlink("update/package", branchSha);

        using var sourceVersioning = new GitSourceVersioningFactory(TimeProvider.System, NullLoggerFactory.Instance)
            .CreateSourceVersioning(fixture.SuperprojectClone);
        using var workspace = sourceVersioning.CreateWorkspace(
            NoCredentials, Path.Join(root.TemporaryDirectory, "worktree"), "main", "update/package", "update-package"
        );
        var directory = workspace.GetWorkspaceDirectory();

        // Act
        workspace.TryPullRebase("main", "Updater", "updater@example.com");
        Assert.Equal(branchTip, GitCli.Run(directory, "rev-parse", "HEAD").Trim());
        if (changePackage)
        {
            File.WriteAllText(Path.Join(directory, "packages.lock.json"), "{}");
        }

        var hasChanges = workspace.HasUncommitedChanges();
        workspace.CommitChanges("Update packages", "Updater", "updater@example.com");

        // Assert
        Assert.Equal(branchSha, GitCli.Run(directory, "rev-parse", "HEAD:sub").Trim());
        Assert.Equal(changePackage, hasChanges);
        if (changePackage)
        {
            Assert.Equal("packages.lock.json", GitCli.Run(directory, "diff", "--name-only", branchTip, "HEAD").Trim());
        }
        else
        {
            Assert.Equal(branchTip, GitCli.Run(directory, "rev-parse", "HEAD").Trim());
        }

        Assert.False(workspace.HasUncommitedChanges());
    }

    [Fact]
    public void UpdateSubmodule_ReturnsCommitsBetweenSourceBranchAndUpstream()
    {
        // Arrange
        using var root = new TemporaryDirectoryProvider(NullLogger.Instance);
        var fixture = SubmoduleFixture.Create(root.TemporaryDirectory);

        var initialSha = fixture.SubmoduleSha;
        var secondSha = fixture.CommitToSubmodule("Second change");
        var thirdSha = fixture.CommitToSubmodule("Third change\n\nWith a body");

        using var sourceVersioning = new GitSourceVersioningFactory(TimeProvider.System, NullLoggerFactory.Instance)
            .CreateSourceVersioning(fixture.SuperprojectClone);

        using var workspace = sourceVersioning.CreateWorkspace(
            NoCredentials,
            Path.Join(root.TemporaryDirectory, "worktree"),
            sourceBranchName: "main",
            branchName: "update/submodule",
            worktreeName: "update-submodule"
        );

        // Act
        var result = workspace.UpdateSubmodule("sub", "main", "main");

        // Assert
        Assert.NotNull(result);
        Assert.Equal("sub", result.Path);
        Assert.Equal(fixture.SubmoduleRemote, result.RemoteUrl);
        Assert.Equal(initialSha, result.FromCommit);
        Assert.Equal(thirdSha, result.ToCommit);
        Assert.Equal([thirdSha, secondSha], result.Commits.Select(x => x.Sha));
        Assert.Equal("Third change\n\nWith a body\n", result.Commits[0].Message);
        Assert.True(workspace.HasUncommitedChanges());
        workspace.CommitChanges("Update submodule", "Updater", "updater@example.com");
        Assert.Equal(thirdSha, GitCli.Run(workspace.GetWorkspaceDirectory(), "rev-parse", "HEAD:sub").Trim());
        Assert.False(workspace.HasUncommitedChanges());
    }

    [Fact]
    public void UpdateSubmodule_WithoutNewCommits_ReturnsEmptyCommitList()
    {
        // Arrange
        using var root = new TemporaryDirectoryProvider(NullLogger.Instance);
        var fixture = SubmoduleFixture.Create(root.TemporaryDirectory);

        using var sourceVersioning = new GitSourceVersioningFactory(TimeProvider.System, NullLoggerFactory.Instance)
            .CreateSourceVersioning(fixture.SuperprojectClone);

        using var workspace = sourceVersioning.CreateWorkspace(
            NoCredentials,
            Path.Join(root.TemporaryDirectory, "worktree"),
            sourceBranchName: "main",
            branchName: "update/submodule",
            worktreeName: "update-submodule"
        );

        // Act
        var result = workspace.UpdateSubmodule("sub", "main", "main");

        // Assert
        Assert.NotNull(result);
        Assert.Equal(fixture.SubmoduleSha, result.FromCommit);
        Assert.Equal(fixture.SubmoduleSha, result.ToCommit);
        Assert.Empty(result.Commits);
        Assert.False(workspace.HasUncommitedChanges());
    }

    [Fact]
    public void UpdateSubmodule_UnknownBranch_ReturnsNull()
    {
        // Arrange
        using var root = new TemporaryDirectoryProvider(NullLogger.Instance);
        var fixture = SubmoduleFixture.Create(root.TemporaryDirectory);

        using var sourceVersioning = new GitSourceVersioningFactory(TimeProvider.System, NullLoggerFactory.Instance)
            .CreateSourceVersioning(fixture.SuperprojectClone);

        using var workspace = sourceVersioning.CreateWorkspace(
            NoCredentials,
            Path.Join(root.TemporaryDirectory, "worktree"),
            sourceBranchName: "main",
            branchName: "update/submodule",
            worktreeName: "update-submodule"
        );

        // Act
        var result = workspace.UpdateSubmodule("sub", "does-not-exist", "main");

        // Assert
        Assert.Null(result);
    }

    private sealed class SubmoduleFixture
    {
        public required string SubmoduleRemote { get; init; }
        public required string SubmoduleWorkingCopy { get; init; }
        public required string SuperprojectClone { get; init; }
        public required string SuperprojectWorkingCopy { get; init; }
        public required string SubmoduleSha { get; init; }

        public static SubmoduleFixture Create(string root)
        {
            var submoduleRemote = Path.Join(root, "sub-remote.git");
            var submoduleWorkingCopy = Path.Join(root, "sub-work");
            var superprojectRemote = Path.Join(root, "super-remote.git");
            var superprojectWorkingCopy = Path.Join(root, "super-work");
            var superprojectClone = Path.Join(root, "super-clone");

            Git(root, "init", "--bare", "-b", "main", submoduleRemote);
            Git(root, "clone", "-q", submoduleRemote, submoduleWorkingCopy);
            File.WriteAllText(Path.Join(submoduleWorkingCopy, "README.md"), "initial");
            Git(submoduleWorkingCopy, "add", ".");
            Git(submoduleWorkingCopy, "commit", "-q", "-m", "Initial commit");
            Git(submoduleWorkingCopy, "push", "-q", "origin", "HEAD:main");
            var submoduleSha = Git(submoduleWorkingCopy, "rev-parse", "HEAD").Trim();

            Git(root, "init", "--bare", "-b", "main", superprojectRemote);
            Git(root, "clone", "-q", superprojectRemote, superprojectWorkingCopy);
            File.WriteAllText(Path.Join(superprojectWorkingCopy, "README.md"), "superproject");
            Git(superprojectWorkingCopy, "add", ".");
            Git(superprojectWorkingCopy, "commit", "-q", "-m", "Initial commit");
            // Only the updater clone needs a checkout of the submodule.
            Git(superprojectWorkingCopy, "config", "-f", ".gitmodules", "submodule.sub.path", "sub");
            Git(superprojectWorkingCopy, "config", "-f", ".gitmodules", "submodule.sub.url", submoduleRemote);
            Git(superprojectWorkingCopy, "config", "-f", ".gitmodules", "submodule.sub.branch", "main");
            Git(superprojectWorkingCopy, "add", ".gitmodules");
            Git(superprojectWorkingCopy, "update-index", "--add", "--cacheinfo", $"160000,{submoduleSha},sub");
            Git(superprojectWorkingCopy, "commit", "-q", "-m", "Add submodule");
            Git(superprojectWorkingCopy, "push", "-q", "origin", "HEAD:main");

            Git(root, "-c", "protocol.file.allow=always", "clone", "-q", "--recurse-submodules", superprojectRemote, superprojectClone);

            return new SubmoduleFixture
            {
                SubmoduleRemote = submoduleRemote,
                SubmoduleWorkingCopy = submoduleWorkingCopy,
                SuperprojectClone = superprojectClone,
                SuperprojectWorkingCopy = superprojectWorkingCopy,
                SubmoduleSha = submoduleSha,
            };
        }

        public string PushGitlink(string branch, string sha)
        {
            Git(SuperprojectWorkingCopy, "update-index", "--cacheinfo", $"160000,{sha},sub");
            Git(SuperprojectWorkingCopy, "commit", "-qm", "Update submodule");
            Git(SuperprojectWorkingCopy, "push", "-q", "origin", $"HEAD:{branch}");
            return Git(SuperprojectWorkingCopy, "rev-parse", "HEAD").Trim();
        }

        public string CommitToSubmodule(string message)
        {
            File.AppendAllText(Path.Join(SubmoduleWorkingCopy, "README.md"), Environment.NewLine + message);
            Git(SubmoduleWorkingCopy, "add", ".");
            Git(SubmoduleWorkingCopy, "commit", "-q", "-m", message);
            Git(SubmoduleWorkingCopy, "push", "-q", "origin", "HEAD:main");

            return Git(SubmoduleWorkingCopy, "rev-parse", "HEAD").Trim();
        }

        private static string Git(string workingDirectory, params string[] arguments) => GitCli.Run(workingDirectory, arguments);
    }
}
