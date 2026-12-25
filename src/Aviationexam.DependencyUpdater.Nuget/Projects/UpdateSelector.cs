using Aviationexam.DependencyUpdater.Common;
using Aviationexam.DependencyUpdater.Nuget.Extensions;
using Aviationexam.DependencyUpdater.Nuget.Models;
using System.Collections.Generic;
using System.Linq;

namespace Aviationexam.DependencyUpdater.Nuget.Projects;

/// <summary>
/// Selects the updates of one group that every affected project can restore together.
/// </summary>
/// <remarks>
/// Only problems caused by the updates count. A problem the project already has does not block an update.
/// </remarks>
public sealed class UpdateSelector(
    ProjectGraph projectGraph,
    PackageCatalog packageCatalog
)
{
    private readonly RestoreResolver _restoreResolver = new(projectGraph, packageCatalog);
    private readonly Dictionary<ProjectContext, RestoreResult> _currentResults = [];

    public UpdateSelection Select(IReadOnlyCollection<NugetUpdateCandidate> candidates)
    {
        var updates = candidates.ToList();
        var rejectedUpdates = RejectUpdates(updates);

        // An update can be valid again after the one it did not fit with was rejected
        for (var i = 0; i < rejectedUpdates.Count; i++)
        {
            var (problem, requiredUpdates) = FindRequiredUpdates(rejectedUpdates[i].Candidate, updates, rejectedUpdates);

            if (problem is null)
            {
                updates.AddRange(requiredUpdates);
                rejectedUpdates.RemoveAll(x => requiredUpdates.Contains(x.Candidate));
                i = -1;
            }
            else
            {
                rejectedUpdates[i] = new RejectedUpdate(rejectedUpdates[i].Candidate, problem.Context, problem.GetDescription());
            }
        }

        return new UpdateSelection(updates, rejectedUpdates);
    }

    /// <summary>
    /// Collects the rejected updates that must be applied together with the candidate.
    /// </summary>
    /// <returns>The updates, or the problem they do not solve.</returns>
    private (RestoreProblem? Problem, IReadOnlyCollection<NugetUpdateCandidate> RequiredUpdates) FindRequiredUpdates(
        NugetUpdateCandidate candidate,
        IReadOnlyCollection<NugetUpdateCandidate> updates,
        IReadOnlyCollection<RejectedUpdate> rejectedUpdates
    )
    {
        var requiredUpdates = new List<NugetUpdateCandidate> { candidate };

        while (true)
        {
            var problem = requiredUpdates
                .SelectMany(GetProjects)
                .Distinct()
                .Select(x => FindNewProblem(x, [.. updates, .. requiredUpdates]))
                .FirstOrDefault(x => x is not null);

            if (problem is null)
            {
                return (null, requiredUpdates);
            }

            var remainingUpdates = rejectedUpdates.Select(x => x.Candidate).Except(requiredUpdates).ToList();
            var requiredUpdate = problem.PackageDeclarations
                .Concat(problem.DependentDeclarations)
                .Select(x => FindUpdate(remainingUpdates, x))
                .FirstOrDefault(x => x is not null);

            if (requiredUpdate is null)
            {
                return (problem, []);
            }

            requiredUpdates.Add(requiredUpdate);
        }
    }

    /// <summary>
    /// Removes updates until every project can be restored.
    /// </summary>
    private List<RejectedUpdate> RejectUpdates(List<NugetUpdateCandidate> updates)
    {
        var rejectedUpdates = new List<RejectedUpdate>();
        var projects = new Queue<EvaluatedProject>(updates.SelectMany(GetProjects).Distinct());

        while (projects.TryDequeue(out var project))
        {
            if (FindNewProblem(project, updates) is not { } problem)
            {
                continue;
            }

            var candidate = GetResponsibleUpdate(problem, project, updates);
            updates.Remove(candidate);
            rejectedUpdates.Add(new RejectedUpdate(candidate, project.Context, problem.GetDescription()));

            foreach (var affectedProject in GetProjects(candidate).Append(project).Except(projects).ToList())
            {
                projects.Enqueue(affectedProject);
            }
        }

        return rejectedUpdates;
    }

    private RestoreProblem? FindNewProblem(EvaluatedProject project, IReadOnlyCollection<NugetUpdateCandidate> updates)
    {
        if (!_currentResults.TryGetValue(project.Context, out var currentResult))
        {
            currentResult = _restoreResolver.Restore(project, new Dictionary<PackageDeclaration, PackageVersion>());
            _currentResults.Add(project.Context, currentResult);
        }

        // Central versions belong to many projects that do not restore the package
        if (currentResult.PackageNames is { } packageNames && !updates.Any(x => packageNames.Contains(x.NugetDependency.NugetPackage.GetPackageName())))
        {
            return null;
        }

        var versions = updates.ToDictionary(
            x => PackageDeclaration.Create(x.NugetDependency),
            PackageVersion (x) => x.PossiblePackageVersion.PackageVersion
        );

        return _restoreResolver.Restore(project, versions).Problems.FirstOrDefault(x => currentResult.Problems.All(problem => problem.Key != x.Key));
    }

    private NugetUpdateCandidate GetResponsibleUpdate(
        RestoreProblem problem,
        EvaluatedProject project,
        IReadOnlyCollection<NugetUpdateCandidate> updates
    )
    {
        var declarations = problem.Type is ERestoreProblem.VersionTooHigh
            ? problem.PackageDeclarations.Concat(problem.DependentDeclarations)
            : problem.DependentDeclarations.Concat(problem.PackageDeclarations);

        return declarations
                   .Select(x => FindUpdate(updates, x))
                   .FirstOrDefault(x => x is not null)
               ?? updates.First(x => GetProjects(x).Contains(project));
    }

    private static NugetUpdateCandidate? FindUpdate(IReadOnlyCollection<NugetUpdateCandidate> updates, PackageDeclaration declaration) =>
        updates.FirstOrDefault(x => PackageDeclaration.Create(x.NugetDependency) == declaration);

    private IEnumerable<EvaluatedProject> GetProjects(NugetUpdateCandidate candidate) =>
        projectGraph.GetProjects(PackageDeclaration.Create(candidate.NugetDependency));
}
