using Aviationexam.DependencyUpdater.Common;
using Aviationexam.DependencyUpdater.Nuget.Models;
using Aviationexam.DependencyUpdater.Nuget.Services;
using Aviationexam.DependencyUpdater.Nuget.Tests.Extensions;
using NSubstitute;
using NuGet.Frameworks;
using NuGet.Packaging;
using NuGet.Protocol;
using NuGet.Protocol.Core.Types;
using NuGet.Versioning;
using System.Collections.Generic;
using System.Threading.Tasks;
using Xunit;

namespace Aviationexam.DependencyUpdater.Nuget.Tests;

public sealed class DependencyVersionsFetcherTests
{
    [Theory]
    [InlineData(true, true, EPackageSource.Default, 0)]
    [InlineData(false, false, EPackageSource.Fallback, 1)]
    [InlineData(true, false, EPackageSource.Default, 0)]
    public async Task FetchPackageMetadataAsync_QueriesFallbackOnlyWhenDefaultMetadataIsMissing(
        bool hasMetadata,
        bool hasGroups,
        EPackageSource expectedSource,
        int fallbackCalls
    )
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        var source = new NugetSource("primary", "https://primary.test/v3/index.json", NugetSourceVersion.V3, []);
        var primary = NuGet.Protocol.Core.Types.Repository.Factory.GetCoreV3(source.Source);
        var fallback = NuGet.Protocol.Core.Types.Repository.Factory.GetCoreV3("https://fallback.test/v3/index.json");
        var fallbackMetadata = CreateMetadata([new PackageDependencyGroup(NuGetFramework.ParseFolder("net8.0"), [])]);
        var package = new Package("Example", fallbackMetadata.MapToPackageVersion());
        IPackageSearchMetadata? primaryMetadata = hasMetadata
            ? CreateMetadata(hasGroups ? [new PackageDependencyGroup(NuGetFramework.ParseFolder("net9.0"), [])] : [])
            : null;
        var fetcher = Substitute.For<INugetVersionFetcher>();
        fetcher.FetchPackageMetadataAsync(primary, package, Arg.Any<SourceCacheContext>(), cancellationToken).Returns(primaryMetadata);
        fetcher.FetchPackageMetadataAsync(fallback, package, Arg.Any<SourceCacheContext>(), cancellationToken).Returns(fallbackMetadata);

        // Act
        var result = await new DependencyVersionsFetcher(fetcher).FetchPackageMetadataAsync(
            package,
            [source],
            new Dictionary<NugetSource, NugetSourceRepository> { [source] = new(primary, fallback) },
            new CachingConfiguration { MaxCacheAge = null },
            cancellationToken
        );

        // Assert
        await fetcher.Received(1).FetchPackageMetadataAsync(primary, package, Arg.Any<SourceCacheContext>(), cancellationToken);
        await fetcher.Received(fallbackCalls).FetchPackageMetadataAsync(fallback, package, Arg.Any<SourceCacheContext>(), cancellationToken);
        Assert.NotNull(result);
        var (actualSource, groups) = Assert.Single(result.DependencySets);
        Assert.Equal(expectedSource, actualSource);
        if (hasMetadata && !hasGroups)
        {
            Assert.Empty(groups);
        }
        else
        {
            Assert.Equal(hasMetadata ? "net9.0" : "net8.0", Assert.Single(groups).TargetFramework);
        }
    }

    private static PackageSearchMetadataRegistration CreateMetadata(
        PackageDependencyGroup[] groups
    ) => new PackageSearchMetadataRegistration()
        .SetPackageId("Example")
        .SetVersion(NuGetVersion.Parse("1.0.0"))
        .SetDependencySetsInternal(groups);
}
