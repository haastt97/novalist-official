using Novalist.Core.Models;
using Novalist.Core.Services;
using Xunit;

namespace Novalist.Core.Tests.Services;

/// <summary>
/// The rule that a relationship is written on both entries. Pulled out of the
/// RPC so the Codex and an extension get the same one; these are the cases
/// where "written" and "written on both sides" differ.
/// </summary>
public class RelationshipWriterTests
{
    private static CharacterData Person(string name, string surname = "")
        => new() { Id = Guid.NewGuid().ToString(), Name = name, Surname = surname };

    [Fact]
    public void TheSubjectsOwnRowsAreReplacedWholesale()
    {
        var subject = Person("Mara");
        subject.Relationships.Add(new EntityRelationship { Role = "old", Target = "Gone" });

        RelationshipWriter.Apply(subject, "Mara",
            [new RelationshipRow("mother", "Liam")], [subject]);

        Assert.Single(subject.Relationships);
        Assert.Equal("mother", subject.Relationships[0].Role);
        Assert.Equal("Liam", subject.Relationships[0].Target);
    }

    [Fact]
    public void RowsWithNeitherARoleNorATargetAreDropped()
    {
        // An empty line somebody tabbed through is not a relationship.
        var subject = Person("Mara");

        RelationshipWriter.Apply(subject, "Mara",
            [new RelationshipRow("", ""), new RelationshipRow("  ", "   ")], [subject]);

        Assert.Empty(subject.Relationships);
    }

    [Fact]
    public void RolesAndTargetsAreTrimmed()
    {
        var subject = Person("Mara");

        RelationshipWriter.Apply(subject, "Mara",
            [new RelationshipRow("  mother ", " Liam ", "  family ")], [subject]);

        Assert.Equal("mother", subject.Relationships[0].Role);
        Assert.Equal("Liam", subject.Relationships[0].Target);
        Assert.Equal("family", subject.Relationships[0].Category);
    }

    [Fact]
    public void AnInverseRoleAuthorsTheOtherHalf()
    {
        var subject = Person("Mara");
        var liam = Person("Liam");

        var result = RelationshipWriter.Apply(subject, "Mara",
            [new RelationshipRow("mother", "Liam", null, "son")], [subject, liam]);

        Assert.Contains(liam.Relationships, r => r.Role == "son" && r.Target == "Mara");
        Assert.Contains(result.Changed, c => c.Id == liam.Id);
        Assert.Contains(("mother", "son"), result.Pairs);
    }

    [Fact]
    public void WithoutAnInverseRoleTheOtherEntryIsLeftAlone()
    {
        // Guessing what the far side is called is worse than leaving it empty:
        // a wrong role reads as a fact the writer never wrote.
        var subject = Person("Mara");
        var liam = Person("Liam");

        var result = RelationshipWriter.Apply(subject, "Mara",
            [new RelationshipRow("mother", "Liam")], [subject, liam]);

        Assert.Empty(liam.Relationships);
        Assert.Empty(result.Changed);
        Assert.Empty(result.Pairs);
    }

    [Fact]
    public void TheFarSideIsFoundByItsWholeName()
    {
        // A character is two fields, and a row stores the name as displayed.
        var subject = Person("Mara");
        var liam = Person("Liam", "Cole");

        RelationshipWriter.Apply(subject, "Mara",
            [new RelationshipRow("mother", "liam cole", null, "son")], [subject, liam]);

        Assert.Contains(liam.Relationships, r => r.Role == "son");
    }

    [Fact]
    public void AnyKindOfEntryCanBeTheFarSide()
    {
        // A relationship names a thing, not a character: an item's owner has to
        // be authored on the item as much as on the person.
        var subject = Person("Mara");
        var sword = new ItemData { Id = Guid.NewGuid().ToString(), Name = "Dawnedge" };

        var result = RelationshipWriter.Apply(subject, "Mara",
            [new RelationshipRow("owner", "Dawnedge", null, "owned by")], [subject, sword]);

        Assert.Contains(sword.Relationships, r => r.Role == "owned by" && r.Target == "Mara");
        Assert.Contains(result.Changed, c => c.Id == sword.Id);
    }

