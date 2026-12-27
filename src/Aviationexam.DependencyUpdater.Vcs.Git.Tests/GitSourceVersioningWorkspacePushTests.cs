using Aviationexam.DependencyUpdater.Common;
using Aviationexam.DependencyUpdater.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;
using System;
using System.IO;
using Xunit;

namespace Aviationexam.DependencyUpdater.Vcs.Git.Tests;

public class GitSourceVersioningWorkspacePushTests
{
    private const string SourceBranch = "develop";
    private const string UpdaterBranch = "dependency-updater/nuget/group";
    private const string UpdaterName = "Dependency Updater";
    private const string UpdaterEmail = "updater@example.com";

    private static readonly GitCredentialsConfiguration NoCredentials = new();

    [Fact]
    public void TryPullRebase_BaseMoved_KeepsRemoteCommitOfOtherAuthor()
    {
        // Arrange
        using var root = new TemporaryDirectoryProvider(NullLogger.Instance);
        var fixture = RepositoryFixture.Create(root.TemporaryDirectory);

        fixture.PushToUpdaterBranch(UpdaterName, UpdaterEmail, "a.txt", "a-updater", "Updates a");
        fixture.PushToUpdaterBranch("Human", "human@example.com", "c.txt", "c-human", "Human change");
        var developTip = fixture.PushToSourceBranch("d.txt", "d-develop", "Develop change");

        using var sourceVersioning = fixture.CreateSourceVersioning();
        using var workspace = CreateWorkspace(sourceVersioning, root);

        // Act
        workspace.TryPullRebase(SourceBranch, UpdaterName, UpdaterEmail);
        var pushed = workspace.Push(SourceBranch);

        // Assert
        Assert.True(pushed);
        Assert.Equal(["Human change", "Updates a", "Develop change", "Initial commit"], fixture.RemoteLog(UpdaterBranch));
        Assert.True(fixture.IsAncestor(developTip, UpdaterBranch));
    }

    [Fact]
    public void TryPullRebase_UpdaterCommitConflicts_RecreatesBranchWithCommitsOfOtherAuthors()
    {
        // Arrange
        using var root = new TemporaryDirectoryProvider(NullLogger.Instance);
        var fixture = RepositoryFixture.Create(root.TemporaryDirectory);

        fixture.PushToUpdaterBranch(UpdaterName, UpdaterEmail, "a.txt", "a-updater", "Updates a");
        fixture.PushToUpdaterBranch("Human", "human@example.com", "c.txt", "c-human", "Human change");
        var developTip = fixture.PushToSourceBranch("a.txt", "a-develop", "Develop change");

        using var sourceVersioning = fixture.CreateSourceVersioning();
        using var workspace = CreateWorkspace(sourceVersioning, root);

        // Act
        workspace.TryPullRebase(SourceBranch, UpdaterName, UpdaterEmail);
        File.WriteAllText(Path.Join(workspace.GetWorkspaceDirectory(), "a.txt"), "a-updater-2");
        workspace.CommitChanges("Updates a again", UpdaterName, UpdaterEmail);
        var pushed = workspace.Push(SourceBranch);

        // Assert
        Assert.True(pushed);
        Assert.Equal(["Updates a again", "Human change", "Develop change", "Initial commit"], fixture.RemoteLog(UpdaterBranch));
        Assert.True(fixture.IsAncestor(developTip, UpdaterBranch));
        Assert.Equal("Human <human@example.com>", fixture.RemoteAuthor($"{UpdaterBranch}~1"));
    }

