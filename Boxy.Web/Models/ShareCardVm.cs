using Boxy.Data.Entities;

namespace Boxy.Web.Models;

/// <summary>One share in the library: the item, its path on this host, and the absolute link to copy.</summary>
public sealed record ShareCardVm(MediaItem Item, string Path, string Url);
