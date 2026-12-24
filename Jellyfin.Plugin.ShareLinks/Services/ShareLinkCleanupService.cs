using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.ShareLinks.Models;
using Jellyfin.Plugin.ShareLinks.Storage;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ShareLinks.Services;

/// <summary>Cleanly expires links and tears down temporary guest state.</summary>
public sealed class ShareLinkCleanupService : IShareLinkCleanupService
{
    private readonly ShareLinkStore _store;
    private readonly ILibraryManager _libraryManager;
    private readonly ItemTagService _itemTagService;
    private readonly JellyfinGuestUserService _guestUserService;
    private readonly ILogger<ShareLinkCleanupService> _logger;

    /// <summary>Initializes a new instance of the <see cref="ShareLinkCleanupService"/> class.</summary>
    public ShareLinkCleanupService(
        ShareLinkStore store,
        ILibraryManager libraryManager,
        ItemTagService itemTagService,
        JellyfinGuestUserService guestUserService,
        ILogger<ShareLinkCleanupService> logger)
    {
        _store = store;
        _libraryManager = libraryManager;
        _itemTagService = itemTagService;
        _guestUserService = guestUserService;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task CleanupAsync(CancellationToken cancellationToken)
    {
        // A migrated server may have many finished records. Keep each teardown
        // atomic, but let invitation requests run between records instead of
        // holding the global gate throughout a potentially long startup pass.
        var records = await _store.ListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var record in records)
        {
            await CleanupRecordAsync(record.Id, false, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Revokes a specific share link and immediately runs teardown.</summary>
    public async Task<ShareLinkRecord?> RevokeAsync(Guid id, CancellationToken cancellationToken)
    {
        await _store.InviteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return await RevokeCoreAsync(id, cancellationToken).ConfigureAwait(false); }
        finally { _store.InviteGate.Release(); }
    }

    private async Task<ShareLinkRecord?> RevokeCoreAsync(Guid id, CancellationToken cancellationToken)
    {
        var record = await _store.GetByIdAsync(id, cancellationToken).ConfigureAwait(false);
        if (record is null)
        {
            return null;
        }

        record.Status = ShareLinkStatus.Revoked;
        record.CleanupError = null;
        await _store.UpdateAsync(record, cancellationToken).ConfigureAwait(false);

        var records = await _store.ListAsync(cancellationToken).ConfigureAwait(false);
        return await CleanupRecordInternalAsync(record, records, true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Runs cleanup for one record by id.</summary>
    public async Task CleanupRecordAsync(Guid id, bool force, CancellationToken cancellationToken, bool inviteGateHeld = false)
    {
        if (!inviteGateHeld) await _store.InviteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { await CleanupRecordCoreAsync(id, force, cancellationToken).ConfigureAwait(false); }
        finally { if (!inviteGateHeld) _store.InviteGate.Release(); }
    }

    private async Task CleanupRecordCoreAsync(Guid id, bool force, CancellationToken cancellationToken)
    {
        var record = await _store.GetByIdAsync(id, cancellationToken).ConfigureAwait(false);
        if (record is null)
        {
            return;
        }

        var records = await _store.ListAsync(cancellationToken).ConfigureAwait(false);
        await CleanupRecordInternalAsync(record, records, force, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs a normal cleanup pass and then drops every record that is finished
    /// with, so the admin list does not grow forever. A link that can still be
    /// used is never removed, and neither is one whose guest is still watching.
    /// </summary>
    public async Task<int> PurgeFinishedAsync(CancellationToken cancellationToken)
    {
        // Teardown first: this expires anything past its date and removes the guest
        // account and tags, so nothing is dropped from the store while it still has
        // state hanging off it.
        await CleanupAsync(cancellationToken).ConfigureAwait(false);

        var records = await _store.ListAsync(cancellationToken).ConfigureAwait(false);
        var removed = 0;
        foreach (var record in records)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (record.Status is not (ShareLinkStatus.Expired or ShareLinkStatus.Revoked or ShareLinkStatus.Failed))
            {
                continue;
            }

            await _store.DeleteAsync(record.Id, cancellationToken).ConfigureAwait(false);
            removed++;
        }

        if (removed > 0)
        {
            _logger.LogInformation("ShareLinks: purged {Count} finished share-link record(s).", removed);
        }

        return removed;
    }

    private async Task<ShareLinkRecord> CleanupRecordInternalAsync(
        ShareLinkRecord record,
        IReadOnlyList<ShareLinkRecord> allRecords,
        bool force,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var shouldExpire = record.ExpiresAtUtc <= now && record.Status is not ShareLinkStatus.Expired and not ShareLinkStatus.Revoked;
        if (shouldExpire)
        {
            record.Status = ShareLinkStatus.Expired;
            record.CleanedUpAtUtc = null;
        }

        var shouldTeardown = force
            || record.Status is ShareLinkStatus.Expired
            || record.Status is ShareLinkStatus.Revoked
            || record.Status is ShareLinkStatus.Failed;

        if (!shouldTeardown)
        {
            await RestoreTagAsync(record, cancellationToken).ConfigureAwait(false);
            return record;
        }

        // Finished links stay in the list as history. Their guest and tags are
        // gone, so there is nothing left to do for them on every later pass.
        if (record.CleanedUpAtUtc is not null && !force)
        {
            return record;
        }

        record.CleanupAttempts += 1;

        // The share URL carries the raw token, and it is kept on the record only so
        // the dashboard can offer "copy" while the link is still usable. Once the
        // link is torn down the token is dead weight, so drop it rather than leave
        // it sitting in the store for good.
        record.ShareUrl = null;

        var errors = new List<string>();
        try
        {
            await _guestUserService.DisableGuestUserAsync(record, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            errors.Add($"disable:{ex.Message}");
            _logger.LogWarning(ex, "ShareLinks: failed to disable guest user for record {RecordId}.", record.Id);
        }

        try
        {
            await _guestUserService.DeleteGuestUserAsync(record, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            errors.Add($"delete:{ex.Message}");
            _logger.LogWarning(ex, "ShareLinks: failed to delete guest user for record {RecordId}.", record.Id);
        }

        var tagStillInUse = IsTagStillInUse(record, allRecords, now);
        if (!string.IsNullOrWhiteSpace(record.AllowedTag) && !tagStillInUse)
        {
            foreach (var item in new[] { TryGetItem(record.ItemId), TryGetItem(record.PreviousItemId) })
            {
                if (item is null)
                {
                    continue;
                }

                try
                {
                    var removed = await _itemTagService.RemoveTagTreeAsync(item, record.AllowedTag!, cancellationToken).ConfigureAwait(false);
                    record.MetadataTouched |= removed;
                }
                catch (Exception ex)
                {
                    errors.Add($"tag:{ex.Message}");
                    _logger.LogWarning(ex, "ShareLinks: failed to remove tag {Tag} from record {RecordId}.", record.AllowedTag, record.Id);
                }
            }
        }

        record.CleanupError = errors.Count == 0 ? null : string.Join(" | ", errors);
        if (errors.Count == 0 && !tagStillInUse)
        {
            record.PreviousItemId = null;
        }

        // A failure, or a tag another link still needs, is worth another visit.
        record.CleanedUpAtUtc = errors.Count == 0 && !tagStillInUse ? now : null;
        await _store.UpdateAsync(record, cancellationToken).ConfigureAwait(false);
        return record;
    }

    /// <summary>
    /// A metadata refresh replaces an item's tags with the provider's, share tag
    /// included. The guest stays signed in but may no longer open the title.
    /// </summary>
    private async Task RestoreTagAsync(ShareLinkRecord record, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(record.AllowedTag)
            || record.Status is not (ShareLinkStatus.Active or ShareLinkStatus.Redeeming or ShareLinkStatus.Redeemed)
            || TryGetItem(record.ItemId) is not { } item)
        {
            return;
        }

        try
        {
            // A watch party that moved on to another title without getting to
            // close the one before it.
            if (record.PreviousItemId is not null)
            {
                if (record.PreviousItemId != record.ItemId && TryGetItem(record.PreviousItemId) is { } previous)
                {
                    await _itemTagService.RemoveTagTreeAsync(previous, record.AllowedTag, cancellationToken).ConfigureAwait(false);
                }

                record.PreviousItemId = null;
                await _store.UpdateAsync(record, cancellationToken).ConfigureAwait(false);
            }

            if (await _itemTagService.EnsureTagTreeAsync(item, record.AllowedTag, cancellationToken).ConfigureAwait(false))
            {
                _logger.LogWarning("ShareLinks: restored the lost tag of record {RecordId} on \"{ItemName}\".", record.Id, item.Name);
                if (!record.MetadataTouched)
                {
                    record.MetadataTouched = true;
                    await _store.UpdateAsync(record, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "ShareLinks: could not check the tag of record {RecordId}.", record.Id);
        }
    }

    private BaseItem? TryGetItem(string? itemId)
    {
        if (!Guid.TryParse(itemId, out var id))
        {
            return null;
        }

        return _libraryManager.GetItemById(id);
    }

    private static bool IsTagStillInUse(ShareLinkRecord record, IReadOnlyList<ShareLinkRecord> allRecords, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(record.AllowedTag))
        {
            return false;
        }

        return allRecords.Any(other =>
            other.Id != record.Id
            && string.Equals(other.AllowedTag, record.AllowedTag, StringComparison.OrdinalIgnoreCase)
            && other.ExpiresAtUtc > now
            && other.Status is ShareLinkStatus.Pending
                or ShareLinkStatus.Active
                or ShareLinkStatus.Redeeming
                or ShareLinkStatus.Redeemed);
    }
}
