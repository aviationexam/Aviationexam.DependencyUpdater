namespace Aviationexam.DependencyUpdater.Nuget.Models;

public sealed record NugetTargetFramework(
    string TargetFramework
)
{
    /// <summary>
    /// Stands for a dependency whose target framework is not known, so every version of the package is allowed.
    /// </summary>
    public static NugetTargetFramework Any { get; } = new("any");

    public string TargetFramework { get; } = TargetFramework.ToLowerInvariant();
}
