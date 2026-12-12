namespace Backroom.Modules.Messaging.Application.Attachments;

/// <summary>
/// The flag <c>Features:Attachments</c> (docs/contracts/phase-2.md, flow 6 and "Server details (step 22)"); it needs <c>Features:Files</c> on the same host. Off (the
/// default outside development until the gate): a send, reply or forward that names attachments answers <c>403 messaging.attachments_unavailable</c>, message
/// reads carry no <c>attachments</c> field and files are not released on a delete; stored rows stay. Switching it off while attached messages exist
/// would leave their files unreleased, so the flag stays on once a message carried a file.
/// </summary>
internal sealed record AttachmentsFeature(bool Enabled)
{
    public const string Flag = "Features:Attachments";
}
