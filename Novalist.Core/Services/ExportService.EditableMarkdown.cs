using System.Text;
using Novalist.Core.Utilities;

namespace Novalist.Core.Services;

public partial class ExportService
{
    private static async Task<List<ChapterExportContent>> CompileEditableManuscriptAsync(
        ExportOptions options, IEnumerable<VolumeSource> volumes)
    {
        var chapters = new List<ChapterExportContent>();
        foreach (var volume in volumes)
        {
            foreach (var chapter in IncludedChapters(volume, options))
            {
                var content = new ChapterExportContent { Title = chapter.Title, Guid = chapter.Guid };
                foreach (var scene in IncludedScenes(volume, chapter, options))
                {
                    content.Scenes.Add(new SceneExportContent
                    {
                        Title = scene.Title,
                        Id = scene.Id,
                        HtmlContent = TrackedChanges.Final(await volume.ReadScene(chapter, scene))
                    });
                }
                chapters.Add(content);
            }
        }
        return chapters;
    }

    private static async Task WriteEditableMarkdownAsync(
        IEnumerable<ChapterExportContent> chapters, string outputPath)
    {
        var markdown = new StringBuilder();
        foreach (var chapter in chapters)
        {
            markdown.Append("# ").AppendLine(EditableHeading(chapter.Title)).AppendLine();
            foreach (var scene in chapter.Scenes)
            {
                markdown.Append("## ").AppendLine(EditableHeading(scene.Title)).AppendLine();
                foreach (var block in ParseHtmlToBlocks(scene.HtmlContent))
                {
                    var prose = SegmentsToMarkdown(block.Segments, null, MarkdownHardBreak, EscapeEditableText);
                    markdown.AppendLine(prose).AppendLine();
                }
            }
        }
        await File.WriteAllTextAsync(outputPath, markdown.ToString());
    }

    private static string EditableHeading(string title) => title.Length == 0 ? "&#32;" :
        EscapeEditableText(title).Replace("\r", "&#13;").Replace("\n", "&#10;");

    // Encode literal Markdown punctuation before applying inline emphasis. The
    // importer recognizes headings and ornaments before decoding these entities.
    private static string EscapeEditableText(string text) => text
        .Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;")
        .Replace("#", "&#35;").Replace("\\", "&#92;").Replace("*", "&#42;")
        .Replace("~", "&#126;").Replace("_", "&#95;").Replace("---", "&#45;--");
}
