namespace MuseDesktop.Core;

// ───────────────── settings row filter (2026-12-09) ─────────────────

/// <summary>
/// One searchable Settings row: the section it lives in, a stable
/// key for the row, the section's display text, and the row's own
/// display text (its label and description words, in the window's
/// language). The shell builds these from the live controls, so the
/// words a user sees are the words that find the row — no second,
/// hand-kept list to drift from the layout.
/// </summary>
public sealed record SettingsRowEntry(string SectionId, string RowKey, string SectionText, string RowText);

/// <summary>The rows and sections a search leaves visible.</summary>
public sealed record SettingsRowFilterResult(
    IReadOnlySet<string> VisibleRowKeys,
    IReadOnlySet<string> VisibleSectionIds);

/// <summary>
/// The row-level half of Settings search. The section-level half
/// (<see cref="SettingsSearch"/>) finds sections by title and
/// keyword; this filter finds individual rows by their visible,
/// localized text. The rule is a plain case-insensitive substring
/// match: a row stays visible when the query appears in its own
/// text or in its section's title (a search for a section's name
/// keeps the whole section), and a section stays visible when any
/// of its rows stays visible. A blank query shows everything,
/// exactly as if no search ran. The shell only applies visibility;
/// every decision lives here and is unit-tested.
/// </summary>
public static class SettingsRowFilter
{
    public static SettingsRowFilterResult Filter(string? query, IReadOnlyList<SettingsRowEntry> entries)
    {
        var allRowKeys = new HashSet<string>(entries.Select(e => e.RowKey));
        var allSectionIds = new HashSet<string>(entries.Select(e => e.SectionId));
        if (string.IsNullOrWhiteSpace(query))
            return new SettingsRowFilterResult(allRowKeys, allSectionIds);

        var needle = query.Trim();
        var visibleRows = new HashSet<string>();
        var visibleSections = new HashSet<string>();
        foreach (var entry in entries)
        {
            if (entry.RowText.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || entry.SectionText.Contains(needle, StringComparison.OrdinalIgnoreCase))
            {
                visibleRows.Add(entry.RowKey);
                visibleSections.Add(entry.SectionId);
            }
        }
        return new SettingsRowFilterResult(visibleRows, visibleSections);
    }
}
