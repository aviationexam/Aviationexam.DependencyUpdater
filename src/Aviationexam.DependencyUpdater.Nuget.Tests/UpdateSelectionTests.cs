using Aviationexam.DependencyUpdater.Common;
using Aviationexam.DependencyUpdater.Nuget.Extensions;
using Aviationexam.DependencyUpdater.Nuget.Factories;
using Aviationexam.DependencyUpdater.Nuget.Filtering;
using Aviationexam.DependencyUpdater.Nuget.Helpers;
using Aviationexam.DependencyUpdater.Nuget.Models;
using Aviationexam.DependencyUpdater.Nuget.Parsers;
using Aviationexam.DependencyUpdater.Nuget.Projects;
using Aviationexam.DependencyUpdater.Nuget.Services;
using Aviationexam.DependencyUpdater.Nuget.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Xunit;
using static Aviationexam.DependencyUpdater.Nuget.Tests.Infrastructure.TestPackages;

namespace Aviationexam.DependencyUpdater.Nuget.Tests;

/// <summary>
/// Runs the analyzer, the filter, and the version conflict check against an in-memory feed.
/// </summary>
public sealed class UpdateSelectionTests
{
    private static readonly Package A1 = Package("A", 1, 0, 0);
    private static readonly Package A15 = Package("A", 1, 5, 0);
    private static readonly Package A2 = Package("A", 2, 0, 0);
    private static readonly Package B3 = Package("B", 3, 1, 0);
    private static readonly Package B4 = Package("B", 4, 0, 0);
    private static readonly Package C1 = Package("C", 1, 0, 0);
    private static readonly Package C2 = Package("C", 2, 0, 0);
    private static readonly Package Near = Package("Near", 1, 0, 0);
    private static readonly Package Far = Package("Far", 1, 0, 0);
    private static readonly Package Shared = Package("Shared", 1, 0, 0);

    private static readonly IgnoreEntry IgnoreMajorOfB = new("B", ["version-update:semver-major"]);

    [Fact]
    public async Task PinnedDependencyIsTooLow_BlocksUpdate()
    {
        // Arrange
        var feed = new InMemoryPackageFeed
        {
            { A1, [new DependencySet(NetStandard20, [])] },
            { A2, [new DependencySet(NetStandard20, [AtLeast(B4)])] },
            { B3, [new DependencySet(NetStandard20, []), new DependencySet(Net60, [])] },
            { B4, [new DependencySet(NetStandard20, []), new DependencySet(Net60, [])] },
        };

        // Act
        var updates = await SelectUpdatesAsync(feed, ignoreEntries: [], Uses(A1, Net100), Uses(B3, Net100));

        // Assert
        Assert.Equal([B4], updates);
    }

    [Fact]
    public async Task PinnedDependencyWouldNeedIgnoredMajor_BlocksUpdate()
    {
        // Arrange
        var feed = new InMemoryPackageFeed
        {
            { A1, [new DependencySet(NetStandard20, [])] },
            { A15, [new DependencySet(NetStandard20, [AtLeast(B3)])] },
            { A2, [new DependencySet(NetStandard20, [AtLeast(B4)])] },
            { B3, [new DependencySet(NetStandard20, [])] },
            { B4, [new DependencySet(NetStandard20, [])] },
        };

        // Act
        var updates = await SelectUpdatesAsync(feed, [IgnoreMajorOfB], Uses(A1, Net100), Uses(B3, Net100));

        // Assert
        Assert.Equal([A15], updates);
    }

