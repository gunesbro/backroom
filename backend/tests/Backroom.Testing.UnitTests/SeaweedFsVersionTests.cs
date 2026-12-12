using AwesomeAssertions;
using Backroom.Testing.SeaweedFs;

namespace Backroom.Testing.UnitTests;

/// <summary>The file tests must run the SeaweedFS that development runs, so uploads and signed URLs behave the same.</summary>
public sealed class SeaweedFsVersionTests
{
    [Fact]
    public void AppHostImage_ComparedWithTheTestContainer_IsTheSameVersion()
    {
        var appHost = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "apphost", "DevelopmentServices.cs"));

        appHost.Should().Contain($"SeaweedFsImageTag = \"{SeaweedFsServer.Version}\"");
    }

    [Fact]
    public void AppHostStore_ComparedWithTheTestContainer_AllowsTheSameExactOrigins()
    {
        var services = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "apphost", "DevelopmentServices.cs"));
        var origins = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "apphost", "WebOrigins.cs"));

        services.Should().Contain("-s3.allowedOrigins={string.Join(',', WebOrigins.ForUploads)}");
        foreach (var origin in SeaweedFsServer.AllowedOrigins)
        {
            origins.Should().Contain($"\"{origin}\"");
        }

        origins.Should().Contain("origin != OpsOrigin", "the ops origin never uploads files");
        SeaweedFsServer.AllowedOrigins.Should().NotContain("http://localhost:5174");
    }
}
