using System.Globalization;
using Novalist.Core.Services;
using Novalist.Core.Tests.TestHelpers;
using Xunit;

namespace Novalist.Core.Tests.Services;

/// <summary>Arabic first-launch cases live in <see cref="ArabicInterfaceLanguageTests"/>.</summary>
public class FirstLaunchInterfaceLanguageTests
{
    [Theory]
    [InlineData("ru-RU", "ru")]
    [InlineData("ru-KZ", "ru")]
    [InlineData("fr-FR", "en")]
    public async Task FirstLaunchUsesTheOperatingSystemLanguageWhateverItsRegion(string culture, string expected)
    {
        using var directory = new TempDir();
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = new CultureInfo(culture);
            var settings = new SettingsService(directory.Path);
            await settings.LoadAsync();

            Assert.Equal(expected, settings.Settings.Language);
            Assert.Equal("en", settings.Settings.AutoReplacementLanguage);
        }
        finally { CultureInfo.CurrentUICulture = previous; }
    }
}
