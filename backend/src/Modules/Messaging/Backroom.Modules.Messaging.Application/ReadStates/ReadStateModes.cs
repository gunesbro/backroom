namespace Backroom.Modules.Messaging.Application.ReadStates;

/// <summary>The <c>mode</c> of <c>PUT .../read-state</c> (docs/contracts/phase-2.md, "HTTP APIs").</summary>
internal static class ReadStateModes
{
    /// <summary>The conversation was shown: moves forward only, and only with the current version.</summary>
    public const string Auto = "auto";

    /// <summary>"Mark read" or "mark unread": sets the value whatever it was and bumps the version.</summary>
    public const string Explicit = "explicit";
}