    [Theory]
    [InlineData(5, true)]
    [InlineData(0, false)]
    public async Task UndeclaredDependencyNeedsHigherPinnedVersion_BlocksUpdateAsync(int pinnedMinorVersion, bool isUpdated)
    {
        // Arrange
        var undeclared = Package("Undeclared", 1, 0, 0);
        var requiredPinned = Package("Pinned", 2, 5, 0);
        var feed = new InMemoryPackageFeed
        {
            { A1, [] },
            { A2, [new DependencySet(Net80, [AtLeast(undeclared)])] },
            { undeclared, [new DependencySet(NetStandard20, [AtLeast(requiredPinned)])] },
            { Package("Pinned", 2, 0, 0), [] },
            { requiredPinned, [] },
        };

        // Act
        var updates = await SelectUpdatesAsync(feed, ignoreEntries: [], Uses(A1, Net100), Uses(Package("Pinned", 2, pinnedMinorVersion, 0), Net100));

        // Assert
        Assert.Equal(isUpdated, updates.Contains(A2));
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(0, false)]
    public async Task UpdateRaisesVersionOfReferencedProject_ChecksItsDependenciesAsync(int inheritedMinorVersion, bool isUpdated)
    {
        // Arrange
        var inherited = Package("Inherited", 1, inheritedMinorVersion, 0);
        var requiredInherited = Package("Inherited", 1, 1, 0);
        var feed = new InMemoryPackageFeed
        {
            { A1, [] },
            { A2, [new DependencySet(Net80, [AtLeast(requiredInherited)])] },
            { Package("Inherited", 1, 0, 0), [] },
            { requiredInherited, [new DependencySet(NetStandard20, [AtLeast(B4)])] },
            { B3, [] },
            { B4, [] },
        };
        var context = ReadRepository(new InMemoryFileSystem
        {
            ["App/App.csproj"] = Projects.ProjectEvaluatorTests.Project(
                Net100,
                """
                <PackageReference Include="A" Version="1.0.0" />
                <PackageReference Include="B" Version="3.1.0" />
                <ProjectReference Include="../Library/Library.csproj" />
                """
            ),
            ["Library/Library.csproj"] = Projects.ProjectEvaluatorTests.Project(
                Net100, $"<PackageReference Include=\"Inherited\" Version=\"{inherited.Version.GetSerializedVersion()}\" />"
            ),
        });

        // Act
        var updates = await SelectUpdatesAsync(feed, ignoreEntries: [], context);

        // Assert
        Assert.Equal(isUpdated, updates.Contains(A2));
    }

    [Fact]
    public async Task IgnoredDependencyOnlyInNearestGroup_BlocksUpdate()
    {
        // Arrange
        var feed = new InMemoryPackageFeed
        {
            { A1, [new DependencySet(NetStandard20, [])] },
            { A2, [new DependencySet(NetStandard20, []), new DependencySet(Net80, [AtLeast(B4)])] },
            { B3, [] },
            { B4, [] },
        };

        // Act
        var updates = await SelectUpdatesAsync(feed, [IgnoreMajorOfB], Uses(A1, Net100), Uses(B3, Net100));

        // Assert
        Assert.Empty(updates);
    }

    [Fact]
    public async Task IgnoredDependencyBehindTwoPaths_BlocksUpdate()
    {
        // Arrange
        var feed = new InMemoryPackageFeed
        {
            { A1, [] },
            { A2, [new DependencySet(Net80, [AtLeast(Near), AtLeast(Far)])] },
            { C1, [] },
            { C2, [new DependencySet(Net80, [AtLeast(Far)])] },
            { Near, [new DependencySet(Net80, [AtLeast(B4)])] },
            { Far, [new DependencySet(Net80, [AtLeast(Near)])] },
            { B3, [] },
            { B4, [] },
        };

        // Act
        var updates = await SelectUpdatesAsync(
            feed, [IgnoreMajorOfB],
            Uses(A1, Net100),
            Uses(B3, Net100),
            Uses(C1, Net100)
        );

        // Assert
        Assert.Empty(updates);
    }

    [Fact]
    public async Task IgnoredDependencyInOneTargetFramework_DoesNotAffectOtherTargetFramework()
    {
        // Arrange
        var feed = new InMemoryPackageFeed
        {
            { A1, [] },
            { A2, [new DependencySet(Net80, [AtLeast(Shared)]), new DependencySet(Net100, [AtLeast(Shared)])] },
            { Shared, [new DependencySet(Net80, [AtLeast(B4)]), new DependencySet(Net100, [])] },
            { B3, [] },
            { B4, [] },
        };

        // Act
        var candidates = await SelectCandidatesAsync(
            feed, [IgnoreMajorOfB],
            Uses(A1, Net80),
            Uses(A1, Net100) with { DeclarationIndex = 1 },
            Uses(B3, Net80)
        );

        // Assert
        Assert.Equal([new NugetTargetFramework(Net100), NugetTargetFramework.Any], Assert.Single(candidates).NugetDependency.TargetFrameworks);
    }

    [Fact]
    public async Task SeparateGroupsForEachTargetFramework_AllowsUpdate()
    {
        // Arrange
        var feed = new InMemoryPackageFeed
        {
            { A1, [new DependencySet(Net462, []), new DependencySet(Net80, [])] },
            { A2, [new DependencySet(Net462, []), new DependencySet(Net80, [])] },
        };

        // Act
        var updates = await SelectUpdatesAsync(feed, ignoreEntries: [], Uses(A1, Net48, Net100));

        // Assert
        Assert.Equal([A2], updates);
    }

