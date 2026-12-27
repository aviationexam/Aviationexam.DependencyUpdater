using Aviationexam.DependencyUpdater.Interfaces;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Aviationexam.DependencyUpdater.Nuget.Tests.Infrastructure;

/// <summary>
/// Holds repository files in memory. File paths are relative to <see cref="RepositoryPath"/>.
/// </summary>
internal sealed class InMemoryFileSystem : IFileSystem
{
    public const string RepositoryPath = "/repository";

    private readonly Dictionary<string, byte[]> _files = [];

    public string this[string relativePath]
    {
        get => Encoding.UTF8.GetString(_files[GetFullPath(relativePath)]);
        set => _files[GetFullPath(relativePath)] = Encoding.UTF8.GetBytes(value);
    }

    public IEnumerable<string> EnumerateFiles(
        string path, string searchPattern, EnumerationOptions enumerationOptions
    )
    {
        var files = _files.Keys.Where(x => x.StartsWith(Path.GetFullPath($"{path}/"), StringComparison.Ordinal)).ToList();

        return files.Count == 0
            ? throw new DirectoryNotFoundException(path)
            : files
                .Where(x => System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(searchPattern, Path.GetFileName(x)))
                .Order(StringComparer.Ordinal);
    }

    public bool Exists(string path) => _files.ContainsKey(Path.GetFullPath(path));

    public bool DirectoryExists(string path)
    {
        var prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)) + Path.DirectorySeparatorChar;
        return _files.Keys.Any(x => x.StartsWith(prefix, StringComparison.Ordinal));
    }

    public Stream FileOpen(string path, FileMode mode, FileAccess access, FileShare share)
    {
        path = Path.GetFullPath(path);

        return new FileStream(_files[path], content => _files[path] = content);
    }

    private static string GetFullPath(string relativePath) => Path.GetFullPath($"{RepositoryPath}/{relativePath}");

    private sealed class FileStream : MemoryStream
    {
        private readonly Action<byte[]> _save;

        public FileStream(byte[] content, Action<byte[]> save)
        {
            _save = save;
            Write(content);
            Position = 0;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && CanWrite)
            {
                _save(ToArray());
            }

            base.Dispose(disposing);
        }
    }
}
