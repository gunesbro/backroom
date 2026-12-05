using System.Globalization;
using System.Text.Json;
using Backroom.BuildingBlocks.Domain.Errors;

namespace Backroom.Modules.Messaging.Application.Sidebar;

/// <summary>
/// Reads the bodies of the prefs and section requests. A field that is absent stays as it is, <c>null</c> clears; every refusal names its
/// field by a fixed reason, never by text taken from the request.
/// </summary>
internal static class SidebarParsing
{
    public const string Forever = "forever";
    public const int MaxNameLength = 80;
    public const double MaxPosition = 1_000_000_000;
    public static readonly TimeSpan MaxMute = TimeSpan.FromDays(366);
    private const int MaxTimeTextLength = 64;

    // ISO 8601 with a zone (Z or an offset), whole minutes, seconds or fractions of a second; nothing that depends on a culture or on the server's zone.
    // The zone is spelled out (`'Z'` or `zzz`): `K` also matches no zone at all and would read the time in the server's zone.
    private static readonly string[] s_isoFormats =
    [
        "yyyy-MM-dd'T'HH:mm'Z'",
        "yyyy-MM-dd'T'HH:mm:ss'Z'",
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'",
        "yyyy-MM-dd'T'HH:mmzzz",
        "yyyy-MM-dd'T'HH:mm:sszzz",
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz",
    ];

    public static readonly Error PrefsInvalid =
        Error.Validation("messaging.prefs_invalid", "The prefs are not valid; the reason names the field.");

    public static readonly Error SectionInvalid =
        Error.Validation("messaging.section_invalid", "The section is not valid; the reason names the field.");

    /// <summary>The types of the fields; the bounds that need the time or the database come after the access check.</summary>
    public static Result<PrefsPatch> ParsePrefs(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object)
        {
            return PrefsInvalid.WithReason("body");
        }

        var patch = new PrefsPatch();
        foreach (var property in body.EnumerateObject())
        {
            switch (property.Name)
            {
                case "starred":
                    if (!TryBoolean(property.Value, out var starred))
                    {
                        return PrefsInvalid.WithReason("starred");
                    }

                    patch = patch with { SetStarred = true, Starred = starred };
                    break;
                case "hidden":
                    if (!TryBoolean(property.Value, out var hidden))
                    {
                        return PrefsInvalid.WithReason("hidden");
                    }

                    patch = patch with { SetHidden = true, Hidden = hidden };
                    break;
                case "mutedUntil":
                    switch (property.Value.ValueKind)
                    {
                        case JsonValueKind.Null:
                            patch = patch with { SetMuted = true, MutedUntil = null, MutedForever = false };
                            break;
                        case JsonValueKind.String when string.Equals(property.Value.GetString(), Forever, StringComparison.Ordinal):
                            patch = patch with { SetMuted = true, MutedUntil = null, MutedForever = true };
                            break;
                        case JsonValueKind.String when TryTime(property.Value.GetString(), out var until):
                            patch = patch with { SetMuted = true, MutedUntil = until, MutedForever = false };
                            break;
                        default:
                            return PrefsInvalid.WithReason("muted_until");
                    }

                    break;
                case "sectionId":
                    switch (property.Value.ValueKind)
                    {
                        case JsonValueKind.Null:
                            patch = patch with { SetSection = true, SectionId = null };
                            break;
                        case JsonValueKind.String when Guid.TryParse(property.Value.GetString(), out var section) && section != Guid.Empty:
                            patch = patch with { SetSection = true, SectionId = section };
                            break;
                        default:
                            return PrefsInvalid.WithReason("section");
                    }

                    break;
                default:
                    break;
            }
        }