    [Fact]
    public void Push_RemoteMovedAfterFetch_RebasesOntoRemoteInsteadOfOverwriting()
    {
        // Arrange
        using var root = new TemporaryDirectoryProvider(NullLogger.Instance);
        var fixture = RepositoryFixture.Create(root.TemporaryDirectory);

        fixture.PushToUpdaterBranch(UpdaterName, UpdaterEmail, "a.txt", "a-updater", "Updates a");

        using var sourceVersioning = fixture.CreateSourceVersioning();
        using var workspace = CreateWorkspace(sourceVersioning, root);

        workspace.TryPullRebase(SourceBranch, UpdaterName, UpdaterEmail);
        File.WriteAllText(Path.Join(workspace.GetWorkspaceDirectory(), "lock.json"), "lock");
        workspace.CommitChanges("Update package.lock.json", UpdaterName, UpdaterEmail);

        // A push made between the fetch of the updater and its push
        var humanCommit = fixture.PushToUpdaterBranch("Human", "human@example.com", "c.txt", "c-human", "Human change");

        // Act
        var pushed = workspace.Push(SourceBranch);

        // Assert
        Assert.True(pushed);
        Assert.Equal(["Update package.lock.json", "Human change", "Updates a", "Initial commit"], fixture.RemoteLog(UpdaterBranch));
        Assert.True(fixture.IsAncestor(humanCommit, UpdaterBranch));
    }

    [Fact]
    public void Push_RemoteMovedBetweenTipCheckAndPush_RetriesWithoutOverwriting()
    {
        // Arrange
        using var root = new TemporaryDirectoryProvider(NullLogger.Instance);
        var fixture = RepositoryFixture.Create(root.TemporaryDirectory);

        fixture.PushToUpdaterBranch(UpdaterName, UpdaterEmail, "a.txt", "a-updater", "Updates a");

        using var sourceVersioning = fixture.CreateSourceVersioning();
        using var workspace = CreateWorkspace(sourceVersioning, root);

        workspace.TryPullRebase(SourceBranch, UpdaterName, UpdaterEmail);
        File.WriteAllText(Path.Join(workspace.GetWorkspaceDirectory(), "lock.json"), "lock");
        workspace.CommitChanges("Update package.lock.json", UpdaterName, UpdaterEmail);

        // The push sees a moved branch while the tip check does not, as when someone pushes between the tip check and the push
        fixture.SetPushUrlToRemoteWithCommit("Human", "human@example.com", "c.txt", "c-human", "Human change");

        // Act
        var pushed = workspace.Push(SourceBranch);

        // Assert
        Assert.False(pushed);
        Assert.Equal(["Updates a", "Initial commit"], fixture.RemoteLog(UpdaterBranch));
    }

    [Fact]
    public void Push_ForcedPushAfterRemoteMovedBetweenTipCheckAndPush_DoesNotOverwrite()
    {
        // Arrange
        using var root = new TemporaryDirectoryProvider(NullLogger.Instance);
        var fixture = RepositoryFixture.Create(root.TemporaryDirectory);

        fixture.PushToUpdaterBranch(UpdaterName, UpdaterEmail, "a.txt", "a-updater", "Updates a");
        fixture.PushToSourceBranch("d.txt", "d-develop", "Develop change");

        using var sourceVersioning = fixture.CreateSourceVersioning();
        using var workspace = CreateWorkspace(sourceVersioning, root);

        // The rebase onto the moved source branch makes the push a forced one
        workspace.TryPullRebase(SourceBranch, UpdaterName, UpdaterEmail);
        File.WriteAllText(Path.Join(workspace.GetWorkspaceDirectory(), "lock.json"), "lock");
        workspace.CommitChanges("Update package.lock.json", UpdaterName, UpdaterEmail);

        fixture.SetPushUrlToRemoteWithCommit("Human", "human@example.com", "c.txt", "c-human", "Human change");

        // Act
        var pushed = workspace.Push(SourceBranch);

        // Assert
        Assert.False(pushed);
        Assert.Equal(["Updates a", "Initial commit"], fixture.RemoteLog(UpdaterBranch));
    }

