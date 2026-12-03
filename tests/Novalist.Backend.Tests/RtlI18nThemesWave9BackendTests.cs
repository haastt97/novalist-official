using Novalist.Backend;
using Novalist.Backend.Rpc;
using Novalist.Core.Models;
using Novalist.Core.Services;
using Xunit;

namespace Novalist.Backend.Tests;

public sealed class RtlI18nThemesWave9BackendTests : IDisposable
{
    private readonly string _root;
    private readonly Workspace _workspace;
    private readonly EntityService _entities;
    private readonly WikiRpc _wikiRpc;
    private readonly EntitiesRpc _entitiesRpc;

    public RtlI18nThemesWave9BackendTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "nl-wave9-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _workspace = new Workspace(Path.Combine(_root, "settings"));
        _workspace.Projects.CreateProjectAsync(_root, "Wave9Novel", "Book").GetAwaiter().GetResult();
        _workspace.OpenProjectAsync(_workspace.Projects.ProjectRoot!).GetAwaiter().GetResult();
        _entities = new EntityService(_workspace.Projects);
        _wikiRpc = new WikiRpc(_workspace);
        _entitiesRpc = new EntitiesRpc(_workspace);
    }

    public void Dispose()
    {
        _workspace.Dispose();
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    [Theory]
    [InlineData("en", "true", "Yes")]
    [InlineData("en", "false", "No")]
    [InlineData("de", "TRUE", "Ja")]
    [InlineData("de-DE", "false", "Nein")]
    [InlineData("zh-CN", "true", "是")]
    [InlineData("zh", "false", "否")]
    [InlineData("ar", "true", "نعم")]
    [InlineData("ar-EG", "false", "لا")]
    [InlineData("ru", "true", "Да")]
    [InlineData("ru-RU", "false", "Нет")]
    [InlineData(null, "true", "Yes")]
    [InlineData(null, "false", "No")]
    public void FormatCustomFieldValue_LocalizesBoolFieldAcrossSupportedLanguages(
        string? language, string rawValue, string expected)
    {
        var def = new CustomEntityFieldDefinition { Key = "active", DisplayName = "Active", Type = CustomPropertyType.Bool };

        Assert.Equal(expected, WikiRpc.FormatCustomFieldValue(def, rawValue, language));
    }

    [Fact]
    public void FormatCustomFieldValue_PreservesNonBoolFieldsAndNonBooleanValues()
    {
        var boolDef = new CustomEntityFieldDefinition { Key = "active", Type = CustomPropertyType.Bool };
        var textDef = new CustomEntityFieldDefinition { Key = "notes", Type = CustomPropertyType.String };

        Assert.Equal("maybe", WikiRpc.FormatCustomFieldValue(boolDef, "maybe", "de"));
        Assert.Equal("true", WikiRpc.FormatCustomFieldValue(textDef, "true", "de"));
        Assert.Equal("true", WikiRpc.FormatCustomFieldValue(null, "true", "de"));
    }

    [Fact]
    public async Task WikiArticleAndFocusPeek_LocalizeCustomBoolFieldsUsingUiLanguage()
    {
        await _entities.SaveCustomEntityTypeAsync(new CustomEntityTypeDefinition
        {
            TypeKey = "faction",
            DisplayName = "Faction",
            DefaultFields =
            [
                new CustomEntityFieldDefinition { Key = "secret", DisplayName = "Secret", Type = CustomPropertyType.Bool },
                new CustomEntityFieldDefinition { Key = "active", DisplayName = "Active", Type = CustomPropertyType.Bool },
                new CustomEntityFieldDefinition { Key = "motto", DisplayName = "Motto", Type = CustomPropertyType.String }
            ]
        });

        var faction = new CustomEntityData
        {
            EntityTypeKey = "faction",
            Name = "Lantern Guild",
            Fields = new Dictionary<string, string>
            {
                ["secret"] = "true",
                ["active"] = "false",
                ["motto"] = "Keep the flame"
            }
        };
        await _entities.SaveCustomEntityAsync(faction);

        _workspace.Settings.Settings.Language = "de";

        var article = await _wikiRpc.ArticleAsync("faction", faction.Id);
        Assert.Equal("Ja", article.Infobox.Fields.Single(f => f.LiteralLabel == "Secret").Value);
        Assert.Equal("Nein", article.Infobox.Fields.Single(f => f.LiteralLabel == "Active").Value);
        Assert.Equal("Keep the flame", article.Infobox.Fields.Single(f => f.LiteralLabel == "Motto").Value);

        var peek = await _entitiesRpc.PeekAsync("faction", faction.Id);
        Assert.Equal("Ja", peek.CustomProps.Single(p => p.Key == "Secret").Value);
        Assert.Equal("Nein", peek.CustomProps.Single(p => p.Key == "Active").Value);
        Assert.Equal("Keep the flame", peek.CustomProps.Single(p => p.Key == "Motto").Value);
    }
}