        return patch;
    }

    /// <summary>A mute ends in the future and at most a year ahead (366 days, so a leap year is covered).</summary>
    public static bool MuteInRange(DateTimeOffset until, DateTimeOffset now) => until > now && until <= now + MaxMute;

    public static Result<SectionPatch> ParseSectionPatch(JsonElement body, bool builtIn)
    {
        if (body.ValueKind != JsonValueKind.Object)
        {
            return SectionInvalid.WithReason("body");
        }

        var patch = new SectionPatch();
        foreach (var property in body.EnumerateObject())
        {
            switch (property.Name)
            {
                case "name":
                    if (builtIn || !TryName(property.Value, out var name))
                    {
                        return SectionInvalid.WithReason("name");
                    }

                    patch = patch with { SetName = true, Name = name };
                    break;
                case "position":
                    if (!TryPosition(property.Value, out var position))
                    {
                        return SectionInvalid.WithReason("position");
                    }

                    patch = patch with { SetPosition = true, Position = position };
                    break;
                case "collapsed":
                    if (property.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    {
                        return SectionInvalid.WithReason("collapsed");
                    }

                    patch = patch with { SetCollapsed = true, Collapsed = property.Value.GetBoolean() };
                    break;
                case "show":
                    if (property.Value.ValueKind != JsonValueKind.String || property.Value.GetString() is not (SidebarSection.ShowAll or SidebarSection.ShowUnread))
                    {
                        return SectionInvalid.WithReason("show");
                    }

                    patch = patch with { SetShow = true, Show = property.Value.GetString() };
                    break;
                case "sort":
                    if (property.Value.ValueKind != JsonValueKind.String || property.Value.GetString() is not (SidebarSection.SortRecent or SidebarSection.SortName))
                    {
                        return SectionInvalid.WithReason("sort");
                    }

                    patch = patch with { SetSort = true, Sort = property.Value.GetString() };
                    break;
                case "maxItems":
                    if (property.Value.ValueKind == JsonValueKind.Null)
                    {
                        patch = patch with { SetMaxItems = true, MaxItems = null };
                    }
                    else if (property.Value.ValueKind == JsonValueKind.Number && property.Value.TryGetInt32(out var max) && max is 5 or 10 or 15 or 20)
                    {
                        patch = patch with { SetMaxItems = true, MaxItems = max };
                    }
                    else
                    {
                        return SectionInvalid.WithReason("max_items");
                    }

                    break;
                default:
                    break;
            }
        }

        return patch;
    }

    public static Result<(string Name, double? Position)> ParseNewSection(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object)
        {
            return SectionInvalid.WithReason("body");
        }

        string? name = null;
        double? position = null;
        foreach (var property in body.EnumerateObject())
        {
            if (string.Equals(property.Name, "name", StringComparison.Ordinal))
            {
                if (!TryName(property.Value, out var parsed))
                {
                    return SectionInvalid.WithReason("name");
                }

                name = parsed;
            }
            else if (string.Equals(property.Name, "position", StringComparison.Ordinal) && property.Value.ValueKind != JsonValueKind.Null)
            {
                if (!TryPosition(property.Value, out var parsed))
                {
                    return SectionInvalid.WithReason("position");
                }

                position = parsed;
            }
        }

        if (name is null)
        {
            return SectionInvalid.WithReason("name");
        }

        return (name, position);
    }

    private static bool TryBoolean(JsonElement value, out bool result)
    {
        result = value.ValueKind == JsonValueKind.True;
        return value.ValueKind is JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null;
    }

    private static bool TryName(JsonElement value, out string name)
    {
        name = string.Empty;
        return value.ValueKind == JsonValueKind.String && DisplayText.TryNormalize(value.GetString(), MaxNameLength, out name);
    }

    private static bool TryPosition(JsonElement value, out double position)
    {
        position = 0;
        return value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out position) && double.IsFinite(position) && Math.Abs(position) <= MaxPosition;
    }

    internal static bool TryTime(string? text, out DateTimeOffset time)
    {
        time = default;
        return text is { Length: > 0 and <= MaxTimeTextLength }
            && DateTimeOffset.TryParseExact(text, s_isoFormats, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out time);
    }
}
