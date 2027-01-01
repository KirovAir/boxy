using Boxy.Data;
using Boxy.Data.Entities;
using Boxy.Web.Extensions;
using Boxy.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;

namespace Boxy.Web.Controllers;

// Uploads by a signed-in account, and replacing the file behind an existing item. The public drop-off
// counterpart is UploadController.
[Authorize]
[Route("dashboard")]
public class DashboardUploadController(
    IDbContextFactory<AppDbContext> dbFactory,
    IngestionService ingestion,
    ChunkedUploadService chunked,
    UploadFinalizer finalizer,
    VideoSettingsProvider videoSettings,
    QuotaService quota,
    IStringLocalizer<Texts> texts,
    ILogger<DashboardUploadController> logger) : Controller
{
    private const string StorageFull = "Your storage is full. Delete something, or ask an admin for more space.";

    private int UserId => User.GetUserId();

    // No-JS fallback: plain multipart form post.
    [HttpPost("upload")]
    [ValidateAntiForgeryToken]
    [DisableRequestSizeLimit]
    [RequestFormLimits(MultipartBodyLengthLimit = long.MaxValue)]
    public async Task<IActionResult> Upload(CancellationToken ct)
    {
        var profile = await ProfileForUploadAsync(ConversionProfiles.Parse(Request.Form["profile"]), ct);
        var expiry = await quota.DefaultExpiryAsync(UserId, ct);
        var maxBytes = await quota.MaxUploadBytesAsync(UserId, ct);
        var count = 0;
        var tooBig = 0;
        var full = false;
        foreach (var file in Request.Form.Files)
        {
            if (file.Length == 0)
            {
                continue;
            }

            if (maxBytes > 0 && file.Length > maxBytes)
            {
                tooBig++;
                continue;
            }

            try
            {
                await using var stream = file.OpenReadStream();
                await ingestion.IngestAsync(UploadSource.FromStream(stream), file.FileName, null, true, null, null, UserId, profile, expiry, maxBytes, UserId, ct);
                count++;
            }
            catch (QuotaExceededException)
            {
                // This file didn't fit; a smaller later one still might, so keep going.
                full = true;
                continue;
            }
        }

        if (tooBig > 0)
        {
            this.FlashError($"{tooBig} file{(tooBig == 1 ? " was" : "s were")} over the {UploadResults.Mb(maxBytes)} limit and skipped.");
        }

        if (full)
        {
            this.FlashError(StorageFull);
        }

        if (count > 0)
        {
            this.FlashSuccess($"Uploaded {count} file{(count == 1 ? "" : "s")}. Processing now.");
        }
        else if (tooBig == 0 && !full)
        {
            this.FlashWarning("No files were selected.");
        }

        return RedirectToAction(nameof(DashboardController.Index), "Dashboard");
    }

    // Chunked engine (JS): same reliable large-file path as the public page. Admin uploads
    // are published immediately.
    [HttpPost("upload/chunk")]
    [IgnoreAntiforgeryToken]
    [RequestSizeLimit(ChunkedUploadService.MaxChunkBytes)]
    public async Task<IActionResult> UploadChunk([FromQuery] string uploadId, [FromQuery] int index, CancellationToken ct)
    {
        return await UploadResults.StoreChunkAsync(
            async () => await chunked.WriteChunkAsync(uploadId, index, Request.Body, await quota.MaxUploadBytesAsync(UserId, ct), ct),
            texts, logger);
    }

    // Existing chunk indices for a resumed admin upload. A part only counts when its length matches the
    // slot the client would put it in, so a stale part is re-sent rather than trusted.
    [HttpGet("upload/chunks")]
    [IgnoreAntiforgeryToken]
    public IActionResult UploadChunks([FromQuery] string uploadId, [FromQuery] long size, [FromQuery] long chunkSize)
    {
        try
        {
            return Json(new { have = chunked.ExistingChunks(uploadId, size, chunkSize) });
        }
        catch (ArgumentException)
        {
            return BadRequest();
        }
    }

    // Assembly runs detached from this request - a multi-GB concatenate outlasts any proxy's read timeout -
    // so this answers with the finished item, or a 202 the client polls on.
    [HttpPost("upload/complete")]
    [IgnoreAntiforgeryToken]
    public async Task<IActionResult> UploadComplete([FromQuery] string uploadId, [FromQuery] int total, [FromQuery] string name,
        [FromQuery] long size, [FromQuery] long chunkSize, [FromQuery] string? profile, CancellationToken ct)
    {
        var layout = new UploadLayout(size, chunkSize, total);
        var chosen = await ProfileForUploadAsync(ConversionProfiles.Parse(profile), ct);
        var expiry = await quota.DefaultExpiryAsync(UserId, ct);
        var maxBytes = await quota.MaxUploadBytesAsync(UserId, ct);
        var userId = UserId;

        var run = finalizer.StartOrJoin(uploadId, (services, jobCt) => UploadResults.AssembleAsync(services, StorageFull,
            async chunked => await chunked.CompleteAsync(uploadId, layout, name, null, true, null, null, userId, chosen, expiry, maxBytes, userId, jobCt)));

        return await UploadResults.AwaitOrAcceptAsync(run);
    }

    [HttpGet("upload/complete/status")]
    [IgnoreAntiforgeryToken]
    public IActionResult UploadCompleteStatus([FromQuery] string uploadId)
    {
        return UploadResults.Describe(finalizer.Find(uploadId));
    }

    // Refused once the assembly has started: pulling the parts out from under it would fail the upload the
    // user is waiting on.
    [HttpPost("upload/abort")]
    [IgnoreAntiforgeryToken]
    public IActionResult UploadAbort([FromQuery] string uploadId)
    {
        try
        {
            if (finalizer.IsRunning(uploadId))
            {
                return Conflict(new { error = "This upload is already being saved." });
            }

            chunked.Abort(uploadId);
        }
        catch (ArgumentException)
        {
            return BadRequest();
        }

        return Ok();
    }

    // Swap in a newer version of a file while keeping its share URL, title, views, and likes. The
    // chunked path (below) is the same reliable engine a new upload uses, with live progress; this
    // multipart action is the no-JS fallback.
    [HttpPost("media/{id:int}/replace")]
    [ValidateAntiForgeryToken]
    [DisableRequestSizeLimit]
    [RequestFormLimits(MultipartBodyLengthLimit = long.MaxValue)]
    public async Task<IActionResult> ReplaceMedia(int id, IFormFile? file, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var item = await db.MediaItems.OwnedBy(UserId).AsNoTracking().FirstOrDefaultAsync(m => m.Id == id, ct);
        if (item is null)
        {
            this.FlashError("That file no longer exists.");
            return RedirectToAction(nameof(DashboardController.Index), "Dashboard");
        }

        if (file is null || file.Length == 0)
        {
            this.FlashWarning("Choose a file to replace it with.");
            return RedirectToAction(nameof(MediaItemController.Edit), "MediaItem", new { id });
        }

        var maxBytes = await quota.MaxUploadBytesAsync(UserId, ct);
        if (maxBytes > 0 && file.Length > maxBytes)
        {
            this.FlashError($"That file is over the {UploadResults.Mb(maxBytes)} upload limit.");
            return RedirectToAction(nameof(MediaItemController.Edit), "MediaItem", new { id });
        }

        try
        {
            await using var stream = file.OpenReadStream();
            await ingestion.ReplaceAsync(id, UploadSource.FromStream(stream), file.FileName, maxBytes, UserId, ct);
            this.FlashSuccess("File replaced. Processing the new version now.");
        }
        catch (QuotaExceededException)
        {
            this.FlashError(StorageFull);
        }

        return RedirectToAction(nameof(MediaItemController.Edit), "MediaItem", new { id });
    }

    // Chunked replace: upload.js stages parts through the shared upload/chunk endpoint, then calls this
    // to assemble them into this existing item. Owner-checked; the chunk staging is item-agnostic.
    [HttpPost("media/{id:int}/replace/complete")]
    [IgnoreAntiforgeryToken]
    public async Task<IActionResult> ReplaceComplete(int id, [FromQuery] string uploadId, [FromQuery] int total,
        [FromQuery] string name, [FromQuery] long size, [FromQuery] long chunkSize, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        if (!await db.MediaItems.OwnedBy(UserId).AnyAsync(m => m.Id == id, ct))
        {
            // A body keeps this a clean 404 for the XHR caller: a bodiless NotFound() would be
            // re-executed by UseStatusCodePagesWithReExecute against the GET-only status page (405).
            return NotFound(new { error = "That file no longer exists." });
        }

        var layout = new UploadLayout(size, chunkSize, total);
        var maxBytes = await quota.MaxUploadBytesAsync(UserId, ct);
        var userId = UserId;

        var run = finalizer.StartOrJoin(uploadId, (services, jobCt) => UploadResults.AssembleAsync(services, StorageFull,
            chunked => chunked.CompleteReplaceAsync(uploadId, layout, name, id, maxBytes, userId, jobCt)));

        return await UploadResults.AwaitOrAcceptAsync(run);
    }

    [HttpGet("media/{id:int}/replace/complete/status")]
    [IgnoreAntiforgeryToken]
    public IActionResult ReplaceCompleteStatus(int id, [FromQuery] string uploadId)
    {
        return UploadResults.Describe(finalizer.Find(uploadId));
    }

    /// <summary>What to do with a video uploaded here: what the uploader picked, else the instance
    /// default. A dashboard upload is a share the uploader owns, so there is no box default in between.</summary>
    private async Task<ConversionProfile> ProfileForUploadAsync(ConversionProfile? chosen, CancellationToken ct = default)
    {
        var settings = await videoSettings.GetEffectiveAsync(ct);
        return ConversionProfiles.Resolve(chosen, null, settings.DefaultProfile);
    }
}
