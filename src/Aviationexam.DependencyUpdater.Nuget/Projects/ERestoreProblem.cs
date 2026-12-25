namespace Aviationexam.DependencyUpdater.Nuget.Projects;

public enum ERestoreProblem
{
    /// <summary>
    /// The project uses a lower version than the dependent requires.
    /// </summary>
    VersionTooLow,

    /// <summary>
    /// The project uses a higher version than the dependent allows.
    /// </summary>
    VersionTooHigh,

    /// <summary>
    /// The package does not support the target framework of the project.
    /// </summary>
    UnsupportedTargetFramework,

    /// <summary>
    /// The restored versions cannot be worked out.
    /// </summary>
    UnknownVersions,
}