    [Fact]
    public async Task OneTargetFrameworkIsNotSupported_SelectsLastSupportedVersion()
    {
        // Arrange
        var feed = new InMemoryPackageFeed
        {
            { A1, [new DependencySet(NetStandard20, [])] },
            { A15, [new DependencySet(NetStandard20, []), new DependencySet(Net80, [])] },
            { A2, [new DependencySet(Net80, [])] },
        };

        // Act
        var updates = await SelectUpdatesAsync(feed, ignoreEntries: [], Uses(A1, NetStandard20, Net100));

        // Assert
        Assert.Equal([A15], updates);
    }

    [Fact]
    public async Task DependencyWithoutMinimumVersion_AllowsUpdate()
    {
        // Arrange
        var feed = new InMemoryPackageFeed
        {
            { A1, [] },
            { A2, [new DependencySet(Net80, [AnyVersion("B")])] },
        };

        // Act
        var updates = await SelectUpdatesAsync(feed, ignoreEntries: [], Uses(A1, Net100));

        // Assert
        Assert.Equal([A2], updates);
    }

    [Fact]
    public async Task DeclarationsDisagree_ChecksLowestVersion()
    {
        // Arrange
        var feed = new InMemoryPackageFeed
        {
            { A1, [] },
            { A2, [new DependencySet(Net80, [AtLeast(B4)])] },
            { B3, [] },
            { B4, [] },
        };

        // Act
        var updates = await SelectUpdatesAsync(
            feed, [IgnoreMajorOfB],
            Uses(A1, Net100),
            Uses(B3, Net100),
            Uses(B4, Net100)
        );

        // Assert
        Assert.Empty(updates);
    }

    [Fact]
    public async Task CentralVersionWithoutPackageReference_BlocksUpdateThatNeedsIgnoredMajor()
    {
        // Arrange
        var feed = new InMemoryPackageFeed
        {
            { A1, [new DependencySet(NetStandard20, [AtLeast(B3)])] },
            { A2, [new DependencySet(Net80, [AtLeast(B4)])] },
            { B3, [] },
            { B4, [] },
        };
        var context = ReadCentrallyManagedProject([A1], A1, B3);

        // Act
        var updates = await SelectUpdatesAsync(feed, [IgnoreMajorOfB], context);

        // Assert
        Assert.Empty(updates);
    }

    [Fact]
    public async Task CentralVersionWithoutPackageReference_BlocksUpdateThatNeedsHigherVersion()
    {
        // Arrange
        var feed = new InMemoryPackageFeed
        {
            { A1, [new DependencySet(NetStandard20, [AtLeast(B3)])] },
            { A2, [new DependencySet(Net80, [AtLeast(B4)])] },
            { B3, [] },
            { B4, [] },
        };
        var context = ReadCentrallyManagedProject([A1], A1, B3);

        // Act
        var updates = await SelectUpdatesAsync(feed, ignoreEntries: [], context);

        // Assert
        Assert.Equal([B4], updates);
    }

    [Fact]
    public async Task UpdateOfCentralVersionWithoutPackageReference_ChecksItsDependencies()
    {
        // Arrange
        var feed = new InMemoryPackageFeed
        {
            { A1, [new DependencySet(Net80, [AtLeast(B3)])] },
            { A2, [new DependencySet(Net80, [AtLeast(B4)])] },
            { B3, [] },
            { B4, [] },
            { C1, [new DependencySet(NetStandard20, [AtLeast(Near)])] },
            { Near, [new DependencySet(NetStandard20, [AtLeast(A1)])] },
        };
        var context = ReadCentrallyManagedProject([C1], A1, B3, C1);

        // Act
        var updates = await SelectUpdatesAsync(feed, [IgnoreMajorOfB], context);

        // Assert
        Assert.Empty(updates);
    }

    [Fact]
    public async Task CentralVersionWithoutPackageReference_MustSupportTargetFrameworksThatRestoreIt()
    {
        // Arrange
        var feed = new InMemoryPackageFeed
        {
            { A1, [new DependencySet(NetStandard20, [])] },
            { A15, [new DependencySet(Net80, [])] },
            { A2, [new DependencySet(Net100, [])] },
            { C1, [new DependencySet(NetStandard20, [AtLeast(A1)])] },
        };
        var context = ReadCentrallyManagedProject([C1], A1, C1);

        // Act
        var candidates = await SelectCandidatesAsync(feed, ignoreEntries: [], context);

        // Assert
        var candidate = Assert.Single(candidates);
        Assert.Equal(A15.Version, new PackageVersion(candidate.PossiblePackageVersion.PackageVersion));
        Assert.Equal(
            [new NugetTargetFramework(Net100), new NugetTargetFramework(Net80), NugetTargetFramework.Any],
            candidate.NugetDependency.TargetFrameworks
        );
    }