    [Fact]
    public void Push_TryPullRebaseSkippedOnDirtyWorkdir_KeepsRemoteCommits()
    {
        // Arrange
        using var root = new TemporaryDirectoryProvider(NullLogger.Instance);
        var fixture = RepositoryFixture.Create(root.TemporaryDirectory);

        fixture.PushToUpdaterBranch(UpdaterName, UpdaterEmail, "a.txt", "a-updater", "Updates a");
        fixture.PushToUpdaterBranch("Human", "human@example.com", "c.txt", "c-human", "Human change");
        fixture.FetchUpdaterClone();

        using var sourceVersioning = fixture.CreateSourceVersioning();
        using var workspace = CreateWorkspace(sourceVersioning, root);

        File.WriteAllText(Path.Join(workspace.GetWorkspaceDirectory(), "b.txt"), "b-updater");

        // Act
        workspace.TryPullRebase(SourceBranch, UpdaterName, UpdaterEmail);
        workspace.CommitChanges("Updates b", UpdaterName, UpdaterEmail);
        var pushed = workspace.Push(SourceBranch);

        // Assert
        Assert.True(pushed);
        Assert.Equal(["Updates b", "Human change", "Updates a", "Initial commit"], fixture.RemoteLog(UpdaterBranch));
    }

    [Fact]
    public void Push_RemoteMergedSourceBranchAndConflicts_DoesNotCopySourceBranchCommits()
    {
        // Arrange
        using var root = new TemporaryDirectoryProvider(NullLogger.Instance);
        var fixture = RepositoryFixture.Create(root.TemporaryDirectory);

        fixture.PushToUpdaterBranch(UpdaterName, UpdaterEmail, "a.txt", "a-updater", "Updates a");

        using var sourceVersioning = fixture.CreateSourceVersioning();
        using var workspace = CreateWorkspace(sourceVersioning, root);

        workspace.TryPullRebase(SourceBranch, UpdaterName, UpdaterEmail);
        File.WriteAllText(Path.Join(workspace.GetWorkspaceDirectory(), "a.txt"), "a-updater-2");
        workspace.CommitChanges("Updates a again", UpdaterName, UpdaterEmail);

        // During the run, someone merges the source branch into the updater branch and pushes a conflicting commit
        fixture.PushToSourceBranch("d.txt", "d-develop", "Develop change");
        fixture.MergeSourceIntoUpdaterBranch();
        fixture.PushToUpdaterBranch("Human", "human@example.com", "a.txt", "a-human", "Human change");

        // Act
        var pushed = workspace.Push(SourceBranch);

        // Assert
        Assert.True(pushed);
        Assert.Equal(["Updates a again", "Updates a", "Initial commit"], fixture.RemoteLog(UpdaterBranch));
    }

    [Fact]
    public void Push_RemoteMovedWithConflictingCommit_ForcePushesLocalCommitsWithCommitsThatApply()
    {
        // Arrange
        using var root = new TemporaryDirectoryProvider(NullLogger.Instance);
        var fixture = RepositoryFixture.Create(root.TemporaryDirectory);

        fixture.PushToUpdaterBranch(UpdaterName, UpdaterEmail, "a.txt", "a-updater", "Updates a");

        using var sourceVersioning = fixture.CreateSourceVersioning();
        using var workspace = CreateWorkspace(sourceVersioning, root);

        workspace.TryPullRebase(SourceBranch, UpdaterName, UpdaterEmail);
        File.WriteAllText(Path.Join(workspace.GetWorkspaceDirectory(), "a.txt"), "a-updater-2");
        workspace.CommitChanges("Updates a again", UpdaterName, UpdaterEmail);

        fixture.PushToUpdaterBranch("Human", "human@example.com", "a.txt", "a-human", "Human change");
        fixture.PushToUpdaterBranch("Human", "human@example.com", "c.txt", "c-human", "Human change 2");

        // Act
        var pushed = workspace.Push(SourceBranch);

        // Assert
        Assert.True(pushed);
        Assert.Equal(["Human change 2", "Updates a again", "Updates a", "Initial commit"], fixture.RemoteLog(UpdaterBranch));
        Assert.Equal("a-updater-2", fixture.RemoteShow($"{UpdaterBranch}:a.txt"));
    }

