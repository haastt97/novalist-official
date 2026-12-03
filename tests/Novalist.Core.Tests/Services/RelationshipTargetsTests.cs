using Novalist.Core.Models;
using Novalist.Core.Services;
using Xunit;

namespace Novalist.Core.Tests.Services;

/// <summary>
/// Which entries a row's target names. One reading, because the graph and the
/// write-back each had their own and disagreed about first names and lists.
/// </summary>
public class RelationshipTargetsTests
{
    private static CharacterData Person(string name, string surname = "")
        => new() { Id = Guid.NewGuid().ToString(), Name = name, Surname = surname };

    private static string[] Ids(RelationshipTargets targets, string? text)
        => [.. targets.Resolve(text).Select(e => e.Id)];

    [Fact]
    public void AWholeNameNamesItsEntryWhateverTheCaseOrSpacing()
    {
        var liam = Person("Liam", "Cole");
        var targets = new RelationshipTargets([Person("Amy"), liam]);

        Assert.Equal([liam.Id], Ids(targets, "  liam COLE "));
    }

    [Fact]
    public void AFirstNameNamesTheOnlyCharacterWhoHasIt()
    {
        var liam = Person("Liam", "Cole");
        var targets = new RelationshipTargets([Person("Amy", "Cole"), liam]);

        Assert.Equal([liam.Id], Ids(targets, "Liam"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AWholeNameWinsOverSomebodyElsesFirstName(bool wholeNameFirst)
    {
        // "Liam" is one person's entire name and another's first name. The row
        // means the first of them, whichever order the entries are read in.
        var justLiam = Person("Liam");
        var liamCole = Person("Liam", "Cole");
        IEntityData[] everything = wholeNameFirst ? [justLiam, liamCole] : [liamCole, justLiam];

        Assert.Equal([justLiam.Id], Ids(new RelationshipTargets(everything), "Liam"));
    }

    [Fact]
    public void AFirstNameTwoCharactersShareNamesNeither()
    {
        var targets = new RelationshipTargets([Person("Liam", "Cole"), Person("Liam", "Reed")]);

        Assert.Empty(Ids(targets, "Liam"));
    }

    [Fact]
    public void ANameTwoEntriesShareNamesNeitherWhateverKindTheyAre()
    {
        // A person and a ship called the same thing are two candidates, and
        // choosing one would write a relationship onto the wrong one half the time.
        var rose = Person("Rose");
        var ship = new ItemData { Id = "ship", Name = "Rose" };

        Assert.Empty(Ids(new RelationshipTargets([rose, ship]), "Rose"));
    }

    [Fact]
    public void AnEntryOfAnyKindIsNamedByItsName()
    {
        var place = new LocationData { Id = "foundry", Name = "The Foundry" };
        var law = new LoreData { Id = "law", Name = "The Salt Law" };
        var guild = new CustomEntityData { Id = "guild", Name = "The Guild", EntityTypeKey = "faction" };
        var targets = new RelationshipTargets([Person("Mara"), place, law, guild]);

        Assert.Equal(["foundry"], Ids(targets, "the foundry"));
        Assert.Equal(["law"], Ids(targets, "The Salt Law"));
        Assert.Equal(["guild"], Ids(targets, "The Guild"));
    }

    [Fact]
    public void ACommaSeparatedListNamesEachEntryOnceInOrder()
    {
        var liam = Person("Liam", "Cole");
        var amy = Person("Amy");
        var targets = new RelationshipTargets([amy, liam]);

        Assert.Equal([liam.Id, amy.Id], Ids(targets, "Liam, Amy ,, liam cole"));
    }

    [Fact]
    public void AListSkipsTheNamesThatFitNobodyOrMoreThanOne()
    {
        var amy = Person("Amy");
        var targets = new RelationshipTargets([amy, Person("Liam", "Cole"), Person("Liam", "Reed")]);

        Assert.Equal([amy.Id], Ids(targets, "Liam, Nobody, Amy"));
    }

    [Fact]
    public void ANameWithACommaOfItsOwnIsReadWholeBeforeItIsReadAsAList()
    {
        var brave = Person("Mira, the Brave");
        var mira = Person("Mira");
        var targets = new RelationshipTargets([mira, brave]);

        Assert.Equal([brave.Id], Ids(targets, "Mira, the Brave"));
    }

    [Fact]
    public void AnAliasIsNotAName()
    {
        // Neither the graph nor the write-back ever followed an alias, and a
        // row that silently started to would change what old projects draw.
        var liam = Person("Liam", "Cole");
        liam.Aliases.Add("The Fox");

        Assert.Empty(Ids(new RelationshipTargets([liam]), "The Fox"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(" , ")]
    public void NothingIsNamedByNoText(string? text)
        => Assert.Empty(Ids(new RelationshipTargets([Person("Liam")]), text));

    [Fact]
    public void ARowPointsAtAnEntryItNamesByFirstNameOrInAList()
    {
        var mara = Person("Mara", "Vance");
        var targets = new RelationshipTargets([mara, Person("Liam")]);

        Assert.True(targets.PointsAt(new EntityRelationship { Target = "Mara" }, mara, mara.DisplayName));
        Assert.True(targets.PointsAt(new EntityRelationship { Target = "Liam, mara vance" }, mara, mara.DisplayName));
        Assert.False(targets.PointsAt(new EntityRelationship { Target = "Liam" }, mara, mara.DisplayName));
    }

    [Fact]
    public void ARowSayingTheNameOutrightPointsAtItEvenWhenTheNameIsShared()
    {
        // Two entries are called Mara, so the name alone resolves to neither -
        // but a row that says "Mara" is not missing from either of them.
        var mara = Person("Mara");
        var targets = new RelationshipTargets([mara, Person("Mara")]);

        Assert.True(targets.PointsAt(new EntityRelationship { Target = " mara " }, mara, "Mara"));
    }

    [Fact]
    public void ARowWithNoTargetPointsAtNobodyNotEvenAnEntryWithNoName()
    {
        var nameless = Person("");

        Assert.False(new RelationshipTargets([nameless])
            .PointsAt(new EntityRelationship { Target = "" }, nameless, nameless.DisplayName));
    }
}
