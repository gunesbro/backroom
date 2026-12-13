using System.Text.Json;
using AwesomeAssertions;

namespace Backroom.ArchitectureTests;

public sealed class ImageDecodingUsageTests
{
    [Fact]
    public void CompiledAssemblies_WhenOutsideFilesInfrastructure_DoNotReferenceImageLibraries()
    {
        var violations = SolutionAssemblies.All
            .SelectMany(assembly => ImageDecodingUsageRules.FindViolations(
                assembly.GetName().Name!,
                assembly.GetReferencedAssemblies().Select(reference => reference.Name!)))
            .ToList();

        violations.Should().BeEmpty();
    }

    [Fact]
    public void CompiledAssemblies_FilesInfrastructure_IsLoadedAndUsesSkiaSharp()
    {
        // Guards the test above against passing because the module was not loaded.
        var files = SolutionAssemblies.Get(ImageDecodingUsageRules.FilesInfrastructure);

        files.GetReferencedAssemblies().Should().Contain(reference => reference.Name == "SkiaSharp");
    }

    [Fact]
    public void NuGetPackages_WhenOutsideFilesInfrastructure_DoNotIncludeImageLibraries()
    {
        var violations = new List<string>();
        foreach (var lockFile in Directory.EnumerateFiles(RepositoryPaths.SourceDirectory, "packages.lock.json", SearchOption.AllDirectories))
        {
            var project = Path.GetFileName(Path.GetDirectoryName(lockFile)!);
            using var document = JsonDocument.Parse(File.ReadAllText(lockFile));
            var direct = document.RootElement.GetProperty("dependencies").EnumerateObject()
                .SelectMany(framework => framework.Value.EnumerateObject())
                .Where(package => package.Value.TryGetProperty("type", out var type)
                    && string.Equals(type.GetString(), "Direct", StringComparison.Ordinal))
                .Select(package => package.Name);

            violations.AddRange(ImageDecodingUsageRules.FindViolations(project, direct));
        }

        violations.Should().BeEmpty();
    }

    [Theory]
    [InlineData("Backroom.Modules.Messaging.Infrastructure", "SkiaSharp")]
    [InlineData("Backroom.Modules.Files.Application", "SkiaSharp.NativeAssets.Linux.NoDependencies")]
    [InlineData("Backroom.Cell.Host", "Svg.Skia")]
    [InlineData("Backroom.Modules.Files.Infrastructure", "SixLabors.ImageSharp")]
    [InlineData("Backroom.Modules.Files.Infrastructure", "System.Drawing.Common")]
    public void FindViolations_WhenAnImageLibraryIsUsedWhereItIsNotAllowed_ReturnsViolation(string assembly, string reference)
    {
        ImageDecodingUsageRules.FindViolations(assembly, [reference]).Should().ContainSingle();
    }

    [Theory]
    [InlineData("Backroom.Modules.Files.Infrastructure", "SkiaSharp")]
    [InlineData("Backroom.Modules.Files.Infrastructure", "SkiaSharp.NativeAssets.Linux.NoDependencies")]
    [InlineData("Backroom.Modules.Messaging.Infrastructure", "AWSSDK.Core")]
    public void FindViolations_WhenAllowed_ReturnsNothing(string assembly, string reference)
    {
        ImageDecodingUsageRules.FindViolations(assembly, [reference]).Should().BeEmpty();
    }
}
