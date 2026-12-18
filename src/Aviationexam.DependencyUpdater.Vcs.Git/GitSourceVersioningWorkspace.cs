using Aviationexam.DependencyUpdater.Constants;
using Aviationexam.DependencyUpdater.Interfaces;
using Aviationexam.DependencyUpdater.Vcs.Git.Extensions;
using LibGit2Sharp;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using ZLinq;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;
using SubmoduleUpdate = Aviationexam.DependencyUpdater.Interfaces.SubmoduleUpdate;

namespace Aviationexam.DependencyUpdater.Vcs.Git;

public sealed class GitSourceVersioningWorkspace(
    Lock gitRepositoryLock,
    GitCredentialsConfiguration gitCredentials,
    Repository rootRepository,
    Worktree worktree,
    TimeProvider timeProvider,
    ILogger logger
) : ISourceVersioningWorkspace
{
    private const int MaxPushAttempts = 3;

    private Repository _worktreeRepository = worktree.WorktreeRepository;

    // HEAD after TryPullRebase; the commits on top of it are the local updater work
    private ObjectId _preparedHead = worktree.WorktreeRepository.Head.Tip.Id;

    private ObjectId? _leaseTip;
    private bool _isLeaseFetched;
    private string? _authorName;
    private string? _authorEmail;

    public void Dispose()
    {
        lock (gitRepositoryLock)
        {
            var worktreeName = worktree.Name;
            if (Directory.Exists(GetWorkspaceDirectory()))
            {
                var branchName = _worktreeRepository.Head.FriendlyName;

                _worktreeRepository.Worktrees.Prune(worktree, ifLocked: false);

                var existingBranch = rootRepository.Branches.AsValueEnumerable().SingleOrDefault(x => x.FriendlyName == branchName);
                if (existingBranch is not null)
                {
                    rootRepository.Branches.Remove(existingBranch);
                }

                existingBranch = rootRepository.Branches.AsValueEnumerable().SingleOrDefault(x => x.FriendlyName == worktreeName);
                if (existingBranch is not null)
                {
                    rootRepository.Branches.Remove(existingBranch);
                }
            }

            _worktreeRepository.Dispose();
        }
    }

    public string GetWorkspaceDirectory()
    {
        lock (gitRepositoryLock)
        {
            return _worktreeRepository.Info.WorkingDirectory;
        }
    }

    public string GetBranchName()
    {
        lock (gitRepositoryLock)
        {
            return _worktreeRepository.Head.FriendlyName;
        }
    }

    public bool IsPathInsideRepository(
        string fullPath
    )
    {
        var workingDirectory = GetWorkspaceDirectory();

        if (!fullPath.StartsWith(workingDirectory))
        {
            return false;
        }

        lock (gitRepositoryLock)
        {
            foreach (var submodule in _worktreeRepository.Submodules)
            {
                var submodulePath = Path.Join(workingDirectory, submodule.Path);

                if (fullPath.StartsWith(submodulePath))
                {
                    return false;
                }
            }
        }

        return true;
    }

    public SubmoduleUpdate? UpdateSubmodule(
        string submodule,
        string branch,
        string? sourceBranchName
    )
    {
        lock (gitRepositoryLock)
        {
            var submoduleInstance = _worktreeRepository.Submodules[submodule];

            using var submoduleRepository = new Repository(Path.Join(_worktreeRepository.Info.WorkingDirectory, submoduleInstance.Path));

            var remote = submoduleRepository.Network.Remotes[GitConstants.DefaultRemote];

            Commands.Fetch(submoduleRepository, remote.Name, [
                $"+{GitConstants.HeadsPrefix}{branch}:{GitConstants.RemoteRef(GitConstants.DefaultRemote)}{branch}",
            ], new FetchOptions
            {
                CredentialsProvider = (_, _, _) => gitCredentials.ToGitCredentials(),
            }, logMessage: null);

            var upstreamBranch = submoduleRepository.Branches[$"{GitConstants.DefaultRemote}/{branch}"];

            if (upstreamBranch is null)
            {
                return null;
            }

            submoduleRepository.Reset(ResetMode.Hard, upstreamBranch.Tip);
            Commands.Stage(_worktreeRepository, submoduleInstance.Path, new StageOptions { ExplicitPathsOptions = new() });

            // The pull request branch may already carry an earlier bump, so the commits are listed since the source branch
            var fromCommit = GetSubmoduleCommitOnSourceBranch(submoduleInstance.Path, sourceBranchName) ?? submoduleInstance.HeadCommitId;

            return new SubmoduleUpdate(
                submoduleInstance.Path,
                submoduleInstance.Url,
                fromCommit?.Sha,
                upstreamBranch.Tip.Sha,
                GetSubmoduleCommits(submoduleRepository, fromCommit, upstreamBranch.Tip)
            );
        }
    }

    private ObjectId? GetSubmoduleCommitOnSourceBranch(
        string submodulePath,
        string? sourceBranchName
    )
    {
        if (sourceBranchName is null)
        {
            return null;
        }

        var sourceBranch = _worktreeRepository.Branches[$"{GitConstants.DefaultRemote}/{sourceBranchName}"];

        return sourceBranch?.Tip[submodulePath] is { TargetType: TreeEntryTargetType.GitLink } entry
            ? entry.Target.Id
            : null;
    }

    private static IReadOnlyList<SubmoduleCommit> GetSubmoduleCommits(
        Repository submoduleRepository,
        ObjectId? fromCommit,
        Commit toCommit
    )
    {
        if (fromCommit is null || submoduleRepository.Lookup<Commit>(fromCommit) is null)
        {
            return [];
        }

        var filter = new CommitFilter
        {
            IncludeReachableFrom = toCommit,
            ExcludeReachableFrom = fromCommit,
            SortBy = CommitSortStrategies.Topological | CommitSortStrategies.Time,
        };

        return submoduleRepository.Commits
            .QueryBy(filter)
            .AsValueEnumerable()
            .Select(x => new SubmoduleCommit(x.Sha, x.Message))
            .ToList();
    }

    public bool HasUncommitedChanges()
    {
        lock (gitRepositoryLock)
        {
            return GetFileChanges().IsDirty || HasStagedChanges();
        }
    }

    // A reset or rebase can move a gitlink without moving its checkout. Only UpdateSubmodule stages gitlinks.
    private RepositoryStatus GetFileChanges() => _worktreeRepository.RetrieveStatus(new StatusOptions
    {
        Show = StatusShowOption.WorkDirOnly,
        ExcludeSubmodules = true,
        IncludeIgnored = false,
        RecurseUntrackedDirs = true,
    });

    private bool HasStagedChanges() => _worktreeRepository.RetrieveStatus(new StatusOptions { Show = StatusShowOption.IndexOnly }).IsDirty;

    public void CommitChanges(
        string message,
        string authorName,
        string authorEmail
    )
    {
        lock (gitRepositoryLock)
        {
            var files = GetFileChanges();
            if (files.IsDirty)
            {
                Commands.Stage(_worktreeRepository, files.AsValueEnumerable().Select(x => x.FilePath).ToArray(), new StageOptions { ExplicitPathsOptions = new() });
            }

            if (!HasStagedChanges())
            {
                return;
            }

            // Create the commit
            var signature = new Signature(
                name: authorName,
                email: authorEmail,
                timeProvider.GetUtcNow()
            );

            _authorName = authorName;
            _authorEmail = authorEmail;

            _worktreeRepository.Commit(message, signature, signature);
            _worktreeRepository = worktree.WorktreeRepository;
        }
    }

    public void TryPullRebase(
        string? sourceBranchName,
        string authorName,
        string authorEmail
    )
    {
        if (GetWorkspaceDirectory() is { } dir && !Directory.Exists(dir))
        {
            if (logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning("Workspace Directory {WorkspaceDirectory} does not exists", dir);
            }
            return;
        }

        // Check for unstaged changes before attempting rebase
        if (HasUncommitedChanges())
        {
            lock (gitRepositoryLock)
            {
                if (logger.IsEnabled(LogLevel.Warning))
                {
                    logger.LogWarning("Unstaged changes exist in workdir, skipping rebase for branch {Branch}", _worktreeRepository.Head.FriendlyName);
                }
            }

            return;
        }

        lock (gitRepositoryLock)
        {
            _authorName = authorName;
            _authorEmail = authorEmail;

            var branchName = _worktreeRepository.Head.FriendlyName;

            FetchBranches(branchName, sourceBranchName);

            var upstreamBranch = _worktreeRepository.Branches[$"{GitConstants.DefaultRemote}/{branchName}"];

            // The push lease: the remote branch may only be overwritten while it still points here
            _leaseTip = upstreamBranch?.Tip.Id;
            _isLeaseFetched = true;

            if (upstreamBranch is not null)
            {
                _worktreeRepository.Reset(ResetMode.Hard, upstreamBranch.Tip);
                _worktreeRepository = worktree.WorktreeRepository;
            }

            var sourceBranch = _worktreeRepository.Branches[$"{GitConstants.DefaultRemote}/{sourceBranchName}"];
            if (sourceBranch is null)
            {
                if (logger.IsEnabled(LogLevel.Warning))
                {
                    logger.LogWarning("Target branch {SourceBranchName} not found locally", sourceBranchName);
                }

                _preparedHead = _worktreeRepository.Head.Tip.Id;
                return; // remote branch doesn't exist
            }

            RebaseOntoSourceBranch(sourceBranch, authorName, authorEmail, recreateOnConflict: true);

            _preparedHead = _worktreeRepository.Head.Tip.Id;
        }
    }

    private void FetchBranches(
        string branchName,
        string? sourceBranchName
    )
    {
        var remote = _worktreeRepository.Network.Remotes[GitConstants.DefaultRemote];

        Commands.Fetch(_worktreeRepository, remote.Name, [
            $"+{GitConstants.HeadsPrefix}{branchName}:{GitConstants.RemoteRef(GitConstants.DefaultRemote)}{branchName}",
            $"+{GitConstants.HeadsPrefix}{sourceBranchName}:{GitConstants.RemoteRef(GitConstants.DefaultRemote)}{sourceBranchName}",
        ], new FetchOptions
        {
            CredentialsProvider = (_, _, _) => gitCredentials.ToGitCredentials(),
        }, logMessage: null);

        _worktreeRepository = worktree.WorktreeRepository;
    }

    /// <summary>
    /// Rebases HEAD onto the source branch. On a conflict, <paramref name="recreateOnConflict"/> selects the fallback:
    /// <c>true</c> recreates the branch from the source branch and keeps only the commits of other authors that apply cleanly,
    /// <c>false</c> leaves HEAD where it was.
    /// </summary>
    private void RebaseOntoSourceBranch(
        Branch sourceBranch,
        string authorName,
        string authorEmail,
        bool recreateOnConflict
    )
    {
        var branch = _worktreeRepository.Head;
        var originalHead = branch.Tip;

        if (_worktreeRepository.ObjectDatabase.FindMergeBase(originalHead, sourceBranch.Tip)?.Id == sourceBranch.Tip.Id)
        {
            // Already based on the source branch; a rebase would only rewrite the commits
            return;
        }

        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation("Rebasing {CurrentBranch} onto {SourceBranch}", branch.FriendlyName, sourceBranch.FriendlyName);
        }

        try
        {
            var options = new RebaseOptions
            {
                FileConflictStrategy = CheckoutFileConflictStrategy.Theirs,
            };

            var identity = new Identity(
                name: authorName,
                email: authorEmail
            );

            var rebaseResult = _worktreeRepository.Rebase.Start(branch, sourceBranch, sourceBranch, identity, options);
            if (logger.IsEnabled(LogLevel.Information))
            {
                logger.LogInformation("Rebase status: {RebaseResult}", rebaseResult.Status);
            }

            _worktreeRepository = worktree.WorktreeRepository;

            if (rebaseResult.Status is RebaseStatus.Conflicts)
            {
                ResetToOriginalHead(_worktreeRepository, originalHead, branch);
                _worktreeRepository = worktree.WorktreeRepository;

                if (recreateOnConflict)
                {
                    RecreateFromSourceBranch(originalHead, sourceBranch.Tip, authorName, authorEmail);
                }
            }
        }
        catch (Exception exception)
        {
            if (logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning(exception, "Rebase failed — restoring HEAD and workspace");
            }

            ResetToOriginalHead(_worktreeRepository, originalHead, branch);
            _worktreeRepository = worktree.WorktreeRepository;
        }
    }

    /// <summary>
    /// Recreates the branch from the source branch after a rebase conflict.
    /// The updater regenerates its own commits, so only the commits of other authors are cherry-picked, one by one.
    /// A commit that conflicts is dropped and the push overwrites it.
    /// </summary>
    private void RecreateFromSourceBranch(
        Commit branchTip,
        Commit sourceTip,
        string authorName,
        string authorEmail
    )
    {
        var foreignCommits = GetCommitsToReplay(branchTip, sourceTip)
            .AsValueEnumerable()
            .Where(x => !IsAuthoredBy(x, authorName, authorEmail))
            .ToList();

        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "Rebase conflicts, recreating branch from {SourceCommit} with {CommitCount} commit(s) of other authors",
                sourceTip.Id.Sha[..7],
                foreignCommits.Count
            );
        }

        ResetHard(sourceTip);

        CherryPickSkippingConflicts(foreignCommits, authorName, authorEmail);
    }

    /// <summary>
    /// Cherry-picks <paramref name="commits"/> onto HEAD one by one. A commit that conflicts is skipped and logged.
    /// </summary>
    private void CherryPickSkippingConflicts(
        IReadOnlyList<Commit> commits,
        string authorName,
        string authorEmail
    )
    {
        var committer = new Signature(authorName, authorEmail, timeProvider.GetUtcNow());

        foreach (var commit in commits)
        {
            var head = _worktreeRepository.Head.Tip;

            try
            {
                var result = _worktreeRepository.CherryPick(commit, committer, new CherryPickOptions());
                _worktreeRepository = worktree.WorktreeRepository;

                if (result.Status is not CherryPickStatus.Conflicts)
                {
                    continue;
                }
            }
            catch (EmptyCommitException)
            {
                // The change is already in HEAD, as a rebase would skip it
                ResetHard(head);
                continue;
            }
            catch (LibGit2SharpException exception)
            {
                ResetHard(head);

                if (logger.IsEnabled(LogLevel.Warning))
                {
                    logger.LogWarning(
                        exception,
                        "Cherry-pick of commit {Commit} by {Author} \"{Message}\" failed and the commit is dropped; the push overwrites it",
                        commit.Id.Sha[..7],
                        commit.Author.Name,
                        commit.MessageShort
                    );
                }

                continue;
            }

            ResetHard(head);

            if (logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning(
                    "Commit {Commit} by {Author} \"{Message}\" conflicts and is dropped; the push overwrites it",
                    commit.Id.Sha[..7],
                    commit.Author.Name,
                    commit.MessageShort
                );
            }
        }
    }

    private static bool IsAuthoredBy(
        Commit commit,
        string authorName,
        string authorEmail
    ) => string.Equals(commit.Author.Name, authorName, StringComparison.Ordinal)
         && string.Equals(commit.Author.Email, authorEmail, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Lists the non-merge commits reachable from <paramref name="tip"/> but not from any of <paramref name="exclude"/>, oldest first.
    /// Merge commits are skipped, as a rebase does, and logged, because the push overwrites them.
    /// </summary>
    private List<Commit> GetCommitsToReplay(
        Commit tip,
        params Commit?[] exclude
    )
    {
        var filter = new CommitFilter
        {
            IncludeReachableFrom = tip,
            ExcludeReachableFrom = exclude.AsValueEnumerable().OfType<Commit>().ToList(),
            SortBy = CommitSortStrategies.Topological | CommitSortStrategies.Reverse,
        };

        var commits = new List<Commit>();

        foreach (var commit in _worktreeRepository.Commits.QueryBy(filter))
        {
            if (commit.Parents.AsValueEnumerable().Count() > 1)
            {
                if (logger.IsEnabled(LogLevel.Warning))
                {
                    logger.LogWarning(
                        "Merge commit {Commit} by {Author} \"{Message}\" is not replayed and is dropped; the push overwrites it",
                        commit.Id.Sha[..7],
                        commit.Author.Name,
                        commit.MessageShort
                    );
                }

                continue;
            }

            commits.Add(commit);
        }

        return commits;
    }

    /// <summary>
    /// Resets HEAD to <paramref name="baseCommit"/> and cherry-picks <paramref name="commits"/> on top.
    /// On a conflict HEAD is restored to where it was before and <c>false</c> is returned.
    /// </summary>
    private bool TryReplayCommits(
        Commit baseCommit,
        IReadOnlyList<Commit> commits,
        string authorName,
        string authorEmail
    )
    {
        var originalHead = _worktreeRepository.Head.Tip;

        ResetHard(baseCommit);

        var committer = new Signature(authorName, authorEmail, timeProvider.GetUtcNow());

        try
        {
            foreach (var commit in commits)
            {
                CherryPickResult result;
                try
                {
                    result = _worktreeRepository.CherryPick(commit, committer, new CherryPickOptions());
                }
                catch (EmptyCommitException)
                {
                    // The change is already in the base, as a rebase would skip it
                    ResetHard(_worktreeRepository.Head.Tip);
                    continue;
                }

                _worktreeRepository = worktree.WorktreeRepository;

                if (result.Status is CherryPickStatus.Conflicts)
                {
                    ResetHard(originalHead);
                    return false;
                }
            }
        }
        catch (LibGit2SharpException exception)
        {
            if (logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning(exception, "Cherry-pick failed — restoring HEAD and workspace");
            }

            ResetHard(originalHead);
            return false;
        }

        return true;
    }

    private void ResetHard(Commit commit)
    {
        _worktreeRepository.Reset(ResetMode.Hard, commit);
        _worktreeRepository = worktree.WorktreeRepository;
    }

    private void ResetToOriginalHead(Repository repository, Commit originalHead, Branch branch)
    {
        try
        {
            // Only abort rebase if a rebase is in progress
            var gitDir = repository.Info.Path;
            var rebaseMerge = Path.Combine(gitDir, "rebase-merge");
            var rebaseApply = Path.Combine(gitDir, "rebase-apply");

            if (
                Directory.Exists(rebaseMerge)
                || Directory.Exists(rebaseApply)
            )
            {
                repository.Rebase.Abort();
            }
        }
        catch (NotFoundException)
        {
            // No rebase in progress, ignore
        }

        repository.Reset(ResetMode.Hard, originalHead);
        Commands.Checkout(repository, branch);
    }

    public bool Push(
        string? sourceBranchName
    )
    {
        lock (gitRepositoryLock)
        {
            var branchName = _worktreeRepository.Head.FriendlyName;
            var canonicalName = _worktreeRepository.Head.CanonicalName;

            // Without the fetch in TryPullRebase, HEAD is not based on the remote branch, so every remote commit is integrated
            var expectedRemoteTip = _isLeaseFetched ? _leaseTip : null;

            for (var attempt = 1; attempt <= MaxPushAttempts; attempt++)
            {
                var currentRemoteTip = GetRemoteBranchTip(canonicalName);

                if (currentRemoteTip != expectedRemoteTip)
                {
                    if (logger.IsEnabled(LogLevel.Information))
                    {
                        logger.LogInformation(
                            "Remote branch {BranchName} moved from {ExpectedCommit} to {CurrentCommit} since the last fetch, rebasing local commits onto it",
                            canonicalName,
                            expectedRemoteTip?.Sha[..7] ?? "(none)",
                            currentRemoteTip?.Sha[..7] ?? "(none)"
                        );
                    }

                    IntegrateRemoteChanges(branchName, sourceBranchName, expectedRemoteTip);

                    // The lease moves to the fetched tip; when the integration failed, the push overwrites it
                    expectedRemoteTip = currentRemoteTip;
                }

                var sourceBranch = _worktreeRepository.Branches[$"{GitConstants.DefaultRemote}/{sourceBranchName}"];
                var remotePushedBranch = currentRemoteTip is null
                    ? null
                    : _worktreeRepository.Branches[$"{GitConstants.DefaultRemote}/{branchName}"];
                var localTip = _worktreeRepository.Head.Tip;

                if (
                    currentRemoteTip is null
                    && sourceBranch?.Tip.Equals(localTip) is true
                )
                {
                    if (logger.IsEnabled(LogLevel.Information))
                    {
                        logger.LogInformation("Branch {BranchName} is empty, skipping push", canonicalName);
                    }

                    return false;
                }

                if (
                    remotePushedBranch is not null
                    && sourceBranch is not null
                    && remotePushedBranch.Tip.Id == currentRemoteTip
                    && AreBranchesEquivalent(localTip, remotePushedBranch.Tip, sourceBranch.Tip)
                )
                {
                    if (logger.IsEnabled(LogLevel.Information))
                    {
                        logger.LogInformation(
                            "Branch {BranchName} has identical content and base as remote, skipping push",
                            canonicalName
                        );
                    }

                    return false;
                }

                var isFastForward = currentRemoteTip is null
                                    || _worktreeRepository.ObjectDatabase.FindMergeBase(localTip, _worktreeRepository.Lookup<Commit>(currentRemoteTip))?.Id == currentRemoteTip;

                if (!isFastForward && logger.IsEnabled(LogLevel.Information))
                {
                    logger.LogInformation(
                        "Force push {BranchName}, replacing remote {RemoteCommit} with {LocalCommit}",
                        canonicalName,
                        currentRemoteTip!.Sha[..7],
                        localTip.Id.Sha[..7]
                    );
                }
                else if (logger.IsEnabled(LogLevel.Information))
                {
                    logger.LogInformation("Push {BranchName}", canonicalName);
                }

                string? pushError = null;
                var leaseTip = currentRemoteTip ?? ObjectId.Zero;
                try
                {
                    _worktreeRepository.Network.Push(
                        remote: _worktreeRepository.Network.Remotes[GitConstants.DefaultRemote],
                        pushRefSpec: isFastForward ? $"{canonicalName}:{canonicalName}" : $"+{canonicalName}:{canonicalName}",
                        pushOptions: new PushOptions
                        {
                            CredentialsProvider = (_, _, _) => gitCredentials.ToGitCredentials(),
                            OnPushStatusError = error => pushError = error.Message,
                            // Force-with-lease: SourceObjectId is the remote tip that the push connection replaces; cancel when it is not the checked tip
                            OnNegotiationCompletedBeforePush = updates => updates
                                .AsValueEnumerable()
                                .Where(x => x.DestinationRefName == canonicalName)
                                .All(x => x.SourceObjectId == leaseTip),
                        }
                    );
                }
                // The remote branch moved after the tip check; the next attempt integrates it
                catch (NonFastForwardException exception)
                {
                    pushError = exception.Message;
                }
                catch (UserCancelledException)
                {
                    pushError = "the remote branch moved after the tip check";
                }

                if (pushError is null)
                {
                    _leaseTip = localTip.Id;
                    _isLeaseFetched = true;

                    return true;
                }

                if (logger.IsEnabled(LogLevel.Warning))
                {
                    logger.LogWarning(
                        "Push of {BranchName} rejected (attempt {Attempt}/{MaxAttempts}): {PushError}",
                        canonicalName,
                        attempt,
                        MaxPushAttempts,
                        pushError
                    );
                }
            }

            if (logger.IsEnabled(LogLevel.Error))
            {
                logger.LogError("Push of {BranchName} failed after {MaxAttempts} attempts", canonicalName, MaxPushAttempts);
            }

            return false;
        }
    }

    private ObjectId? GetRemoteBranchTip(string canonicalName)
    {
        var remote = _worktreeRepository.Network.Remotes[GitConstants.DefaultRemote];

        var reference = _worktreeRepository.Network
            .ListReferences(remote, (_, _, _) => gitCredentials.ToGitCredentials())
            .AsValueEnumerable()
            .FirstOrDefault(x => x.CanonicalName == canonicalName);

        return reference?.ResolveToDirectReference()?.TargetIdentifier is { } sha
            ? new ObjectId(sha)
            : null;
    }

    /// <summary>
    /// Pull --rebase: fetches the remote branch, replays the commits made since <see cref="TryPullRebase"/> on top of it,
    /// then rebases the result onto the source branch. When the replay conflicts, the local commits stay and the remote
    /// commits pushed since <paramref name="expectedRemoteTip"/> by other authors are cherry-picked onto them; the push overwrites the remote branch.
    /// Commits that are already in the source branch, for example through a merge of the source branch, are not cherry-picked.
    /// </summary>
    private void IntegrateRemoteChanges(
        string branchName,
        string? sourceBranchName,
        ObjectId? expectedRemoteTip
    )
    {
        var localTip = _worktreeRepository.Head.Tip;
        var localCommits = GetCommitsToReplay(localTip, _worktreeRepository.Lookup<Commit>(_preparedHead));

        FetchBranches(branchName, sourceBranchName);

        var remoteBranch = _worktreeRepository.Branches[$"{GitConstants.DefaultRemote}/{branchName}"];
        if (remoteBranch is null)
        {
            return;
        }

        var committerName = _authorName ?? localTip.Committer.Name;
        var committerEmail = _authorEmail ?? localTip.Committer.Email;

        if (!TryReplayCommits(remoteBranch.Tip, localCommits, committerName, committerEmail))
        {
            var newRemoteCommits = GetCommitsToReplay(
                    remoteBranch.Tip,
                    expectedRemoteTip is null ? localTip : _worktreeRepository.Lookup<Commit>(expectedRemoteTip),
                    _worktreeRepository.Branches[$"{GitConstants.DefaultRemote}/{sourceBranchName}"]?.Tip
                )
                .AsValueEnumerable()
                .Where(x => _authorName is null || _authorEmail is null || !IsAuthoredBy(x, _authorName, _authorEmail))
                .ToList();

            if (logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning(
                    "Local commits conflict with remote branch {BranchName} at {RemoteCommit}; "
                    + "cherry-picking its {CommitCount} new commit(s) onto the local commits, the push overwrites the remote branch",
                    branchName,
                    remoteBranch.Tip.Id.Sha[..7],
                    newRemoteCommits.Count
                );
            }

            CherryPickSkippingConflicts(newRemoteCommits, committerName, committerEmail);

            return;
        }

        if (_worktreeRepository.Branches[$"{GitConstants.DefaultRemote}/{sourceBranchName}"] is { } sourceBranch)
        {
            // Keep the remote commits even when the rebase onto the source branch conflicts; the next run retries it
            RebaseOntoSourceBranch(sourceBranch, committerName, committerEmail, recreateOnConflict: false);
        }
    }

    /// <summary>
    /// Checks if local and remote branches have identical content and share the same merge base.
    /// Used to skip redundant force pushes after rebase (rebase changes commit IDs via committer timestamp).
    /// </summary>
    private bool AreBranchesEquivalent(Commit localTip, Commit remoteTip, Commit sourceTip)
    {

        if (localTip.Id.Equals(remoteTip.Id))
        {
            return true;
        }

        var localMergeBase = _worktreeRepository.ObjectDatabase.FindMergeBase(localTip, sourceTip);
        var remoteMergeBase = _worktreeRepository.ObjectDatabase.FindMergeBase(remoteTip, sourceTip);

        if (localMergeBase is null || remoteMergeBase is null)
        {
            return false;
        }

        if (!localMergeBase.Id.Equals(remoteMergeBase.Id))
        {
            return false;
        }

        using var changes = _worktreeRepository.Diff.Compare<TreeChanges>(localTip.Tree, remoteTip.Tree);

        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "Branch diff: {ChangeCount} file(s) changed between local {LocalCommit} and remote {RemoteCommit}",
                changes.Count,
                localTip.Id.Sha[..7],
                remoteTip.Id.Sha[..7]
            );
        }

        return changes.Count == 0;
    }
}
