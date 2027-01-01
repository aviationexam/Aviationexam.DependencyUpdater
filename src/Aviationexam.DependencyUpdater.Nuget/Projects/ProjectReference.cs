namespace Aviationexam.DependencyUpdater.Nuget.Projects;

/// <param name="ProjectPath">Referenced project file path relative to the repository</param>
/// <param name="IsPrivate">True when the reference does not flow to projects that reference this project</param>
/// <param name="IsBuildOnly">True when the project does not use the output of the referenced project, so NuGet ignores it</param>
public sealed record ProjectReference(
    string ProjectPath,
    bool IsPrivate,
    bool IsBuildOnly
);
