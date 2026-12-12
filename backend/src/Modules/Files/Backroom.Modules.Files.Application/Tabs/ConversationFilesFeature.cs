namespace Backroom.Modules.Files.Application.Tabs;

/// <summary>
/// The flag <c>Features:Attachments</c> as Files reads it (docs/contracts/phase-2.md, "Server details (step 25, tabs)"): the Files tab lists attached files, and files
/// are attached only with it on. Off: <c>GET .../conversations/{id}/files</c> answers <c>404 files.attachments_unavailable</c> before anything else is looked at.
/// </summary>
internal sealed record ConversationFilesFeature(bool Enabled)
{
    public const string Flag = "Features:Attachments";
}
