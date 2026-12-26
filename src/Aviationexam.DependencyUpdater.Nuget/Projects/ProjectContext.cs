namespace Aviationexam.DependencyUpdater.Nuget.Projects;

/// <summary>
/// One target framework of one project. NuGet restores each of them separately.
/// </summary>
/// <param name="ProjectPath">Project file path relative to the repository</param>
/// <param name="TargetFramework">Target framework of the project</param>
public sealed record ProjectContext(
    string ProjectPath,
    string TargetFramework
);
