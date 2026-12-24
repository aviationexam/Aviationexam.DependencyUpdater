using Aviationexam.DependencyUpdater.Common;
using Aviationexam.DependencyUpdater.Interfaces;
using Aviationexam.DependencyUpdater.Interfaces.Repository;
using Aviationexam.DependencyUpdater.Nuget.Extensions;
using Aviationexam.DependencyUpdater.Nuget.Models;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Aviationexam.DependencyUpdater.Nuget.Writers;

public sealed class NugetVersionWriter(
    NugetDirectoryPackagesPropsVersionWriter directoryPackagesPropsVersionWriter,
    NugetCsprojVersionWriter csprojVersionWriter,
    DotnetToolsVersionWriter dotnetToolsVersionWriter,
    Optional<IPackageFeedClient> optionalPackageFeedClient
)
{
    public async Task<ESetVersion> TrySetVersion(
        NugetUpdateCandidate nugetUpdateCandidate,
        ISourceVersioningWorkspace gitWorkspace,
        CancellationToken cancellationToken
    )
    {
        var workspaceDirectory = gitWorkspace.GetWorkspaceDirectory();

        var targetFullPath = nugetUpdateCandidate.NugetDependency.NugetFile.GetFullPath(workspaceDirectory);

        if (optionalPackageFeedClient.Value is { } packageFeedClient)
        {
            await packageFeedClient.EnsurePackageVersionIsAvailableAsync(
                nugetUpdateCandidate.NugetDependency.NugetPackage.GetPackageName(),
                nugetUpdateCandidate.PossiblePackageVersion.PackageVersion.GetSerializedVersion(),
                cancellationToken
            );
        }

        return nugetUpdateCandidate.NugetDependency.NugetFile.Type switch
        {
            ENugetFileType.DirectoryPackagesProps => await directoryPackagesPropsVersionWriter.TrySetVersionAsync(nugetUpdateCandidate, targetFullPath, cancellationToken),
            ENugetFileType.Csproj or ENugetFileType.Targets => await csprojVersionWriter.TrySetVersionAsync(nugetUpdateCandidate, targetFullPath, cancellationToken),
            ENugetFileType.DotnetTools => await dotnetToolsVersionWriter.TrySetVersionAsync(nugetUpdateCandidate, targetFullPath, cancellationToken),
            // ENugetFileType.NugetConfig => false, // we should not update nuget.config
            _ => throw new ArgumentOutOfRangeException(nameof(nugetUpdateCandidate.NugetDependency.NugetFile.Type), nugetUpdateCandidate.NugetDependency.NugetFile.Type, null),
        };
    }
}
