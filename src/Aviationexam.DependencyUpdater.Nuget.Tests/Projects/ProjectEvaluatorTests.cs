using Aviationexam.DependencyUpdater.Common;
using Aviationexam.DependencyUpdater.Nuget.Models;
using Aviationexam.DependencyUpdater.Nuget.Projects;
using Aviationexam.DependencyUpdater.Nuget.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using System.Collections.Generic;
using System.Linq;
using Xunit;
using static Aviationexam.DependencyUpdater.Nuget.Tests.Infrastructure.TestPackages;

namespace Aviationexam.DependencyUpdater.Nuget.Tests.Projects;

public sealed class ProjectEvaluatorTests
{
    private const string ProjectPath = "src/App/App.csproj";

    private static readonly Package A1 = Package("A", 1, 0, 0);
    private static readonly Package A2 = Package("A", 2, 0, 0);
    private static readonly Package A8 = Package("A", 8, 0, 0);
    private static readonly Package A10 = Package("A", 10, 0, 0);
    private static readonly Package B1 = Package("B", 1, 0, 0);
    private static readonly Package C1 = Package("C", 1, 0, 0);

    [Fact]
    public void Evaluate_TargetFrameworkFromDirectoryBuildProps_IsInherited()
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            ["Directory.Build.props"] = "<Project><PropertyGroup><LibraryFramework>netstandard2.0</LibraryFramework></PropertyGroup></Project>",
            ["src/Directory.Build.props"] = """
                <Project>
                  <Import Project="$([MSBuild]::GetPathOfFileAbove('Directory.Build.props', '$(MSBuildThisFileDirectory)../'))" />
                  <PropertyGroup><TargetFrameworks>$(LibraryFramework);net10.0</TargetFrameworks></PropertyGroup>
                </Project>
                """,
            [ProjectPath] = """<Project><ItemGroup><PackageReference Include="A" Version="1.0.0" /></ItemGroup></Project>""",
        };

        // Act
        var packages = Evaluate(fileSystem);

        // Assert
        Assert.Equal([new(NetStandard20, A1), new(Net100, A1)], packages);
    }

    [Fact]
    public void Evaluate_WithoutTargetFramework_UsesConfiguredTargetFrameworks()
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            [ProjectPath] = """<Project><ItemGroup><PackageReference Include="A" Version="1.0.0" /></ItemGroup></Project>""",
        };

        // Act
        var packages = Evaluate(fileSystem);

        // Assert
        Assert.Equal([new("net9.0", A1)], packages);
    }

    [Fact]
    public void Evaluate_CentralVersions_ComeFromNearestFile()
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            ["Directory.Packages.props"] = CentralVersions("""<PackageVersion Include="A" Version="1.0.0" />"""),
            ["src/Directory.Packages.props"] = CentralVersions("""<PackageVersion Include="A" Version="2.0.0" />"""),
            [ProjectPath] = Project("net10.0", """<PackageReference Include="A" />"""),
        };

        // Act
        var packages = Evaluate(fileSystem);

        // Assert
        Assert.Equal([new(Net100, A2)], packages);
    }

    [Fact]
    public void Evaluate_ConditionalCentralVersions_SelectsOneForEachTargetFramework()
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            ["Directory.Packages.props"] = CentralVersions(
                """
                <PackageVersion Include="A" Version="8.0.0" Condition="'$(TargetFramework)' == 'net8.0'" />
                <PackageVersion Include="A" Version="10.0.0" Condition="'$(TargetFramework)' != 'net8.0'" />
                """
            ),
            [ProjectPath] = Project("net8.0;net9.0;net10.0", """<PackageReference Include="A" />"""),
        };

        // Act
        var packages = Evaluate(fileSystem);

        // Assert
        Assert.Equal([new(Net80, A8), new("net9.0", A10), new(Net100, A10)], packages);
    }

    [Fact]
    public void Evaluate_UpdatedCentralVersion_SelectsMatchingFramework()
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            ["Directory.Packages.props"] = CentralVersions(
                """
                <PackageVersion Include="A" Version="10.0.0" />
                <PackageVersion Update="A" Version="8.0.0" Condition="'$(TargetFramework)' == 'net8.0'" />
                """
            ),
            [ProjectPath] = Project("net8.0;net10.0", """<PackageReference Include="A" />"""),
        };

        // Act
        var packages = Evaluate(fileSystem);

        // Assert
        Assert.Equal([new(Net80, A8), new(Net100, A10)], packages);
    }

    [Fact]
    public void Evaluate_VersionOverride_ReplacesCentralVersion()
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            ["Directory.Packages.props"] = CentralVersions("""<PackageVersion Include="A" Version="1.0.0" />"""),
            [ProjectPath] = Project("net10.0", """<PackageReference Include="A" VersionOverride="2.0.0" />"""),
        };

        // Act
        var projects = new ProjectEvaluator(fileSystem, NullLogger<ProjectEvaluator>.Instance, InMemoryFileSystem.RepositoryPath)
            .Evaluate(ProjectPath, []);

        // Assert
        var package = Assert.Single(Assert.Single(projects).Packages.Values);
        Assert.Equal(A2.Version, package.Version);
        Assert.Equal(new PackageDeclaration(ProjectPath, "A", 0), package.Declaration);
    }

    public static TheoryData<string, EvaluatedPackage[]> TransitivePinningData() => new()
    {
        { "true", [new(Net100, A1), new(Net100, B1, IsReferenced: false)] },
        { "false", [new(Net100, A1)] },
    };

    [Theory]
    [MemberData(nameof(TransitivePinningData))]
    public void Evaluate_UnreferencedCentralVersion_AppliesOnlyWithTransitivePinning(string transitivePinning, EvaluatedPackage[] expected)
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            ["Directory.Build.props"] = $"<Project><PropertyGroup><CentralPackageTransitivePinningEnabled>{transitivePinning}</CentralPackageTransitivePinningEnabled></PropertyGroup></Project>",
            ["Directory.Packages.props"] = CentralVersions(
                """
                <PackageVersion Include="A" Version="1.0.0" />
                <PackageVersion Include="B" Version="1.0.0" />
                """
            ),
            [ProjectPath] = Project("net10.0", """<PackageReference Include="A" />"""),
        };

        // Act
        var packages = Evaluate(fileSystem);

        // Assert
        Assert.Equal(expected, packages);
    }

    [Fact]
    public void Evaluate_ImportedFile_AddsItsPackages()
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            ["src/Shared.targets"] = """<Project><ItemGroup><PackageReference Include="A" Version="1.0.0" /></ItemGroup></Project>""",
            [ProjectPath] = """
                <Project>
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <Import Project="..\Shared.targets" />
                </Project>
                """,
        };

        // Act
        var packages = Evaluate(fileSystem);

        // Assert
        Assert.Equal([new(Net100, A1)], packages);
    }

    public static TheoryData<string, EvaluatedPackage[]> PackageItemsData() => new()
    {
        { """<PackageReference Include="A" Version="1.0.0" /><PackageReference Remove="A" />""", [] },
        { """<PackageReference Include="A" Version="1.0.0" /><PackageReference Include="B" Version="2.0.0" /><PackageReference Remove="A;B" />""", [] },
        { """<PackageReference Include="$(PackageName)" Version="1.0.0" />""", [new(Net100, Package("Named", 1, 0, 0), HasDeclaration: false)] },
        { """<PackageReference Include="A" Version="1.0.0" /><PackageReference Include="A" Version="2.0.0" />""", [new(Net100, A1)] },
        { """<PackageReference Update="A" Version="2.0.0" />""", [] },
        { """<PackageReference Include="A" /><PackageReference Update="A" VersionOverride="2.0.0" />""", [new(Net100, A2)] },
        { """<PackageReference Include="A" VersionOverride="2.0.0" /><PackageReference Update="A" Version="1.0.0" />""", [new(Net100, A2)] },
        { """<PackageReference Include="A"><VersionOverride>2.0.0</VersionOverride></PackageReference>""", [new(Net100, A2, HasDeclaration: false)] },
        { """<GlobalPackageReference Include="A" Version="1.0.0" />""", [new(Net100, A1)] },
        { """<PackageReference Include="A" Version="1.0.0" Condition="Unsupported('x')" />""", [new(Net100, A1)] },
        { """<PackageReference Include="A" Version="1.0.0" /><PackageReference Remove="A" Condition="Unsupported('x')" />""", [new(Net100, A1)] },
        { """<PackageReference Include="A"><Version>1.0.0</Version><Version Condition="'$(TargetFramework)' == 'net8.0'">2.0.0</Version></PackageReference>""", [new(Net100, A1, HasDeclaration: false)] },
    };

    [Theory]
    [MemberData(nameof(PackageItemsData))]
    public void Evaluate_PackageItems_AreAppliedLikeInMsBuild(string items, EvaluatedPackage[] expected)
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            ["Directory.Build.props"] = "<Project><PropertyGroup><PackageName>Named</PackageName></PropertyGroup></Project>",
            [ProjectPath] = Project("net10.0", items),
        };

        // Act
        var packages = Evaluate(fileSystem);

        // Assert
        Assert.Equal(expected, packages);
    }

    [Theory]
    [InlineData("<TargetFrameworkVersion>v4.5.2</TargetFrameworkVersion>", "net452")]
    [InlineData("""<TargetFramework>net8.0</TargetFramework><TargetFramework Condition="'$(Configuration)' == 'Release'">net10.0</TargetFramework>""", "net8.0")]
    [InlineData("""<TargetFramework>net8.0</TargetFramework><TargetFramework Condition="'$(Configuration)' == 'Debug'">net10.0</TargetFramework>""", "net10.0")]
    public void Evaluate_TargetFrameworkProperties_AreApplied(string properties, string expectedTargetFramework)
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            [ProjectPath] = $"""<Project><PropertyGroup>{properties}</PropertyGroup><ItemGroup><PackageReference Include="A" Version="1.0.0" /></ItemGroup></Project>""",
        };

        // Act
        var packages = Evaluate(fileSystem);

        // Assert
        Assert.Equal([new(expectedTargetFramework, A1)], packages);
    }

    [Theory]
    [InlineData("""<Import Project="..\Directory.Build.props" Condition="Exists('..\Directory.Build.props')" />""", "net8.0")]
    [InlineData("""<Import Project="..\Directory.Build.props" Condition="HasTrailingSlash('shared/')" />""", "net8.0")]
    [InlineData("""<Import Project="..\Missing.props" Condition="Exists('..\Missing.props')" />""", "net9.0")]
    [InlineData("""<Import Project="$([MSBuild]::GetPathOfFileAbove('Shared.props', '$(MSBuildThisFileDirectory)'))" />""", "net10.0")]
    [InlineData("""<Import Project="$([MSBuild]::GetPathOfFileAbove('Shared.props'))" />""", "net10.0")]
    [InlineData("""<Import Project="$([MSBuild]::GetPathOfFileAbove('$(MSBuildThisFile)', '$(MSBuildThisFileDirectory)../'))" />""", "net8.0")]
    [InlineData("""<Import Project="$([MSBuild]::GetPathOfFileAbove('Shared.props', '$(MSBuildThisFileDirectory)..'))" />""", "net7.0")]
    [InlineData("""<Import Project="$([MSBuild]::GetDirectoryNameOfFileAbove('$(MSBuildThisFileDirectory)..', 'Shared.props'))\Shared.props" />""", "net7.0")]
    [InlineData("""<Import Project="..\..\outside\Outside.props" />""", "net9.0")]
    public void Evaluate_Import_LoadsExpectedFile(string import, string expectedTargetFramework)
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            ["Directory.Build.props"] = "<Project><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>",
            ["Shared.props"] = "<Project><PropertyGroup><TargetFramework>net7.0</TargetFramework></PropertyGroup></Project>",
            ["../outside/Outside.props"] = "<Project><PropertyGroup><TargetFramework>net6.0</TargetFramework></PropertyGroup></Project>",
            ["src/Shared.props"] = "<Project><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>",
            ["src/Directory.Build.props"] = $"<Project>{import}</Project>",
            [ProjectPath] = """<Project><ItemGroup><PackageReference Include="A" Version="1.0.0" /></ItemGroup></Project>""",
        };

        // Act
        var packages = Evaluate(fileSystem);

        // Assert
        Assert.Equal([new(expectedTargetFramework, A1)], packages);
    }

    [Fact]
    public void Evaluate_ItemCondition_UsesDirectoryOfItsOwnFile()
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            ["Directory.Build.props"] = """
                <Project>
                  <PropertyGroup><RootDirectory>$(MSBuildThisFileDirectory)</RootDirectory></PropertyGroup>
                  <ItemGroup Condition="'$(MSBuildThisFileDirectory)' == '$(RootDirectory)'"><PackageReference Include="A" Version="1.0.0" /></ItemGroup>
                </Project>
                """,
            [ProjectPath] = Project("net10.0", ""),
        };

        // Act
        var packages = Evaluate(fileSystem);

        // Assert
        Assert.Equal([new(Net100, A1)], packages);
    }

    [Theory]
    [InlineData("net8.0", "A")]
    [InlineData("net10.0", "B")]
    public void Evaluate_Choose_UsesFirstMatchingBranch(string targetFramework, string expectedPackage)
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            ["Directory.Build.targets"] = """
                <Project>
                  <Choose>
                    <When Condition="$(TargetFramework.StartsWith('net8'))"><ItemGroup><PackageReference Include="A" Version="1.0.0" /></ItemGroup></When>
                    <Otherwise><ItemGroup><PackageReference Include="B" Version="1.0.0" /></ItemGroup></Otherwise>
                  </Choose>
                </Project>
                """,
            [ProjectPath] = Project(targetFramework, ""),
        };

        // Act
        var packages = Evaluate(fileSystem);

        // Assert
        Assert.Equal([new(targetFramework, Package(expectedPackage, 1, 0, 0))], packages);
    }

    public static TheoryData<string, EvaluatedPackage[]> CentralVersionsFileData() => new()
    {
        { "<DirectoryPackagesPropsPath>$(MSBuildThisFileDirectory)eng/Versions.props</DirectoryPackagesPropsPath>", [new(Net100, A2)] },
        { "<ImportDirectoryPackagesProps>false</ImportDirectoryPackagesProps>", [] },
        { "", [new(Net100, A1)] },
    };

    [Theory]
    [MemberData(nameof(CentralVersionsFileData))]
    public void Evaluate_DirectoryBuildProps_SelectsCentralVersionsFile(string properties, EvaluatedPackage[] expected)
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            ["Directory.Build.props"] = $"<Project><PropertyGroup>{properties}</PropertyGroup></Project>",
            ["Directory.Packages.props"] = CentralVersions("""<PackageVersion Include="A" Version="1.0.0" />"""),
            ["eng/Versions.props"] = CentralVersions("""<PackageVersion Include="A" Version="2.0.0" />"""),
            [ProjectPath] = Project("net10.0", """<PackageReference Include="A" />"""),
        };

        // Act
        var packages = Evaluate(fileSystem);

        // Assert
        Assert.Equal(expected, packages);
    }

    [Fact]
    public void Evaluate_CentralVersionsAreDisabled_AreNotUsed()
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            ["Directory.Packages.props"] = """<Project><ItemGroup><PackageVersion Include="A" Version="1.0.0" /></ItemGroup></Project>""",
            [ProjectPath] = Project("net10.0", """<PackageReference Include="A" />"""),
        };

        // Act
        var packages = Evaluate(fileSystem);

        // Assert
        Assert.Empty(packages);
    }

    [Fact]
    public void Evaluate_ConditionOnFrameworkIdentifier_SelectsTargetFramework()
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            [ProjectPath] = Project(
                "net472;net10.0",
                """
                <PackageReference Include="A" Version="1.0.0" Condition="'$(TargetFrameworkIdentifier)' == '.NETFramework'" />
                <PackageReference Include="B" Version="1.0.0" Condition="'$(TargetFrameworkIdentifier)' == '.NETCoreApp' And '$(TargetFrameworkVersion)' == 'v10.0'" />
                <PackageReference Include="C" Version="1.0.0" Condition="'$(TargetFrameworkVersion)' == 'v4.7.2'" />
                """
            ),
        };

        // Act
        var packages = Evaluate(fileSystem);

        // Assert
        Assert.Equal([new("net472", A1), new("net472", C1), new(Net100, B1)], packages);
    }

    public static TheoryData<string, EvaluatedPackage[]> UncertainImportData() => new()
    {
        { "HasTrailingSlash('shared')", [new(Net100, A1), new(Net100, B1)] },
        { "'$(Configuration)' == 'Release'", [new(Net100, A1), new(Net100, B1)] },
        { "'$(Configuration)' == 'Other'", [new(Net100, A1)] },
        { "'$(Configuration)' != ''", [new(Net100, B1)] },
    };

    [Theory]
    [MemberData(nameof(UncertainImportData))]
    public void Evaluate_ImportThatMayNotApply_OnlyAddsPackages(string condition, EvaluatedPackage[] expected)
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            ["Directory.Build.targets"] = $"""<Project><Import Project="Shared.targets" Condition="{condition}" /></Project>""",
            ["Shared.targets"] = """<Project><ItemGroup><PackageReference Remove="A" /><PackageReference Include="B" Version="1.0.0" /></ItemGroup></Project>""",
            [ProjectPath] = Project("net10.0", """<PackageReference Include="A" Version="1.0.0" />"""),
        };

        // Act
        var packages = Evaluate(fileSystem);

        // Assert
        Assert.Equal(expected, packages);
    }

    [Theory]
    [InlineData("Debug")]
    [InlineData("Release")]
    public void Evaluate_PackageOfOneConfiguration_IsKept(string configuration)
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            [ProjectPath] = Project("net10.0", $"""<PackageReference Include="A" Version="1.0.0" Condition="'$(Configuration)' == '{configuration}'" />"""),
        };

        // Act
        var packages = Evaluate(fileSystem);

        // Assert
        Assert.Equal([new(Net100, A1)], packages);
    }

    [Theory]
    [InlineData("'$(OS)' == 'Windows_NT'", true)]
    [InlineData("!('$(OS)' == 'Windows_NT')", true)]
    [InlineData("$(OS.StartsWith('Windows'))", true)]
    [InlineData("Exists('$(ExternalDirectory)/Package.props')", true)]
    [InlineData("'$(TargetFramework)' == 'net8.0' And '$(OS)' == 'Windows_NT'", false)]
    [InlineData("'$(IsTestProject)' == 'true'", false)]
    [InlineData("'$(TargetFrameworkIdentifier)' == '.NETFramework'", false)]
    public void Evaluate_ConditionOnPropertySetOutsideRepository_KeepsPackage(string condition, bool isKept)
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            ["tests/Directory.Build.props"] = "<Project><PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup></Project>",
            [ProjectPath] = Project("net10.0", $"""<PackageReference Include="A" Version="1.0.0" Condition="{condition}" />"""),
        };

        // Act
        var packages = Evaluate(fileSystem);

        // Assert
        Assert.Equal(isKept ? [new(Net100, A1)] : [], packages);
    }

    [Theory]
    [InlineData("""<AVersion Condition="'$(OS)' == 'Windows_NT'">1.0.0</AVersion>""", 1)]
    [InlineData("""<AVersion Condition="!$(OS.StartsWith('Windows'))">1.0.0</AVersion>""", 1)]
    [InlineData("""<AVersion>1.0.0</AVersion><AVersion Condition="'$(OS)' == 'Windows_NT'">2.0.0</AVersion>""", 1, 2)]
    [InlineData("""<AVersion>2.0.0</AVersion><AVersion Condition="'$(OS)' != 'Windows_NT'">1.0.0</AVersion>""", 1, 2)]
    [InlineData("""<AVersion Condition="'$(OS)' != 'Windows_NT'">1.0.0</AVersion><AVersion Condition="'$(AVersion)' == ''">2.0.0</AVersion>""", 1, 2)]
    [InlineData("""<AVersion Condition="'$(OS)' == 'Windows_NT'">2.0.0</AVersion><AVersion Condition="'$(OS)' != 'Windows_NT'">1.0.0</AVersion>""", 1, 2)]
    [InlineData("""<AVersion Condition="'$(OS)' == 'Windows_NT'">1.0.0</AVersion><AVersion Condition="'$(OS)' == 'Unix'">2.0.0</AVersion>""", 1, 2)]
    [InlineData("""<AVersion>1.0.0</AVersion><AVersion Condition="'$(OS)' == 'Windows_NT'">2.0.0</AVersion><AVersion Condition="'$(OS)' == 'Unix'">3.0.0</AVersion>""", 1, 2, 3)]
    [InlineData("""<AVersion Condition="'$(OS)' == 'Windows_NT'">1.0.0</AVersion><AVersion>2.0.0</AVersion><AVersion Condition="HasTrailingSlash('shared')">3.0.0</AVersion>""", 2, 3)]
    [InlineData("""<AVersion Condition="'$(OS)' == 'Windows_NT'">2.0.0</AVersion><AVersion Condition="'$(AVersion)' == ''">1.0.0</AVersion>""", 1, 2)]
    [InlineData("""<AVersion>1.0.0</AVersion><IsWindows Condition="'$(OS)' == 'Windows_NT'">true</IsWindows><AVersion Condition="'$(IsWindows)' == 'true'">2.0.0</AVersion>""", 1, 2)]
    public void Evaluate_VersionPropertyWithUnknownCondition_KeepsEachPossibleVersion(string properties, params int[] expectedMajors)
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            ["Directory.Build.props"] = $"<Project><PropertyGroup>{properties}</PropertyGroup></Project>",
            [ProjectPath] = Project("net10.0", """<PackageReference Include="A" Version="$(AVersion)" />"""),
        };

        // Act
        var packages = EvaluatePossiblePackages(fileSystem);

        // Assert
        Assert.Equal(expectedMajors.Select(x => Package("A", x, 0, 0)), packages);
    }

    [Theory]
    [InlineData("""<PropertyGroup><AVersion>2.0.0</AVersion></PropertyGroup><PropertyGroup Condition="'$(OS)' != 'Windows_NT'"><AVersion>1.0.0</AVersion></PropertyGroup>""", 1, 2)]
    [InlineData("""<Import Project="A1.props" /><PropertyGroup Condition="'$(Legacy)' != 'true'"><AVersion Condition="'$(OS)' == 'Windows_NT'">2.0.0</AVersion></PropertyGroup>""", 1, 2)]
    [InlineData("""<Import Project="A1.props" /><PropertyGroup Condition="'$(OS)' == 'Windows_NT'"><AVersion Condition="'$(OS)' != 'Unix'">2.0.0</AVersion></PropertyGroup>""", 1, 2)]
    [InlineData("""<PropertyGroup><AVersion>1.0.0</AVersion></PropertyGroup><Import Project="A2.props" Condition="'$(OS)' == 'Windows_NT'" />""", 1, 2)]
    [InlineData("""<PropertyGroup><AVersion>1.0.0</AVersion></PropertyGroup><Import Project="A2.props" Condition="'$(OS)' != 'Windows_NT'" />""", 2, 1)]
    [InlineData("""<Import Project="A2.props" Condition="'$(OS)' == 'Windows_NT'" /><Import Project="A2.props" Condition="'$(OS)' != 'Windows_NT'" />""", 2)]
    [InlineData("""<PropertyGroup><AVersion>1.0.0</AVersion></PropertyGroup><Import Project="A2.props" Condition="'$(Configuration)' == 'Debug'" />""", 1, 2)]
    [InlineData("""<Choose><When Condition="'$(OS)' == 'Windows_NT'"><Import Project="A2.props" /></When><Otherwise><Import Project="A1.props" /></Otherwise></Choose>""", 1, 2)]
    [InlineData("""<Choose><When Condition="'$(OS)' != 'Windows_NT'"><Import Project="A1.props" /></When><Otherwise><Import Project="A2.props" /></Otherwise></Choose>""", 1, 2)]
    [InlineData("""<Choose><When Condition="HasTrailingSlash('shared')"><Import Project="A2.props" /></When><Otherwise><Import Project="A1.props" /></Otherwise></Choose>""", 2, 1)]
    [InlineData("""<Choose><When Condition="'$(OS)' == 'Windows_NT'"><Import Project="A1.props" /></When><When Condition="'$(OS)' == 'Unix'"><Import Project="A2.props" /></When></Choose>""", 2, 1)]
    [InlineData("""<PropertyGroup Condition="HasTrailingSlash('shared')"><AVersion>1.0.0</AVersion><AVersion>2.0.0</AVersion></PropertyGroup>""", 2)]
    [InlineData("""<ImportGroup Condition="HasTrailingSlash('shared')"><Import Project="A1.props" /><Import Project="A2.props" /></ImportGroup>""", 1, 2)]
    [InlineData("""<Import Project="A1.props" /><Choose><When Condition="HasTrailingSlash('shared')"><Choose><Otherwise><Import Project="A2.props" /></Otherwise></Choose></When></Choose>""", 1, 2)]
    public void Evaluate_VersionPropertyInUnknownContainer_KeepsEachPossibleVersion(string elements, params int[] expectedMajors)
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            ["A1.props"] = "<Project><PropertyGroup><AVersion>1.0.0</AVersion></PropertyGroup></Project>",
            ["A2.props"] = "<Project><PropertyGroup><AVersion>2.0.0</AVersion></PropertyGroup></Project>",
            ["Directory.Build.props"] = $"<Project>{elements}</Project>",
            [ProjectPath] = Project("net10.0", """<PackageReference Include="A" Version="$(AVersion)" />"""),
        };

        // Act
        var packages = EvaluatePossiblePackages(fileSystem);

        // Assert
        Assert.Equal(expectedMajors.Select(x => Package("A", x, 0, 0)), packages);
    }

    [Theory]
    [InlineData("""<TargetFrameworks>net10.0</TargetFrameworks><TargetFrameworks Condition="'$(OS)' == 'Windows_NT'">$(TargetFrameworks);net8.0</TargetFrameworks>""")]
    [InlineData("""<TargetFrameworks>net10.0</TargetFrameworks><TargetFrameworks Condition="'$(OS)' == 'Windows_NT'">net8.0</TargetFrameworks>""")]
    [InlineData("""<TargetFrameworks>net10.0;net8.0</TargetFrameworks><TargetFrameworks Condition="'$(OS)' == 'Windows_NT'">net10.0</TargetFrameworks>""")]
    [InlineData("""<TargetFrameworks>net10.0;net8.0</TargetFrameworks><TargetFrameworks Condition="'$(OS)' != 'Windows_NT'">net10.0</TargetFrameworks>""")]
    [InlineData("""<TargetFrameworks Condition="'$(OS)' == 'Windows_NT'">net8.0</TargetFrameworks><TargetFrameworks Condition="'$(TargetFrameworks)' == ''">net10.0</TargetFrameworks>""")]
    [InlineData("""<TargetFrameworks Condition="'$(OS)' != 'Windows_NT'">net10.0</TargetFrameworks><TargetFrameworks Condition="'$(TargetFrameworks)' == ''">net8.0</TargetFrameworks>""")]
    [InlineData("""<TargetFramework>net10.0</TargetFramework><TargetFramework Condition="'$(OS)' == 'Windows_NT'">net8.0</TargetFramework>""")]
    [InlineData("""<TargetFramework>net10.0</TargetFramework><TargetFrameworks Condition="'$(OS)' == 'Windows_NT'">net8.0</TargetFrameworks>""")]
    [InlineData("""<TargetFrameworks Condition="'$(OS)' == 'Windows_NT'">net8.0</TargetFrameworks><TargetFramework>net10.0</TargetFramework>""")]
    [InlineData("""<TargetFrameworks>net10.0;net8.0</TargetFrameworks><Flag Condition="'$(OS)' == 'Windows_NT'">1</Flag><TargetFrameworks Condition="'$(Flag)' == '1'">net10.0</TargetFrameworks>""")]
    public void Evaluate_TargetFrameworksWithUnknownCondition_EvaluatesEachPossibleOne(string properties)
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            [ProjectPath] = $"""<Project><PropertyGroup>{properties}</PropertyGroup><ItemGroup><PackageReference Include="A" Version="1.0.0" /></ItemGroup></Project>""",
        };

        // Act
        var packages = Evaluate(fileSystem);

        // Assert
        Assert.Equal([new(Net100, A1), new(Net80, A1)], packages);
    }

    [Theory]
    [InlineData("""<PackageReference Include="A" Version="1.0.0" /><PackageReference Remove="A" Condition="'$(OS)' != 'Windows_NT'" />""", 1)]
    [InlineData("""<PackageReference Include="A" Version="1.0.0" Condition="'$(OS)' != 'Windows_NT'" /><PackageReference Include="A" Version="2.0.0" Condition="'$(OS)' == 'Windows_NT'" />""", 1, 2)]
    [InlineData("""<PackageReference Include="A"><Version Condition="'$(OS)' == 'Windows_NT'">1.0.0</Version></PackageReference>""", 1)]
    [InlineData("""<PackageReference Include="A" Condition="'$(OS)' == 'Windows_NT'"><Version Condition="'$(OS)' != 'Unix'">1.0.0</Version></PackageReference>""", 1)]
    [InlineData("""<PackageReference Include="A" Version="1.0.0"><Version Condition="'$(OS)' == 'Windows_NT'">2.0.0</Version></PackageReference>""", 1, 2)]
    [InlineData("""<PackageReference Include="A" Version="1.0.0"><Version Condition="'$(OS)' != 'Windows_NT'">2.0.0</Version></PackageReference>""", 2, 1)]
    [InlineData("""<PackageReference Include="A" Version="1.0.0" /><PackageReference Update="A"><Version Condition="'$(OS)' == 'Windows_NT'">2.0.0</Version></PackageReference>""", 1, 2)]
    [InlineData("""<PackageReference Include="A" Version="1.0.0" /><PackageReference Update="A"><Version Condition="'$(OS)' != 'Windows_NT'">2.0.0</Version></PackageReference>""", 2, 1)]
    public void Evaluate_ItemWithUnknownCondition_KeepsEachPossibleVersion(string items, params int[] expectedMajors)
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem { [ProjectPath] = Project("net10.0", items) };

        // Act
        var packages = EvaluatePossiblePackages(fileSystem);

        // Assert
        Assert.Equal(expectedMajors.Select(x => Package("A", x, 0, 0)), packages);
    }

    [Fact]
    public void Evaluate_PackageReplacedUnderUnknownCondition_KeepsBothVersions()
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            [ProjectPath] = """
                <Project>
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup><PackageReference Include="A" Version="1.0.0" /></ItemGroup>
                  <ItemGroup Condition="'$(OS)' == 'Windows_NT'">
                    <PackageReference Remove="A" />
                    <PackageReference Include="A" Version="2.0.0" />
                  </ItemGroup>
                </Project>
                """,
        };

        // Act
        var packages = EvaluatePossiblePackages(fileSystem);

        // Assert
        Assert.Equal([Package("A", 1, 0, 0), Package("A", 2, 0, 0)], packages);
    }

    [Fact]
    public void Evaluate_ConditionOnTargetFrameworksThatNoFileSets_IsKnown()
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            [ProjectPath] = """
                <Project>
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup><PackageReference Include="A" Version="1.0.0" Condition="'$(TargetFrameworks)' != ''" /></ItemGroup>
                </Project>
                """,
        };

        // Act
        var packages = Evaluate(fileSystem);

        // Assert
        Assert.Empty(packages);
    }

    [Fact]
    public void Evaluate_ChooseWithUnknownCondition_DoesNotMixBranches()
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            ["Directory.Build.props"] = """
                <Project>
                  <Choose>
                    <When Condition="'$(OS)' == 'Windows_NT'" />
                    <Otherwise><PropertyGroup><AVersion>1.0.0</AVersion></PropertyGroup></Otherwise>
                  </Choose>
                  <PropertyGroup><AVersion Condition="'$(AVersion)' == ''">2.0.0</AVersion></PropertyGroup>
                </Project>
                """,
            [ProjectPath] = Project("net10.0", """<PackageReference Include="A" Version="$(AVersion)" />"""),
        };

        // Act
        var packages = EvaluatePossiblePackages(fileSystem);

        // Assert
        Assert.Equal([Package("A", 1, 0, 0), Package("A", 2, 0, 0)], packages);
    }

    [Fact]
    public void Evaluate_OnlyTargetFrameworkHasUnknownCondition_EvaluatesConfiguredOnesToo()
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            [ProjectPath] = """
                <Project>
                  <PropertyGroup><TargetFramework Condition="'$(OS)' == 'Windows_NT'">net8.0</TargetFramework></PropertyGroup>
                  <ItemGroup><PackageReference Include="A" Version="1.0.0" /></ItemGroup>
                </Project>
                """,
        };

        // Act
        var packages = Evaluate(fileSystem);

        // Assert
        Assert.Equal([new("net9.0", A1), new(Net80, A1)], packages);
    }

    [Theory]
    [InlineData("""<Import Project="Windows.props" Condition="'$(OS)' == 'Windows_NT'" /><Import Project="Mac.props" Condition="$([MSBuild]::IsOSPlatform('OSX'))" />""")]
    [InlineData("""<ImportGroup Condition="'$(OS)' == 'Windows_NT'"><Import Project="Windows.props" /><Import Project="Mac.props" /></ImportGroup>""")]
    [InlineData("""<Import Project="Windows.props" Condition="'$(OS)' == 'Windows_NT'" /><PropertyGroup Condition="'$(OS)' == 'OSX'"><TargetFrameworks>net9.0</TargetFrameworks></PropertyGroup>""")]
    [InlineData("""<Import Project="Windows.props" Condition="'$(OS)' == 'Windows_NT'" /><PropertyGroup><TargetFrameworks Condition="'$(OS)' == 'OSX'">net9.0</TargetFrameworks></PropertyGroup>""")]
    public void Evaluate_TargetFrameworksInContainerWithUnknownCondition_AreAdded(string elements)
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            ["src/App/Windows.props"] = "<Project><PropertyGroup><TargetFrameworks>net8.0</TargetFrameworks></PropertyGroup></Project>",
            ["src/App/Mac.props"] = "<Project><PropertyGroup><TargetFrameworks>net9.0</TargetFrameworks></PropertyGroup></Project>",
            [ProjectPath] = $"""
                <Project>
                  <PropertyGroup><TargetFrameworks>net10.0</TargetFrameworks></PropertyGroup>
                  {elements}
                  <ItemGroup><PackageReference Include="A" Version="1.0.0" /></ItemGroup>
                </Project>
                """,
        };

        // Act
        var packages = Evaluate(fileSystem);

        // Assert
        Assert.Equal([new(Net100, A1), new(Net80, A1), new("net9.0", A1)], packages);
    }

    [Fact]
    public void Evaluate_PinnedPackageReferencedUnderUnknownCondition_IsReferenced()
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            ["Directory.Build.props"] = "<Project><PropertyGroup><CentralPackageTransitivePinningEnabled>true</CentralPackageTransitivePinningEnabled></PropertyGroup></Project>",
            ["Directory.Packages.props"] = CentralVersions("""<PackageVersion Include="A" Version="1.0.0" />"""),
            [ProjectPath] = Project("net10.0", """<PackageReference Include="A" Condition="'$(OS)' == 'Windows_NT'" />"""),
        };

        // Act
        var packages = Evaluate(fileSystem);

        // Assert
        Assert.Equal([new(Net100, A1, IsReferenced: true)], packages);
    }

    [Theory]
    [InlineData("""<ManagePackageVersionsCentrally Condition="'$(OS)' == 'Windows_NT'">false</ManagePackageVersionsCentrally>""", "", 1)]
    [InlineData("""<ImportDirectoryPackagesProps Condition="'$(OS)' == 'Windows_NT'">false</ImportDirectoryPackagesProps>""", "", 1)]
    [InlineData("", """<VersionOverride Condition="'$(OS)' == 'Windows_NT'">2.0.0</VersionOverride>""", 1, 2)]
    public void Evaluate_CentralVersionWithUnknownCondition_KeepsCentralVersion(string projectProperties, string metadata, params int[] expectedMajors)
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            ["Directory.Build.props"] = $"<Project><PropertyGroup>{projectProperties}</PropertyGroup></Project>",
            ["Directory.Packages.props"] = CentralVersions("""<PackageVersion Include="A" Version="1.0.0" />"""),
            [ProjectPath] = Project("net10.0", $"""<PackageReference Include="A">{metadata}</PackageReference>"""),
        };

        // Act
        var packages = EvaluatePossiblePackages(fileSystem);

        // Assert
        Assert.Equal(expectedMajors.Select(x => Package("A", x, 0, 0)), packages);
    }

    [Theory]
    [InlineData("<Choose><When Condition=\"HasTrailingSlash('shared')\"><PropertyGroup><UseA>false</UseA></PropertyGroup></When><Otherwise><PropertyGroup><UseA>true</UseA></PropertyGroup></Otherwise></Choose>", true)]
    [InlineData("<PropertyGroup><UseA>false</UseA></PropertyGroup><PropertyGroup Condition=\"HasTrailingSlash('shared')\"><UseA>true</UseA></PropertyGroup>", true)]
    [InlineData("<PropertyGroup Condition=\"'$(Configuration)' == 'Release'\"><UseA>true</UseA></PropertyGroup>", true)]
    [InlineData("<PropertyGroup><UseA Condition=\"HasTrailingSlash('shared')\">true</UseA><UseB>$(UseA)</UseB><UseA>$(UseB)</UseA></PropertyGroup>", true)]
    [InlineData("<PropertyGroup><UseA Condition=\"HasTrailingSlash('shared')\">true</UseA><UseA>false</UseA></PropertyGroup>", false)]
    [InlineData("<PropertyGroup><UseA>false</UseA><UseA Condition=\"HasTrailingSlash('shared')\">false</UseA></PropertyGroup>", false)]
    public void Evaluate_PropertyThatMayDiffer_KeepsPackagesThatDependOnIt(string properties, bool isKept)
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            ["Directory.Build.props"] = $"<Project>{properties}</Project>",
            [ProjectPath] = Project("net10.0", """<PackageReference Include="A" Version="1.0.0" Condition="'$(UseA)' == 'true'" />"""),
        };

        // Act
        var packages = Evaluate(fileSystem);

        // Assert
        Assert.Equal(isKept ? [new(Net100, A1)] : [], packages);
    }

    [Fact]
    public void Evaluate_ChooseWithUnsupportedCondition_KeepsPackagesOfPossibleBranches()
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            [ProjectPath] = """
                <Project>
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <Choose>
                    <When Condition="HasTrailingSlash('shared/')"><ItemGroup><PackageReference Include="A" Version="1.0.0" /></ItemGroup></When>
                    <Otherwise><ItemGroup><PackageReference Include="B" Version="1.0.0" /></ItemGroup></Otherwise>
                  </Choose>
                </Project>
                """,
        };

        // Act
        var packages = Evaluate(fileSystem);

        // Assert
        Assert.Equal([new(Net100, A1), new(Net100, B1)], packages);
    }

    public static TheoryData<string, string, Package[]> UncertainUpdatesData() => new()
    {
        { """<PackageReference Include="A" Version="1.0.0" />""", """<PackageReference Update="A" Version="2.0.0" />""", [A1, A2] },
        { """<PackageReference Include="A" VersionOverride="1.0.0" />""", """<PackageReference Update="A" Version="2.0.0" />""", [A1] },
        { """<PackageReference Include="A" Version="1.0.0" />""", """<PackageReference Update="A" VersionOverride="2.0.0" />""", [A1, A2] },
    };

    [Theory]
    [MemberData(nameof(UncertainUpdatesData))]
    public void Evaluate_UncertainUpdate_KeepsPossibleVersions(string initial, string update, Package[] expected)
    {
        var fileSystem = new InMemoryFileSystem
        {
            ["Directory.Build.targets"] = """<Project><Import Project="Shared.targets" Condition="'$(Configuration)' == 'Release'" /></Project>""",
            ["Shared.targets"] = $"<Project><ItemGroup>{update}</ItemGroup></Project>",
            [ProjectPath] = Project("net10.0", initial),
        };

        Assert.Equal(expected, EvaluatePossiblePackages(fileSystem));
    }

    [Fact]
    public void Evaluate_ConfigurationDependentUpdate_KeepsBothVersions()
    {
        var fileSystem = new InMemoryFileSystem
        {
            [ProjectPath] = Project("net10.0", """
                <PackageReference Include="A" Version="1.0.0" />
                <PackageReference Update="A" Version="2.0.0" Condition="'$(Configuration)' == 'Release'" />
                """),
        };

        Assert.Equal([A1, A2], EvaluatePossiblePackages(fileSystem));
    }

    [Fact]
    public void Evaluate_UncertainVersionOverride_ResistsLaterVersionUpdate()
    {
        var fileSystem = new InMemoryFileSystem
        {
            [ProjectPath] = Project("net10.0", """
                <PackageReference Include="A" Version="1.0.0" />
                <PackageReference Update="A" VersionOverride="2.0.0" Condition="'$(Configuration)' == 'Release'" />
                <PackageReference Update="A" Version="10.0.0" />
                """),
        };

        Assert.Equal([A10, A2], EvaluatePossiblePackages(fileSystem));
    }

    [Fact]
    public void Evaluate_UncertainCentralUpdate_KeepsBothVersions()
    {
        var fileSystem = new InMemoryFileSystem
        {
            ["Directory.Packages.props"] = CentralVersions("""
                <PackageVersion Include="A" Version="1.0.0" />
                <PackageVersion Update="A" Version="2.0.0" Condition="'$(Configuration)' == 'Release'" />
                """),
            [ProjectPath] = Project("net10.0", """<PackageReference Include="A" />"""),
        };

        Assert.Equal([A1, A2], EvaluatePossiblePackages(fileSystem));
    }

    [Theory]
    [InlineData("""<PackageReference Update="A" Version="10.0.0" />""", 10)]
    [InlineData("""<PackageReference Remove="A" /><PackageReference Include="A" Version="10.0.0" />""", 10)]
    public void Evaluate_AfterUncertainUpdate_CertainOperationsReplaceAlternatives(string subsequent, int expectedMajor)
    {
        var fileSystem = new InMemoryFileSystem
        {
            [ProjectPath] = Project("net10.0", $"""
                <PackageReference Include="A" Version="1.0.0" />
                <PackageReference Update="A" Version="2.0.0" Condition="'$(Configuration)' == 'Release'" />
                {subsequent}
                """),
        };

        Assert.Equal([Package("A", expectedMajor, 0, 0)], EvaluatePossiblePackages(fileSystem));
    }

    private static IEnumerable<Package> EvaluatePossiblePackages(InMemoryFileSystem fileSystem)
    {
        var evaluator = new ProjectEvaluator(fileSystem, NullLogger<ProjectEvaluator>.Instance, InMemoryFileSystem.RepositoryPath);
        var project = Assert.Single(evaluator.Evaluate(ProjectPath, []));
        return Assert.Single(project.Packages.Values).PossiblePackages.Select(x => new Package(x.Name, x.Version));
    }

    [Fact]
    public void Evaluate_PropertyGroupCondition_IsEvaluatedBeforeProperties()
    {
        var fileSystem = new InMemoryFileSystem
        {
            [ProjectPath] = """
                <Project>
                  <PropertyGroup Condition="'$(First)' == ''">
                    <First>set</First>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                  <ItemGroup><PackageReference Include="A" Version="1.0.0" /></ItemGroup>
                </Project>
                """,
        };

        Assert.Equal([new(Net100, A1)], Evaluate(fileSystem));
    }

    [Theory]
    [InlineData("""<PackageReference Include="A" Version="1.0.0" PrivateAssets="all" />""", true)]
    [InlineData("""<PackageReference Include="A" Version="1.0.0" PrivateAssets="$(Visibility)" />""", true)]
    [InlineData("""<PackageReference Include="A" Version="1.0.0" PrivateAssets="all" /><PackageReference Update="A" PrivateAssets="none" />""", false)]
    [InlineData("""<PackageReference Include="A" Version="1.0.0" PrivateAssets="all" /><PackageReference Update="A" Version="2.0.0" />""", true)]
    [InlineData("""<PackageReference Include="A" Version="1.0.0"><PrivateAssets Condition="'$(TargetFramework)' == 'net8.0'">all</PrivateAssets></PackageReference>""", false)]
    [InlineData("""<GlobalPackageReference Include="A" Version="1.0.0" />""", true)]
    public void Evaluate_PrivateAssets_UsesLastValue(string items, bool expected)
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            ["Directory.Build.props"] = "<Project><PropertyGroup><Visibility>all</Visibility></PropertyGroup></Project>",
            [ProjectPath] = Project("net10.0", items),
        };

        // Act
        var projects = EvaluateProjects(fileSystem);

        // Assert
        Assert.Equal(expected, Assert.Single(Assert.Single(projects).Packages.Values).IsPrivate);
    }

    [Theory]
    [InlineData("""<ProjectReference Include="..\Core\Core.csproj" />""", new[] { "src/Core/Core.csproj" })]
    [InlineData("""<ProjectReference Include="..\Core\Core.csproj;../Library/Library.csproj" />""", new[] { "src/Core/Core.csproj", "src/Library/Library.csproj" })]
    [InlineData("""<ProjectReference Include="..\*\*.csproj" Exclude="..\App\*.csproj" />""", new[] { "src/Core/Core.csproj", "src/Library/Library.csproj" })]
    [InlineData("""<ProjectReference Include="..\**\Core.csproj" />""", new[] { "src/Core/Core.csproj" })]
    [InlineData("""<ProjectReference Include="..\*\*.csproj" /><ProjectReference Remove="..\App\App.csproj;..\Core\Core.csproj" />""", new[] { "src/Library/Library.csproj" })]
    [InlineData("""<ProjectReference Include="..\Core\Core.csproj" /><ProjectReference Update="..\Core\Core.csproj" ReferenceOutputAssembly="false" />""", new string[0])]
    [InlineData("""<ProjectReference Include="..\Core\Core.csproj" ReferenceOutputAssembly="$(IsEnabled)" />""", new string[0])]
    [InlineData("""<ProjectReference Include="..\..\..\Outside.csproj" />""", new string[0])]
    [InlineData("""<ProjectReference Include="..\Missing\*.csproj" />""", new string[0])]
    [InlineData("""<ProjectReference Include="..\FSharp\*.fsproj" />""", new[] { "src/FSharp/FSharp.fsproj" })]
    public void Evaluate_ProjectReferences_AreAppliedLikeInMsBuild(string items, string[] expected)
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            ["Directory.Build.props"] = "<Project><PropertyGroup><IsEnabled>false</IsEnabled></PropertyGroup></Project>",
            ["../Outside.csproj"] = Project("net10.0", ""),
            ["src/Core/Core.csproj"] = Project("net10.0", ""),
            ["src/Library/Library.csproj"] = Project("net10.0", ""),
            ["src/FSharp/FSharp.fsproj"] = Project("net10.0", ""),
            [ProjectPath] = Project("net10.0", items),
        };

        // Act
        var projects = EvaluateProjects(fileSystem);

        // Assert
        Assert.Equal(expected, Assert.Single(projects).ProjectReferences.Select(x => x.ProjectPath));
    }

    [Theory]
    [InlineData("""<ProjectReference Include="..\Core\Core.csproj" /><ProjectReference Include="..\Core\Core.csproj" PrivateAssets="all" />""", false)] // NuGet uses the first one
    [InlineData("""<ProjectReference Include="..\Core\Core.csproj" PrivateAssets="all" /><ProjectReference Include="..\Core\Core.csproj" />""", true)]
    [InlineData("""<ProjectReference Include="..\Core\Core.csproj" PrivateAssets="all" Condition="'$(Configuration)' == 'Debug'" /><ProjectReference Include="..\Core\Core.csproj" />""", false)]
    [InlineData("""<ProjectReference Include="..\Core\Core.csproj" /><ProjectReference Include="..\Core\Core.csproj" ReferenceOutputAssembly="false" Condition="'$(Configuration)' == 'Release'" />""", false)]
    [InlineData("""<ProjectReference Include="..\Core\Core.csproj" ReferenceOutputAssembly="false" /><ProjectReference Include="..\Core\Core.csproj" PrivateAssets="all" />""", true)]
    [InlineData("""<ProjectReference Include="..\Core\Core.csproj" PrivateAssets="all" Condition="'$(OS)' != 'Windows_NT'" /><ProjectReference Include="..\Core\Core.csproj" />""", false)]
    [InlineData("""<ProjectReference Include="..\Core\Core.csproj" PrivateAssets="$(Visibility)" />""", false)]
    [InlineData("""<ProjectReference Include="..\Core\Core.csproj" ReferenceOutputAssembly="$(IsBuildOrderOnly)" />""", false)]
    public void Evaluate_ProjectReferenceDiffersByItemOrConfiguration_IsPrivateOnlyWhenNuGetAlwaysHidesIt(string items, bool isPrivate)
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            ["Directory.Build.props"] = """
                <Project>
                  <PropertyGroup Condition="'$(Configuration)' == 'Debug'">
                    <Visibility>all</Visibility>
                    <IsBuildOrderOnly>false</IsBuildOrderOnly>
                  </PropertyGroup>
                </Project>
                """,
            ["src/Core/Core.csproj"] = Project("net10.0", ""),
            [ProjectPath] = Project("net10.0", items),
        };

        // Act
        var projects = EvaluateProjects(fileSystem);

        // Assert
        Assert.Equal([new ProjectReference("src/Core/Core.csproj", isPrivate, IsBuildOnly: false)], Assert.Single(projects).ProjectReferences);
    }

    [Theory]
    [InlineData("""<PackageReference Include="A" Version="1.0.0" PrivateAssets="$(Visibility)" />""")]
    [InlineData("""<PackageReference Include="A" Version="1.0.0"><PrivateAssets Condition="'$(Visibility)' == 'all'">all</PrivateAssets></PackageReference>""")]
    public void Evaluate_PrivateAssetsFromPropertyOfOneConfiguration_IsNotPrivate(string packageReference)
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            ["Directory.Build.props"] = """<Project><PropertyGroup><Visibility Condition="'$(Configuration)' == 'Debug'">all</Visibility></PropertyGroup></Project>""",
            [ProjectPath] = Project("net10.0", packageReference),
        };

        // Act
        var projects = EvaluateProjects(fileSystem);

        // Assert
        Assert.False(Assert.Single(Assert.Single(projects).Packages.Values).IsPrivate);
    }

    [Fact]
    public void Evaluate_ProjectReferenceInImportedFile_UsesDirectoryOfThatFile()
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            ["Directory.Build.props"] = """<Project><ItemGroup><ProjectReference Include="$(MSBuildThisFileDirectory)Shared/Shared.csproj" /></ItemGroup></Project>""",
            ["Shared/Shared.csproj"] = Project("net10.0", ""),
            [ProjectPath] = Project("net10.0", ""),
        };

        // Act
        var projects = EvaluateProjects(fileSystem);

        // Assert
        Assert.Equal(["Shared/Shared.csproj"], Assert.Single(projects).ProjectReferences.Select(x => x.ProjectPath));
    }

    internal static string Project(
        string targetFrameworks,
        string items
    ) => $"<Project><PropertyGroup><TargetFrameworks>{targetFrameworks}</TargetFrameworks></PropertyGroup><ItemGroup>{items}</ItemGroup></Project>";

    internal static string CentralVersions(
        string items
    ) => $"<Project><PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup><ItemGroup>{items}</ItemGroup></Project>";

    private static IReadOnlyCollection<EvaluatedProject> EvaluateProjects(InMemoryFileSystem fileSystem) => new ProjectEvaluator(
        fileSystem, NullLogger<ProjectEvaluator>.Instance, InMemoryFileSystem.RepositoryPath
    ).Evaluate(ProjectPath, [new NugetTargetFramework("net9.0")]);

    private static IEnumerable<EvaluatedPackage> Evaluate(InMemoryFileSystem fileSystem) => EvaluateProjects(fileSystem)
        .SelectMany(x => x.Packages.Values.Select(package => new EvaluatedPackage(
            x.Context.TargetFramework,
            new Package(package.Name, package.Version),
            package.IsReferenced,
            HasDeclaration: package.Declaration is not null
        )));

    public sealed record EvaluatedPackage(
        string TargetFramework,
        Package Package,
        bool IsReferenced = true,
        bool HasDeclaration = true
    );
}
