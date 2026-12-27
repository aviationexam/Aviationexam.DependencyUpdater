using Aviationexam.DependencyUpdater.Common;
using System.Collections.Generic;

namespace Aviationexam.DependencyUpdater.Nuget.Models;

/// <summary>
/// Ignore rules apply to declared pins too. Only installed versions can skip the dependency walk.
/// </summary>
public sealed record PackageBaselines(
    IReadOnlyDictionary<string, IDictionary<string, PackageVersion>> Declared,
    IReadOnlyDictionary<string, IDictionary<string, PackageVersion>> Installed
);
