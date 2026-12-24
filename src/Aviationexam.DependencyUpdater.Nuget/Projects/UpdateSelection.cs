using Aviationexam.DependencyUpdater.Nuget.Models;
using System.Collections.Generic;

namespace Aviationexam.DependencyUpdater.Nuget.Projects;

public sealed record UpdateSelection(
    IReadOnlyCollection<NugetUpdateCandidate> Updates,
    IReadOnlyCollection<RejectedUpdate> RejectedUpdates
);
