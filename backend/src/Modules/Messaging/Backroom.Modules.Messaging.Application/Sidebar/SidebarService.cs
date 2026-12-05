using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Backroom.BuildingBlocks.Application.Identifiers;
using Backroom.BuildingBlocks.Application.Organizations;
using Backroom.BuildingBlocks.Domain.Errors;
using Backroom.Modules.Messaging.Application.Conversations;
using Backroom.Modules.Messaging.Application.Live;
using Backroom.Modules.Messaging.Application.Messages;
using Backroom.Modules.Realtime.Contracts;

namespace Backroom.Modules.Messaging.Application.Sidebar;

/// <summary>
/// A person's prefs of conversations and their sidebar sections (docs/contracts/phase-2.md, "Server details (step 17)"). Everything here is
/// personal: every statement names the caller's account, never one taken from a request, and nothing lists another person's rows. Behind
/// <c>Features:SidebarPrefs</c>. Section names are personal data: logs carry ids only.
/// </summary>
internal sealed partial class SidebarService(
    ISidebarStore store,
    IConversationStore conversations,
    AfterCommitLiveEvents liveEvents,
    IOrganizationContext context,
    IIdGenerator ids,
    SidebarPrefsFeature feature,
    TimeProvider timeProvider,
    ILogger<SidebarService> logger)
{
    /// <summary>At most this many personal sections per person.</summary>
    public const int MaxCustomSections = 50;

    public static readonly Error Unavailable =
        Error.NotFound("messaging.sidebar_prefs_unavailable", "Sidebar prefs are not available yet.");

    public static readonly Error SectionLimit =
        Error.Conflict("messaging.section_limit", "A person can have at most 50 sections.");

    public static readonly Error SectionNotFound =
        Error.NotFound("messaging.section_not_found", "There is no such section.");

    /// <summary><c>PUT .../conversations/{id}/prefs</c>: a partial update; answers the stored prefs.</summary>
    public async Task<Result<ConversationPrefs>> SetPrefsAsync(Guid accountId, Guid conversationId, JsonElement body, CancellationToken cancellationToken)
    {
        if (!feature.Enabled)
        {
            return Unavailable;
        }

        var parsed = SidebarParsing.ParsePrefs(body);
        if (!parsed.IsSuccess)
        {
            return parsed.Error;
        }

        var patch = parsed.GetValueOrThrow();
        var organizationId = OrganizationId;

        // Read access and an open membership: one answer for an unknown conversation, an unreadable one and one the person is not in (Owner and
        // Admin included, and a reader of a public channel who has not joined). A thread has no prefs of its own.
        var access = await conversations.FindAsync(organizationId, conversationId, accountId, cancellationToken);
        if (access is not { CanRead: true, IsMember: true, IsThread: false })
        {
            return MessageService.ConversationNotFound;
        }

        var now = StoredTime.Now(timeProvider);
        if (patch is { SetMuted: true, MutedUntil: { } until } && !SidebarParsing.MuteInRange(until, now))
        {
            return SidebarParsing.PrefsInvalid.WithReason("muted_until");
        }

        // The locks come before the checks that depend on them (docs/contracts/phase-2.md, "Server details (step 17)"): the open membership is read again
        // by the write itself, and a section cannot be deleted between its check and the write.
        await store.LockForPrefsAsync(organizationId, accountId, conversationId, patch is { SetSection: true, SectionId: not null }, cancellationToken);
        if (patch is { SetSection: true, SectionId: { } sectionId }
            && !await store.HasCustomSectionAsync(organizationId, accountId, sectionId, cancellationToken))
        {
            return SidebarParsing.PrefsInvalid.WithReason("section");
        }

        var result = await store.ApplyPrefsAsync(organizationId, accountId, conversationId, patch, now, cancellationToken);
        if (result is null)
        {
            return MessageService.ConversationNotFound;
        }

        var prefs = result.Stored.ToPrefs(result.LastMessageSeq, now);
        liveEvents.Add(new ConversationPrefsChangedPayload(organizationId, accountId, conversationId, ToPayload(prefs)));
        LogPrefsChanged(logger, organizationId, accountId, conversationId);
        return prefs;
    }

    /// <summary><c>GET /sidebar/sections</c>.</summary>
    public async Task<Result<IReadOnlyList<SidebarSection>>> ListSectionsAsync(Guid accountId, CancellationToken cancellationToken) =>
        feature.Enabled
            ? Result<IReadOnlyList<SidebarSection>>.Success(await LoadSectionsAsync(OrganizationId, accountId, cancellationToken))
            : Unavailable;

    /// <summary>The caller's sections with the fixed ones' defaults filled in, ordered; for the list endpoint and sync (which check the flag themselves).</summary>
    public async Task<IReadOnlyList<SidebarSection>> LoadSectionsAsync(Guid organizationId, Guid accountId, CancellationToken cancellationToken) =>
        WithDefaults(await store.ListSectionsAsync(organizationId, accountId, cancellationToken));

    /// <summary><c>POST /sidebar/sections { name, position? }</c>.</summary>
    public async Task<Result<SidebarSection>> CreateSectionAsync(Guid accountId, JsonElement body, CancellationToken cancellationToken)
    {
        if (!feature.Enabled)
        {
            return Unavailable;
        }

        var parsed = SidebarParsing.ParseNewSection(body);
        if (!parsed.IsSuccess)
        {
            return parsed.Error;
        }

        var organizationId = OrganizationId;
        var (name, position) = parsed.GetValueOrThrow();
        var section = await store.CreateSectionAsync(organizationId, accountId, ids.NewId(), name, position, MaxCustomSections, cancellationToken);
        if (section is null)
        {
            return SectionLimit;
        }

        liveEvents.Add(new SidebarSectionsChangedPayload(organizationId, accountId));
        LogSectionChanged(logger, organizationId, accountId, section.Id, "created");
        return section;
    }

    /// <summary><c>PATCH /sidebar/sections/{id}</c>; <paramref name="id"/> is a personal section's id or <c>channels</c> / <c>dms</c>.</summary>
    public async Task<Result<SidebarSection>> UpdateSectionAsync(Guid accountId, string id, JsonElement body, CancellationToken cancellationToken)
    {
        if (!feature.Enabled)
        {
            return Unavailable;
        }

        var organizationId = OrganizationId;
        SidebarSection? section;
        if (string.Equals(id, SectionKinds.Channels, StringComparison.Ordinal) || string.Equals(id, SectionKinds.Dms, StringComparison.Ordinal))
        {
            var builtIn = SidebarParsing.ParseSectionPatch(body, builtIn: true);
            if (!builtIn.IsSuccess)
            {
                return builtIn.Error;
            }

            section = await store.UpdateBuiltInSectionAsync(organizationId, accountId, ids.NewId(), SidebarSection.DefaultFor(id), builtIn.GetValueOrThrow(), cancellationToken);
        }
        else
        {
            if (!Guid.TryParse(id, out var sectionId))
            {
                return SectionNotFound;
            }

            var parsed = SidebarParsing.ParseSectionPatch(body, builtIn: false);
            if (!parsed.IsSuccess)
            {
                return parsed.Error;
            }

            section = await store.UpdateSectionAsync(organizationId, accountId, sectionId, parsed.GetValueOrThrow(), cancellationToken);
            if (section is null)
            {
                return SectionNotFound;
            }
        }

        liveEvents.Add(new SidebarSectionsChangedPayload(organizationId, accountId));
        LogSectionChanged(logger, organizationId, accountId, section.Id, "updated");
        return section;
    }

    /// <summary><c>DELETE /sidebar/sections/{id}</c>: a personal section only; the person's conversations in it go back to their kind's section.</summary>
    public async Task<Result> DeleteSectionAsync(Guid accountId, string id, CancellationToken cancellationToken)
    {
        if (!feature.Enabled)
        {
            return Unavailable;
        }

        if (string.Equals(id, SectionKinds.Channels, StringComparison.Ordinal) || string.Equals(id, SectionKinds.Dms, StringComparison.Ordinal))
        {
            return SidebarParsing.SectionInvalid.WithReason("builtin");
        }

        if (!Guid.TryParse(id, out var sectionId))
        {
            return SectionNotFound;
        }

        var organizationId = OrganizationId;
        if (!await store.DeleteSectionAsync(organizationId, accountId, sectionId, StoredTime.Now(timeProvider), cancellationToken))
        {
            return SectionNotFound;
        }

        liveEvents.Add(new SidebarSectionsChangedPayload(organizationId, accountId));
        LogSectionChanged(logger, organizationId, accountId, id, "deleted");
        return Result.Success;
    }

    /// <summary>The stored sections plus the defaults of the fixed ones that have no row, ordered by position, then id as text.</summary>
    public static IReadOnlyList<SidebarSection> WithDefaults(IReadOnlyList<SidebarSection> stored)
    {
        ArgumentNullException.ThrowIfNull(stored);
        var all = new List<SidebarSection>(stored.Count + 2);
        all.AddRange(stored);
        foreach (var kind in new[] { SectionKinds.Channels, SectionKinds.Dms })
        {
            if (!stored.Any(section => string.Equals(section.Kind, kind, StringComparison.Ordinal)))
            {
                all.Add(SidebarSection.DefaultFor(kind));
            }
        }

        all.Sort(static (left, right) =>
        {
            var byPosition = left.Position.CompareTo(right.Position);
            return byPosition != 0 ? byPosition : string.CompareOrdinal(left.Id, right.Id);
        });
        return all;
    }

    /// <summary>The prefs as live events and clients see them.</summary>
    public static SidebarPrefsPayload ToPayload(ConversationPrefs prefs)
    {
        ArgumentNullException.ThrowIfNull(prefs);
        return new SidebarPrefsPayload(prefs.Starred, prefs.Muted, MutedUntilText(prefs), prefs.Hidden, prefs.SectionId);
    }

    /// <summary>An ISO time, <c>forever</c>, or null when no mute is in force.</summary>
    public static string? MutedUntilText(ConversationPrefs prefs)
    {
        ArgumentNullException.ThrowIfNull(prefs);
        return prefs.MutedForever
            ? SidebarParsing.Forever
            : prefs.MutedUntil?.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFF'Z'", CultureInfo.InvariantCulture);
    }

    private Guid OrganizationId =>
        context.OrganizationId ?? throw new InvalidOperationException("The request has not entered an organization.");

    // Ids only: never a section name.
    [LoggerMessage(EventId = 1, Level = LogLevel.Debug, Message = "Prefs of conversation {ConversationId} changed in organization {OrganizationId} for account {AccountId}.")]
    private static partial void LogPrefsChanged(ILogger logger, Guid organizationId, Guid accountId, Guid conversationId);

    [LoggerMessage(EventId = 2, Level = LogLevel.Debug, Message = "Sidebar section {SectionId} {Change} in organization {OrganizationId} for account {AccountId}.")]
    private static partial void LogSectionChanged(ILogger logger, Guid organizationId, Guid accountId, string sectionId, string change);
}
