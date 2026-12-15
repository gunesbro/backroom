using System.Diagnostics;

namespace Backroom.Modules.Files.Application.Thumbnails;

/// <summary>The module's OpenTelemetry source (added to the hosts' tracing in the service defaults). Spans carry ids, sizes and result codes, never names or content.</summary>
public static class FilesTelemetry
{
    public const string ActivitySourceName = "Backroom.Files";

    internal static readonly ActivitySource Source = new(ActivitySourceName);
}
