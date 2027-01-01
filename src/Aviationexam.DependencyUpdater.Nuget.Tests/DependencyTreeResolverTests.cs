using Aviationexam.DependencyUpdater.Common;
using Aviationexam.DependencyUpdater.Nuget.Models;
using Aviationexam.DependencyUpdater.Nuget.Projects;
using Aviationexam.DependencyUpdater.Nuget.Services;
using Aviationexam.DependencyUpdater.Nuget.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Xunit;
using static Aviationexam.DependencyUpdater.Nuget.Tests.Infrastructure.TestPackages;

namespace Aviationexam.DependencyUpdater.Nuget.Tests;

public sealed class DependencyTreeResolverTests
{
    [Fact]
    public async Task ResolveTargetFrameworksAsync_SharedPin_TracksOnlyProjectsThatRestoreItAsync()
    {
        // Arrange
        var a = Package("A", 1, 0, 0);
        var b = Package("B", 3, 0, 0);
        var dependency = Uses(a, Net100);
        var declaration = PackageDeclaration.Create(dependency);
        var pin = new ProjectPackage(a.Name, a.Version, declaration, IsReferenced: false);
        var direct = new ProjectPackage(b.Name, b.Version, null, IsReferenced: true);
        var library = new ProjectContext("Library.csproj", Net100);
        var app = new ProjectContext("App.csproj", Net100);
        var consumer = new ProjectContext("Consumer.csproj", Net100);
        var c = Package("C", 1, 0, 0);
        var graph = new ProjectGraph(
        [
            new(library, new Dictionary<string, ProjectPackage> { ["A"] = pin with { IsReferenced = true } }, []),
            new(app, new Dictionary<string, ProjectPackage> { ["A"] = pin, ["B"] = direct }, []),
            new(consumer, new Dictionary<string, ProjectPackage> { ["A"] = pin, ["C"] = new(c.Name, c.Version, null, IsReferenced: true) }, []),
        ]);
        var feed = new InMemoryPackageFeed
        {
            { a, [] },
            { b, [] },
            { c, [new DependencySet(Net100, [AtLeast(a)])] },
        };
        var resolver = new DependencyTreeResolver(feed, new TargetFrameworksResolver(), NullLogger<DependencyTreeResolver>.Instance);

        // Act
        var result = await resolver.ResolveTargetFrameworksAsync(
            new NugetUpdaterContext([], [dependency]) { ProjectGraph = graph },
            new Dictionary<NugetSource, NugetSourceRepository>(),
            new CachingConfiguration { MaxCacheAge = null },
            TestContext.Current.CancellationToken
        );

        // Assert
        Assert.Equal([library, consumer], result.ProjectGraph.GetNodes(declaration).Select(x => x.Context));
        Assert.Contains("A", Assert.Single(result.ProjectGraph.Nodes, x => x.Context == app).Packages.Keys);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public async Task ResolveTargetFrameworksAsync_SiblingProjects_WalksOnlyTheHighestVersionAsync(int siblingMajorVersion, bool isPinReached)
    {
        // Arrange
        var pinned = Package("A", 1, 0, 0);
        var lower = Package("B", 1, 0, 0);
        var sibling = Package("B", siblingMajorVersion, 0, 0);
        var pin = Uses(pinned, Net100);
        var declaration = PackageDeclaration.Create(pin);
        var app = new ProjectContext("App.csproj", Net100);
        var graph = new ProjectGraph(
        [
            new(
                app,
                new Dictionary<string, ProjectPackage> { ["A"] = new(pinned.Name, pinned.Version, declaration, IsReferenced: false) },
                [new("Library.csproj", IsPrivate: false, IsBuildOnly: false), new("Sibling.csproj", IsPrivate: false, IsBuildOnly: false)]
            ),
            new(new("Library.csproj", Net100), new Dictionary<string, ProjectPackage> { ["B"] = new(lower.Name, lower.Version, null, IsReferenced: true) }, []),
            new(new("Sibling.csproj", Net100), new Dictionary<string, ProjectPackage> { ["B"] = new(sibling.Name, sibling.Version, null, IsReferenced: true) }, []),
        ]);
        var feed = new InMemoryPackageFeed
        {
            { pinned, [] },
            { lower, [new DependencySet(Net100, [AtLeast(pinned)])] },
            { Package("B", 2, 0, 0), [] },
        };
        var resolver = new DependencyTreeResolver(feed, new TargetFrameworksResolver(), NullLogger<DependencyTreeResolver>.Instance);

        // Act
        var result = await resolver.ResolveTargetFrameworksAsync(
            new NugetUpdaterContext([], [pin]) { ProjectGraph = graph },
            new Dictionary<NugetSource, NugetSourceRepository>(),
            new CachingConfiguration { MaxCacheAge = null },
            TestContext.Current.CancellationToken
        );

        // Assert
        Assert.Equal(isPinReached ? [app] : [], result.ProjectGraph.GetNodes(declaration).Select(x => x.Context));
    }
}