    [Fact]
    public void ATargetTheProjectDoesNotHaveIsStillWrittenOnTheSubject()
    {
        // The row is what the writer meant; the entry may be created later.
        var subject = Person("Mara");

        var result = RelationshipWriter.Apply(subject, "Mara",
            [new RelationshipRow("mother", "Nobody", null, "son")], [subject]);

        Assert.Single(subject.Relationships);
        Assert.Empty(result.Changed);
    }

    [Fact]
    public void AnEntryRelatingToItselfDoesNotWriteItsOwnInverse()
    {
        var subject = Person("Mara");

        var result = RelationshipWriter.Apply(subject, "Mara",
            [new RelationshipRow("rival", "Mara", null, "rival")], [subject]);

        Assert.Single(subject.Relationships);
        Assert.Empty(result.Changed);
    }

    [Fact]
    public void AnInverseAlreadyThereIsNotAddedTwice()
    {
        var subject = Person("Mara");
        var liam = Person("Liam");
        liam.Relationships.Add(new EntityRelationship { Role = "Son", Target = "mara" });

        var result = RelationshipWriter.Apply(subject, "Mara",
            [new RelationshipRow("mother", "Liam", null, "son")], [subject, liam]);

        Assert.Single(liam.Relationships);
        Assert.Empty(result.Changed);
        // The pair is still worth learning even when nothing had to be written.
        Assert.Contains(("mother", "son"), result.Pairs);
    }

    [Fact]
    public void OneTargetNamedTwiceIsSavedOnce()
    {
        var subject = Person("Mara");
        var liam = Person("Liam");

        var result = RelationshipWriter.Apply(subject, "Mara",
            [
                new RelationshipRow("mother", "Liam", null, "son"),
                new RelationshipRow("teacher", "Liam", null, "student")
            ],
            [subject, liam]);

        Assert.Equal(2, liam.Relationships.Count);
        Assert.Single(result.Changed);
    }

    // ── Which entries a row names ──

    [Fact]
    public void AFirstNameReachesTheOnlyCharacterWhoHasIt()
    {
        // The graph always drew this line; the entry at the end of it got nothing.
        var subject = Person("Mara");
        var liam = Person("Liam", "Cole");

        var result = RelationshipWriter.Apply(subject, "Mara",
            [new RelationshipRow("mother", "Liam", null, "son")], [subject, liam]);

        Assert.Contains(liam.Relationships, r => r.Role == "son" && r.Target == "Mara");
        Assert.Contains(result.Changed, c => c.Id == liam.Id);
    }

    [Fact]
    public void EveryEntryInAListGetsTheOtherHalf()
    {
        var subject = Person("Mara");
        var liam = Person("Liam");
        var amy = Person("Amy", "Cole");

        var result = RelationshipWriter.Apply(subject, "Mara",
            [new RelationshipRow("mother", "Liam, Amy", null, "child")], [subject, liam, amy]);

        Assert.Contains(liam.Relationships, r => r.Role == "child" && r.Target == "Mara");
        Assert.Contains(amy.Relationships, r => r.Role == "child" && r.Target == "Mara");
        Assert.Equal(2, result.Changed.Count);
        Assert.Equal([("mother", "child")], result.Pairs);
    }

    [Fact]
    public void ANameThatFitsMoreThanOneEntryWritesNothingAndTeachesNothing()
    {
        var subject = Person("Mara");
        var first = Person("Liam", "Cole");
        var second = Person("Liam", "Reed");

        var result = RelationshipWriter.Apply(subject, "Mara",
            [new RelationshipRow("mother", "Liam", null, "son")], [subject, first, second]);

        Assert.Empty(first.Relationships);
        Assert.Empty(second.Relationships);
        Assert.Empty(result.Changed);
        Assert.Empty(result.Pairs);
        // The row itself is what the writer typed, and stays.
        Assert.Equal("Liam", Assert.Single(subject.Relationships).Target);
    }

    // ── An inverse box that was read before it was written ──

    private static EntityRelationship Back(string role, string target)
        => new() { Role = role, Target = target };

    [Fact]
    public void ARowSavedAsItWasReadChangesNothingAndTeachesNothing()
    {
        var subject = Person("Mara");
        var liam = Person("Liam");
        liam.Relationships.Add(Back("son", "Mara"));

        var result = RelationshipWriter.Apply(subject, "Mara",
            [new RelationshipRow("mother", "Liam", null, "son", "son")], [subject, liam]);

        Assert.Equal("son", Assert.Single(liam.Relationships).Role);
        Assert.Empty(result.Changed);
        // Whatever two entries happen to say is not a pair anybody typed.
        Assert.Empty(result.Pairs);
    }

