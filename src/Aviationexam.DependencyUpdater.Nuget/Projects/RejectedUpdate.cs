using Aviationexam.DependencyUpdater.Nuget.Models;

namespace Aviationexam.DependencyUpdater.Nuget.Projects;

/// <param name="Candidate">The update that is not applied</param>
/// <param name="Context">The project that could not be restored with the update</param>
/// <param name="Reason">Why the project could not be restored</param>
public sealed record RejectedUpdate(
    NugetUpdateCandidate Candidate,
    ProjectContext Context,
    string Reason
);
