using Aviationexam.DependencyUpdater.Common;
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
    private readonly Dictionary<ProjectContext, HashSet<(ERestoreProblem Type, string DependentName, string PackageName)>> _currentProblems = [];

    public UpdateSelection Select(IReadOnlyCollection<NugetUpdateCandidate> candidates)
    {
        var updates = candidates.ToList();
        var rejectedUpdates = RejectUpdates(updates);

        // An update can be valid again after the one it did not fit with was rejected
        while (rejectedUpdates.FirstOrDefault(x => CanAdd(updates, x.Candidate)) is { } acceptedUpdate)
        {
            rejectedUpdates.Remove(acceptedUpdate);
            updates.Add(acceptedUpdate.Candidate);
        }

        return new UpdateSelection(updates, rejectedUpdates);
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

    private bool CanAdd(IReadOnlyCollection<NugetUpdateCandidate> updates, NugetUpdateCandidate candidate) =>
        GetProjects(candidate).All(x => FindNewProblem(x, [.. updates, candidate]) is null);

    private RestoreProblem? FindNewProblem(EvaluatedProject project, IReadOnlyCollection<NugetUpdateCandidate> updates)
    {
        if (!_currentProblems.TryGetValue(project.Context, out var currentProblems))
        {
            currentProblems = [.. _restoreResolver.FindProblems(project, new Dictionary<PackageDeclaration, PackageVersion>()).Select(x => x.Key)];
            _currentProblems.Add(project.Context, currentProblems);
        }

        var versions = updates.ToDictionary(
            x => PackageDeclaration.Create(x.NugetDependency),
            PackageVersion (x) => x.PossiblePackageVersion.PackageVersion
        );

        return _restoreResolver.FindProblems(project, versions).FirstOrDefault(x => !currentProblems.Contains(x.Key));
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
                   .Select(x => updates.FirstOrDefault(update => PackageDeclaration.Create(update.NugetDependency) == x))
                   .FirstOrDefault(x => x is not null)
               ?? updates.First(x => GetProjects(x).Contains(project));
    }

    private IEnumerable<EvaluatedProject> GetProjects(NugetUpdateCandidate candidate) =>
        projectGraph.GetProjects(PackageDeclaration.Create(candidate.NugetDependency));
}
