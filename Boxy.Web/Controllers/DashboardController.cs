using Boxy.Data;
using Boxy.Data.Entities;
using Boxy.Data.Extensions;
using Boxy.Web.Extensions;
using Boxy.Web.Models;
using Boxy.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Boxy.Web.Controllers;

// The signed-in landing page: your shares and your boxes. Every query here and in the controllers next to
// it is scoped to the current account; the admin-only area lives in SettingsController.
[Authorize]
[Route("dashboard")]
public class DashboardController(
    IDbContextFactory<AppDbContext> dbFactory,
    VideoSettingsProvider videoSettings,
    IConfiguration config) : Controller
{
    private const int VideoPageSize = 24;
    public const int FilePageSize = 20;

    private int UserId => User.GetUserId();

    [HttpGet("")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Index(int? vp, string? vs, int? fp, string? fs, string? tab, CancellationToken ct)
    {
        ViewData["Tab"] = tab == "boxes" ? "boxes" : "shares";
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var buckets = await db.Buckets.AsNoTracking().Where(b => b.OwnerId == UserId)
            .OrderByDescending(b => b.CreatedDate).ToListAsync(ct);
        var counts = await db.MediaItems.Where(m => m.BucketId != null && m.Bucket!.OwnerId == UserId)
            .GroupBy(m => m.BucketId!.Value)
            .Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Key, x => x.Count, ct);

        var (vNum, vSort) = Page<MediaItem>.Normalize(vp, vs, MediaSort.Shares.Keys(), MediaSort.Default);
        var (fNum, fSort) = Page<MediaItem>.Normalize(fp, fs, MediaSort.Files.Keys(), MediaSort.Default);
        var vFilter = MediaFilter.From(Request.Query, "v");
        var fFilter = MediaFilter.From(Request.Query, "f");

        var videoQuery = db.MediaItems.AsNoTracking().Where(m => m.BucketId == null && m.OwnerId == UserId);
        var filesQuery = db.MediaItems.AsNoTracking().Where(m => m.BucketId != null && m.Bucket!.OwnerId == UserId);
        var videos = await videoQuery.ToPageAsync(vFilter, vNum, VideoPageSize, vSort, ct);
        var files = await filesQuery.ToPageAsync(fFilter, fNum, FilePageSize, fSort, ct);
        var videoKindCounts = await videoQuery.KindCountsAsync(vFilter, ct);
        var fileKindCounts = await filesQuery.KindCountsAsync(fFilter, ct);

        var me = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == UserId, ct);
        var isAdmin = me?.Role == UserRole.Admin;
        var settings = await db.GetSettingsAsync<PlatformSettings>(ct);
        var quotaBytes = isAdmin ? 0L : Math.Max(0L, me?.QuotaBytes ?? settings.DefaultUserQuotaBytes);

        return View(new AdminDashboardViewModel
        {
            Buckets = buckets,
            BucketCounts = counts,
            Videos = videos,
            Files = files,
            VideosFilter = vFilter,
            FilesFilter = fFilter,
            VideoKindCounts = videoKindCounts,
            FileKindCounts = fileKindCounts,
            BaseUrl = config.PublicBaseUrl(Request),
            OwnerUsername = me?.Username,
            OwnerIsAdmin = isAdmin,
            MaxUploadBytes = isAdmin ? 0L : settings.MaxUploadBytes,
            DefaultProfile = (await videoSettings.GetEffectiveAsync(ct)).DefaultProfile,
            QuotaBytes = quotaBytes,
            UsageBytes = quotaBytes > 0 ? await QuotaService.UsageBytesAsync(db, UserId, ct) : 0
        });
    }
}
