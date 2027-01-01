using Aviationexam.DependencyUpdater.Common;
using System.Collections.Generic;

namespace Aviationexam.DependencyUpdater.Nuget.Models;

public record DependencyAnalysisResult(
    IReadOnlyDictionary<UpdateCandidate, IReadOnlyCollection<PossiblePackageVersion>> DependenciesToUpdate,
    IDictionary<Package, IDictionary<NugetTargetFramework, EDependencyFlag>> PackageFlags,
    IReadOnlyDictionary<Package, PackageVersionWithDependencySets?> PackagesMetadata
)
{
    public IReadOnlyDictionary<UpdateCandidate, IDictionary<Package, IDictionary<NugetTargetFramework, EDependencyFlag>>>? CandidatePackageFlags { get; init; }
}
