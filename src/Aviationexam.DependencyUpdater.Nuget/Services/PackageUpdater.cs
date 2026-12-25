using Aviationexam.DependencyUpdater.Common;
using Aviationexam.DependencyUpdater.Interfaces;
using Aviationexam.DependencyUpdater.Interfaces.Repository;
using Aviationexam.DependencyUpdater.Nuget.Configurations;
using Aviationexam.DependencyUpdater.Nuget.Extensions;
using Aviationexam.DependencyUpdater.Nuget.Models;
using Aviationexam.DependencyUpdater.Nuget.Projects;
using Aviationexam.DependencyUpdater.Nuget.Writers;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ZLinq;

namespace Aviationexam.DependencyUpdater.Nuget.Services;

public sealed class PackageUpdater(
    NugetVersionWriter nugetVersionWriter,
    NugetCli nugetCli,
    IRepositoryClient repositoryClient,
    ReleaseNotesCollector releaseNotesCollector,
    ILogger<PackageUpdater> logger
)
{
    public async Task<IReadOnlyCollection<string>> ProcessPackageUpdatesAsync(
        ISourceVersioning sourceVersioning,
        RepositoryConfig repositoryConfig,
        NugetAuthConfig authConfig,
        GitCredentialsConfiguration gitCredentialsConfiguration,
        GitMetadataConfig gitMetadataConfig,
        bool executeRestore,
        string? restoreDirectory,
        Queue<(IReadOnlyCollection<NugetUpdateCandidate> NugetUpdateCandidates, GroupEntry GroupEntry)> groupedPackagesToUpdateQueue,
        PackageCatalog packageCatalog,
        NugetUpdaterContext nugetUpdaterContext,
        IReadOnlyDictionary<NugetSource, NugetSourceRepository> sourceRepositories,
        CachingConfiguration cachingConfiguration,
        string updater,
        CancellationToken cancellationToken
    )
    {
        var pullRequestIds = new ConcurrentBag<string>();
        var updateSelector = new UpdateSelector(nugetUpdaterContext.ProjectGraph, packageCatalog);

        foreach (var groupedPackagesToUpdate in groupedPackagesToUpdateQueue)
        {
            var pullRequestId = await ProcessSinglePackageGroupAsync(
                repositoryConfig,
                authConfig,
                gitCredentialsConfiguration,
                gitMetadataConfig,
                executeRestore,
                restoreDirectory,
                groupedPackagesToUpdate.GroupEntry,
                groupedPackagesToUpdate.NugetUpdateCandidates,
                updateSelector,
                nugetUpdaterContext,
                sourceRepositories,
                cachingConfiguration,
                sourceVersioning,
                updater,
                cancellationToken
            );

            if (pullRequestId is not null)
            {
                pullRequestIds.Add(pullRequestId);
            }
        }

        return pullRequestIds;
    }

    private async Task<string?> ProcessSinglePackageGroupAsync(
        RepositoryConfig repositoryConfig,
        NugetAuthConfig authConfig,
        GitCredentialsConfiguration gitCredentialsConfiguration,
        GitMetadataConfig gitMetadataConfig,
        bool executeRestore,
        string? restoreDirectory,
        GroupEntry groupEntry,
        IReadOnlyCollection<NugetUpdateCandidate> nugetUpdateCandidates,
        UpdateSelector updateSelector,
        NugetUpdaterContext nugetUpdaterContext,
        IReadOnlyDictionary<NugetSource, NugetSourceRepository> sourceRepositories,
        CachingConfiguration cachingConfiguration,
        ISourceVersioning sourceVersioning,
        string updater,
        CancellationToken cancellationToken
    )
    {
        using var temporaryDirectory = new TemporaryDirectoryProvider(logger, create: false);
        using var gitWorkspace = sourceVersioning.CreateWorkspace(
            gitCredentialsConfiguration,
            temporaryDirectory.TemporaryDirectory,
            sourceBranchName: repositoryConfig.SourceBranchName,
            branchName: BranchNameGenerator.GetBranchName(groupEntry, repositoryConfig, updater),
            worktreeName: groupEntry.GroupName.Replace('/', '-')
        );

        gitWorkspace.TryPullRebase(
            sourceBranchName: repositoryConfig.SourceBranchName,
            authorName: gitMetadataConfig.CommitAuthor,
            authorEmail: gitMetadataConfig.CommitAuthorEmail
        );

        var updateSelection = updateSelector.Select([
            .. nugetUpdateCandidates.Where(x => gitWorkspace.IsPathInsideRepository(x.NugetDependency.NugetFile.GetFullPath(gitWorkspace.GetWorkspaceDirectory()))),
        ]);
        LogRejectedUpdates(updateSelection.RejectedUpdates);

        if (updateSelection.Updates.Count > 0)
        {
            await RevertRejectedUpdatesAsync(gitWorkspace, updateSelection.RejectedUpdates, cancellationToken);
        }

        var updatedPackages = await UpdatePackageVersionsAsync(
            gitWorkspace,
            updateSelection.Updates,
            cancellationToken
        );

        // Get existing pull request if it exists
        var pullRequestId = await repositoryClient.GetPullRequestForBranchAsync(
            branchName: gitWorkspace.GetBranchName(),
            cancellationToken
        );

        var commitMessage = updatedPackages.GetCommitMessage();
        if (commitMessage is null)
        {
            // Keep an existing PR tracked without publishing unrelated changes from a restore.
            return pullRequestId;
        }

        var releaseNotes = await releaseNotesCollector.CollectReleaseNotesAsync(
            updatedPackages,
            nugetUpdaterContext,
            sourceRepositories,
            cachingConfiguration,
            cancellationToken
        );

        var description = ReleaseNotesFormatter.AppendToDescription(
            commitMessage,
            ReleaseNotesFormatter.BuildSection(releaseNotes),
            repositoryClient.MaxPullRequestDescriptionLength
        );

        // Process pull request based on update status
        return await HandlePullRequestAsync(
            gitWorkspace,
            commitMessage,
            description,
            pullRequestId,
            repositoryConfig,
            authConfig,
            gitMetadataConfig,
            executeRestore,
            restoreDirectory,
            groupEntry.GetTitle(updatedPackages),
            updater,
            cancellationToken
        );
    }

    /// <summary>
    /// Sets the original version of the rejected updates, because the branch can contain them from an earlier run.
    /// </summary>
    private async Task RevertRejectedUpdatesAsync(
        ISourceVersioningWorkspace gitWorkspace,
        IReadOnlyCollection<RejectedUpdate> rejectedUpdates,
        CancellationToken cancellationToken
    )
    {
        foreach (var candidate in rejectedUpdates.Select(x => x.Candidate))
        {
            if (candidate.NugetDependency.NugetPackage.GetVersion() is not { } originalVersion)
            {
                continue;
            }

            var originalPackageVersion = new PackageVersionWithDependencySets(originalVersion)
            {
                DependencySets = new Dictionary<EPackageSource, IReadOnlyCollection<DependencySet>>(),
            };

            await nugetVersionWriter.TrySetVersion(
                candidate with { PossiblePackageVersion = new PossiblePackageVersion(originalPackageVersion, []) },
                gitWorkspace,
                cancellationToken
            );
        }
    }

    /// <returns>
    /// The updated packages, or an empty collection when one of them cannot be written.
    /// The updates were selected to be restored together, so the others must not be published without it.
    /// </returns>
    private async Task<IReadOnlyCollection<NugetUpdateCandidate>> UpdatePackageVersionsAsync(
        ISourceVersioningWorkspace gitWorkspace,
        IReadOnlyCollection<NugetUpdateCandidate> packagesToUpdate,
        CancellationToken cancellationToken
    )
    {
        foreach (var packageToUpdate in packagesToUpdate)
        {
            if (await nugetVersionWriter.TrySetVersion(packageToUpdate, gitWorkspace, cancellationToken) is ESetVersion.VersionSet)
            {
                continue;
            }

            if (logger.IsEnabled(LogLevel.Error))
            {
                logger.LogError(
                    "Cannot set version '{Version}' for package '{PackageName}': its declaration was not found in '{Path}'. The group is not updated",
                    packageToUpdate.PossiblePackageVersion.PackageVersion.GetSerializedVersion(),
                    packageToUpdate.NugetDependency.NugetPackage.GetPackageName(),
                    packageToUpdate.NugetDependency.NugetFile.RelativePath
                );
            }

            return [];
        }

        return packagesToUpdate;
    }

    private void LogRejectedUpdates(IReadOnlyCollection<RejectedUpdate> rejectedUpdates)
    {
        if (!logger.IsEnabled(LogLevel.Error))
        {
            return;
        }

        foreach (var (candidate, context, reason) in rejectedUpdates)
        {
            logger.LogError(
                "Cannot update '{PackageName}' to version '{Version}' in project '{ProjectPath}' ({TargetFramework}): {Reason}",
                candidate.NugetDependency.NugetPackage.GetPackageName(),
                candidate.PossiblePackageVersion.PackageVersion.GetSerializedVersion(),
                context.ProjectPath,
                context.TargetFramework,
                reason
            );
        }
    }

    public async Task<string?> HandlePullRequestAsync(
        ISourceVersioningWorkspace gitWorkspace,
        string? commitMessage,
        string? description,
        string? pullRequestId,
        RepositoryConfig repositoryConfig,
        NugetAuthConfig authConfig,
        GitMetadataConfig gitMetadataConfig,
        bool executeRestore,
        string? restoreDirectory,
        string title,
        string updater,
        CancellationToken cancellationToken
    )
    {
        description ??= commitMessage;

        if (
            description is not null
            && pullRequestId is not null
        )
        {
            // Just update PR title and description if already exists
            await repositoryClient.UpdatePullRequestAsync(
                pullRequestId: pullRequestId,
                title: title,
                description: description,
                cancellationToken
            );
        }

        if (
            commitMessage is not null
            && gitWorkspace.HasUncommitedChanges()
        )
        {
            // Commit changes and create/update PR
            gitWorkspace.CommitChanges(
                message: commitMessage,
                authorName: gitMetadataConfig.CommitAuthor,
                authorEmail: gitMetadataConfig.CommitAuthorEmail
            );
        }

        if (executeRestore)
        {
            await RestoreNugetPackagesAsync(
                gitWorkspace,
                restoreDirectory,
                authConfig,
                gitMetadataConfig,
                cancellationToken
            );
        }

        var pushed = gitWorkspace.Push(sourceBranchName: repositoryConfig.SourceBranchName);

        if (
            pushed
            && description is not null
        )
        {
            return await CreateOrUpdatePullRequestAsync(
                gitWorkspace,
                pullRequestId,
                repositoryConfig,
                gitMetadataConfig,
                title,
                description,
                updater,
                cancellationToken
            );
        }

        // Return existing PR ID even if nothing was pushed, to preserve PR tracking
        // and prevent cleanup from closing valid PRs on subsequent runs
        return pullRequestId;
    }

    private async Task RestoreNugetPackagesAsync(
        ISourceVersioningWorkspace gitWorkspace,
        string? restoreDirectory,
        NugetAuthConfig authConfig,
        GitMetadataConfig gitMetadataConfig,
        CancellationToken cancellationToken
    )
    {
        var workingDirectory = gitWorkspace.GetWorkspaceDirectory();
        if (restoreDirectory is not null)
        {
            workingDirectory = Path.Join(workingDirectory, restoreDirectory);
        }

        var restored = await nugetCli.Restore(
            workingDirectory,
            authConfig,
            cancellationToken
        );

        if (restored && gitWorkspace.HasUncommitedChanges())
        {
            gitWorkspace.CommitChanges(
                message: "Update package.lock.json",
                authorName: gitMetadataConfig.CommitAuthor,
                authorEmail: gitMetadataConfig.CommitAuthorEmail
            );
        }
    }

    private async Task<string?> CreateOrUpdatePullRequestAsync(
        ISourceVersioningWorkspace gitWorkspace,
        string? pullRequestId,
        RepositoryConfig repositoryConfig,
        GitMetadataConfig gitMetadataConfig,
        string title,
        string description,
        string updater,
        CancellationToken cancellationToken
    )
    {
        if (pullRequestId is not null)
        {
            await repositoryClient.UpdatePullRequestAsync(
                pullRequestId: pullRequestId,
                title: title,
                description: description,
                cancellationToken
            );
            return pullRequestId;
        }

        return await repositoryClient.CreatePullRequestAsync(
            branchName: gitWorkspace.GetBranchName(),
            targetBranchName: repositoryConfig.SourceBranchName,
            title: title,
            description: description,
            gitMetadataConfig.Milestone,
            gitMetadataConfig.Reviewers,
            gitMetadataConfig.Labels,
            sourceDirectory: repositoryConfig.SubdirectoryPath ?? string.Empty,
            updater: updater,
            cancellationToken
        );
    }
}
