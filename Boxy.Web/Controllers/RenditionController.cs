using Boxy.Data;
using Boxy.Data.Entities;
using Boxy.Web.Extensions;
using Boxy.Web.Models;
using Boxy.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Boxy.Web.Controllers;

// Playback versions the owner encoded themselves, for when this machine would take all night over it.
[Authorize]
[Route("dashboard")]
public class RenditionController(
    IDbContextFactory<AppDbContext> dbFactory,
    IBlobStore storage,
    MediaProcessor processor,
    VideoSettingsProvider videoSettings,
    MediaProcessingQueue queue,
    QuotaService quota,
    ILogger<RenditionController> logger) : Controller
{
    private int UserId => User.GetUserId();

    // The owner supplies the web version themselves, encoded at home on a fast machine, instead of making
    // this box grind through a long transcode. Accepted only when it already meets the universal contract
    // (H.264 8-bit 4:2:0, AAC/MP3 or no audio) and matches the source's duration, then stored under the
    // exact name the worker would have produced - which is what keeps every existing path working: the
    // startup heal accepts it, a later "convert again" under the same profile reuses it, and a profile
    // switch replaces and cleans it up like any other rendition.
    [HttpPost("media/{id:int}/webversion")]
    [ValidateAntiForgeryToken]
    [DisableRequestSizeLimit]
    [RequestFormLimits(MultipartBodyLengthLimit = long.MaxValue)]
    public async Task<IActionResult> UploadWebVersion(int id, IFormFile? file, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var (item, refusal) = await CheckHandInAsync(db, id, file, false, ct);
        if (item is null || file is null)
        {
            return refusal!;
        }

        var scratch = storage.ScratchDir;
        var tmpIn = Path.Combine(scratch, $"tmp_{Guid.NewGuid():N}{Path.GetExtension(file.FileName)}");
        var tmpOut = Path.Combine(scratch, $"tmp_{Guid.NewGuid():N}.mp4");
        try
        {
            await using (var fs = System.IO.File.Create(tmpIn))
            {
                await file.CopyToAsync(fs, ct);
            }

            var (made, error) = await StageRenditionAsync(tmpIn, tmpOut, item,
                p => MediaProcessor.CanStreamCopyToMp4(p.VideoCodec, p.AudioCodec, p.PixFmt),
                MediaProcessor.UniversalCodecs,
                "This file won't play everywhere. Export it as H.264 (8-bit) with AAC audio.", ct);
            if (made is null)
            {
                this.FlashError(error!);
                return RedirectToAction(nameof(MediaItemController.Edit), "MediaItem", new { id });
            }

            // The remux took a while for a big file; if a conversion was queued or started in the
            // meantime, or a dedup twin appeared, back off rather than overwrite what they rely on.
            if (queue.IsPending(item.Id)
                || await HasTwinAsync(db, item, ct))
            {
                this.FlashWarning("This video changed while your file was uploading. Try again in a moment.");
                return RedirectToAction(nameof(MediaItemController.Edit), "MediaItem", new { id });
            }

            // "Don't convert it" has no web lane to swap - but an owner-supplied H.264 is the missing
            // piece of the Best shape, with zero server encoding: this file becomes the universal lane
            // and the original (H.265 and all) goes back to being offered first to devices that take it.
            // The worker settles that second part via a backfill, because it needs the original (a big
            // download on a remote store, so not for a request thread) - and for THIS item that is only
            // probe, validate and stream-copy work: it adopts the file stored here, never re-encodes.
            if (!ConversionProfiles.Transcodes(item.Profile))
            {
                // The backfill below runs under the global conversion ceiling; with Remux it would
                // collapse the profile straight back to as-uploaded and never adopt this file. Refuse up
                // front instead of storing a rendition nothing will ever reference.
                if ((await videoSettings.GetEffectiveAsync(ct)).ConversionMode != ConversionMode.Full)
                {
                    this.FlashError("This server never converts videos, so this version would not be used. An admin can change that under Settings, Video.");
                    return RedirectToAction(nameof(MediaItemController.Edit), "MediaItem", new { id });
                }

                var bestName = item.ContentHash + ConversionProfiles.WebSuffix(ConversionProfile.Best);
                await storage.PutAsync(bestName, tmpOut, ct);
                item.Profile = ConversionProfile.Best;
                item.ErrorMessage = null;
                await db.SaveChangesAsync(ct);
                queue.EnqueueBackfill(item.Id);

                logger.LogInformation("Owner-supplied web version for {Slug} (was as-uploaded): {Codec} {Width}x{Height}",
                    item.Slug, made.VideoCodec, made.Width, made.Height);
                this.FlashSuccess("Saved. Browsers that can't play the original will get this version.");
                return RedirectToAction(nameof(MediaItemController.Edit), "MediaItem", new { id });
            }

            // Safari's HLS copy must change the moment the mp4 does: repackage it from the exact bytes
            // about to be stored - they are still local here - or clear it, so Safari falls back to
            // progressive rather than keep serving the old video. The H.265 package is untouched: that
            // rendition didn't change.
            item.HlsCodecs = (await videoSettings.GetEffectiveAsync(ct)).EnableHls
                ? await RepackageHlsAsync(item, tmpOut, ConversionProfiles.HlsWebVariant, MediaProcessor.UniversalCodecs, ct)
                : null;
            item.HlsWebStem = item.HlsCodecs is null
                ? null
                : ConversionProfiles.HlsStem(ConversionProfiles.HlsWebVariant, item.Profile);
            if (item.HlsCodecs is null)
            {
                item.HlsHqCodecs = null; // no master playlist without the floor, so don't advertise the rest
            }

            var webName = item.ContentHash + ConversionProfiles.WebSuffix(item.Profile);
            var webSize = new FileInfo(tmpOut).Length; // before PutAsync - it moves the file away
            await storage.PutAsync(webName, tmpOut, ct);

            var (oldWeb, oldHq) = (item.WebFileName, item.HqFileName);
            item.WebFileName = webName;
            item.WebCodec = made.VideoCodec;
            item.WebSizeBytes = webSize;
            item.WebWidth = made.Width;
            item.WebHeight = made.Height;
            item.WebEncoder = "uploaded";
            item.EncodeCrf = null;
            item.EncodePreset = null;
            item.EncodeToneMapped = false;
            item.EncodeMs = null;
            item.Status = MediaStatus.Ready;
            item.ErrorMessage = null;

            // A profile that offers no H.265 rendition must not keep advertising one. It can be here as a
            // leftover of a failed switch away from Best (the fail path restores the old renditions), and
            // this upload is exactly the rescue for that failure - leaving it would keep offering the H.265
            // file and make the startup heal requeue the item on every boot.
            if (!ConversionProfiles.WantsHq(item.Profile))
            {
                item.HqFileName = null;
                item.HqCodecs = null;
                item.HqSizeBytes = null;
                // The master playlist offers the H.265 variant off HlsHqCodecs alone; a profile with no
                // H.265 lane must stop advertising it, and clearing this lets the sweep reclaim the pair.
                item.HlsHqCodecs = null;
            }

            // Last gate, at the save itself: the repackage and store above can take minutes, and a
            // conversion enqueued in that window would fight these columns. The blobs already hold the
            // new bytes; bailing keeps the columns consistent and the queued run settles from there.
            if (queue.IsPending(item.Id))
            {
                this.FlashWarning("A conversion started while your file was uploading. Check the result when it's done, and upload again if needed.");
                return RedirectToAction(nameof(MediaItemController.Edit), "MediaItem", new { id });
            }

            await db.SaveChangesAsync(ct);

            // Drop what this replaced when it lived under another name (a legacy suffix, or an earlier
            // profile's lane) and nothing else references it - the worker's own cleanup rules.
            foreach (var stale in new[] { oldWeb, oldHq })
            {
                if (stale is null || stale == item.WebFileName || stale == item.HqFileName
                    || !ConversionProfiles.IsDerivedRendition(stale))
                {
                    continue;
                }

                if (!await db.MediaItems.AnyAsync(m => m.WebFileName == stale || m.HqFileName == stale, ct))
                {
                    await storage.DeleteAsync(stale, ct);
                }
            }

            await MediaBlobs.DeleteUnreferencedHlsAsync(db, storage, item.Id, item.ContentHash,
                item.HlsWebStem, item.HlsHqCodecs is not null, ct);

            logger.LogInformation("Owner-supplied web version for {Slug}: {Codec} {Width}x{Height} {Bytes} bytes",
                item.Slug, made.VideoCodec, made.Width, made.Height, item.WebSizeBytes);
            this.FlashSuccess("Saved. The share now plays this version.");
        }
        finally
        {
            LocalFiles.TryDelete(tmpIn);
            LocalFiles.TryDelete(tmpOut);
        }

        return RedirectToAction(nameof(MediaItemController.Edit), "MediaItem", new { id });
    }

    // Same idea, for the better rendition: a source with no H.265 of its own (AV1, VP9, plain H.264) gets
    // nothing offered ahead of the H.264 copy, but the owner can encode one at home and hand it in here.
    // Stored under the worker's own name ({hash}-hevc.mp4), and ProduceHqAsync's reuse branch runs before
    // its source gate precisely so a reprocess adopts this file instead of throwing it away.
    [HttpPost("media/{id:int}/hqversion")]
    [ValidateAntiForgeryToken]
    [DisableRequestSizeLimit]
    [RequestFormLimits(MultipartBodyLengthLimit = long.MaxValue)]
    public async Task<IActionResult> UploadHqVersion(int id, IFormFile? file, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var (item, refusal) = await CheckHandInAsync(db, id, file, true, ct);
        if (item is null || file is null)
        {
            return refusal!;
        }

        var scratch = storage.ScratchDir;
        var tmpIn = Path.Combine(scratch, $"tmp_{Guid.NewGuid():N}{Path.GetExtension(file.FileName)}");
        var tmpOut = Path.Combine(scratch, $"tmp_{Guid.NewGuid():N}.mp4");
        try
        {
            await using (var fs = System.IO.File.Create(tmpIn))
            {
                await file.CopyToAsync(fs, ct);
            }

            var (made, error) = await StageRenditionAsync(tmpIn, tmpOut, item,
                p => MediaProcessor.CanKeepAsHq(p.VideoCodec, p.AudioCodec, p.PixFmt),
                MediaProcessor.HqCodecSet,
                "This isn't an H.265 file that browsers can play. Export it as H.265 Main or Main 10 with AAC audio.", ct);
            if (made is null)
            {
                this.FlashError(error!);
                return RedirectToAction(nameof(MediaItemController.Edit), "MediaItem", new { id });
            }

            // A source we can't describe exactly is one we never offer: browsers only SKIP the H.265 file
            // when the codecs string tells them precisely what it is. The remux forced the hvc1 tag, so
            // this only fails on an exotic profile (Rext, 4:4:4 snuck past as e.g. a mislabeled stream).
            if (MediaProcessor.HevcCodecs(made) is not { } codecs)
            {
                this.FlashError("This isn't an H.265 file that browsers can play. Export it as H.265 Main or Main 10 with AAC audio.");
                return RedirectToAction(nameof(MediaItemController.Edit), "MediaItem", new { id });
            }

            if (queue.IsPending(item.Id)
                || await HasTwinAsync(db, item, ct))
            {
                this.FlashWarning("This video changed while your file was uploading. Try again in a moment.");
                return RedirectToAction(nameof(MediaItemController.Edit), "MediaItem", new { id });
            }

            // Safari's HLS copy of this rendition must change along with it; a new package can only ride
            // in a master playlist that exists, so without the web variant there is nothing to update.
            item.HlsHqCodecs = item.HlsCodecs is not null && (await videoSettings.GetEffectiveAsync(ct)).EnableHls
                ? await RepackageHlsAsync(item, tmpOut, ConversionProfiles.HlsHqVariant, MediaProcessor.HqCodecSet, ct)
                : null;

            var hqName = item.ContentHash + ConversionProfiles.HqSuffix;
            var hqSize = new FileInfo(tmpOut).Length; // before PutAsync - it moves the file away
            await storage.PutAsync(hqName, tmpOut, ct);

            var oldHq = item.HqFileName;
            item.HqFileName = hqName;
            item.HqCodecs = codecs;
            item.HqSizeBytes = hqSize;
            // Same last gate as the web version: don't let these columns race a just-queued conversion.
            if (queue.IsPending(item.Id))
            {
                this.FlashWarning("A conversion started while your file was uploading. Check the result when it's done, and upload again if needed.");
                return RedirectToAction(nameof(MediaItemController.Edit), "MediaItem", new { id });
            }

            await db.SaveChangesAsync(ct);

            // The old HQ file can be the ORIGINAL blob (an upload that already was a faststart hvc1 mp4);
            // IsDerivedRendition is what keeps that one safe from this cleanup.
            if (oldHq is not null && oldHq != hqName && ConversionProfiles.IsDerivedRendition(oldHq)
                && !await db.MediaItems.AnyAsync(m => m.WebFileName == oldHq || m.HqFileName == oldHq, ct))
            {
                await storage.DeleteAsync(oldHq, ct);
            }

            await MediaBlobs.DeleteUnreferencedHlsAsync(db, storage, item.Id, item.ContentHash,
                item.HlsWebStem, item.HlsHqCodecs is not null, ct);

            logger.LogInformation("Owner-supplied H.265 rendition for {Slug}: {Codecs} {Bytes} bytes",
                item.Slug, codecs, hqSize);
            this.FlashSuccess("Saved. Devices that support H.265 will use this version.");
        }
        finally
        {
            LocalFiles.TryDelete(tmpIn);
            LocalFiles.TryDelete(tmpOut);
        }

        return RedirectToAction(nameof(MediaItemController.Edit), "MediaItem", new { id });
    }

    // Everything that can rule a file out before its bytes are looked at. Returns the item, or the redirect
    // that explains why not.
    private async Task<(MediaItem? Item, IActionResult? Refusal)> CheckHandInAsync(AppDbContext db, int id, IFormFile? file,
        bool asHq, CancellationToken ct)
    {
        var item = await db.MediaItems.OwnedBy(UserId).FirstOrDefaultAsync(m => m.Id == id, ct);
        if (item is null)
        {
            this.FlashError("That file no longer exists.");
            return (null, RedirectToAction(nameof(DashboardController.Index), "Dashboard"));
        }

        var maxBytes = await quota.MaxUploadBytesAsync(UserId, ct);
        string? problem = null;
        if (file is null || file.Length == 0)
        {
            problem = "Choose a file to upload.";
        }
        else if (item.Kind != MediaKind.Video)
        {
            problem = "Only a video can have another version.";
        }
        else if (asHq && !ConversionProfiles.WantsHq(item.Profile))
        {
            // Only "Best" advertises a second file; on any other profile the heal would rightly flag it.
            problem = $"An H.265 version needs the conversion set to “{ConversionProfiles.Label(ConversionProfile.Best)}”.";
        }
        else if (item.Status is MediaStatus.Uploaded or MediaStatus.Processing || queue.IsPending(item.Id))
        {
            // Both sides would write the same columns. Status alone doesn't cover it: a "convert again" keeps
            // the item Ready the whole run. Failed is fine, this is the rescue for a transcode that timed out.
            problem = "This video is still converting. Wait for that to finish first.";
        }
        else if (await HasTwinAsync(db, item, ct))
        {
            problem = "This video was uploaded more than once. Delete the other copy first.";
        }
        else if (maxBytes > 0 && file.Length > maxBytes)
        {
            problem = $"This file is over the {UploadResults.Mb(maxBytes)} limit.";
        }

        if (problem is null)
        {
            return (item, null);
        }

        this.FlashError(problem);
        return (null, RedirectToAction(nameof(MediaItemController.Edit), "MediaItem", new { id }));
    }

    // Identical bytes are stored once, renditions included, so a hand-in would change what the other item
    // plays too. This does confirm the same file exists on the server, to someone who already has it.
    private static Task<bool> HasTwinAsync(AppDbContext db, MediaItem item, CancellationToken ct)
    {
        return db.MediaItems.AnyAsync(m => m.Id != item.Id && m.ContentHash == item.ContentHash, ct);
    }

    /// <summary>
    /// Repackage one HLS variant from a freshly staged rendition (still local), mirroring the worker's
    /// packaging bar: package, validate, store media before playlist. Returns the variant's CODECS value,
    /// or null when anything declined - the caller then simply stops advertising HLS and the share plays
    /// progressive, exactly like a video the worker never packaged.
    /// </summary>
    private async Task<string?> RepackageHlsAsync(MediaItem item, string localSource, string variant,
        IReadOnlyCollection<string> allowedCodecs, CancellationToken ct)
    {
        var workDir = Path.Combine(storage.ScratchDir, $"tmp_hls_{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(workDir);
            var playlist = Path.Combine(workDir, variant + ".m3u8");
            if (!await processor.PackageHlsAsync(localSource, workDir, variant, variant, ct)
                || await processor.ValidateHlsAsync(playlist, item.DurationSeconds, allowedCodecs, ct) is not { } packaged
                || MediaProcessor.HlsVariantCodecs(packaged) is not { } codecs)
            {
                return null;
            }

            var stem = ConversionProfiles.HlsStem(variant, item.Profile);
            await storage.PutAsync(ConversionProfiles.HlsMediaName(item.ContentHash, stem),
                Path.Combine(workDir, variant + ".m4s"), ct);
            await storage.PutAsync(ConversionProfiles.HlsPlaylistName(item.ContentHash, stem), playlist, ct);
            return codecs;
        }
        finally
        {
            try
            {
                if (Directory.Exists(workDir))
                {
                    Directory.Delete(workDir, true);
                }
            }
            catch
            {
                /* best-effort scratch cleanup; the periodic sweep catches leftovers */
            }
        }
    }

    /// <summary>
    /// Holds an owner-supplied rendition to the same bar as a worker-made file: the caller's codec gate on
    /// the probe, then the same lossless faststart remux every produced file goes through (whatever
    /// container it arrived in), then <see cref="MediaProcessor.ValidateWebOutputAsync"/> - including the
    /// duration check against the original, here enforced BOTH ways, because user input can be the wrong
    /// video entirely and a longer one sails past the validator's truncation-only rule. Returns the probe
    /// of the accepted mp4 now sitting at <paramref name="tmpOut"/>, or an error to flash.
    /// </summary>
    private async Task<(ProbeResult? Made, string? Error)> StageRenditionAsync(string tmpIn, string tmpOut,
        MediaItem item, Func<ProbeResult, bool> accepts, IReadOnlyCollection<string> allowedCodecs,
        string codecError, CancellationToken ct)
    {
        var probe = await processor.ProbeAsync(tmpIn, ct);
        if (probe is null || !accepts(probe))
        {
            return (null, codecError);
        }

        if (!await processor.RemuxFastStartAsync(tmpIn, tmpOut, probe.VideoCodec, ct)
            || await processor.ValidateWebOutputAsync(tmpOut, item.DurationSeconds, allowedCodecs, ct) is not { } made)
        {
            return (null, "This file isn't as long as the original. Make sure it's the same video and the export finished.");
        }

        var madeDuration = made.VideoDuration ?? made.Duration;
        if (item.DurationSeconds is > 1 && madeDuration is { } dur
            && dur > item.DurationSeconds.Value + Math.Max(1.0, item.DurationSeconds.Value * 0.04))
        {
            return (null, "This file is longer than the original, so it doesn't look like the same video.");
        }

        return (made, null);
    }
}
