using Boxy.Data;
using Boxy.Data.Entities;
using Boxy.Data.Extensions;
using Boxy.Web.Extensions;
using Boxy.Web.Models;
using Boxy.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Boxy.Web.Controllers;

// One file, whether it is a share or something dropped in a box: editing, sharing, deleting.
[Authorize]
[Route("dashboard")]
public class MediaItemController(
    IDbContextFactory<AppDbContext> dbFactory,
    IBlobStore storage,
    MediaProcessor processor,
    MediaProcessingQueue queue,
    QuotaService quota,
    IEmailSender emailSender,
    EmailComposer emailComposer,
    GeoLookup geo,
    IConfiguration config) : Controller
{
    private int UserId => User.GetUserId();

    // Restart a share's countdown, or restore it during the grace window.
    [HttpPost("media/{id:int}/keep")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> KeepMedia(int id, CancellationToken ct)
    {
        var expiry = await quota.DefaultExpiryAsync(UserId, ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var affected = await db.MediaItems.Where(m => m.Id == id && m.OwnerId == UserId && m.BucketId == null)
            .ExecuteUpdateAsync(s => s
                .SetProperty(m => m.ExpiresAt, expiry)
                .SetProperty(m => m.ExpiryRemindedAt, (DateTime?)null), ct);
        if (affected > 0)
        {
            this.FlashSuccess(expiry is null ? "This share will no longer expire." : $"Kept. The share now expires on {expiry:d MMMM yyyy}.");
        }

        return RedirectToAction(nameof(Edit), new { id });
    }

    // Download an arbitrary selection of the caller's own files (drop-offs or shares) as one zip.
    [HttpPost("media/bulk-download")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> BulkDownload(int[] ids, CancellationToken ct)
    {
        if (ids is not { Length: > 0 })
        {
            return RedirectToAction(nameof(DashboardController.Index), "Dashboard");
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var files = await db.MediaItems.OwnedBy(UserId).AsNoTracking().Where(m => ids.Contains(m.Id))
            .OrderBy(m => m.CreatedDate)
            .Select(m => new ZipEntry(m.ContentHash, m.Extension, m.OriginalFileName))
            .ToListAsync(ct);
        if (files.Count == 0)
        {
            this.FlashInfo("Nothing selected to download.");
            return RedirectToAction(nameof(DashboardController.Index), "Dashboard");
        }

        await ZipDownload.StreamAsync(HttpContext, storage, files, "selected.zip", ct);
        return new EmptyResult();
    }

    // Delete a selection of the caller's own files in one go. Rows go first, then any now-unreferenced
    // blobs (dedup-safe across the whole batch). Redirects back to wherever the selection was made.
    [HttpPost("media/bulk-delete")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> BulkDelete(int[] ids, string? returnUrl, CancellationToken ct)
    {
        if (ids is { Length: > 0 })
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var items = await db.MediaItems.OwnedBy(UserId).Where(m => ids.Contains(m.Id)).ToListAsync(ct);
            foreach (var m in items)
            {
                db.MediaItems.Remove(m);
            }

            await db.SaveChangesAsync(ct);
            foreach (var m in items)
            {
                await MediaBlobs.DeleteUnreferencedAsync(db, storage, queue, m, ct);
            }

            this.FlashSuccess($"Deleted {items.Count} item{(items.Count == 1 ? "" : "s")}.");
        }

        return LocalRedirect(Url.IsLocalUrl(returnUrl) ? returnUrl! : Url.Action(nameof(DashboardController.Index), "Dashboard")!);
    }

    // Download the original file (admin only) - how the admin retrieves bucket drop-offs.
    [HttpGet("media/{id:int}/download")]
    public async Task<IActionResult> Download(int id)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var item = await db.MediaItems.OwnedBy(UserId).AsNoTracking().FirstOrDefaultAsync(m => m.Id == id);
        if (item is null)
        {
            return NotFound();
        }

        var serve = await storage.GetServeAsync(item.ContentHash + item.Extension, HttpContext.RequestAborted);
        if (serve is null)
        {
            return NotFound();
        }

        return BlobServing.Serve(serve, item.ContentType, item.OriginalFileName, true);
    }

    [HttpGet("media/{id:int}")]
    public async Task<IActionResult> Edit(int id)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var item = await db.MediaItems.OwnedBy(UserId).AsNoTracking().FirstOrDefaultAsync(m => m.Id == id);
        if (item is null)
        {
            return NotFound();
        }

        var me = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == UserId);
        ViewBag.BaseUrl = config.PublicBaseUrl(Request);
        ViewBag.OwnerUsername = me?.Username;
        ViewBag.OwnerIsAdmin = me?.Role == UserRole.Admin;
        ViewBag.MaxUploadBytes = me?.Role == UserRole.Admin ? 0L : (await db.GetSettingsAsync<PlatformSettings>()).MaxUploadBytes;
        ViewBag.EmailEnabled = await emailSender.IsEnabledAsync();
        return View(item);
    }

    // The share's view timeline: one entry per counted view (same rules as the counter: no owner
    // previews, no bots, no locked views). The counter predates the log, so an older share can show
    // more total views than logged entries - the page says so rather than pretend.
    [HttpGet("media/{id:int}/views")]
    public async Task<IActionResult> ViewLog(int id)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var item = await db.MediaItems.OwnedBy(UserId).AsNoTracking().FirstOrDefaultAsync(m => m.Id == id);
        if (item is null || item.BucketId is not null)
        {
            return NotFound();
        }

        var views = await db.MediaViews.AsNoTracking()
            .Where(v => v.MediaItemId == id)
            .OrderByDescending(v => v.CreatedDate)
            .Take(ViewLogViewModel.Cap)
            .Select(v => new { v.CreatedDate, v.Ip })
            .ToListAsync();
        return View(new ViewLogViewModel
        {
            Item = item,
            Views = views.Select(v => new ViewLogRow(v.CreatedDate, v.Ip, geo.Locate(v.Ip))).ToList()
        });
    }

    [HttpPost("media/{id:int}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(int id, string title, string? description, string? slug, bool published, bool allowDownload, string? sharePassword, bool removePassword, int? maxDownloads,
        IFormFile? thumbnail, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var item = await db.MediaItems.OwnedBy(UserId).FirstOrDefaultAsync(m => m.Id == id, ct);
        if (item is null)
        {
            this.FlashError("That file no longer exists.");
            return RedirectToAction(nameof(DashboardController.Index), "Dashboard");
        }

        item.Title = string.IsNullOrWhiteSpace(title) ? item.Title : title.Trim();
        item.Description = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
        // Only an owner's share (BucketId == null) can be public. A drop-off is never publishable, so this
        // toggle can't turn a file a stranger dropped into a box into a public link (defence-in-depth: the
        // serving path also refuses to publicly serve a drop-off).
        item.Published = published && item.BucketId == null;
        // A plain file is always downloadable, and a limit needs that on record.
        // What it is can still change while it's processing, so the limit is always kept then.
        var kindNow = item.Status == MediaStatus.Ready ? MediaKinds.Of(item) : item.Kind;
        item.AllowDownload = allowDownload || (maxDownloads is > 0 && kindNow == MediaKind.File);
        item.MaxDownloads = (item.AllowDownload || item.Status != MediaStatus.Ready) && maxDownloads is > 0 ? maxDownloads : null;

        // Password: remove wins; else a non-blank value sets/replaces it; blank leaves it unchanged.
        if (removePassword)
        {
            item.SharePasswordHash = null;
        }
        else if (!string.IsNullOrEmpty(sharePassword))
        {
            item.SharePasswordHash = SharePasswords.Hash(sharePassword);
        }

        // The link and the thumbnail can be refused; everything else on the form is saved regardless.
        var problems = new List<string>();

        // Custom link: only a share has a public URL to rename (a drop-off never does).
        if (item.BucketId is null && item.OwnerId is int ownerId)
        {
            var owner = await db.Users.FirstOrDefaultAsync(u => u.Id == ownerId, ct);
            var slugError = owner is null ? null : await ApplyCustomSlugAsync(db, item, owner, slug, ct);
            if (slugError is not null)
            {
                problems.Add(slugError);
            }
        }

        string? stalePoster = null;
        if (thumbnail is { Length: > 0 })
        {
            // For a video, size the poster to the video's resolution so it lines up with the frame;
            // for anything else, keep the image's own aspect.
            var kind = MediaKinds.Of(item.Extension, item.VideoCodec is not null, item.WebFileName is not null);
            var (tw, th) = kind == MediaKind.Video ? (item.Width, item.Height) : (null, null);
            var newPoster = await SaveCustomThumbAsync(thumbnail, tw, th, ct);
            if (newPoster is null)
            {
                problems.Add("The thumbnail couldn't be read as an image.");
            }
            else
            {
                stalePoster = item.PosterFileName != newPoster ? item.PosterFileName : null;
                item.PosterFileName = newPoster;
            }
        }

        await db.SaveChangesAsync(ct);

        // Drop the previous poster once nothing else references it (dedup-safe). After the save, the
        // worker's own order: the row must never point at a blob this method already deleted.
        if (stalePoster is not null
            && !await db.MediaItems.AnyAsync(m => m.PosterFileName == stalePoster && m.Id != id, ct))
        {
            await storage.DeleteAsync(stalePoster, ct);
        }

        // Stay on the edit page so the change is visible and confirmed.
        if (problems.Count > 0)
        {
            this.FlashWarning($"{string.Join(" ", problems)} Your other changes are saved.");
        }
        else
        {
            this.FlashSuccess("Changes saved.");
        }

        return RedirectToAction(nameof(Edit), new { id });
    }

    /// <summary>Validate and set a share's custom slug within its owner's namespace (an admin's is the
    /// root <c>/s/</c>; a user's is <c>/s/{username}/</c>). Returns an error to flash, or null on success -
    /// including a no-op or a cleared slug (which reverts the URL to the stable token).</summary>
    private static async Task<string?> ApplyCustomSlugAsync(AppDbContext db, MediaItem item, User owner, string? raw, CancellationToken ct)
    {
        var slug = ShareUrls.Normalize(raw);
        if (slug == item.CustomSlug)
        {
            return null;
        }

        if (slug is null)
        {
            item.CustomSlug = null;
            return null;
        }

        if (!ShareUrls.IsValid(slug))
        {
            return "A custom link uses 1-64 letters, numbers, dots, hyphens or underscores.";
        }

        // A regular user's shares live under their username; without one there's no namespace for a
        // custom link to resolve in. (An admin publishes to the root, so this never blocks them.)
        if (owner.Role != UserRole.Admin && string.IsNullOrEmpty(owner.Username))
        {
            return "Set a username on this account before choosing a custom link.";
        }

        // Must be free in this share's namespace. At the root, that means no other item's stable token
        // and no other admin custom slug; for a user, nothing else of theirs resolves to it.
        var taken = owner.Role == UserRole.Admin
            ? await db.MediaItems.AnyAsync(m => m.Id != item.Id
                                                && (m.Slug == slug || (m.CustomSlug == slug && m.Owner!.Role == UserRole.Admin)), ct)
            : await db.MediaItems.AnyAsync(m => m.Id != item.Id && m.OwnerId == owner.Id
                                                                && (m.Slug == slug || m.CustomSlug == slug), ct);
        if (taken)
        {
            return "That link is already taken. Choose another.";
        }

        item.CustomSlug = slug;
        return null;
    }

    /// <summary>
    /// Normalizes an uploaded image into a stored, content-addressed JPEG poster (scaled down, like an
    /// auto-generated one). Returns the stored file name, or null when the upload is not a usable image.
    /// </summary>
    private async Task<string?> SaveCustomThumbAsync(IFormFile file, int? width, int? height, CancellationToken ct)
    {
        var scratch = storage.ScratchDir;
        var tmpIn = Path.Combine(scratch, $"tmp_{Guid.NewGuid():N}{Path.GetExtension(file.FileName)}");
        var tmpOut = Path.Combine(scratch, $"tmp_{Guid.NewGuid():N}.jpg");
        try
        {
            await using (var fs = System.IO.File.Create(tmpIn))
            {
                await file.CopyToAsync(fs, ct);
            }

            if (!await processor.ResizeThumbnailAsync(tmpIn, tmpOut, width, height, ct))
            {
                return null;
            }

            await using var jpg = System.IO.File.OpenRead(tmpOut);
            var stored = await storage.SaveAsync(jpg, ".jpg", ct);
            return stored.Hash + ".jpg";
        }
        finally
        {
            LocalFiles.TryDelete(tmpIn);
            LocalFiles.TryDelete(tmpOut);
        }
    }

    // Email a published share's public link to one or more addresses (WeTransfer-style). Recipients need
    // no account. Owner-scoped, capped, and gated on the share being published and email being configured.
    [HttpPost("media/{id:int}/email")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> EmailShare(int id, string? recipients, string? message, CancellationToken ct)
    {
        const int maxRecipients = 10;

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var item = await db.MediaItems.OwnedBy(UserId).AsNoTracking().FirstOrDefaultAsync(m => m.Id == id && m.BucketId == null, ct);
        if (item is null)
        {
            this.FlashError("That share no longer exists.");
            return RedirectToAction(nameof(DashboardController.Index), "Dashboard");
        }

        // Only email a link that will actually work for the recipient: the public share page 404s for
        // non-owners unless it's published, finished processing, and not past its expiry.
        if (!item.Published || item.Status != MediaStatus.Ready || Retention.IsExpired(item.ExpiresAt, DateTime.UtcNow))
        {
            this.FlashError("You can email this link once the share is published, ready and not expired.");
            return RedirectToAction(nameof(Edit), new { id });
        }

        if (!await emailSender.IsEnabledAsync(ct))
        {
            this.FlashError("Email isn't set up on this server yet.");
            return RedirectToAction(nameof(Edit), new { id });
        }

        var addresses = (recipients ?? string.Empty)
            .Split([',', ';', ' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var typos = addresses.Where(a => !EmailAddress.IsPlausible(a)).ToList();
        if (typos.Count > 0)
        {
            this.FlashError($"Nothing was sent, this isn't an email address: {string.Join(", ", typos)}.");
            return RedirectToAction(nameof(Edit), new { id });
        }

        if (addresses.Count == 0)
        {
            this.FlashError("Enter at least one valid email address.");
            return RedirectToAction(nameof(Edit), new { id });
        }

        if (addresses.Count > maxRecipients)
        {
            this.FlashError($"You can email up to {maxRecipients} addresses at once.");
            return RedirectToAction(nameof(Edit), new { id });
        }

        var owner = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == UserId, ct);
        var senderName = owner?.Name ?? owner?.Username ?? owner?.Email ?? "Someone";
        var link = config.PublicBaseUrl(Request) + ShareUrls.Path(item, owner?.Username, owner?.Role == UserRole.Admin);
        var note = string.IsNullOrWhiteSpace(message) ? null : message.Trim();
        if (note is { Length: > 500 })
        {
            note = note[..500];
        }

        var msg = await emailComposer.ShareLinkAsync(new ShareLinkEmail(senderName, item.Title, link, note));
        var failed = new List<string>();
        foreach (var address in addresses)
        {
            if (!await emailSender.SendAsync(address, msg.Subject, msg.Html, msg.Text, ct))
            {
                failed.Add(address);
            }
        }

        var sent = addresses.Count - failed.Count;
        if (failed.Count == 0)
        {
            this.FlashSuccess($"Link emailed to {sent} recipient{(sent == 1 ? "" : "s")}.");
        }
        else if (sent > 0)
        {
            this.FlashWarning($"Sent to {sent} of {addresses.Count}. Not sent to: {string.Join(", ", failed)}.");
        }
        else
        {
            this.FlashError("The email couldn't be sent. Try again, or ask an admin to check the email settings.");
        }

        return RedirectToAction(nameof(Edit), new { id });
    }

    // Re-run the conversion under a different profile. Needed because re-uploading the same file is a
    // no-op: ingestion dedups on content and hands back the item that already exists, so without this the
    // choice made at upload could never be taken back.
    //
    // The item stays Ready throughout, so the share keeps serving what it has for the whole re-encode and
    // nothing goes dark. It goes in the backfill lane for the same reason: nobody is waiting on it, and it
    // must not delay somebody's actual upload.
    [HttpPost("media/{id:int}/convert")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ConvertMedia(int id, string? profile, CancellationToken ct)
    {
        if (ConversionProfiles.Parse(profile) is not { } chosen)
        {
            this.FlashError("Choose how to convert the video.");
            return RedirectToAction(nameof(Edit), new { id });
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var item = await db.MediaItems.OwnedBy(UserId).FirstOrDefaultAsync(m => m.Id == id, ct);
        if (item is null)
        {
            return RedirectToAction(nameof(DashboardController.Index), "Dashboard");
        }

        item.Profile = chosen;
        // Clear the tombstone, so an item that failed under the previous profile is genuinely reconsidered
        // rather than skipped as already-hopeless.
        item.ErrorMessage = null;
        await db.SaveChangesAsync(ct);
        // The item stays Ready (its share keeps playing), so status alone wouldn't tell the edit page a
        // re-encode is happening. Enqueuing marks it pending, which the status endpoint surfaces as "Queued"
        // from the click, then the worker's live report takes over. No request-thread write to the progress
        // store, so there's no race with the worker clearing it.
        queue.EnqueueBackfill(item.Id);

        this.FlashSuccess($"Converting again as “{ConversionProfiles.Label(chosen)}”. It keeps playing until the new version is ready.");
        return RedirectToAction(nameof(Edit), new { id });
    }

    [HttpPost("media/{id:int}/delete")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteMedia(int id, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var item = await db.MediaItems.OwnedBy(UserId).FirstOrDefaultAsync(m => m.Id == id, ct);
        if (item is null)
        {
            this.FlashInfo("That file was already deleted.");
            return RedirectToAction(nameof(DashboardController.Index), "Dashboard");
        }

        var bucketId = item.BucketId;
        db.MediaItems.Remove(item);
        await db.SaveChangesAsync(ct);
        await MediaBlobs.DeleteUnreferencedAsync(db, storage, queue, item, ct);

        // A drop-off is managed on its box page; a share on the dashboard. Return to whichever it was.
        if (bucketId is int bid)
        {
            this.FlashSuccess("File deleted.");
            return RedirectToAction(nameof(BoxController.Bucket), "Box", new { id = bid });
        }

        this.FlashSuccess("Share deleted.");
        return RedirectToAction(nameof(DashboardController.Index), "Dashboard");
    }
}
