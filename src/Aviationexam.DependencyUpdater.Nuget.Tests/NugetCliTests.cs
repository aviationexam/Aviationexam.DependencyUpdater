using Aviationexam.DependencyUpdater.Common;
using Aviationexam.DependencyUpdater.Nuget.Configurations;
using Aviationexam.DependencyUpdater.Nuget.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading.Tasks;
using Xunit;

namespace Aviationexam.DependencyUpdater.Nuget.Tests;

/// <summary>
/// Integration tests for NugetCli.Restore. They run the real dotnet restore on a temporary project.
/// </summary>
public sealed class NugetCliTests
{
    [Fact]
    public async Task Restore_WhenRestoreFails_LogsRestoreOutputAsErrors()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        using var directory = new TemporaryDirectoryProvider(NullLogger<TemporaryDirectoryProvider>.Instance);
        await File.WriteAllTextAsync(
            directory.GetPath("Broken.proj"),
            """<Project><Target Name="Restore"><Error Code="NU1004" Text="The lock file is out of date" /></Target></Project>""",
            cancellationToken
        );
        var logger = new ErrorLogger();

        // Act
        var succeeded = await new NugetCli(logger).Restore(
            directory.TemporaryDirectory,
            new NugetAuthConfig { NugetFeedAuthentications = [] },
            cancellationToken
        );

        // Assert
        Assert.False(succeeded);
        Assert.Contains(logger.Errors, x => x.StartsWith("[restore]", StringComparison.Ordinal) && x.Contains("NU1004", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Restore_WhenRestoreSucceeds_DoesNotLogRestoreOutputAsErrors()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        using var directory = new TemporaryDirectoryProvider(NullLogger<TemporaryDirectoryProvider>.Instance);
        await File.WriteAllTextAsync(
            directory.GetPath("Working.proj"),
            """<Project><Target Name="Restore"><Message Importance="high" Text="Restored" /></Target></Project>""",
            cancellationToken
        );
        var logger = new ErrorLogger();

        // Act
        var succeeded = await new NugetCli(logger).Restore(
            directory.TemporaryDirectory,
            new NugetAuthConfig { NugetFeedAuthentications = [] },
            cancellationToken
        );

        // Assert
        Assert.True(succeeded);
        Assert.DoesNotContain(logger.Errors, x => x.Contains("Restored", StringComparison.Ordinal));
    }

    private sealed class ErrorLogger : ILogger<NugetCli>
    {
        public ConcurrentQueue<string> Errors { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            if (IsEnabled(logLevel))
            {
                Errors.Enqueue(formatter(state, exception));
            }
        }
    }
}
