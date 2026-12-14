using System;
using System.Diagnostics;

namespace Aviationexam.DependencyUpdater.Vcs.Git.Tests;

internal static class GitCli
{
    public static string Run(string workingDirectory, params string[] arguments) => RunAs(workingDirectory, "Test", "test@example.com", arguments);

    public static string RunAs(string workingDirectory, string authorName, string authorEmail, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo("git")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        startInfo.Environment["GIT_AUTHOR_NAME"] = authorName;
        startInfo.Environment["GIT_AUTHOR_EMAIL"] = authorEmail;
        startInfo.Environment["GIT_COMMITTER_NAME"] = authorName;
        startInfo.Environment["GIT_COMMITTER_EMAIL"] = authorEmail;

        using var process = Process.Start(startInfo)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"git {string.Join(' ', arguments)} failed ({process.ExitCode}): {error}");
        }

        return output;
    }
}
