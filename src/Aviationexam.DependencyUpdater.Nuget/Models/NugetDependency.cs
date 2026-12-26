using System;
using System.Collections.Generic;
using ZLinq;

namespace Aviationexam.DependencyUpdater.Nuget.Models;

public sealed record NugetDependency(
    NugetFile NugetFile,
    INugetPackage NugetPackage,
    IReadOnlyCollection<NugetTargetFramework> TargetFrameworks
)
{
    /// <summary>
    /// Position of the declaration among the declarations of the same package in <see cref="NugetFile"/>.
    /// Unlike the version, it stays the same on a branch that already contains an earlier update.
    /// </summary>
    public int DeclarationIndex { get; init; }

    /// <summary>
    /// Conditions of the declaration and its parents. They verify that <see cref="DeclarationIndex"/> still points to the same declaration.
    /// </summary>
    public IReadOnlyList<string>? DeclarationConditions { get; init; }

    internal (bool IsUpdate, bool IsVersionOverride)? DeclarationAttributes { get; init; }

    public bool Equals(NugetDependency? other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other is null) return false;

        return NugetFile == other.NugetFile
               && NugetPackage.Equals(other.NugetPackage)
               && DeclarationIndex == other.DeclarationIndex
               && TargetFrameworks.AsValueEnumerable().SequenceEqual(other.TargetFrameworks);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(NugetFile);
        hash.Add(NugetPackage);
        hash.Add(DeclarationIndex);
        foreach (var mapping in TargetFrameworks)
        {
            hash.Add(mapping);
        }

        return hash.ToHashCode();
    }
}
