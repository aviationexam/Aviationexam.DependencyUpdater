using Aviationexam.DependencyUpdater.Common;
using Aviationexam.DependencyUpdater.Nuget.Models;
using System.Collections.Generic;

namespace Aviationexam.DependencyUpdater.Nuget.Projects;

/// <summary>
/// Selects the updates of one group that every affected project can restore together.
/// </summary>
public sealed class UpdateSelector(
    ProjectGraph projectGraph,
    IReadOnlyDictionary<(Package Package, NugetTargetFramework TargetFramework), IReadOnlyCollection<PackageDependencyInfo>> packageDependencies
)
{
    public UpdateSelection Select(IReadOnlyCollection<NugetUpdateCandidate> candidates)
    {
        var remainingCandidates = new List<NugetUpdateCandidate>(candidates);
        var rejectedUpdates = new List<RejectedUpdate>();

        while (true)
        {
            var packageVersions = new PackageVersionSet(projectGraph, packageDependencies);
            var (updates, conflicts) = SelectWithoutConflict(remainingCandidates, packageVersions);

            if (FindUnsupportedUpdate(updates, packageVersions) is not { } unsupportedUpdate)
            {
                return new UpdateSelection(updates, [.. rejectedUpdates, .. conflicts]);
            }

            // Other updates may depend on the rejected one, so select them again without it
            rejectedUpdates.Add(unsupportedUpdate);
            remainingCandidates.Remove(unsupportedUpdate.Candidate);
        }
    }

    /// <summary>
    /// Applies the updates repeatedly, because one update can provide the version that another one requires.
    /// </summary>
    private static (IReadOnlyCollection<NugetUpdateCandidate> Updates, IReadOnlyCollection<RejectedUpdate> Conflicts) SelectWithoutConflict(
        IReadOnlyCollection<NugetUpdateCandidate> candidates,
        PackageVersionSet packageVersions
    )
    {
        var updates = new List<NugetUpdateCandidate>();

        while (true)
        {
            var conflicts = new List<RejectedUpdate>();

            foreach (var candidate in candidates)
            {
                if (packageVersions.FindConflict(candidate) is { } conflict)
                {
                    conflicts.Add(new RejectedUpdate(
                        candidate,
                        conflict.Context,
                        $"it requires '{conflict.Required.Name}' version '{conflict.Required.Version.GetSerializedVersion()}', "
                        + $"but the project uses version '{conflict.CurrentVersion.GetSerializedVersion()}'"
                    ));
                }
                else
                {
                    packageVersions.SetVersion(candidate);
                    updates.Add(candidate);
                }
            }

            if (conflicts.Count == candidates.Count || conflicts.Count == 0)
            {
                return (updates, conflicts);
            }

            candidates = [.. conflicts.ConvertAll(x => x.Candidate)];
        }
    }

    private static RejectedUpdate? FindUnsupportedUpdate(
        IReadOnlyCollection<NugetUpdateCandidate> updates,
        PackageVersionSet packageVersions
    )
    {
        foreach (var update in updates)
        {
            if (packageVersions.FindUnsupportedDependent(update) is var (context, dependent))
            {
                return new RejectedUpdate(
                    update,
                    context,
                    $"'{dependent.Name}' version '{dependent.Version.GetSerializedVersion()}' does not support it"
                );
            }
        }

        return null;
    }
}