    [Fact]
    public void TryPullRebase_CommitOfOtherAuthorConflicts_ForcePushesBranchRecreatedFromBaseWithCommitsThatApply()
    {
        // Arrange
        using var root = new TemporaryDirectoryProvider(NullLogger.Instance);
        var fixture = RepositoryFixture.Create(root.TemporaryDirectory);

        fixture.PushToUpdaterBranch(UpdaterName, UpdaterEmail, "b.txt", "b-updater", "Updates b");
        fixture.PushToUpdaterBranch("Human", "human@example.com", "a.txt", "a-human", "Human change");
        fixture.PushToUpdaterBranch("Human", "human@example.com", "c.txt", "c-human", "Human change 2");
        var developTip = fixture.PushToSourceBranch("a.txt", "a-develop", "Develop change");

        using var sourceVersioning = fixture.CreateSourceVersioning();
        using var workspace = CreateWorkspace(sourceVersioning, root);

        // Act
        workspace.TryPullRebase(SourceBranch, UpdaterName, UpdaterEmail);
        File.WriteAllText(Path.Join(workspace.GetWorkspaceDirectory(), "b.txt"), "b-updater");
        workspace.CommitChanges("Updates b", UpdaterName, UpdaterEmail);
        var pushed = workspace.Push(SourceBranch);

        // Assert
        Assert.True(pushed);
        Assert.Equal(["Updates b", "Human change 2", "Develop change", "Initial commit"], fixture.RemoteLog(UpdaterBranch));
        Assert.Equal(developTip, fixture.RemoteRevParse($"{UpdaterBranch}~2"));
        Assert.Equal("a-develop", fixture.RemoteShow($"{UpdaterBranch}:a.txt"));
    }

    private static ISourceVersioningWorkspace CreateWorkspace(
        ISourceVersioning sourceVersioning,
        TemporaryDirectoryProvider root
    ) => sourceVersioning.CreateWorkspace(
        NoCredentials,
        Path.Join(root.TemporaryDirectory, "worktree"),
        sourceBranchName: SourceBranch,
        branchName: UpdaterBranch,
        worktreeName: "group"
    );

    private sealed class RepositoryFixture
    {
        public required string Remote { get; init; }
        public required string HumanWorkingCopy { get; init; }
        public required string UpdaterClone { get; init; }

        public static RepositoryFixture Create(string root)
        {
            var remote = Path.Join(root, "remote.git");
            var humanWorkingCopy = Path.Join(root, "human");
            var updaterClone = Path.Join(root, "updater");

            GitCli.Run(root, "init", "--bare", "-b", SourceBranch, remote);
            GitCli.Run(root, "clone", "-q", remote, humanWorkingCopy);
            File.WriteAllText(Path.Join(humanWorkingCopy, "a.txt"), "a");
            File.WriteAllText(Path.Join(humanWorkingCopy, "b.txt"), "b");
            GitCli.Run(humanWorkingCopy, "add", ".");
            GitCli.Run(humanWorkingCopy, "commit", "-q", "-m", "Initial commit");
            GitCli.Run(humanWorkingCopy, "push", "-q", "origin", $"HEAD:{SourceBranch}");
            GitCli.Run(humanWorkingCopy, "push", "-q", "origin", $"HEAD:{UpdaterBranch}");

            GitCli.Run(root, "clone", "-q", remote, updaterClone);

            return new RepositoryFixture
            {
                Remote = remote,
                HumanWorkingCopy = humanWorkingCopy,
                UpdaterClone = updaterClone,
            };
        }

        public ISourceVersioning CreateSourceVersioning() => new GitSourceVersioningFactory(TimeProvider.System, NullLoggerFactory.Instance)
            .CreateSourceVersioning(UpdaterClone);

