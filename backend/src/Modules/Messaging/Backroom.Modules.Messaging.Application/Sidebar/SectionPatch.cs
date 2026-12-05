namespace Backroom.Modules.Messaging.Application.Sidebar;

/// <summary>
/// A partial change of a section; a <c>Set…</c> flag says that the field was in the request (<see langword="null"/> max items means all).
/// </summary>
internal sealed record SectionPatch
{
    public bool SetName { get; init; }

    public string? Name { get; init; }

    public bool SetPosition { get; init; }

    public double Position { get; init; }

    public bool SetCollapsed { get; init; }

    public bool Collapsed { get; init; }

    public bool SetShow { get; init; }

    public string? Show { get; init; }

    public bool SetSort { get; init; }

    public string? Sort { get; init; }

    public bool SetMaxItems { get; init; }

    public int? MaxItems { get; init; }
}
