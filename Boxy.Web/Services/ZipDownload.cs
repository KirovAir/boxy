using System.IO.Compression;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Net.Http.Headers;

namespace Boxy.Web.Services;

public record ZipEntry(string ContentHash, string Extension, string? OriginalFileName);

/// <summary>Streams stored files into the response as one zip, without buffering any of them.</summary>
public static class ZipDownload
{
    // Streams the given files into the response as a zip, entry by entry (never buffering a whole file).
    public static async Task StreamAsync(HttpContext http, IBlobStore storage, IReadOnlyList<ZipEntry> files, string zipName, CancellationToken ct)
    {
        // ZipArchive writes synchronously; allow sync IO on this one response so the zip can stream.
        var bodyControl = http.Features.Get<IHttpBodyControlFeature>();
        if (bodyControl is not null)
        {
            bodyControl.AllowSynchronousIO = true;
        }

        http.Response.ContentType = "application/zip";
        var disposition = new ContentDispositionHeaderValue("attachment");
        disposition.SetHttpFileName(zipName); // headers are ASCII; this adds filename* for the rest
        http.Response.Headers.ContentDisposition = disposition.ToString();

        // NoCompression: the contents are already-compressed media, so deflate would just burn CPU.
        using var zip = new ZipArchive(http.Response.Body, ZipArchiveMode.Create, true);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in files)
        {
            var blobName = f.ContentHash + f.Extension;
            if (!await storage.ExistsAsync(blobName, ct))
            {
                continue;
            }

            var name = SafeEntryName(string.IsNullOrWhiteSpace(f.OriginalFileName) ? $"file{f.Extension}" : f.OriginalFileName);
            var entry = zip.CreateEntry(UniqueEntryName(used, name), CompressionLevel.NoCompression);
            await using var entryStream = entry.Open();
            await using var fs = await storage.OpenReadAsync(blobName, ct);
            await fs.CopyToAsync(entryStream, ct);
        }
    }

    // A filesystem-safe, header-safe zip name from the box name.
    public static string FileName(string boxName)
    {
        var safe = new string(boxName.Where(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' or '.').ToArray()).Trim();
        return (string.IsNullOrEmpty(safe) ? "box" : safe) + ".zip";
    }

    // Reduce an uploader-controlled filename to a bare, safe zip entry name: strip any directory parts
    // and traversal so extraction can't escape the target folder (zip-slip).
    private static string SafeEntryName(string name)
    {
        name = name.Replace('\\', '/');
        var slash = name.LastIndexOf('/');
        if (slash >= 0)
        {
            name = name[(slash + 1)..];
        }

        foreach (var c in Path.GetInvalidFileNameChars())
        {
            name = name.Replace(c, '_');
        }

        name = name.Trim();
        return name is "" or "." or ".." ? "file" : name;
    }

    // Keep zip entry names distinct when two drop-offs share an original filename.
    private static string UniqueEntryName(HashSet<string> used, string name)
    {
        if (used.Add(name))
        {
            return name;
        }

        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        for (var i = 2;; i++)
        {
            var candidate = $"{stem} ({i}){ext}";
            if (used.Add(candidate))
            {
                return candidate;
            }
        }
    }
}