    [Fact]
    public void ARowTheTargetWroteByFirstNameIsNotWrittenASecondTime()
    {
        // Liam's row says "Mara"; the subject's whole name is "Mara Vance".
        // Comparing the text alone took the row for missing and added another.
        var subject = Person("Mara", "Vance");
        var liam = Person("Liam");
        liam.Relationships.Add(Back("son", "Mara"));

        var result = RelationshipWriter.Apply(subject, subject.DisplayName,
            [new RelationshipRow("mother", "Liam", null, "son", "son")], [subject, liam]);

        Assert.Single(liam.Relationships);
        Assert.Empty(result.Changed);
    }

    [Fact]
    public void AnEditedInverseChangesTheRowItWasReadFrom()
    {
        var subject = Person("Mara");
        var liam = Person("Liam");
        liam.Relationships.Add(Back("son", "Mara"));
        liam.Relationships.Add(Back("heir", "Mara"));

        var result = RelationshipWriter.Apply(subject, "Mara",
            [new RelationshipRow("mother", "Liam", null, "child", "son")], [subject, liam]);

        // The row the box showed is the one edited; the other row that points
        // back is somebody else's business.
        Assert.Equal(["child", "heir"], liam.Relationships.Select(r => r.Role));
        Assert.Single(result.Changed);
        Assert.Equal([("mother", "child")], result.Pairs);
    }

    [Fact]
    public void OfTwoRowsToOneEntryOnlyTheEditedOnesCounterpartChanges()
    {
        var subject = Person("Mara");
        var liam = Person("Liam");
        liam.Relationships.Add(Back("son", "Mara"));
        liam.Relationships.Add(Back("student", "Mara"));

        RelationshipWriter.Apply(subject, "Mara",
            [
                new RelationshipRow("mother", "Liam", null, "son", "son"),
                new RelationshipRow("teacher", "Liam", null, "apprentice", "student")
            ],
            [subject, liam]);

        Assert.Equal(["son", "apprentice"], liam.Relationships.Select(r => r.Role));
    }

    [Fact]
    public void AnEditThatOnlyChangesTheCaseStillReachesTheRow()
    {
        var subject = Person("Mara");
        var liam = Person("Liam");
        liam.Relationships.Add(Back("son", "Mara"));

        var result = RelationshipWriter.Apply(subject, "Mara",
            [new RelationshipRow("mother", "Liam", null, "Son", "son")], [subject, liam]);

        Assert.Equal("Son", Assert.Single(liam.Relationships).Role);
        Assert.Single(result.Changed);
    }

    [Fact]
    public void AnInverseEditedToOneTheTargetAlreadyHoldsLeavesBothRowsAlone()
    {
        // Renaming "son" to "heir" would leave two identical rows; removing
        // "son" would delete something on an entry nobody asked to change.
        var subject = Person("Mara");
        var liam = Person("Liam");
        liam.Relationships.Add(Back("son", "Mara"));
        liam.Relationships.Add(Back("heir", "Mara"));

        var result = RelationshipWriter.Apply(subject, "Mara",
            [new RelationshipRow("mother", "Liam", null, "heir", "son")], [subject, liam]);

        Assert.Equal(["son", "heir"], liam.Relationships.Select(r => r.Role));
        Assert.Empty(result.Changed);
    }

    [Fact]
    public void ClearingTheInverseRemovesNothingFromTheTarget()
    {
        var subject = Person("Mara");
        var liam = Person("Liam");
        liam.Relationships.Add(Back("son", "Mara"));

        var result = RelationshipWriter.Apply(subject, "Mara",
            [new RelationshipRow("mother", "Liam", null, "", "son")], [subject, liam]);

        Assert.Equal("son", Assert.Single(liam.Relationships).Role);
        Assert.Empty(result.Changed);
        Assert.Empty(result.Pairs);
    }

    [Fact]
    public void DroppingTheRowRemovesNothingFromTheTarget()
    {
        var subject = Person("Mara");
        var liam = Person("Liam");
        liam.Relationships.Add(Back("son", "Mara"));

        var result = RelationshipWriter.Apply(subject, "Mara", [], [subject, liam]);

        Assert.Empty(subject.Relationships);
        Assert.Single(liam.Relationships);
        Assert.Empty(result.Changed);
    }

