namespace Boxy.Web.Models;

/// <summary>The shared admin page header: an optional back link, the h1 title, and any status tags.</summary>
public class PageHeader
{
    public required string Title { get; init; }

    public bool Back { get; init; }

    /// <summary>Where the back link points and what it says, when that isn't the shares list.</summary>
    public string? BackHref { get; init; }

    public string? BackLabel { get; init; }

    /// <summary>Status tags after the title, as (text, tag modifier class) pairs.</summary>
    public IReadOnlyList<(string Text, string Css)> Tags { get; init; } = [];
}
