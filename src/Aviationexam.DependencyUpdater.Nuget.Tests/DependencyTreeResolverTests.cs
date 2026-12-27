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
}
