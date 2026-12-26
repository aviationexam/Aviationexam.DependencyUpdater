using System.Collections.Generic;

namespace Aviationexam.DependencyUpdater.Nuget.Projects;

/// <param name="Problems">Versions that do not fit together</param>
/// <param name="PackageNames">Names of the restored packages, or null when the versions are unknown</param>
public sealed record RestoreResult(
    IReadOnlyCollection<RestoreProblem> Problems,
    IReadOnlySet<string>? PackageNames
);
