using Aviationexam.DependencyUpdater.Common;
using Aviationexam.DependencyUpdater.Interfaces;
using Aviationexam.DependencyUpdater.Interfaces.Repository;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Aviationexam.DependencyUpdater.Nuget.Tests;

public sealed class ServiceCollectionExtensionsTests
{
    [Fact]
    public void AddNuget_RegistersEverythingTheUpdaterNeeds()
    {
        // Arrange
        using var serviceProvider = new ServiceCollection()
            .AddLogging()
            .AddCommon()
            .AddNuget()
            .AddScoped(_ => Substitute.For<IFileSystem>())
            .AddScoped(_ => Substitute.For<IEnvVariableProvider>())
            .AddScoped(_ => Substitute.For<ISourceVersioningFactory>())
            .AddScoped(_ => Substitute.For<IRepositoryClient>())
            .AddScoped(_ => new Optional<IPackageFeedClient>(null))
            .BuildServiceProvider();
        using var scope = serviceProvider.CreateScope();

        // Act
        var updater = scope.ServiceProvider.GetService<NugetUpdater>();

        // Assert
        Assert.NotNull(updater);
    }
}
