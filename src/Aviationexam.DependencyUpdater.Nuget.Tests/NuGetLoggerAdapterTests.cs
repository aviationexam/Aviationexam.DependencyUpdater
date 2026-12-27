using Aviationexam.DependencyUpdater.Nuget.Services;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using Xunit;
using NuGetLogLevel = NuGet.Common.LogLevel;

namespace Aviationexam.DependencyUpdater.Nuget.Tests;

public sealed class NuGetLoggerAdapterTests
{
    [Theory]
    [InlineData(false, LogLevel.Information)]
    [InlineData(true, LogLevel.Information)]
    [InlineData(false, LogLevel.Debug)]
    [InlineData(true, LogLevel.Debug)]
    public void Log_RoutineRequests_OnlyAppearAtDebug(bool useLogInformation, LogLevel minimumLevel)
    {
        // Arrange
        var logger = new RecordingLogger(minimumLevel);
        var adapter = new NuGetLoggerAdapter(logger);
        List<string> messages =
        [
            "  GET https://example.invalid/index.json",
            "  OK http://example.invalid/index.json 12ms",
            "  CACHE https://example.invalid/index.json"
        ];

        // Act
        foreach (var message in messages)
        {
            if (useLogInformation)
            {
                adapter.LogInformation(message);
            }
            else
            {
                adapter.Log(NuGetLogLevel.Information, message);
            }
        }

        // Assert
        if (minimumLevel == LogLevel.Information)
        {
            Assert.Empty(logger.Entries);
        }
        else
        {
            Assert.Equal(messages.ConvertAll(message => (LogLevel.Debug, message)), logger.Entries);
        }
    }

    [Fact]
    public void Log_OtherMessages_PreserveLevelsAndText()
    {
        // Arrange
        var logger = new RecordingLogger(LogLevel.Information);
        var adapter = new NuGetLoggerAdapter(logger);

        // Act
        adapter.LogInformation("Retrying GET https://example.invalid/index.json");
        adapter.Log(NuGetLogLevel.Information, "Restoring packages");
        adapter.LogInformation("GET failed, retrying");
        adapter.LogInformation("  NotFound https://example.invalid/index.json 12ms");
        adapter.Log(NuGetLogLevel.Minimal, "OK https://example.invalid/index.json 12ms");
        adapter.Log(NuGetLogLevel.Warning, "CACHE https://example.invalid/index.json");
        adapter.Log(NuGetLogLevel.Error, "GET https://example.invalid/index.json");

        // Assert
        Assert.Equal(
            [
                (LogLevel.Information, "Retrying GET https://example.invalid/index.json"),
                (LogLevel.Information, "Restoring packages"),
                (LogLevel.Information, "GET failed, retrying"),
                (LogLevel.Information, "  NotFound https://example.invalid/index.json 12ms"),
                (LogLevel.Information, "OK https://example.invalid/index.json 12ms"),
                (LogLevel.Warning, "CACHE https://example.invalid/index.json"),
                (LogLevel.Error, "GET https://example.invalid/index.json")
            ],
            logger.Entries
        );
    }

    private sealed class RecordingLogger(LogLevel minimumLevel) : ILogger<NuGetLoggerAdapter>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= minimumLevel;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        ) => Entries.Add((logLevel, formatter(state, exception)));
    }
}
