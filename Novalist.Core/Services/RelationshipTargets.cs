using Novalist.Core.Models;

namespace Novalist.Core.Services;

/// <summary>
/// Which entries a relationship row's target names.
///
/// A row stores what the writer typed, and nothing else: "Liam", "Liam Cole",
/// "Liam, Amy". The graph read that one way - first names counted, a comma made
/// a list - and the write-back read it another, as one whole display name. So a
/// row could draw a line on the graph and still write nothing on the entry at
/// the other end of it, and the graph's own neighbourhood walk disagreed with
/// the lines the canvas drew.
///
/// This is the one reading. Everything that follows a row to the entries it
/// names asks here, against every entry in the project rather than whichever
/// kinds happen to be on screen.
/// </summary>
/// <param name="everything">
/// Every entry of every type. A name is only unambiguous among all of them: a
/// sword and a person called the same thing are two candidates, whether or not
/// swords are being shown.
/// </param>
public sealed class RelationshipTargets(IReadOnlyList<IEntityData> everything)
{
    /// <summary>
    /// The entries the text names, in the order it names them, each once.
    ///
    /// The whole text is tried as one name first, because a name can hold a
    /// comma of its own. Only when it names nobody is it read as a list. A name
    /// that fits more than one entry names none of them: picking one would
    /// write a relationship onto somebody the writer may not have meant.
    /// </summary>
    public IReadOnlyList<IEntityData> Resolve(string? target)
    {
        var text = (target ?? string.Empty).Trim();
        if (text.Length == 0) return [];

        var whole = Named(text);
        if (whole.Count > 0) return whole.Count == 1 ? whole : [];

        var found = new List<IEntityData>();
        foreach (var name in text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var named = Named(name);
            if (named.Count == 1 && !found.Any(e => string.Equals(e.Id, named[0].Id, StringComparison.Ordinal)))
                found.Add(named[0]);
        }
        return found;
    }

    /// <summary>
    /// Whether a row on some other entry names this one.
    ///
    /// The name as written counts on its own, so a row that already says
    /// "Mara" is never taken for missing just because two entries are called
    /// that - the mistake that would add the same row again on every save.
    /// </summary>
    public bool PointsAt(EntityRelationship row, IEntityData entry, string entryName)
        => (!string.IsNullOrWhiteSpace(entryName) && Same(row.Target, entryName))
            || Resolve(row.Target).Any(e => string.Equals(e.Id, entry.Id, StringComparison.Ordinal));

    /// <summary>
    /// The row's target with this entry taken out of it, or null when the row
    /// names nobody else.
    ///
    /// A row can speak for several entries at once - "son" of "Mara, Tom" - and
    /// a change to what one of them is called must not rewrite the other's.
    /// </summary>
    public string? Apart(EntityRelationship row, IEntityData entry, string entryName)
    {
        var text = (row.Target ?? string.Empty).Trim();
        if (Same(text, entryName) || Named(text).Count > 0) return null;

        var others = text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(name => !Same(name, entryName)
                && !(Named(name) is [var only] && string.Equals(only.Id, entry.Id, StringComparison.Ordinal)))
            .ToList();
        return others.Count == 0 ? null : string.Join(", ", others);
    }

    /// <summary>
    /// Everything called exactly this, or failing that every character whose
    /// first name it is. A full name always wins over somebody else's first
    /// name, whichever order the entries come in.
    /// </summary>
    private List<IEntityData> Named(string name)
    {
        var exact = everything.Where(e => Same(e.DisplayName, name)).ToList();
        if (exact.Count > 0) return exact;
        return [.. everything.Where(e => e is CharacterData character && Same(character.Name, name))];
    }

    internal static bool Same(string? left, string? right)
        => string.Equals((left ?? string.Empty).Trim(), (right ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase);
}
