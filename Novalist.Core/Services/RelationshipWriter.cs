using Novalist.Core.Models;

namespace Novalist.Core.Services;

/// <summary>One relationship as it is written: what this entry is to that one.</summary>
/// <param name="InverseRole">
/// What the other entry is back. Empty means the caller does not know, and the
/// other side is left alone rather than guessed at.
/// </param>
/// <param name="LoadedInverseRole">
/// What the inverse box showed when the row was read: the role on the target's
/// own row that points back here. It is how an edit to the box finds the row
/// it is an edit of, so the target's row is changed rather than joined by a
/// second one. Null means the caller never read one - an extension, an import,
/// a shared project - and the row is written the way it always was.
/// </param>
public sealed record RelationshipRow(
    string Role,
    string Target,
    string? Category = null,
    string? InverseRole = null,
    string? LoadedInverseRole = null);

/// <summary>
/// What a relationship write touched besides the entry it was written on.
/// </summary>
/// <param name="Changed">
/// Entries whose own rows were added to or changed and need saving. The subject
/// is not in here: the caller already has it.
/// </param>
/// <param name="Pairs">
/// Role pairs worth remembering, so the next row offers the inverse instead of
/// asking for it to be typed the same way twice.
/// </param>
public sealed record RelationshipWriteResult(
    IReadOnlyList<IEntityData> Changed,
    IReadOnlyList<(string Role, string Inverse)> Pairs);

/// <summary>
/// Writes an entry's relationships, and the other half of each one onto the
/// entry it names.
///
/// A relationship that exists from one side only is worse than none: the graph
/// draws an edge that vanishes when you look from the other end, and a reader
/// of the second entry has no way to know the first one claims anything. So
/// the write-back is not a nicety, and it is not the editor's job either -
/// which is why it lives here rather than in the RPC that used to own it.
/// An extension writing a relationship gets the same rule the Codex applies.
///
/// The subject is mutated in place; every entry is saved by the caller, which
/// is the only thing that knows how each kind is persisted.
/// </summary>
public static class RelationshipWriter
{
    /// <param name="everything">
    /// Every entry in the project, of every type. A relationship row names a
    /// thing, not a character - the target is as likely to be a ship or a
    /// house as a person.
    /// </param>
    public static RelationshipWriteResult Apply(
        IEntityData subject,
        string subjectName,
        IReadOnlyList<RelationshipRow> rows,
        IReadOnlyList<IEntityData> everything)
    {
        subject.Relationships = [.. rows
            // A row with neither a role nor a target is an empty line somebody
            // tabbed through, not a relationship.
            .Where(r => !string.IsNullOrWhiteSpace(r.Role) || !string.IsNullOrWhiteSpace(r.Target))
            .Select(r => new EntityRelationship
            {
                Role = (r.Role ?? string.Empty).Trim(),
                Target = (r.Target ?? string.Empty).Trim(),
                Category = (r.Category ?? string.Empty).Trim()
            })];

        var targets = new RelationshipTargets(everything);
        var changed = new List<IEntityData>();
        var pairs = new List<(string, string)>();

        foreach (var row in rows)
        {
            if (string.IsNullOrWhiteSpace(row.Role)
                || string.IsNullOrWhiteSpace(row.Target)
                || string.IsNullOrWhiteSpace(row.InverseRole))
                continue;

            // An entry relating to itself would write its own inverse onto
            // itself, which reads as two relationships and is one confusion.
            var named = targets.Resolve(row.Target)
                .Where(target => !string.Equals(target.Id, subject.Id, StringComparison.Ordinal))
                .ToList();
            if (named.Count == 0) continue;

            var inverse = row.InverseRole.Trim();
            var loaded = row.LoadedInverseRole?.Trim();
            // The box says what it said when it was read: nothing was asked
            // for. The target is still checked, because the row may since have
            // been pointed at somebody who has no such row yet.
            var authored = loaded == null || !string.Equals(loaded, inverse, StringComparison.Ordinal);

            foreach (var target in named)
            {
                var back = new BackRows(target, subject, subjectName, targets);
                if (back.Write(inverse, authored ? loaded : null)
                    && !changed.Any(c => string.Equals(c.Id, target.Id, StringComparison.Ordinal)))
                    changed.Add(target);
            }

            // A pair nobody typed is not one to learn: it would turn whatever
            // the two entries happen to say into a suggestion.
            if (authored) pairs.Add((row.Role.Trim(), inverse));
        }

        return new RelationshipWriteResult(changed, pairs);
    }

