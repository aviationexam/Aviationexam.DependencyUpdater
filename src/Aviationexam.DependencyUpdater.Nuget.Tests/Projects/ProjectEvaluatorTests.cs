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
    public void Evaluate_UpdatedCentralVersion_IsNotEditable()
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
        Assert.Equal([new(Net80, A8, IsEditable: false), new(Net100, A10)], packages);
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
        var packages = Evaluate(fileSystem);

        // Assert
        Assert.Equal([new(Net100, A2, IsEditable: false)], packages);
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
        { """<PackageReference Include="$(PackageName)" Version="1.0.0" />""", [new(Net100, Package("Named", 1, 0, 0))] },
        { """<PackageReference Include="A" Version="1.0.0" /><PackageReference Include="A" Version="2.0.0" />""", [new(Net100, A1)] },
        { """<GlobalPackageReference Include="A" Version="1.0.0" />""", [new(Net100, A1)] },
        { """<PackageReference Include="A" Version="1.0.0" Condition="Unsupported('x')" />""", [new(Net100, A1)] },
        { """<PackageReference Include="A" Version="1.0.0" /><PackageReference Remove="A" Condition="Unsupported('x')" />""", [new(Net100, A1)] },
        { """<PackageReference Include="A"><Version>1.0.0</Version><Version Condition="'$(TargetFramework)' == 'net8.0'">2.0.0</Version></PackageReference>""", [new(Net100, A1, IsEditable: false)] },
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
    public void Evaluate_ProjectReferences_AreAppliedLikeInMsBuild(string items, string[] expected)
    {
        // Arrange
        var fileSystem = new InMemoryFileSystem
        {
            ["Directory.Build.props"] = "<Project><PropertyGroup><IsEnabled>false</IsEnabled></PropertyGroup></Project>",
            ["../Outside.csproj"] = Project("net10.0", ""),
            ["src/Core/Core.csproj"] = Project("net10.0", ""),
            ["src/Library/Library.csproj"] = Project("net10.0", ""),
            [ProjectPath] = Project("net10.0", items),
        };

        // Act
        var projects = EvaluateProjects(fileSystem);

        // Assert
        Assert.Equal(expected, Assert.Single(projects).ProjectReferences.Select(x => x.ProjectPath));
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

    internal static string Project(string targetFrameworks, string items) =>
        $"<Project><PropertyGroup><TargetFrameworks>{targetFrameworks}</TargetFrameworks></PropertyGroup><ItemGroup>{items}</ItemGroup></Project>";

    internal static string CentralVersions(string items) =>
        $"<Project><PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup><ItemGroup>{items}</ItemGroup></Project>";

    private static IReadOnlyCollection<EvaluatedProject> EvaluateProjects(InMemoryFileSystem fileSystem) => new ProjectEvaluator(
        fileSystem, NullLogger<ProjectEvaluator>.Instance, InMemoryFileSystem.RepositoryPath
    ).Evaluate(ProjectPath, [new NugetTargetFramework("net9.0")]);

    private static IEnumerable<EvaluatedPackage> Evaluate(InMemoryFileSystem fileSystem) => EvaluateProjects(fileSystem)
        .SelectMany(x => x.Packages.Values.Select(package => new EvaluatedPackage(
            x.Context.TargetFramework,
            new Package(package.Name, package.Version),
            package.IsReferenced,
            IsEditable: package.Declaration is not null
        )));

    public sealed record EvaluatedPackage(
        string TargetFramework,
        Package Package,
        bool IsReferenced = true,
        bool IsEditable = true
    );
}
