using Boxy.Data;
using Boxy.Data.Entities;
using Boxy.Web.Extensions;
using Boxy.Web.Models;
using Boxy.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Boxy.Web.Controllers;

// One drop-off box: its files, its settings, and everything you can do to it.
[Authorize]
[Route("dashboard")]
public class BoxController(
    IDbContextFactory<AppDbContext> dbFactory,
    IBlobStore storage,
    QuotaService quota,
    IConfiguration config) : Controller
{
    private int UserId => User.GetUserId();

    [HttpPost("buckets/create")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> CreateBucket(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            this.FlashError("Enter a name for the box.");
            return RedirectToAction(nameof(DashboardController.Index), "Dashboard", new { tab = "boxes" });
        }

        var expiry = await quota.DefaultExpiryAsync(UserId);
        await using var db = await dbFactory.CreateDbContextAsync();
        var bucket = new Bucket { Name = name.Trim(), Slug = await NewBucketSlugAsync(db), IsOpen = true, OwnerId = UserId, ExpiresAt = expiry };
        db.Buckets.Add(bucket);
        await db.SaveChangesAsync();

        this.FlashSuccess($"Box “{name.Trim()}” created.");
        return RedirectToAction(nameof(Bucket), new { id = bucket.Id });
    }

    [HttpGet("buckets/{id:int}")]
    public async Task<IActionResult> Bucket(int id, int? p, string? s, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var bucket = await db.Buckets.AsNoTracking().FirstOrDefaultAsync(b => b.Id == id && b.OwnerId == UserId, ct);
        if (bucket is null)
        {
            return NotFound();
        }

        var (num, sort) = Page<MediaItem>.Normalize(p, s, MediaSort.Files.Keys(), MediaSort.Default);
        var filter = MediaFilter.From(Request.Query, "");
        var baseQuery = db.MediaItems.AsNoTracking().Where(m => m.BucketId == id);

        // "Show only this uploader": the chip link carries a one-way code (never the token, which is a
        // delete-credential). Resolve it against this box's own uploaders so the raw token stays here,
        // then narrow before counting so the type chips and pager reflect just that person's files.
        var resolved = await ResolveUploaderAsync(baseQuery, Request.Query["u"].ToString(), ct);
        if (resolved is { } up)
        {
            baseQuery = baseQuery.Where(m => m.UploaderToken == up.Token);
        }

        var files = await baseQuery.ToPageAsync(filter, num, DashboardController.FilePageSize, sort, ct);
        var kindCounts = await baseQuery.KindCountsAsync(filter, ct);

        // The owner's live email (not the cookie claim, which lags an admin-side email change), so the
        // email toggle reflects where the worker would actually send.
        var ownerEmail = await db.Users.Where(u => u.Id == UserId).Select(u => u.Email).FirstOrDefaultAsync(ct);

        return View(new BucketDetailViewModel
        {
            Bucket = bucket, Files = files, Filter = filter, KindCounts = kindCounts,
            ActiveUploader = resolved?.Identity,
            BaseUrl = config.PublicBaseUrl(Request), OwnerEmail = ownerEmail
        });
    }

    // Save what happens to videos dropped in this box. Null (the empty option) means "whatever the site
    // default is at the time", which is deliberately not snapshotted: an admin changing the site default
    // should move every box that hasn't made its own choice.
    [HttpPost("buckets/{id:int}/conversion")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SetConversion(int id, string? profile, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var box = await db.Buckets.FirstOrDefaultAsync(b => b.Id == id && b.OwnerId == UserId, ct);
        if (box is null)
        {
            return RedirectToAction(nameof(Bucket), new { id });
        }

        box.DefaultProfile = ConversionProfiles.Parse(profile);
        await db.SaveChangesAsync(ct);
        this.FlashSuccess("Saved. It applies to videos dropped in from now on.");
        return RedirectToAction(nameof(Bucket), new { id });
    }

    // Open a box up into a shared gallery, or close it back to private-per-uploader. When on, every
    // visitor sees an "everyone's uploads" list on the drop-off page and can preview and download what
    // others dropped in; deleting stays limited to the uploader (and the owner) regardless. Owner-only.
    [HttpPost("buckets/{id:int}/sharing")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SetSharing(int id, bool sharedView, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var box = await db.Buckets.FirstOrDefaultAsync(b => b.Id == id && b.OwnerId == UserId, ct);
        if (box is null)
        {
            return RedirectToAction(nameof(Bucket), new { id });
        }

        box.SharedView = sharedView;
        await db.SaveChangesAsync(ct);
        this.FlashSuccess(sharedView
            ? "Shared view is on. Everyone with the link now sees and can download every file in this box."
            : "Shared view is off. Each visitor sees only the files they dropped in.");
        return RedirectToAction(nameof(Bucket), new { id });
    }

    // Save the box's drop-off notification settings: a webhook URL and/or email-me toggle (owner-only).
    [HttpPost("buckets/{id:int}/notifications")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SetNotifications(int id, string? webhookUrl, bool emailOnDrop, CancellationToken ct)
    {
        var url = string.IsNullOrWhiteSpace(webhookUrl) ? null : webhookUrl.Trim();
        if (url is not null && (!Uri.TryCreate(url, UriKind.Absolute, out var u)
                                || (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps)))
        {
            this.FlashError("Enter a web address starting with https:// or http://, or leave it empty.");
            return RedirectToAction(nameof(Bucket), new { id });
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var box = await db.Buckets.FirstOrDefaultAsync(b => b.Id == id && b.OwnerId == UserId, ct);
        if (box is null)
        {
            return RedirectToAction(nameof(Bucket), new { id });
        }

        if (url is not null && url != box.WebhookUrl)
        {
            // A new address only hears about what comes in from now on, not the whole box.
            box.WebhookNotifiedAt = DateTime.UtcNow;
        }

        box.WebhookUrl = url;
        if (emailOnDrop && !box.EmailOnDrop)
        {
            box.EmailNotifiedAt = DateTime.UtcNow;
        }

        box.EmailOnDrop = emailOnDrop;
        await db.SaveChangesAsync(ct);
        this.FlashSuccess("Notification settings saved.");
        return RedirectToAction(nameof(Bucket), new { id });
    }

    // Restart a box's expiry countdown (or clear it, if retention is off / the owner is an admin).
    // Also un-expires a box that's in its grace window.
    [HttpPost("buckets/{id:int}/keep")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> KeepBucket(int id, CancellationToken ct)
    {
        var expiry = await quota.DefaultExpiryAsync(UserId, ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var affected = await db.Buckets.Where(b => b.Id == id && b.OwnerId == UserId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(b => b.ExpiresAt, expiry)
                .SetProperty(b => b.ExpiryRemindedAt, (DateTime?)null), ct);
        if (affected > 0)
        {
            this.FlashSuccess(expiry is null ? "This box will no longer expire." : $"Kept. The box now expires on {expiry:d MMMM yyyy}.");
        }

        return RedirectToAction(nameof(Bucket), new { id });
    }

    [HttpPost("buckets/{id:int}/toggle")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ToggleBucket(int id)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var bucket = await db.Buckets.FirstOrDefaultAsync(b => b.Id == id && b.OwnerId == UserId);
        if (bucket is null)
        {
            this.FlashError("That box no longer exists.");
            return RedirectToAction(nameof(DashboardController.Index), "Dashboard", new { tab = "boxes" });
        }

        bucket.IsOpen = !bucket.IsOpen;
        await db.SaveChangesAsync();

        // Stay on the box page (that's where the toggle lives) and confirm what changed.
        this.FlashSuccess(bucket.IsOpen ? "Uploads reopened for this box." : "Uploads closed for this box.");
        return RedirectToAction(nameof(Bucket), new { id });
    }

    [HttpPost("buckets/{id:int}/delete")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteBucket(int id)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        if (!await db.Buckets.AnyAsync(b => b.Id == id && b.OwnerId == UserId))
        {
            this.FlashInfo("That box was already deleted.");
            return RedirectToAction(nameof(DashboardController.Index), "Dashboard", new { tab = "boxes" });
        }

        // Keep the box's drop-off files, but adopt them to the owner first: deleting the box nulls
        // their BucketId (FK set-null), and an item with no box and no owner falls out of every
        // dashboard query. Ownership is confirmed above, so this only touches the owner's own files.
        // They expire like any other share from here on.
        var expiry = await quota.DefaultExpiryAsync(UserId);
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.MediaItems.Where(m => m.BucketId == id).ExecuteUpdateAsync(s => s
            .SetProperty(m => m.OwnerId, UserId)
            .SetProperty(m => m.ExpiresAt, expiry));
        await db.Buckets.Where(b => b.Id == id).ExecuteDeleteAsync();
        await tx.CommitAsync();

        this.FlashSuccess("Box deleted. Its files are now under Shares, as drafts.");
        return RedirectToAction(nameof(DashboardController.Index), "Dashboard", new { tab = "boxes" });
    }

    // Grab every file dropped into a box as one zip. Streamed entry-by-entry so a box of multi-GB
    // footage never buffers in memory. Owner-only.
    [HttpGet("buckets/{id:int}/download-all")]
    public async Task<IActionResult> DownloadBox(int id, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var bucket = await db.Buckets.AsNoTracking().FirstOrDefaultAsync(b => b.Id == id && b.OwnerId == UserId, ct);
        if (bucket is null)
        {
            return NotFound();
        }

        var files = await db.MediaItems.AsNoTracking().Where(m => m.BucketId == id)
            .OrderBy(m => m.CreatedDate)
            .Select(m => new ZipEntry(m.ContentHash, m.Extension, m.OriginalFileName))
            .ToListAsync(ct);
        if (files.Count == 0)
        {
            this.FlashInfo("This box has no files to download yet.");
            return RedirectToAction(nameof(Bucket), new { id });
        }

        await ZipDownload.StreamAsync(HttpContext, storage, files, ZipDownload.FileName(bucket.Name), ct);
        return new EmptyResult();
    }

    /// <summary>Turn an uploader-chip <c>code</c> (a one-way hash, safe in a URL) back into the actual
    /// <c>UploaderToken</c> to filter by - matched only against the distinct uploaders of this very box,
    /// so the token is never accepted from, nor echoed to, the client. Returns null when the code is
    /// absent or matches nobody (a hand-edited URL simply shows the unfiltered box).</summary>
    private static async Task<(string Token, UploaderIdentity Identity)?> ResolveUploaderAsync(
        IQueryable<MediaItem> boxQuery, string? code, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(code))
        {
            return null;
        }

        var tokens = await boxQuery.Where(m => m.UploaderToken != null)
            .Select(m => m.UploaderToken!).Distinct().ToListAsync(ct);
        foreach (var token in tokens)
        {
            if (UploaderIdentity.For(token) is { } identity && identity.Code == code)
            {
                return (token, identity);
            }
        }

        return null;
    }

    private static async Task<string> NewBucketSlugAsync(AppDbContext db)
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var slug = SlugGenerator.New(8);
            if (!await db.Buckets.AnyAsync(b => b.Slug == slug))
            {
                return slug;
            }
        }

        return SlugGenerator.New(12);
    }
}
