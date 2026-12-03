using System.Globalization;
using Novalist.Core.Services;
using Novalist.Core.Tests.TestHelpers;
using Xunit;

namespace Novalist.Core.Tests.Services;

public sealed class RtlI18nThemesWave9Tests
{
    [Theory]
    [InlineData("de-DE", "de")]
    [InlineData("de-AT", "de")]
    [InlineData("zh-CN", "zh-CN")]
    [InlineData("zh-Hans", "zh-CN")]
    [InlineData("zh-SG", "zh-CN")]
    [InlineData("ar-SA", "ar")]
    [InlineData("ru-RU", "ru")]
    [InlineData("en-US", "en")]
    [InlineData("fr-FR", "en")]
    public async Task SettingsService_FirstLaunch_DetectsSupportedOsLanguages(string cultureName, string expectedLanguage)
    {
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = new CultureInfo(cultureName);
            using var dir = new TempDir();
            var sut = new SettingsService(dir.Path);

            await sut.LoadAsync();

            Assert.Equal(expectedLanguage, sut.Settings.Language);
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [Fact]
    public async Task SettingsService_ExistingSettingsFile_PreservesSavedLanguageOverOsCulture()
    {
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = new CultureInfo("de-DE");
            using var dir = new TempDir();
            var sut = new SettingsService(dir.Path);
            sut.Settings.Language = "ru";
            await sut.SaveAsync();

            var reloaded = new SettingsService(dir.Path);
            await reloaded.LoadAsync();

            Assert.Equal("ru", reloaded.Settings.Language);
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [Theory]
    [InlineData("de", "Wörter", "Noch keine Zusammenfassung.", "Noch nichts zu berichten.", "Perspektive", "Szenen", "Wörter", "Anteil", "Gesamt")]
    [InlineData("de-CH", "Wörter", "Noch keine Zusammenfassung.", "Noch nichts zu berichten.", "Perspektive", "Szenen", "Wörter", "Anteil", "Gesamt")]
    [InlineData("zh-CN", "字", "暂无大纲。", "暂无可报告的内容。", "视角", "场景", "字数", "占比", "总计")]
    [InlineData("zh", "字", "暂无大纲。", "暂无可报告的内容。", "视角", "场景", "字数", "占比", "总计")]
    [InlineData("ar", "كلمة", "لا يوجد ملخص بعد.", "لا يوجد ما يُعرَض بعد.", "وجهة النظر", "المشاهد", "الكلمات", "النسبة", "الإجمالي")]
    [InlineData("ar-EG", "كلمة", "لا يوجد ملخص بعد.", "لا يوجد ما يُعرَض بعد.", "وجهة النظر", "المشاهد", "الكلمات", "النسبة", "الإجمالي")]
    [InlineData("ru", "слов", "Синопсиса пока нет.", "Пока нечего включить в отчёт.", "Точка зрения", "Сцены", "Слова", "Доля", "Итого")]
    [InlineData("ru-RU", "слов", "Синопсиса пока нет.", "Пока нечего включить в отчёт.", "Точка зрения", "Сцены", "Слова", "Доля", "Итого")]
    [InlineData("en", "words", "No synopsis yet.", "Nothing to report yet.", "Point of view", "Scenes", "Words", "Share", "Total")]
    [InlineData("fr-FR", "words", "No synopsis yet.", "Nothing to report yet.", "Point of view", "Scenes", "Words", "Share", "Total")]
    [InlineData(null, "words", "No synopsis yet.", "Nothing to report yet.", "Point of view", "Scenes", "Words", "Share", "Total")]
    [InlineData("   ", "words", "No synopsis yet.", "Nothing to report yet.", "Point of view", "Scenes", "Words", "Share", "Total")]
    public void ReportLabels_ForLanguage_ResolvesLocalizedCopy(
        string? language,
        string wordsSuffix,
        string noSynopsis,
        string nothingToReport,
        string pointOfView,
        string scenes,
        string words,
        string share,
        string total)
    {
        var labels = ReportLabels.ForLanguage(language);

        Assert.Equal(wordsSuffix, labels.WordsSuffix);
        Assert.Equal(noSynopsis, labels.NoSynopsis);
        Assert.Equal(nothingToReport, labels.NothingToReport);
        Assert.Equal(pointOfView, labels.PointOfView);
        Assert.Equal(scenes, labels.Scenes);
        Assert.Equal(words, labels.Words);
        Assert.Equal(share, labels.Share);
        Assert.Equal(total, labels.Total);
    }

    [Fact]
    public void ReportBuilder_SynopsisAndPovBreakdown_RenderLocalizedLabels()
    {
        var labels = ReportLabels.ForLanguage("de");
        var scenes = new[]
        {
            new ReportScene { Chapter = "Kapitel 1", Title = "Ankunft", Synopsis = "Sie öffnet die Tür.", Pov = "Mira", Words = 1200 },
            new ReportScene { Chapter = "Kapitel 1", Title = "Stille", Synopsis = "", Pov = "", Words = 300 }
        };

        var synopsis = ReportBuilder.Synopsis(scenes, "Salzstraße", labels);
        Assert.Contains("# Salzstraße", synopsis);
        Assert.Contains($"{1200:N0} Wörter", synopsis);
        Assert.Contains("_Noch keine Zusammenfassung._", synopsis);

        var emptySynopsis = ReportBuilder.Synopsis([], "Salzstraße", labels);
        Assert.Contains("_Noch nichts zu berichten._", emptySynopsis);

        var pov = ReportBuilder.PovBreakdown(scenes, "Salzstraße", labels);
        Assert.Contains("| Perspektive | Szenen | Wörter | Anteil |", pov);
        Assert.Contains("| **Gesamt** | **2** |", pov);

        var emptyPov = ReportBuilder.PovBreakdown([], "Salzstraße", labels);
        Assert.Contains("_Noch nichts zu berichten._", emptyPov);
    }
}