    [Fact]
    public void ARowPointedAtSomebodyElseSinceItWasReadWritesThereAndLeavesTheFirstAlone()
    {
        // The box still says "son" and the row now names Amy, so Amy is what
        // the writer is looking at. Liam's row is not theirs to lose.
        var subject = Person("Mara");
        var liam = Person("Liam");
        var amy = Person("Amy");
        liam.Relationships.Add(Back("son", "Mara"));

        var result = RelationshipWriter.Apply(subject, "Mara",
            [new RelationshipRow("mother", "Amy", null, "son", "son")], [subject, liam, amy]);

        Assert.Equal("son", Assert.Single(amy.Relationships).Role);
        Assert.Single(liam.Relationships);
        Assert.Equal([amy.Id], result.Changed.Select(c => c.Id));
    }

    [Fact]
    public void AnEditedInverseWhoseRowHasGoneIsWrittenAsANewOne()
    {
        var subject = Person("Mara");
        var liam = Person("Liam");

        RelationshipWriter.Apply(subject, "Mara",
            [new RelationshipRow("mother", "Liam", null, "child", "son")], [subject, liam]);

        Assert.Equal("child", Assert.Single(liam.Relationships).Role);
    }

    [Fact]
    public void AnInverseTypedIntoAnEmptyBoxIsAddedAndLearned()
    {
        var subject = Person("Mara");
        var liam = Person("Liam");
        liam.Relationships.Add(Back("friend", "Somebody Else"));

        var result = RelationshipWriter.Apply(subject, "Mara",
            [new RelationshipRow("mother", "Liam", null, "son", "")], [subject, liam]);

        Assert.Equal(["friend", "son"], liam.Relationships.Select(r => r.Role));
        Assert.Equal([("mother", "son")], result.Pairs);
    }

    [Fact]
    public void AnEditedInverseOnAListChangesTheRowOnEachEntryInIt()
    {
        var subject = Person("Mara");
        var liam = Person("Liam");
        var amy = Person("Amy");
        liam.Relationships.Add(Back("ward", "Mara"));
        amy.Relationships.Add(Back("ward", "Mara"));

        var result = RelationshipWriter.Apply(subject, "Mara",
            [new RelationshipRow("guardian", "Liam, Amy", null, "charge", "ward")], [subject, liam, amy]);

        Assert.Equal("charge", Assert.Single(liam.Relationships).Role);
        Assert.Equal("charge", Assert.Single(amy.Relationships).Role);
        Assert.Equal(2, result.Changed.Count);
    }

    [Fact]
    public void AnEditedInverseOnARowThatSpeaksForSomebodyElseTooLeavesTheirsAsItWas()
    {
        // Liam is the son of Mara and of Tom, in one row. Mara's entry changes
        // what he is to her; what he is to Tom was not hers to change.
        var subject = Person("Mara");
        var tom = Person("Tom", "Vance");
        var liam = Person("Liam");
        liam.Relationships.Add(new EntityRelationship { Role = "son", Target = "Tom, mara", Category = "family" });
        liam.Relationships.Add(Back("friend", "Amy"));

        var result = RelationshipWriter.Apply(subject, "Mara",
            [new RelationshipRow("mother", "Liam", null, "stepson", "son")], [subject, tom, liam]);

        Assert.Equal(
            ["son -> Tom", "stepson -> Mara", "friend -> Amy"],
            liam.Relationships.Select(r => $"{r.Role} -> {r.Target}"));
        Assert.Equal("family", liam.Relationships[1].Category);
        Assert.Single(result.Changed);
    }

    [Fact]
    public void ARowThatNamesTheSameEntryTwiceIsStillOnlyThatEntrys()
    {
        var subject = Person("Mara", "Vance");
        var liam = Person("Liam");
        liam.Relationships.Add(Back("son", "Mara, Mara Vance"));

        RelationshipWriter.Apply(subject, subject.DisplayName,
            [new RelationshipRow("mother", "Liam", null, "stepson", "son")], [subject, liam]);

        Assert.Equal("stepson", Assert.Single(liam.Relationships).Role);
    }

    // ── What the inverse box shows ──