    [Fact]
    public async Task ConditionalCentralTransitivePin_MustSupportEveryFrameworkThatReachesIt()
    {
        // Arrange
        var feed = new InMemoryPackageFeed
        {
            { A1, [new DependencySet(NetStandard20, [])] },
            { A15, [new DependencySet(NetStandard20, [])] },
            { A2, [new DependencySet(Net100, [])] },
            { C1, [new DependencySet(NetStandard20, [AtLeast(A1)])] },
        };
        var condition = $"'$(TargetFramework)' == '{Net100}' Or '$(TargetFramework)' == '{Net80}'";
        var context = ReadRepository(new InMemoryFileSystem
        {
            ["Directory.Packages.props"] = CentralVersions(CentralVersion(A1, condition), CentralVersion(C1, condition)),
            ["Project.csproj"] = Project($"{Net80};{Net100}", C1),
        });

        // Act
        var candidates = await SelectCandidatesAsync(feed, ignoreEntries: [], context);

        // Assert
        var candidate = Assert.Single(candidates);
        Assert.Equal(A15.Version, new PackageVersion(candidate.PossiblePackageVersion.PackageVersion));
        Assert.Equal(
            [new NugetTargetFramework(Net100), new NugetTargetFramework(Net80)],
            candidate.NugetDependency.TargetFrameworks
        );
    }

    [Fact]
    public async Task ConditionalCentralTransitivePin_NotReached_PreservesFallbackFramework()
    {
        // Arrange
        var feed = new InMemoryPackageFeed { { C1, [] } };
        var condition = $"'$(TargetFramework)' == '{Net100}' Or '$(TargetFramework)' == '{Net80}'";
        var context = ReadRepository(new InMemoryFileSystem
        {
            ["Directory.Packages.props"] = CentralVersions(CentralVersion(A1, condition), CentralVersion(C1, condition)),
            ["Project.csproj"] = Project($"{Net80};{Net100}", C1),
        });
        var resolver = new DependencyTreeResolver(feed, new TargetFrameworksResolver(), NullLogger<DependencyTreeResolver>.Instance);

        // Act
        var result = await resolver.ResolveTargetFrameworksAsync(
            context, new Dictionary<NugetSource, NugetSourceRepository>(),
            new CachingConfiguration { MaxCacheAge = null }, TestContext.Current.CancellationToken
        );

        // Assert
        var pin = Assert.Single(result.Dependencies, x => x.NugetPackage.GetPackageName() == A1.Name);
        Assert.Equal([NugetTargetFramework.Any], pin.TargetFrameworks);
    }

    [Fact]
    public async Task DependenciesOfOnePackageCannotBeRead_ChecksOtherPackages()
    {
        // Arrange
        var feed = new InMemoryPackageFeed
        {
            { A1, [] },
            { A2, [new DependencySet(Net80, [AtLeast(B4)])] },
            { B3, [] },
            { B4, [] },
            { C1, [] },
            { C2, [] },
        };
        feed.UnavailablePackage = Near.Name;
        var context = ReadCentrallyManagedProject([A1, C1, Near], A1, B3, C1, Near);

        // Act
        var updates = await SelectUpdatesAsync(feed, [IgnoreMajorOfB], context);

        // Assert
        Assert.Equal([C2], updates);
    }

    [Fact]
    public async Task DirectReferenceInOneProject_DoesNotHideTransitiveVersionInOtherProject()
    {
        // Arrange
        var feed = new InMemoryPackageFeed
        {
            { Near, [new DependencySet(NetStandard20, [AtLeast(C1)])] },
            { C1, [new DependencySet(NetStandard20, [AtLeast(B3)])] },
            { C2, [] },
            { B3, [] },
            { B4, [new DependencySet(Net100, [])] },
        };
        var context = ReadRepository(new InMemoryFileSystem
        {
            ["Unrelated/Directory.Packages.props"] = CentralVersions(CentralVersion(C2)),
            ["Unrelated/Unrelated.csproj"] = Project(Net80, C2),
            ["Second/Directory.Packages.props"] = CentralVersions(CentralVersion(Near), CentralVersion(B3)),
            ["Second/Second.csproj"] = Project(Net80, Near),
        });

        // Act
        var candidates = await SelectCandidatesAsync(feed, ignoreEntries: [], context);

        // Assert
        Assert.Empty(candidates);
    }

