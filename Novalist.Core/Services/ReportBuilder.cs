using System.Globalization;
using System.Text;

namespace Novalist.Core.Services;

/// <summary>One scene, as a report needs to see it.</summary>
public sealed class ReportScene
{
    public string Chapter { get; init; } = string.Empty;
    public int ChapterNumber { get; init; }
    public string Title { get; init; } = string.Empty;
    public string Synopsis { get; init; } = string.Empty;
    public string Pov { get; init; } = string.Empty;
    public int Words { get; init; }
}

/// <summary>Localized headings and empty-state copy for generated reports.</summary>
public sealed record ReportLabels
{
    public string WordsSuffix { get; init; } = "words";
    public string NoSynopsis { get; init; } = "No synopsis yet.";
    public string NothingToReport { get; init; } = "Nothing to report yet.";
    public string PointOfView { get; init; } = "Point of view";
    public string Scenes { get; init; } = "Scenes";
    public string Words { get; init; } = "Words";
    public string Share { get; init; } = "Share";
    public string Total { get; init; } = "Total";

    public static ReportLabels English { get; } = new();

    public static ReportLabels ForLanguage(string? language) => NormalizeLanguage(language) switch
    {
        "de" => new ReportLabels
        {
            WordsSuffix = "Wörter",
            NoSynopsis = "Noch keine Zusammenfassung.",
            NothingToReport = "Noch nichts zu berichten.",
            PointOfView = "Perspektive",
            Scenes = "Szenen",
            Words = "Wörter",
            Share = "Anteil",
            Total = "Gesamt"
        },
        "zh-cn" => new ReportLabels
        {
            WordsSuffix = "字",
            NoSynopsis = "暂无大纲。",
            NothingToReport = "暂无可报告的内容。",
            PointOfView = "视角",
            Scenes = "场景",
            Words = "字数",
            Share = "占比",
            Total = "总计"
        },
        "ar" => new ReportLabels
        {
            WordsSuffix = "كلمة",
            NoSynopsis = "لا يوجد ملخص بعد.",
            NothingToReport = "لا يوجد ما يُعرَض بعد.",
            PointOfView = "وجهة النظر",
            Scenes = "المشاهد",
            Words = "الكلمات",
            Share = "النسبة",
            Total = "الإجمالي"
        },
        "ru" => new ReportLabels
        {
            WordsSuffix = "слов",
            NoSynopsis = "Синопсиса пока нет.",
            NothingToReport = "Пока нечего включить в отчёт.",
            PointOfView = "Точка зрения",
            Scenes = "Сцены",
            Words = "Слова",
            Share = "Доля",
            Total = "Итого"
        },
        _ => English
    };

    private static string NormalizeLanguage(string? language)
    {
        if (string.IsNullOrWhiteSpace(language)) return "en";
        var normalized = language.Trim().ToLowerInvariant();
        if (normalized.StartsWith("zh", StringComparison.Ordinal)) return "zh-cn";
        var dash = normalized.IndexOf('-');
        return dash > 0 ? normalized[..dash] : normalized;
    }
}

/// <summary>
/// Documents compiled out of what the writer already recorded.
///
/// Every scene carries a synopsis and a POV, and neither could be read as a
/// whole: the synopsis of a book existed only as forty separate boxes nobody
/// could put side by side, and "how much of this book is in Mira's head" could
/// not be answered at all.
/// </summary>
public static class ReportBuilder
{
    /// <summary>What a synopsis report is called when the writer named nothing.</summary>
    public const string UntitledPov = "—";

    /// <summary>
    /// Every scene's synopsis under its chapter, in reading order.
    ///
    /// A scene with no synopsis is named and left blank rather than skipped:
    /// the gaps are the reason to read this, and a document that quietly omits
    /// them reads as a finished outline.
    /// </summary>
    public static string Synopsis(IEnumerable<ReportScene> scenes, string title, ReportLabels? labels = null)
    {
        var copy = labels ?? ReportLabels.English;
        var sb = new StringBuilder();
        sb.Append("# ").Append(title).Append("\n\n");

        var chapter = string.Empty;
        var any = false;
        foreach (var scene in scenes)
        {
            any = true;
            if (!string.Equals(chapter, scene.Chapter, StringComparison.Ordinal))
            {
                chapter = scene.Chapter;
                sb.Append("\n## ").Append(chapter).Append("\n\n");
            }

            sb.Append("**").Append(scene.Title).Append("**");
            if (scene.Words > 0)
                sb.Append("  \n_").Append(Words(scene.Words, copy.WordsSuffix)).Append('_');
            sb.Append("\n\n");
            sb.Append(string.IsNullOrWhiteSpace(scene.Synopsis)
                ? $"_{copy.NoSynopsis}_"
                : scene.Synopsis.Trim());
            sb.Append("\n\n");
        }

        if (!any) sb.Append('_').Append(copy.NothingToReport).Append("_\n");
        return sb.ToString();
    }

    /// <summary>
    /// How the book divides between points of view, in words and in per cent.
    ///
    /// Scenes with no POV are their own row rather than being dropped. A
    /// breakdown that silently excludes a fifth of the book is worse than one
    /// that says a fifth of the book has no POV recorded.
    /// </summary>
    public static string PovBreakdown(IEnumerable<ReportScene> scenes, string title, ReportLabels? labels = null)
    {
        var copy = labels ?? ReportLabels.English;
        var list = scenes.ToList();
        var total = list.Sum(s => s.Words);

        var sb = new StringBuilder();
        sb.Append("# ").Append(title).Append("\n\n");

        if (list.Count == 0)
        {
            sb.Append('_').Append(copy.NothingToReport).Append("_\n");
            return sb.ToString();
        }

        sb.Append("| ").Append(copy.PointOfView)
          .Append(" | ").Append(copy.Scenes)
          .Append(" | ").Append(copy.Words)
          .Append(" | ").Append(copy.Share)
          .Append(" |\n");
        sb.Append("| --- | ---: | ---: | ---: |\n");

        var groups = list
            .GroupBy(s => string.IsNullOrWhiteSpace(s.Pov) ? UntitledPov : s.Pov.Trim(),
                StringComparer.CurrentCultureIgnoreCase)
            .Select(g => (Pov: g.Key, Scenes: g.Count(), Words: g.Sum(s => s.Words)))
            // Largest first: the question this answers is whose book it is.
            .OrderByDescending(g => g.Words)
            .ThenBy(g => g.Pov, StringComparer.CurrentCultureIgnoreCase);

        foreach (var group in groups)
        {
            sb.Append("| ").Append(group.Pov)
              .Append(" | ").Append(group.Scenes.ToString(CultureInfo.InvariantCulture))
              .Append(" | ").Append(group.Words.ToString("N0", CultureInfo.CurrentCulture))
              .Append(" | ").Append(Share(group.Words, total))
              .Append(" |\n");
        }

        sb.Append("| **").Append(copy.Total).Append("** | **")
          .Append(list.Count.ToString(CultureInfo.InvariantCulture))
          .Append("** | **").Append(total.ToString("N0", CultureInfo.CurrentCulture))
          .Append("** | |\n");
        return sb.ToString();
    }

    private static string Words(int words, string suffix)
        => words.ToString("N0", CultureInfo.CurrentCulture) + " " + suffix;

    /// <summary>
    /// A share of the whole. A book of nothing but empty scenes divides by
    /// zero otherwise, and an outline is exactly where that happens.
    /// </summary>
    private static string Share(int words, int total)
        => total == 0
            ? "—"
            : (words * 100.0 / total).ToString("0.#", CultureInfo.CurrentCulture) + "%";
}
