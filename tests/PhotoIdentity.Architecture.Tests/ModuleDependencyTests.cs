using System.Xml.Linq;
using Xunit;

namespace PhotoIdentity.Architecture.Tests;

/// <summary>
/// Enforces the module rules of ADR-0014 against the project files. Each extracted module adds one row to
/// <see cref="AllowedReferences"/>; a new reference between modules needs a new ADR.
/// </summary>
public sealed class ModuleDependencyTests
{
    public static TheoryData<string, string[]> AllowedReferences => new()
    {
        { "Core", [] },
        { "Web", [] },
        { "Captioning", ["Core"] },
        { "Catalog", ["Core"] },
        { "Collections", ["Core", "Catalog", "Faces"] },
        { "Faces", ["Core"] },
        { "Video", ["Core", "Catalog"] },
        { "VideoProcessing", BelowHostLibraries },
        { "Cli", [.. BelowHostLibraries, "Worker", "VideoProcessing"] },
        { "Api", [.. BelowHostLibraries, "Worker", "VideoProcessing", "Web"] },
    };

    private static string[] BelowHostLibraries =>
    [
        "Core", "Captioning", "Catalog", "Collections", "Faces", "Video", "Persistence.Postgres", "Recognition.Onnx",
        "Imaging.OpenCv", "Source.Local", "Source.OneDriveSync", "Transfer.Bundles",
    ];

    public static TheoryData<string> Modules => new() { "Core", "Captioning", "Catalog", "Collections", "Faces", "Video" };

    [Theory]
    [MemberData(nameof(AllowedReferences))]
    public void Project_references_only_the_projects_allowed_by_the_ADR(string project, string[] allowed)
    {
        Assert.Empty(DisallowedProjectReferences(LoadProject(project), allowed));
    }

    [Theory]
    [MemberData(nameof(Modules))]
    public void Module_uses_the_plain_SDK_and_no_packages_or_frameworks(string module)
    {
        Assert.Empty(ExternalDependencies(LoadProject(module)));
    }

    [Fact]
    public void Checks_report_forbidden_dependencies()
    {
        XDocument project = XDocument.Parse(
            """
            <Project Sdk="Microsoft.NET.Sdk.Web">
              <ItemGroup>
                <PackageReference Include="Npgsql" />
                <FrameworkReference Include="Microsoft.AspNetCore.App" />
                <ProjectReference Include="../PhotoIdentity.Core/PhotoIdentity.Core.csproj" />
                <ProjectReference Include="..\PhotoIdentity.Persistence.Postgres\PhotoIdentity.Persistence.Postgres.csproj" />
              </ItemGroup>
            </Project>
            """);

        Assert.Equal(["Persistence.Postgres"], DisallowedProjectReferences(project, ["Core"]));
        Assert.Equal(
            ["Microsoft.NET.Sdk.Web", "Npgsql", "Microsoft.AspNetCore.App"],
            ExternalDependencies(project));
    }

    private static string[] DisallowedProjectReferences(XDocument project, string[] allowed) =>
        project.Descendants("ProjectReference")
            .Select(reference => ProjectName(reference.Attribute("Include")!.Value))
            .Except(allowed)
            .ToArray();

    private static string[] ExternalDependencies(XDocument project)
    {
        string? sdk = project.Root!.Attribute("Sdk")?.Value;
        IEnumerable<string> references = project.Descendants()
            .Where(element => element.Name.LocalName is "PackageReference" or "FrameworkReference" or "Reference")
            .Select(element => element.Attribute("Include")!.Value);
        return (sdk == "Microsoft.NET.Sdk" ? [] : new[] { sdk ?? "<no Sdk attribute>" })
            .Concat(references)
            .ToArray();
    }

    private static string ProjectName(string path)
    {
        string fileName = path.Split('/', '\\')[^1];
        return fileName["PhotoIdentity.".Length..^".csproj".Length];
    }

    private static XDocument LoadProject(string name) =>
        XDocument.Load(Path.Combine(
            RepositoryRoot(),
            "src",
            $"PhotoIdentity.{name}",
            $"PhotoIdentity.{name}.csproj"));

    private static string RepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PhotoIdentity.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName
            ?? throw new InvalidOperationException("PhotoIdentity.slnx was not found above the test output.");
    }
}