    [Fact]
    public async Task ReferenceIsInImportedFile_UsesCentralVersionsOfTheProject()
    {
        // Arrange
        var feed = new InMemoryPackageFeed
        {
            { C1, [new DependencySet(NetStandard20, [AtLeast(B3)])] },
            { B3, [] },
            { B4, [new DependencySet(Net100, [])] },
        };
        var context = ReadRepository(new InMemoryFileSystem
        {
            ["Common.targets"] = $"<Project><ItemGroup><PackageReference Include=\"{C1.Name}\" /></ItemGroup></Project>",
            ["src/Directory.Packages.props"] = CentralVersions(CentralVersion(C1), CentralVersion(B3)),
            ["src/App.csproj"] = $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>{Net80}</TargetFramework>
                  </PropertyGroup>
                  <Import Project="../Common.targets" />
                </Project>
                """,
        });

        // Act
        var candidates = await SelectCandidatesAsync(feed, ignoreEntries: [], context);

        // Assert
        Assert.Empty(candidates);
    }

    [Fact]
    public async Task CentralVersionNewlyReachedByUpdate_SelectsVersionWithoutIgnoredMajor()
    {
        // Arrange
        var feed = new InMemoryPackageFeed
        {
            { A1, [] },
            { A15, [] },
            { A2, [new DependencySet(Net80, [AtLeast(B4)])] },
            { B3, [] },
            { B4, [] },
        };
        var context = ReadCentrallyManagedProject([A1], A1, B3);

        // Act
        var updates = await SelectUpdatesAsync(feed, [IgnoreMajorOfB], context);

        // Assert
        Assert.Equal([A15], updates);
    }

    [Fact]
    public async Task CentralVersionNewlyReachedByUpdate_ChecksItsDependencies()
    {
        // Arrange
        var feed = new InMemoryPackageFeed
        {
            { A1, [] },
            { A2, [new DependencySet(Net80, [AtLeast(C1)])] },
            { C1, [new DependencySet(Net80, [AtLeast(B4)])] },
            { B3, [] },
            { B4, [] },
        };
        var context = ReadCentrallyManagedProject([A1], A1, B3, C1);

        // Act
        var updates = await SelectUpdatesAsync(feed, [IgnoreMajorOfB], context);

        // Assert
        Assert.Empty(updates);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CentralVersionReferencedInOtherTargetFramework_BlocksUpdateThatNeedsIgnoredMajor(bool isAlreadyReached)
    {
        // Arrange
        var feed = new InMemoryPackageFeed
        {
            { A1, isAlreadyReached ? [new DependencySet(NetStandard20, [AtLeast(B3)])] : [] },
            { A2, [new DependencySet(Net80, [AtLeast(B4)])] },
            { B3, [] },
            { B4, [] },
        };

        // Act
        var updates = await SelectUpdatesAsync(feed, [IgnoreMajorOfB], ReadProjectsWithDifferentTargetFrameworks());

        // Assert
        Assert.Empty(updates);
    }

    [Fact]
    public async Task CentralVersionReferencedInOtherTargetFramework_MustSupportTargetFrameworksThatRestoreIt()
    {
        // Arrange
        var feed = new InMemoryPackageFeed
        {
            { A1, [new DependencySet(NetStandard20, [AtLeast(B3)])] },
            { B3, [] },
            { B4, [new DependencySet(Net100, [])] },
        };

        // Act
        var updates = await SelectUpdatesAsync(feed, ignoreEntries: [], ReadProjectsWithDifferentTargetFrameworks());

        // Assert
        Assert.Empty(updates);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HigherVersionIsDeclared_DoesNotFollowLowerVersion(bool isDeclaredCentrally)
    {
        // Arrange
        var feed = new InMemoryPackageFeed
        {
            { Near, [new DependencySet(NetStandard20, [AtLeast(C1)])] },
            { C1, [new DependencySet(NetStandard20, [AtLeast(B3)])] },
            { C2, [] },
            { B3, [] },
            { B4, [new DependencySet(Net100, [])] },
        };
        var reference = $"<PackageReference Include=\"{C2.Name}\" Version=\"{C2.Version.GetSerializedVersion()}\" />";
        var context = ReadRepository(new InMemoryFileSystem
        {
            ["Directory.Packages.props"] = CentralVersions([CentralVersion(Near), CentralVersion(B3), .. isDeclaredCentrally ? [CentralVersion(C2)] : Array.Empty<string>()]),
            ["Project.csproj"] = Project(Net80, Near).Replace("</ItemGroup>", isDeclaredCentrally ? "</ItemGroup>" : $"{reference}</ItemGroup>", StringComparison.Ordinal),
        });

        // Act
        var updates = await SelectUpdatesAsync(feed, ignoreEntries: [], context);

        // Assert
        Assert.Equal([B4], updates);
    }

    [Fact]
    public async Task CentralVersionIsForOtherTargetFramework_DoesNotFollowIt()
    {
        // Arrange
        var feed = new InMemoryPackageFeed
        {
            { C1, [] },
            { C2, [new DependencySet(NetStandard20, [AtLeast(B3)])] },
            { B3, [] },
            { B4, [new DependencySet(Net100, [])] },
        };
        var context = ReadRepository(new InMemoryFileSystem
        {
            ["Directory.Packages.props"] = CentralVersions(
                CentralVersion(C1, $"'$(TargetFramework)' == '{Net80}'"),
                CentralVersion(C2, $"'$(TargetFramework)' == '{Net100}'"),
                CentralVersion(B3)
            ),
            ["Project.csproj"] = Project($"{Net80};{Net100}", C1),
        });

        // Act
        var candidates = await SelectCandidatesAsync(feed, ignoreEntries: [], context);

        // Assert
        Assert.Contains(candidates, x => x.NugetDependency.NugetPackage.GetPackageName() == B3.Name);
    }

    [Fact]
    public async Task CentralVersionIsForOtherTargetFramework_DoesNotBlockUpdate()
    {
        // Arrange
        var feed = new InMemoryPackageFeed
        {
            { A1, [] },
            { A2, [new DependencySet(Net80, [AtLeast(B4)])] },
            { B3, [] },
            { B4, [] },
        };
        var context = ReadRepository(new InMemoryFileSystem
        {
            ["Directory.Packages.props"] = CentralVersions(CentralVersion(A1), CentralVersion(B3, $"'$(TargetFramework)' == '{Net80}'")),
            ["Project.csproj"] = Project(Net100, A1),
        });

        // Act
        var updates = await SelectUpdatesAsync(feed, [IgnoreMajorOfB], context);

        // Assert
        Assert.Equal([A2], updates);
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("<Import Project=\"$([MSBuild]::GetPathOfFileAbove(Directory.Packages.props, $(MSBuildThisFileDirectory)..))\" />", false)]
    public async Task NestedCentralFile_UsesParentFileOnlyWithImport(string import, bool isUpdateAllowed)
    {
        // Arrange
        var feed = new InMemoryPackageFeed
        {
            { A1, [new DependencySet(NetStandard20, [AtLeast(B3)])] },
            { B3, [] },
            { B4, [new DependencySet(Net100, [])] },
            { C1, [] },
        };
        var context = ReadRepository(new InMemoryFileSystem
        {
            ["Directory.Packages.props"] = CentralVersions(CentralVersion(B3), CentralVersion(C1)),
            ["Root.csproj"] = Project(Net100, C1),
            ["Nested/Directory.Packages.props"] = CentralVersions(CentralVersion(A1)).Replace("<ItemGroup>", $"{import}<ItemGroup>", StringComparison.Ordinal),
            ["Nested/Nested.csproj"] = Project(Net80, A1),
        });

        // Act
        var updates = await SelectUpdatesAsync(feed, ignoreEntries: [], context);

        // Assert
        Assert.Equal(isUpdateAllowed ? [B4] : [], updates);
    }

    [Fact]
    public async Task CentralVersionReachedThroughProjectReference_UsesTargetFrameworksOfBothProjectsAsync()
    {
        // Arrange
        var feed = new InMemoryPackageFeed
        {
            { C1, [new DependencySet(NetStandard20, [AtLeast(B3)])] },
            { B3, [] },
            { B4, [] },
        };
        var context = ReadRepository(new InMemoryFileSystem
        {
            ["Directory.Packages.props"] = CentralVersions(CentralVersion(C1), CentralVersion(B3)),
            ["Library/Library.csproj"] = Project(NetStandard20, C1),
            ["App/App.csproj"] = Project(Net80).Replace("<ItemGroup>", "<ItemGroup><ProjectReference Include=\"../Library/Library.csproj\" />", StringComparison.Ordinal),
        });

        // Act
        var candidates = await SelectCandidatesAsync(feed, ignoreEntries: [], context);

        // Assert
        Assert.Equal(
            [new NugetTargetFramework(Net80), new NugetTargetFramework(NetStandard20), NugetTargetFramework.Any],
            Assert.Single(candidates).NugetDependency.TargetFrameworks
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IgnoredMajorBaseline_UsesOnlyConsumingProjectsAsync(bool sameProject)
    {
        // Arrange
        var feed = new InMemoryPackageFeed
        {
            { A1, [] },
            { A2, [new DependencySet(Net100, [AtLeast(B4)])] },
            { B3, [] },
            { B4, [] },
        };
        var bReference = "<PackageReference Include=\"B\" Version=\"3.1.0\" />";
        var context = ReadRepository(new InMemoryFileSystem
        {
            ["App/App.csproj"] = Projects.ProjectEvaluatorTests.Project(Net100, sameProject ? "" : bReference),
            ["Library/Library.csproj"] = Projects.ProjectEvaluatorTests.Project(
                Net100, $"<PackageReference Include=\"A\" Version=\"1.0.0\" />{(sameProject ? bReference : "")}"
            ),
        });

        // Act
        var updates = await SelectUpdatesAsync(feed, [IgnoreMajorOfB], context);

        // Assert
        Assert.Equal(sameProject ? [] : [A2], updates);
    }

    [Fact]
    public async Task SharedTransitiveDependency_FlagsAreScopedToCandidateAsync()
    {
        // Arrange
        var feed = new InMemoryPackageFeed
        {
            { A1, [] },
            { A2, [new DependencySet(Net100, [AtLeast(B4)])] },
            { C1, [] },
            { C2, [new DependencySet(Net100, [AtLeast(B4)])] },
            { B3, [] },
            { B4, [] },
        };
        var context = ReadRepository(new InMemoryFileSystem
        {
            ["App/App.csproj"] = Projects.ProjectEvaluatorTests.Project(
                Net100, "<PackageReference Include=\"A\" Version=\"1.0.0\" /><PackageReference Include=\"B\" Version=\"3.1.0\" />"
            ),
            ["Library/Library.csproj"] = Projects.ProjectEvaluatorTests.Project(Net100, "<PackageReference Include=\"C\" Version=\"1.0.0\" />"),
        });

        // Act
        var updates = await SelectUpdatesAsync(feed, [IgnoreMajorOfB], context);

        // Assert
        Assert.Equal([C2], updates);
    }

    private static NugetUpdaterContext ReadProjectsWithDifferentTargetFrameworks() => ReadRepository(new InMemoryFileSystem
    {
        ["Directory.Packages.props"] = CentralVersions(CentralVersion(A1), CentralVersion(B3)),
        ["First/First.csproj"] = Project(Net100, B3),
        ["Second/Second.csproj"] = Project(Net80, A1),
    });

    private static NugetUpdaterContext ReadCentrallyManagedProject(Package[] referencedPackages, params Package[] centralVersions) => ReadRepository(new InMemoryFileSystem
    {
        ["Directory.Packages.props"] = CentralVersions([.. centralVersions.Select(x => CentralVersion(x))]),
        ["Project.csproj"] = Project($"{Net80};{Net100}", referencedPackages),
    });

    private static string CentralVersion(
        Package package,
        string? condition = null
    ) => $"<PackageVersion Include=\"{package.Name}\" Version=\"{package.Version.GetSerializedVersion()}\" Condition=\"{condition}\" />";

    private static string CentralVersions(params string[] versions) => $"""
        <Project>
          <PropertyGroup>
            <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
            <CentralPackageTransitivePinningEnabled>true</CentralPackageTransitivePinningEnabled>
          </PropertyGroup>
          <ItemGroup>{string.Concat(versions)}</ItemGroup>
        </Project>
        """;

    private static string Project(string targetFrameworks, params Package[] referencedPackages) => $"""
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFrameworks>{targetFrameworks}</TargetFrameworks>
          </PropertyGroup>
          <ItemGroup>
            {string.Concat(referencedPackages.Select(x => $"<PackageReference Include=\"{x.Name}\" />"))}
          </ItemGroup>
        </Project>
        """;

    private static NugetUpdaterContext ReadRepository(InMemoryFileSystem fileSystem)
    {
        var conditionalTargetFrameworkResolver = new ConditionalTargetFrameworkResolver(NullLogger<ConditionalTargetFrameworkResolver>.Instance);

        return new NugetContextFactory(
            new NugetFinder(fileSystem),
            new NugetConfigParser(fileSystem, NullLogger<NugetConfigParser>.Instance),
            new NugetDirectoryPackagesPropsParser(fileSystem, NullLogger<NugetDirectoryPackagesPropsParser>.Instance, conditionalTargetFrameworkResolver),
            new NugetCsprojParser(fileSystem, NullLogger<NugetCsprojParser>.Instance, conditionalTargetFrameworkResolver),
            new DotnetToolsParser(fileSystem, NullLogger<DotnetToolsParser>.Instance),
            fileSystem,
            NullLogger<ProjectEvaluator>.Instance
        ).CreateContext(
            new RepositoryConfig { RepositoryPath = InMemoryFileSystem.RepositoryPath },
            defaultTargetFrameworks: []
        );
    }

    private static NugetUpdaterContext CreateContext(IReadOnlyCollection<NugetDependency> dependencies)
    {
        var projects = dependencies
            .SelectMany(x => x.TargetFrameworks.Select(targetFramework => (Dependency: x, targetFramework.TargetFramework)))
            .GroupBy(x => x.TargetFramework, x => x.Dependency)
            .Select(x => new EvaluatedProject(
                new ProjectContext("App.csproj", x.Key),
                x.DistinctBy(dependency => dependency.NugetPackage.GetPackageName()).ToDictionary(
                    dependency => dependency.NugetPackage.GetPackageName(),
                    dependency => new ProjectPackage(
                        dependency.NugetPackage.GetPackageName(), dependency.NugetPackage.GetVersion()!, PackageDeclaration.Create(dependency), IsReferenced: true
                    )
                ),
                []
            ))
            .ToList();

        return new NugetUpdaterContext([], dependencies)
        {
            ProjectGraph = new ProjectGraph(projects),
        };
    }

    private static async Task<IReadOnlyCollection<Package>> SelectUpdatesAsync(
        InMemoryPackageFeed feed,
        IReadOnlyCollection<IgnoreEntry> ignoreEntries,
        params NugetDependency[] dependencies
    ) => await SelectUpdatesAsync(feed, ignoreEntries, CreateContext(dependencies));

    private static async Task<IReadOnlyCollection<Package>> SelectUpdatesAsync(
        InMemoryPackageFeed feed,
        IReadOnlyCollection<IgnoreEntry> ignoreEntries,
        NugetUpdaterContext context
    ) => [
        .. (await SelectCandidatesAsync(feed, ignoreEntries, context))
            .Select(x => new Package(x.NugetDependency.NugetPackage.GetPackageName(), new PackageVersion(x.PossiblePackageVersion.PackageVersion))),
    ];

    private static Task<IReadOnlyCollection<NugetUpdateCandidate>> SelectCandidatesAsync(
        InMemoryPackageFeed feed,
        IReadOnlyCollection<IgnoreEntry> ignoreEntries,
        params NugetDependency[] dependencies
    ) => SelectCandidatesAsync(feed, ignoreEntries, CreateContext(dependencies));

    private static async Task<IReadOnlyCollection<NugetUpdateCandidate>> SelectCandidatesAsync(
        InMemoryPackageFeed feed,
        IReadOnlyCollection<IgnoreEntry> ignoreEntries,
        NugetUpdaterContext context
    )
    {
        var targetFrameworksResolver = new TargetFrameworksResolver();
        var analyzer = new DependencyAnalyzer(
            feed,
            new FutureVersionResolver(),
            targetFrameworksResolver,
            new DependencyTreeResolver(feed, targetFrameworksResolver, NullLogger<DependencyTreeResolver>.Instance),
            new IgnoreResolverFactory(NullLogger<IgnoreResolverFactory>.Instance),
            new DependencyUpdateProcessor(new IgnoredDependenciesResolver()),
            NullLogger<DependencyAnalyzer>.Instance
        );

        var result = await analyzer.AnalyzeDependenciesAsync(
            context,
            new Dictionary<NugetSource, NugetSourceRepository>(),
            ignoreEntries,
            new CachingConfiguration { MaxCacheAge = null },
            TestContext.Current.CancellationToken
        );

        var packageVersions = new PackageVersionSet(context.ProjectGraph, result.PackagesMetadata);

        return
        [
            .. new PackageFilterer().FilterPackagesToUpdate(result)
                .Where(x => packageVersions.FindConflict(x) is null),
        ];
    }
}