    /// <summary>
    /// What each of the entry's rows shows in its inverse box: the role on the
    /// target's own row that points back at this entry, or empty when there is
    /// no single honest answer.
    ///
    /// Nothing here is stored. The inverse of a relationship lives on the other
    /// entry, which is the only place it can be true; this reads it from there.
    ///
    /// Where a target has more than one row pointing back, a row whose role is
    /// a learned inverse of this row's role is taken first, and what is left is
    /// paired in order - this entry's rows to that target from the top, with
    /// the target's remaining rows from the top - each row used once. A row
    /// naming several entries shows a role only when all of them hold the same
    /// one back.
    /// </summary>
    /// <param name="knownInverses">The inverses the writer has used for a role before.</param>
    public static IReadOnlyList<string> Inverses(
        IEntityData subject,
        IReadOnlyList<IEntityData> everything,
        Func<string, IReadOnlyList<string>> knownInverses)
    {
        var targets = new RelationshipTargets(everything);
        var rows = subject.Relationships;
        var named = rows
            .Select(row => targets.Resolve(row.Target)
                .Where(target => !string.Equals(target.Id, subject.Id, StringComparison.Ordinal))
                .ToList())
            .ToList();

        var unclaimed = new Dictionary<string, List<EntityRelationship>>(StringComparer.Ordinal);
        List<EntityRelationship> Unclaimed(IEntityData target)
        {
            if (!unclaimed.TryGetValue(target.Id, out var back))
                unclaimed[target.Id] = back =
                    [.. target.Relationships.Where(r => targets.PointsAt(r, subject, subject.DisplayName))];
            return back;
        }

        var claimed = named.Select(list => new EntityRelationship?[list.Count]).ToList();
        void Claim(Func<int, EntityRelationship, bool> fits)
        {
            for (var row = 0; row < rows.Count; row++)
                for (var at = 0; at < named[row].Count; at++)
                {
                    if (claimed[row][at] != null) continue;
                    var back = Unclaimed(named[row][at]);
                    var match = back.FirstOrDefault(candidate => fits(row, candidate));
                    if (match == null) continue;
                    claimed[row][at] = match;
                    back.Remove(match);
                }
        }

        Claim((row, candidate) => knownInverses(rows[row].Role)
            .Any(known => RelationshipTargets.Same(known, candidate.Role)));
        Claim((_, _) => true);

        return [.. claimed.Select(Shown)];
    }

    /// <summary>One role, when every entry the row names holds that role back.</summary>
    private static string Shown(EntityRelationship?[] back)
    {
        if (back.Length == 0 || back.Any(row => row == null)) return string.Empty;
        var role = back[0]!.Role;
        return back.All(row => RelationshipTargets.Same(row!.Role, role)) ? role : string.Empty;
    }

    /// <summary>The rows on one entry that point back at the entry being written.</summary>
    private sealed class BackRows(
        IEntityData target, IEntityData subject, string subjectName, RelationshipTargets targets)
    {
        /// <summary>
        /// Makes sure the target says <paramref name="inverse"/> of the subject.
        /// </summary>
        /// <param name="replaced">
        /// The role the writer changed it from, when they did. That row is the
        /// one edited; a second row beside it would say the same relationship
        /// twice in two wordings.
        /// </param>
        /// <returns>Whether the target's rows were changed.</returns>
        public bool Write(string inverse, string? replaced)
        {
            var existing = Find(inverse);
            var shown = string.IsNullOrEmpty(replaced) ? null : Find(replaced);
            if (shown != null && (existing == null || ReferenceEquals(existing, shown)))
            {
                if (string.Equals(shown.Role, inverse, StringComparison.Ordinal)) return false;
                var others = targets.Apart(shown, subject, subjectName);
                if (others == null)
                {
                    shown.Role = inverse;
                    return true;
                }

                // The row speaks for somebody else as well, and what they are
                // called has not changed: the subject leaves it for a row of
                // its own, placed where it was.
                shown.Target = others;
                target.Relationships.Insert(
                    target.Relationships.IndexOf(shown) + 1,
                    new EntityRelationship { Role = inverse, Target = subjectName, Category = shown.Category });
                return true;
            }

            if (existing != null) return false;
            target.Relationships.Add(new EntityRelationship { Role = inverse, Target = subjectName });
            return true;
        }

        private EntityRelationship? Find(string role)
            => target.Relationships.FirstOrDefault(row =>
                RelationshipTargets.Same(row.Role, role) && targets.PointsAt(row, subject, subjectName));
    }
}
