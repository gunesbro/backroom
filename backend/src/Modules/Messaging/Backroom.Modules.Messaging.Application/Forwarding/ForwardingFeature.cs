namespace Backroom.Modules.Messaging.Application.Forwarding;

/// <summary>
/// The flag <c>Features:Forwarding</c> (docs/contracts/phase-2.md, "Server details (step 16)"). Off (the default outside development):
/// <c>POST .../messages/{id}/forward</c> answers <c>404 messaging.forward_unavailable</c> and the worker does not refresh copies when their original
/// changes; reads still render the copies that exist.
/// </summary>
internal sealed record ForwardingFeature(bool Enabled)
{
    public const string Flag = "Features:Forwarding";

    /// <summary>The most targets one call names, after duplicates are removed.</summary>
    public const int MaxTargets = 10;

    /// <summary>The most targets a request may list before it is refused without being looked at; duplicates are tolerated up to here.</summary>
    public const int MaxRequestedTargets = 100;

    /// <summary>The most live copies one original has.</summary>
    public const int MaxCopiesPerOriginal = 100;

    /// <summary>The longest note, in characters of its derived text.</summary>
    public const int MaxNoteLength = 1000;
}