        public string PushToUpdaterBranch(
            string authorName,
            string authorEmail,
            string file,
            string content,
            string message
        ) => CommitAndPush(UpdaterBranch, authorName, authorEmail, file, content, message);

        public string PushToSourceBranch(
            string file,
            string content,
            string message
        ) => CommitAndPush(SourceBranch, "Developer", "developer@example.com", file, content, message);

        private string CommitAndPush(string branch, string authorName, string authorEmail, string file, string content, string message)
        {
            GitCli.Run(HumanWorkingCopy, "fetch", "-q", "origin");
            GitCli.Run(HumanWorkingCopy, "checkout", "-q", "-B", branch, $"origin/{branch}");
            File.WriteAllText(Path.Join(HumanWorkingCopy, file), content);
            GitCli.Run(HumanWorkingCopy, "add", ".");
            GitCli.RunAs(HumanWorkingCopy, authorName, authorEmail, "commit", "-q", "-m", message);
            GitCli.Run(HumanWorkingCopy, "push", "-q", "origin", $"HEAD:{branch}");

            return GitCli.Run(HumanWorkingCopy, "rev-parse", "HEAD").Trim();
        }

        /// <summary>
        /// Sets the push URL of the updater clone to a mirror of the remote whose updater branch has one more commit.
        /// For a path remote, libgit2 reads the remote refs of a push from the push URL but writes the push to the URL,
        /// so the push sees a moved branch while the tip check, which reads the URL, does not.
        /// </summary>
        public void SetPushUrlToRemoteWithCommit(string authorName, string authorEmail, string file, string content, string message)
        {
            var pushRemote = Path.Join(Path.GetDirectoryName(Remote)!, "push-remote.git");

            GitCli.Run(HumanWorkingCopy, "clone", "-q", "--mirror", Remote, pushRemote);
            GitCli.Run(HumanWorkingCopy, "fetch", "-q", "origin");
            GitCli.Run(HumanWorkingCopy, "checkout", "-q", "-B", UpdaterBranch, $"origin/{UpdaterBranch}");
            File.WriteAllText(Path.Join(HumanWorkingCopy, file), content);
            GitCli.Run(HumanWorkingCopy, "add", ".");
            GitCli.RunAs(HumanWorkingCopy, authorName, authorEmail, "commit", "-q", "-m", message);
            GitCli.Run(HumanWorkingCopy, "push", "-q", pushRemote, $"HEAD:{UpdaterBranch}");
            GitCli.Run(UpdaterClone, "config", "remote.origin.pushurl", pushRemote);
        }

        public void FetchUpdaterClone() => GitCli.Run(UpdaterClone, "fetch", "-q", "origin");

        public void MergeSourceIntoUpdaterBranch()
        {
            GitCli.Run(HumanWorkingCopy, "fetch", "-q", "origin");
            GitCli.Run(HumanWorkingCopy, "checkout", "-q", "-B", UpdaterBranch, $"origin/{UpdaterBranch}");
            GitCli.RunAs(HumanWorkingCopy, "Human", "human@example.com", "merge", "-q", "--no-ff", "-m", $"Merge {SourceBranch}", $"origin/{SourceBranch}");
            GitCli.Run(HumanWorkingCopy, "push", "-q", "origin", $"HEAD:{UpdaterBranch}");
        }

        public string[] RemoteLog(string branch) => GitCli.Run(Remote, "log", "--format=%s", branch)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);

        public string RemoteAuthor(string revision) => GitCli.Run(Remote, "log", "-1", "--format=%an <%ae>", revision).Trim();

        public string RemoteShow(string revision) => GitCli.Run(Remote, "show", revision).Trim();

        public string RemoteRevParse(string revision) => GitCli.Run(Remote, "rev-parse", revision).Trim();

        public bool IsAncestor(string commit, string branch)
        {
            try
            {
                GitCli.Run(Remote, "merge-base", "--is-ancestor", commit, branch);
                return true;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }
    }
}