    private static IReadOnlyList<string> NoneLearned(string role) => [];

    private static string[] Shown(IEntityData subject, IEntityData[] everything,
        Func<string, IReadOnlyList<string>>? known = null)
        => [.. RelationshipWriter.Inverses(subject, everything, known ?? NoneLearned)];

    private static CharacterData With(CharacterData person, params (string Role, string Target)[] rows)
    {
        person.Relationships = [.. rows.Select(r => Back(r.Role, r.Target))];
        return person;
    }

    [Fact]
    public void TheBoxShowsTheRoleTheTargetHoldsBack()
    {
        var mara = With(Person("Mara"), ("mother", "Liam"));
        var liam = With(Person("Liam"), ("friend", "Amy"), ("son", "Mara"));

        Assert.Equal(["son"], Shown(mara, [mara, liam]));
    }

    [Fact]
    public void TheBoxIsEmptyWhenTheTargetHoldsNothingBackOrCannotBeFound()
    {
        var mara = With(Person("Mara"),
            ("mother", "Liam"), ("friend", "Nobody"), ("cousin", "Amy"), ("self", "Mara"), ("alone", ""));
        var liam = With(Person("Liam"), ("friend", "Amy"));
        var amyCole = With(Person("Amy", "Cole"), ("cousin", "Mara"));
        var amyReed = With(Person("Amy", "Reed"), ("cousin", "Mara"));

        // Nothing back, nobody by that name, a name two entries share, the
        // entry itself, and no target at all.
        Assert.Equal(["", "", "", "", ""], Shown(mara, [mara, liam, amyCole, amyReed]));
    }

    [Fact]
    public void TwoRowsToOneEntryAreEachGivenTheRoleLearnedForThem()
    {
        // Liam's rows are in the other order, so pairing by position alone
        // would show each box the other's inverse.
        var mara = With(Person("Mara"), ("mother", "Liam"), ("teacher", "Liam"));
        var liam = With(Person("Liam"), ("student", "Mara"), ("son", "Mara"));
        IReadOnlyList<string> Known(string role) => role == "mother" ? ["Son"] : role == "teacher" ? ["Student"] : [];

        Assert.Equal(["son", "student"], Shown(mara, [mara, liam], Known));
    }

    [Fact]
    public void RowsNoLearnedPairDecidesArePairedInOrderAndEachRowIsUsedOnce()
    {
        var mara = With(Person("Mara"), ("mother", "Liam"), ("teacher", "Liam"), ("landlord", "Liam"));
        var liam = With(Person("Liam"), ("son", "Mara"), ("heir", "Mara"));

        // Three rows out, two back: the third box has nothing left to show.
        Assert.Equal(["son", "heir", ""], Shown(mara, [mara, liam]));
    }

    [Fact]
    public void ALearnedPairIsTakenBeforeTheRowsLeftOverArePairedInOrder()
    {
        var mara = With(Person("Mara"), ("landlord", "Liam"), ("mother", "Liam"));
        var liam = With(Person("Liam"), ("son", "Mara"), ("tenant", "Mara"));
        IReadOnlyList<string> Known(string role) => role == "mother" ? ["son"] : [];

        Assert.Equal(["tenant", "son"], Shown(mara, [mara, liam], Known));
    }

    [Fact]
    public void AListShowsARoleOnlyWhenEveryEntryInItHoldsTheSameOneBack()
    {
        var mara = With(Person("Mara"), ("guardian", "Liam, Amy"), ("mother", "Liam, Amy, Tom"), ("host", "Tom, Amy"));
        var liam = With(Person("Liam"), ("ward", "Mara"), ("son", "Mara"));
        var amy = With(Person("Amy"), ("Ward", "Mara"), ("daughter", "Mara"));
        var tom = With(Person("Tom"));

        // Both wards agree. Son and daughter do not, and Tom says nothing - one
        // box cannot honestly speak for all three.
        Assert.Equal(["ward", "", ""], Shown(mara, [mara, liam, amy, tom]));
    }

    [Fact]
    public void ARowTheTargetWroteByFirstNameStillCountsAsPointingBack()
    {
        var mara = With(Person("Mara", "Vance"), ("mother", "Liam"));
        var liam = With(Person("Liam"), ("son", "Mara"));

        Assert.Equal(["son"], Shown(mara, [mara, liam]));
    }
}

