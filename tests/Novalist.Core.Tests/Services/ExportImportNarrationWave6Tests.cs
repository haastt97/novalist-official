using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text;
using System.Xml.Linq;
using NSubstitute;
using Novalist.Core.Models;
using Novalist.Core.Services;
using Novalist.Core.Tests.TestHelpers;
using Novalist.Core.Utilities;
using Novalist.Sdk.Models.Narration;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using Xunit;
using NarrationSegment = Novalist.Core.Services.NarrationSegment;
using VoiceDirection = Novalist.Core.Services.VoiceDirection;

namespace Novalist.Core.Tests.Services;

public sealed class ExportImportNarrationWave6Tests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly IProjectService _project = Substitute.For<IProjectService>();
    private readonly IEntityService _entity = Substitute.For<IEntityService>();

    public void Dispose() => _dir.Dispose();

    private string PathIn(string name) => Path.Combine(_dir.Path, name);

    private ExportService BuildExportService() => new(_project, _entity);

    private static readonly byte[] OnePixelPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jvIoAAAAASUVORK5CYII=");

    private static byte[] MinimalValidJpeg(int width = 32, int height = 16)
    {
        return
        [
            0xFF, 0xD8,
            0xFF, 0xFF, // fill byte before marker
            0xD0,       // standalone restart marker
            0xFF, 0xE0, 0x00, 0x04, 0x00, 0x00, // short APP0 segment
            0xFF, 0xC0, 0x00, 0x0B, 0x08,
            (byte)(height >> 8), (byte)(height & 0xFF),
            (byte)(width >> 8), (byte)(width & 0xFF),
            0x01, 0x01, 0x11, 0x00,
            0xFF, 0xD9
        ];
    }

    private (ChapterData Chapter, List<SceneData> Scenes) SetupSingleChapter(
        string title, params (string Title, string Html)[] scenes)
    {
        var chapter = new ChapterData { Title = title, Order = 1, Act = "I" };
        var list = new List<SceneData>();
        var order = 1;
        foreach (var (sceneTitle, html) in scenes)
        {
            var scene = new SceneData
            {
                Title = sceneTitle,
                Order = order++,
                ChapterGuid = chapter.Guid,
                WordCount = html.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length
            };
            list.Add(scene);
            _project.ReadSceneContentAsync(chapter, scene).Returns(html);
        }
        _project.GetChaptersOrdered().Returns([chapter]);
        _project.GetScenesForChapter(chapter.Guid).Returns(list);
        return (chapter, list);
    }

    private static string ReadZipEntry(string zipPath, string entryPath)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        var entry = zip.GetEntry(entryPath);
        Assert.NotNull(entry);
        using var reader = new StreamReader(entry!.Open(), Encoding.UTF8);
        return reader.ReadToEnd();
    }

    // ── Bug 1: EPUB prose image media types ──

    [Theory]
    [InlineData("images/image-1.jpg", "image/jpeg")]
    [InlineData("images/image-1.JPEG", "image/jpeg")]
    [InlineData("images/image-1.png", "image/png")]
    [InlineData("images/image-1.gif", "image/gif")]
    [InlineData("images/image-1.webp", "image/webp")]
    [InlineData("images/image-1.svg", "image/svg+xml")]
    [InlineData("images/image-1.bmp", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void EpubMediaTypeForPath_MapsArchiveRelativeHrefsByExtension(string? path, string? expected)
    {
        Assert.Equal(expected, ExportService.MediaTypeForPath(path));
    }

    [Fact]
    public async Task EpubExport_DeclaresActualMediaTypeForJpegAndWebpProseImages()
    {
        var jpgPath = PathIn("photo.jpg");
        var webpPath = PathIn("art.webp");
        await File.WriteAllBytesAsync(jpgPath, MinimalValidJpeg());
        await File.WriteAllBytesAsync(webpPath, [.. "RIFF"u8, 0, 0, 0, 0, .. "WEBP"u8, 0, 0, 0, 0, 0, 0, 0, 0]);

        var (chapter, _) = SetupSingleChapter("One",
            ("S1", $"<p>Intro</p><p><img src=\"{jpgPath}\" alt=\"Photo\"/></p><p><img src=\"{webpPath}\" alt=\"Art\"/></p>"));

        var outPath = PathIn("images.epub");
        await BuildExportService().ExportAsync(new ExportOptions
        {
            Format = ExportFormat.Epub,
            Title = "Img Book",
            SelectedChapterGuids = [chapter.Guid]
        }, outPath);

        var opf = ReadZipEntry(outPath, "OEBPS/content.opf");
        Assert.Contains("href=\"images/image-1.jpg\" media-type=\"image/jpeg\"", opf);
        Assert.Contains("href=\"images/image-2.webp\" media-type=\"image/webp\"", opf);
    }

    // ── Bug 2: EPUB toc.ncx dtb:uid matches content.opf BookId with ISBN ──

    [Fact]
    public async Task EpubExport_UsesSameCanonicalBookIdInOpfAndNcx_WhenIsbnSet()
    {
        var book = new BookData
        {
            Name = "ISBN Book",
            Publishing = new PublishingMetadata { Isbn = "978-0-306-40615-7" }
        };
        _project.ActiveBook.Returns(book);
        var (chapter, _) = SetupSingleChapter("Ch 1", ("S1", "<p>Hello world.</p>"));

        var outPath = PathIn("isbn.epub");
        await BuildExportService().ExportAsync(new ExportOptions
        {
            Format = ExportFormat.Epub,
            Title = "ISBN Book",
            SelectedChapterGuids = [chapter.Guid]
        }, outPath);

        var opf = ReadZipEntry(outPath, "OEBPS/content.opf");
        var ncx = ReadZipEntry(outPath, "OEBPS/toc.ncx");
        Assert.Contains("<dc:identifier id=\"BookId\">urn:isbn:9780306406157</dc:identifier>", opf);
        Assert.Contains("<meta name=\"dtb:uid\" content=\"urn:isbn:9780306406157\"/>", ncx);
    }

    // ── Bug 3: Structured Drop Cap & Lead-in Small Caps (EPUB, DOCX, LaTeX) ──

    [Fact]
    public void SplitOpenerSegments_HandlesEdgeCasesAndStructuredFormatting()
    {
        Assert.Null(ExportService.SplitOpenerSegments([], 3));
        Assert.Null(ExportService.SplitOpenerSegments([new InlineSegment { LineBreak = true }], 3));
        Assert.Null(ExportService.SplitOpenerSegments([new InlineSegment { FootnoteText = "Note" }], 3));
        Assert.Null(ExportService.SplitOpenerSegments([new InlineSegment { Text = "\"Quoted\"" }], 3));

        var noLead = ExportService.SplitOpenerSegments([new InlineSegment { Text = "A", Bold = true }, new InlineSegment { Text = " storm." }], 0);
        Assert.NotNull(noLead);
        Assert.Equal("A", noLead!.Initial.Text);
        Assert.True(noLead.Initial.Bold);
        Assert.Empty(noLead.LeadIn);
        Assert.Single(noLead.Tail);

        var rich = ExportService.SplitOpenerSegments(
        [
            new InlineSegment { Text = "The ", Bold = true },
            new InlineSegment { FootnoteText = "F1" },
            new InlineSegment { Text = "  quiet", Italic = true },
            new InlineSegment { LineBreak = true },
            new InlineSegment { Text = "after break", Strike = true }
        ], 4);
        Assert.NotNull(rich);
        Assert.Equal("T", rich!.Initial.Text);
        Assert.Contains(rich.LeadIn, s => s.FootnoteText == "F1");
        Assert.Contains(rich.LeadIn, s => s.Italic && s.Text.Contains("quiet"));
        Assert.Contains(rich.Tail, s => s.LineBreak);
        Assert.Contains(rich.Tail, s => s.Strike && s.Text == "after break");

        var multiWord = ExportService.SplitOpenerSegments(
        [
            new InlineSegment { Text = "Alpha beta gamma delta" },
            new InlineSegment { Text = " epsilon", Italic = true }
        ], 2);
        Assert.NotNull(multiWord);
        Assert.Equal("A", multiWord!.Initial.Text);
        Assert.Equal("lpha beta", string.Concat(multiWord.LeadIn.Select(s => s.Text)));
        Assert.Equal(" gamma delta epsilon", string.Concat(multiWord.Tail.Select(s => s.Text)));
    }

    [Fact]
    public async Task DropCap_PreservesFormattingFootnotesAndComments_InEpubDocxAndLatex()
    {
        var book = new BookData
        {
            Name = "Drop Cap Book",
            ExportPresets =
            [
                new ExportPreset
                {
                    Id = "dropcap-test",
                    DisplayName = "DropCap",
                    DropCap = true,
                    LeadInSmallCapsWords = 2
                }
            ]
        };
        _project.ActiveBook.Returns(book);

        var (chapter, scenes) = SetupSingleChapter("Opening",
            ("S1", "<p><b>The</b> <i>quiet</i> <s>harbour</s><sup class=\"nv-fn\" data-fn-id=\"fn1\">1</sup> waited.<br/>Second line.</p>"));
        scenes[0].Footnotes = [new SceneFootnote { Id = "fn1", Number = 1, Text = "Harbour note" }];
        scenes[0].Comments =
        [
            new SceneComment { Id = "c1", AnchorText = "waited", Text = "Tighten verb" }
        ];

        // EPUB
        var epubPath = PathIn("dropcap.epub");
        await BuildExportService().ExportAsync(new ExportOptions
        {
            Format = ExportFormat.Epub,
            Title = "Drop Cap Book",
            PresetId = "dropcap-test",
            SelectedChapterGuids = [chapter.Guid]
        }, epubPath);

        var chapterXhtml = ReadZipEntry(epubPath, "OEBPS/chapter-1.xhtml");
        XDocument.Parse(chapterXhtml); // must be well-formed XML
        Assert.Contains("<span class=\"drop-cap\"><strong>T</strong></span>", chapterXhtml);
        Assert.Contains("<span class=\"lead-in\"><strong>he</strong> <em>quiet</em></span>", chapterXhtml);
        Assert.Contains("<s>harbour</s>", chapterXhtml);
        Assert.Contains("epub:type=\"noteref\"", chapterXhtml);
        Assert.Contains("<br/>", chapterXhtml);

        // DOCX
        var docxPath = PathIn("dropcap.docx");
        await BuildExportService().ExportAsync(new ExportOptions
        {
            Format = ExportFormat.Docx,
            Title = "Drop Cap Book",
            PresetId = "dropcap-test",
            SelectedChapterGuids = [chapter.Guid]
        }, docxPath);

        var docXml = ReadZipEntry(docxPath, "word/document.xml");
        XDocument.Parse(docXml);
        Assert.Contains("w:dropCap=\"drop\"", docXml);
        Assert.Contains("<w:smallCaps/>", docXml);
        Assert.Contains("<w:b/><w:bCs/>", docXml);
        Assert.Contains("<w:i/><w:iCs/>", docXml);
        Assert.Contains("<w:strike/>", docXml);
        Assert.Contains("w:footnoteReference", docXml);
        Assert.Contains("w:commentRangeStart", docXml);
        Assert.Contains("w:commentRangeEnd", docXml);

        // LaTeX
        var texPath = PathIn("dropcap.tex");
        await BuildExportService().ExportAsync(new ExportOptions
        {
            Format = ExportFormat.LaTeX,
            Title = "Drop Cap Book",
            PresetId = "dropcap-test",
            SelectedChapterGuids = [chapter.Guid]
        }, texPath);

        var tex = await File.ReadAllTextAsync(texPath);
        Assert.Contains("\\lettrine{\\textbf{T}}{\\textbf{he} \\textit{quiet}}", tex);
        Assert.Contains("\\footnote{Harbour note}", tex);
    }

    // ── Bug 4: Arabic language, GrammarCheck, EPUB RTL, per-paragraph dir ──

    [Fact]
    public void ArabicLanguage_AutoReplacementsAndGrammarCheckMapping()
    {
        Assert.Contains("ar", AutoReplacementDefaults.AvailableLanguages);
        var arPreset = AutoReplacementDefaults.GetPreset("ar");
        Assert.Contains(arPreset, p => p.StartReplace == "\u00AB" && p.EndReplace == "\u00BB");
        Assert.Equal("ar", GrammarCheckService.MapLanguageCode("ar"));
        Assert.Equal("ar", GrammarCheckService.MapLanguageCode("AR"));
    }

    [Theory]
    [InlineData("ar", true)]
    [InlineData("ar-SA", true)]
    [InlineData("he", true)]
    [InlineData("fa", true)]
    [InlineData("ur", true)]
    [InlineData("en", false)]
    [InlineData("de", false)]
    [InlineData(null, false)]
    public void IsRtlLanguage_IdentifiesRtlCodes(string? language, bool expected)
    {
        Assert.Equal(expected, ExportService.IsRtlLanguage(language));
    }

    [Fact]
    public async Task RtlLanguageAndParagraphDir_PropagateToEpubAndDocx()
    {
        var book = new BookData
        {
            Name = "Arabic Book",
            Matter =
            [
                new BookMatterElement
                {
                    Kind = BookMatterKind.Dedication,
                    Placement = BookMatterPlacement.Front,
                    Content = "<p dir=\"rtl\">إهداء</p>",
                    Included = true
                }
            ]
        };
        _project.ActiveBook.Returns(book);

        var (chapter, _) = SetupSingleChapter("الفصل الأول",
            ("S1", "<p dir=\"ltr\">English quote</p><p dir=\"rtl\">مرحبا بالعالم</p><p dir=\"auto\">Default paragraph</p>"));

        var epubPath = PathIn("rtl.epub");
        await BuildExportService().ExportAsync(new ExportOptions
        {
            Format = ExportFormat.Epub,
            Title = "كتاب",
            Language = "ar",
            SelectedChapterGuids = [chapter.Guid]
        }, epubPath);

        var opf = ReadZipEntry(epubPath, "OEBPS/content.opf");
        var css = ReadZipEntry(epubPath, "OEBPS/styles.css");
        var chXhtml = ReadZipEntry(epubPath, "OEBPS/chapter-1.xhtml");
        var matterXhtml = ReadZipEntry(epubPath, "OEBPS/matter-1.xhtml");

        Assert.Contains("page-progression-direction=\"rtl\"", opf);
        Assert.Contains("float: inline-start;", css);
        Assert.Contains("html[dir=\"rtl\"] span.drop-cap", css);
        Assert.Contains("dir=\"rtl\">", chXhtml);
        Assert.Contains("dir=\"ltr\"", chXhtml);
        Assert.Contains("<p dir=\"rtl\">إهداء</p>", matterXhtml);

        var docxPath = PathIn("rtl.docx");
        await BuildExportService().ExportAsync(new ExportOptions
        {
            Format = ExportFormat.Docx,
            Title = "كتاب",
            Language = "ar",
            SelectedChapterGuids = [chapter.Guid]
        }, docxPath);

        var stylesXml = ReadZipEntry(docxPath, "word/styles.xml");
        var docXml = ReadZipEntry(docxPath, "word/document.xml");
        Assert.Contains("<w:lang w:val=\"ar-SA\" w:eastAsia=\"ar-SA\" w:bidi=\"ar-SA\"/>", stylesXml);
        Assert.Contains("<w:bidi w:val=\"0\"/>", docXml);
        Assert.Contains("<w:bidi/>", docXml);
    }

    // ── Bug 5: Codex ForReaders, Custom Entity Types, Relationships, Strip HTML ──

    [Fact]
    public async Task CodexExports_HonorForReaders_IncludeCustomEntitiesAndRelationships_AndStripHtml()
    {
        var imgFile = PathIn("faction.png");
        await File.WriteAllBytesAsync(imgFile, OnePixelPng);
        _entity.GetImageFullPath("Images/faction.png").Returns(imgFile);

        var publicChar = new CharacterData
        {
            Id = "c-pub",
            Name = "Mira",
            Sections =
            [
                new EntitySection { Title = "Bio", Content = "<p>First line</p><p>Second<br/>line</p>" },
                new EntitySection { Title = "Secret", Content = "<p>Spoiler twist</p>", ReaderHidden = true }
            ]
        };
        var hiddenChar = new CharacterData { Id = "c-hid", Name = "Traitor", ReaderHidden = true };

        var loc = new LocationData
        {
            Id = "l-1",
            Name = "Harbour",
            Type = "Port",
            Relationships = [new EntityRelationship { Role = "Allied with", Target = "Guild" }],
            Sections =
            [
                new EntitySection { Title = "Notes", Content = "<p>Busy dock</p>" },
                new EntitySection { Title = "Hidden", Content = "<p>Smuggler tunnel</p>", ReaderHidden = true }
            ]
        };
        var hiddenLoc = new LocationData { Id = "l-hid", Name = "Secret Base", ReaderHidden = true };

        var customTypeWithTitle = new CustomEntityTypeDefinition { TypeKey = "faction", DisplayName = "Factions" };
        var customTypeFallback = new CustomEntityTypeDefinition { TypeKey = "spell", DisplayName = "" };
        var publicFaction = new CustomEntityData
        {
            Id = "f-1",
            EntityTypeKey = "faction",
            Name = "Iron Guild",
            Fields = new Dictionary<string, string> { ["Leader"] = "Vane", ["Blank"] = "  " },
            CustomProperties = new Dictionary<string, string> { ["Motto"] = "Steel holds", ["Empty"] = "" },
            Images = [new EntityImage { Name = "Crest", Path = "Images/faction.png" }],
            Relationships = [new EntityRelationship { Role = "Rival", Target = "Harbour" }],
            Sections =
            [
                new EntitySection { Title = "History", Content = "<p>Founded long ago.</p>" },
                new EntitySection { Title = "Plot", Content = "<p>Secret coup</p>", ReaderHidden = true }
            ]
        };
        var hiddenFaction = new CustomEntityData { Id = "f-hid", EntityTypeKey = "faction", Name = "Shadow Cabal", ReaderHidden = true };
        var publicSpell = new CustomEntityData { Id = "sp-1", EntityTypeKey = "spell", Name = "Spark" };

        _entity.LoadCharactersAsync().Returns([publicChar, hiddenChar]);
        _entity.LoadLocationsAsync().Returns([loc, hiddenLoc]);
        _entity.LoadItemsAsync().Returns([]);
        _entity.LoadLoreAsync().Returns([]);
        _entity.GetCustomEntityTypes().Returns([customTypeWithTitle, customTypeFallback]);
        _entity.LoadCustomEntitiesAsync("faction").Returns([publicFaction, hiddenFaction]);
        _entity.LoadCustomEntitiesAsync("spell").Returns([publicSpell]);

        var (chapter, scenes) = SetupSingleChapter("C1", ("S1", "<p>Body</p>"));
        scenes[0].Cast = ["f-1"];

        // 1. Markdown Codex with ForReaders = true
        var mdPath = PathIn("codex.md");
        await BuildExportService().ExportCodexAsync(new ExportOptions
        {
            Format = ExportFormat.Codex,
            Title = "Reader Codex",
            ForReaders = true
        }, mdPath);
        var md = await File.ReadAllTextAsync(mdPath);
        Assert.Contains("Mira", md);
        Assert.DoesNotContain("Traitor", md);
        Assert.DoesNotContain("Spoiler twist", md);
        Assert.DoesNotContain("Secret Base", md);
        Assert.DoesNotContain("Smuggler tunnel", md);
        Assert.Contains("## Factions", md);
        Assert.Contains("### Iron Guild", md);
        Assert.Contains("Steel holds", md);
        Assert.Contains("- Allied with: Guild", md);
        Assert.Contains("- Rival: Harbour", md);
        Assert.DoesNotContain("Shadow Cabal", md);
        Assert.DoesNotContain("Secret coup", md);
        Assert.Contains("## spell", md);
        Assert.Contains("![Crest]", md);

        // 2. PDF Codex with ForReaders = true
        var pdfPath = PathIn("codex.pdf");
        await BuildExportService().ExportCodexPdfAsync(new ExportOptions
        {
            Format = ExportFormat.CodexPdf,
            Title = "Reader Codex",
            ForReaders = true
        }, pdfPath);
        Assert.True(File.Exists(pdfPath));
        Assert.True(new FileInfo(pdfPath).Length > 0);

        // 3. CodexCsv strips HTML tags & includes custom entities
        var csvPath = PathIn("codex.csv");
        await BuildExportService().ExportDataAsync(new ExportOptions
        {
            Format = ExportFormat.CodexCsv,
            ForReaders = true,
            SelectedChapterGuids = [chapter.Guid]
        }, csvPath);
        var csv = await File.ReadAllTextAsync(csvPath);
        Assert.Contains("Iron Guild", csv);
        Assert.DoesNotContain("Shadow Cabal", csv);
        Assert.DoesNotContain("<p>", csv);
        Assert.Contains("First line", csv);

        // 4. WorldHtml strips raw <p> tags & renders clean <br>, includes custom entities
        var htmlPath = PathIn("world.html");
        await BuildExportService().ExportDataAsync(new ExportOptions
        {
            Format = ExportFormat.WorldHtml,
            Title = "My World",
            ForReaders = true,
            SelectedChapterGuids = [chapter.Guid]
        }, htmlPath);
        var worldHtml = await File.ReadAllTextAsync(htmlPath);
        Assert.Contains("Iron Guild", worldHtml);
        Assert.DoesNotContain("&lt;p&gt;", worldHtml);
        Assert.Contains("First line<br>Second<br>line", worldHtml);

        // 5. Json includes custom entity cast resolution
        var jsonPath = PathIn("meta.json");
        await BuildExportService().ExportDataAsync(new ExportOptions
        {
            Format = ExportFormat.Json,
            ForReaders = true,
            SelectedChapterGuids = [chapter.Guid]
        }, jsonPath);
        var json = await File.ReadAllTextAsync(jsonPath);
        Assert.Contains("Iron Guild", json);

        // Direct StripSectionHtml edge cases
        Assert.Equal(string.Empty, ExportProse.StripSectionHtml(string.Empty));
        Assert.Equal("A\n\nB", ExportProse.StripSectionHtml("<p>A</p>\r\n\r\n\r\n<p>B</p>"));
    }

    // ── Bug 6: Compile-time replacements on text nodes only & HTML-encoded tokens ──

    [Fact]
    public void ExportReplacementsApplyToHtml_LeavesMarkupAndAttributesIntact()
    {
        var rules = new List<ExportReplacement>
        {
            new() { Find = "hero", Replace = "champion", Enabled = true, Order = 0 },
            new() { Find = "disabled", Replace = "nope", Enabled = false, Order = 1 }
        };

        Assert.Equal("", ExportReplacements.ApplyToHtml("", rules));
        Assert.Equal("<p>hero</p>", ExportReplacements.ApplyToHtml("<p>hero</p>", null));
        Assert.Equal("<p>hero</p>", ExportReplacements.ApplyToHtml("<p>hero</p>", [new ExportReplacement { Find = "hero", Enabled = false }]));
        Assert.Equal("champion", ExportReplacements.ApplyToHtml("hero", rules));
        Assert.Equal("champion <unclosed champion", ExportReplacements.ApplyToHtml("hero <unclosed hero", rules));

        var html = "<p class=\"hero\">The hero saw <img src=\"Images/hero.png\" alt=\"hero\"/> hero.</p>";
        var result = ExportReplacements.ApplyToHtml(html, rules);
        Assert.Equal("<p class=\"hero\">The champion saw <img src=\"Images/hero.png\" alt=\"hero\"/> champion.</p>", result);
    }

    [Fact]
    public void ExportTokensResolve_HandlesHtmlEncodedTokensAndEscapesInsertedHtml()
    {
        var ctx = new TokenContext { Title = "Salt & <Iron>", WordCount = 420 };
        var resolved = ExportTokens.Resolve("<p>Title: &lt;$title&gt;, words: &lt;$wordcount&gt;, raw: <$wordcount>, typo: &lt;$nope&gt;</p>", ctx);
        Assert.Equal("<p>Title: Salt &amp; &lt;Iron&gt;, words: 420, raw: 420, typo: &lt;$nope&gt;</p>", resolved);
    }

    [Fact]
    public async Task CompileChapters_RunsReplacementsBeforeImageResolution_AndResolvesEncodedTokens()
    {
        var bookDir = PathIn("book1");
        Directory.CreateDirectory(Path.Combine(bookDir, "Images"));
        var imgAbs = Path.Combine(bookDir, "Images", "hero.png");
        await File.WriteAllBytesAsync(imgAbs, OnePixelPng);

        var book = new BookData
        {
            Name = "Book One",
            ExportReplacements =
            [
                new ExportReplacement { Find = "Images", Replace = "REPLACED", Enabled = true, Order = 0 },
                new ExportReplacement { Find = "oldword", Replace = "newword", Enabled = true, Order = 1 }
            ],
            Matter =
            [
                new BookMatterElement
                {
                    Kind = BookMatterKind.Dedication,
                    Placement = BookMatterPlacement.Front,
                    Content = "<p class=\"oldword\">oldword</p>",
                    Included = true
                },
                new BookMatterElement
                {
                    Kind = BookMatterKind.Copyright,
                    Placement = BookMatterPlacement.Front,
                    Content = "Plain oldword text",
                    Included = true
                }
            ]
        };
        _project.ActiveBook.Returns(book);
        _project.ActiveBookRoot.Returns(bookDir);

        var (chapter, scenes) = SetupSingleChapter("Ch1",
            ("S1", "<p>Images here &lt;$wordcount&gt; <img src=\"Images/hero.png\" alt=\"Hero\"/></p>"));
        scenes[0].WordCount = 123;

        var opts = new ExportOptions
        {
            Format = ExportFormat.Markdown,
            Title = "Book One",
            SelectedChapterGuids = [chapter.Guid]
        };
        var compiled = await BuildExportService().CompileChaptersAsync(opts);
        var sceneHtml = compiled[0].Scenes[0].HtmlContent;

        Assert.Contains("REPLACED here 123", sceneHtml);
        Assert.Contains(imgAbs.Replace('\\', '/'), sceneHtml);
        Assert.Contains("class=\"oldword\">newword", opts.Matter[0].HtmlContent);
        Assert.Contains("Plain newword text", opts.Matter[1].HtmlContent);
    }

    // ── Bug 7: Box-set Vol 2+ images, aggregate matter word count, WorldArchive multi-draft ──

    [Fact]
    public async Task BoxSetCompile_ResolvesVolume2Images_ComputesAggregateWords_AndWorldArchiveUsesActiveDraft()
    {
        var vol1Dir = PathIn("vol1");
        var vol2Dir = PathIn("vol2");
        Directory.CreateDirectory(Path.Combine(vol2Dir, "Images"));
        var vol2Img = Path.Combine(vol2Dir, "Images", "map.png");
        await File.WriteAllBytesAsync(vol2Img, OnePixelPng);

        var ch1 = new ChapterData { Title = "Vol1 Ch1", Order = 1 };
        var sc1Draft = new SceneData { Title = "DraftScene", Order = 1, ChapterGuid = ch1.Guid, Stage = "draft", WordCount = 100 };
        var sc1Final = new SceneData { Title = "FinalScene", Order = 2, ChapterGuid = ch1.Guid, Stage = "final", WordCount = 200 };

        var ch2Draft2 = new ChapterData { Title = "Vol2 Draft2 Ch1", Order = 1 };
        var sc2 = new SceneData { Title = "V2S1", Order = 1, ChapterGuid = ch2Draft2.Guid, Stage = "final", WordCount = 300 };

        var book1 = new BookData
        {
            Id = "b1",
            Name = "Volume One",
            Chapters = [ch1],
            Matter =
            [
                new BookMatterElement
                {
                    Kind = BookMatterKind.Copyright,
                    Placement = BookMatterPlacement.Front,
                    Content = "Total words: <$wordcount>",
                    Included = true
                }
            ]
        };
        var book2 = new BookData
        {
            Id = "b2",
            Name = "Volume Two",
            ActiveDraftId = "draft-2",
            Drafts = [new BookDraftMetadata { Id = "draft-2", Name = "Second Draft" }],
            Chapters = [new ChapterData { Title = "Stale Root Chapter", Order = 1 }]
        };
        var projectMeta = new ProjectMetadata { Name = "Series", Books = [book1, book2] };

        _project.CurrentProject.Returns(projectMeta);
        _project.ActiveBook.Returns(book1);
        _project.ActiveBookRoot.Returns(vol1Dir);
        _project.BookRootFor(book2).Returns(vol2Dir);
        _project.GetChaptersOrdered().Returns([ch1]);
        _project.GetScenesForChapter(ch1.Guid).Returns([sc1Draft, sc1Final]);
        _project.ReadSceneContentAsync(ch1, sc1Final).Returns("<p>Vol1 text</p>");

        var vol2Manifest = new ScenesManifest
        {
            Chapters = new Dictionary<string, List<SceneData>> { [ch2Draft2.Guid] = [sc2] }
        };
        _project.LoadScenesManifestForAsync(book2).Returns(vol2Manifest);
        _project.LoadChaptersForAsync(book2).Returns([ch2Draft2]);
        _project.ReadSceneContentForAsync(book2, ch2Draft2, sc2).Returns("<p><img src=\"Images/map.png\" alt=\"Map\"/></p>");

        var opts = new ExportOptions
        {
            Format = ExportFormat.Markdown,
            Title = "Box Set",
            SelectedChapterGuids = [ch1.Guid],
            IncludedStages = ["final"],
            IncludedBookIds = ["b2"]
        };
        var compiled = await BuildExportService().CompileChaptersAsync(opts);

        // Matter reflects aggregate 200 + 300 = 500 (excluding the 100w draft scene)
        Assert.Contains("Total words: 500", opts.Matter[0].HtmlContent);
        // Volume 2 image resolved against vol2Dir, NOT vol1Dir
        var vol2Chapter = compiled.Single(c => c.Title == "Vol2 Draft2 Ch1");
        Assert.Contains(vol2Img.Replace('\\', '/'), vol2Chapter.Scenes[0].HtmlContent);

        // WorldJson also loads active draft chapters for Volume 2
        _entity.LoadCharactersAsync().Returns([]);
        _entity.LoadLocationsAsync().Returns([]);
        _entity.LoadItemsAsync().Returns([]);
        _entity.LoadLoreAsync().Returns([]);
        var worldPath = PathIn("series-world.json");
        await BuildExportService().ExportDataAsync(new ExportOptions
        {
            Format = ExportFormat.WorldJson,
            Title = "Series",
            SelectedChapterGuids = [ch1.Guid]
        }, worldPath);
        var worldJson = await File.ReadAllTextAsync(worldPath);
        Assert.Contains("Vol2 Draft2 Ch1", worldJson);
        Assert.DoesNotContain("Stale Root Chapter", worldJson);
    }

    // ── Bug 8: PDF Title Page, Presets, Separator, Matter, Inline Styles, CJK Wrapping ──

    [Fact]
    public void PdfLayout_WrapsCjkLongTokensAndHardBreaksWithoutOverflow()
    {
        PdfFontResolver.EnsureInitialized();
        using var doc = new PdfDocument();
        var page = doc.AddPage();
        using var gfx = XGraphics.FromPdfPage(page);
        var regular = new XFont("Times New Roman", 12);
        var bold = new XFont("Times New Roman", 12, XFontStyleEx.Bold);

        Assert.Empty(ExportService.WrapLine("   ", regular, gfx, 100));

        var cjk = "这是一个非常长的中文段落用来测试自动换行功能确保文字不会超出页面边距";
        var cjkLines = ExportService.WrapLine(cjk, regular, gfx, 90);
        Assert.True(cjkLines.Count > 2);

        var longToken = "Supercalifragilisticexpialidocious1234567890ABCDEFGHIJKLMNOPQRSTUVWXYZ";
        var tokenLines = ExportService.WrapLine(longToken, regular, gfx, 80);
        Assert.True(tokenLines.Count > 2);
        Assert.Equal(longToken, string.Concat(tokenLines));

        var styled = ExportService.WrapStyledLines(
        [
            new ExportService.PdfStyledRun("Line one\n\n", regular),
            new ExportService.PdfStyledRun("Bold ", bold),
            new ExportService.PdfStyledRun("struck", regular, Strike: true)
        ], gfx, 200, 200);
        Assert.Equal(3, styled.Count);
        Assert.Empty(styled[1]); // preserved blank line between \n\n

        Assert.Empty(ExportService.WrapStyledLines([new ExportService.PdfStyledRun("   ", regular)], gfx, 100, 100));
    }

    [Fact]
    public async Task PdfDocxLatexMarkdown_HonorPresetsSeparatorsMatterAndPdfInlineFormatting()
    {
        var book = new BookData
        {
            Name = "Typography Book",
            ExportPresets =
            [
                new ExportPreset
                {
                    Id = "custom-fallback",
                    DisplayName = "Fallback",
                    BodyFontFamily = "",
                    BodyFontSizePt = 0,
                    LineSpacingMultiplier = 0,
                    SceneSeparator = "~ ~ ~"
                },
                new ExportPreset
                {
                    Id = "custom-smf-blank",
                    DisplayName = "SmfBlank",
                    BodyFontFamily = "",
                    ShunnHeader = true,
                    DoubleSpaced = true,
                    SceneSeparator = "#"
                },
                new ExportPreset
                {
                    Id = "custom-lineheight",
                    DisplayName = "ExactLine",
                    BodyFontFamily = "Verdana",
                    BodyFontSizePt = 16,
                    LineHeightPt = 22,
                    SceneSeparator = "###"
                }
            ],
            Matter =
            [
                new BookMatterElement
                {
                    Kind = BookMatterKind.Dedication,
                    Placement = BookMatterPlacement.Front,
                    Title = "",
                    Content = "<p>For readers everywhere.</p>",
                    Included = true
                },
                new BookMatterElement
                {
                    Kind = BookMatterKind.Afterword,
                    Placement = BookMatterPlacement.Back,
                    Title = "Afterword",
                    Content = "<ol><li>Final note.</li></ol>",
                    Included = true
                }
            ]
        };
        _project.ActiveBook.Returns(book);

        var (chapter, scenes) = SetupSingleChapter("Chapter One",
            ("S1",
                "<p class=\"nv-style-heading\">Section Head</p>" +
                "<p class=\"nv-style-subheading\">Sub Head</p>" +
                "<p class=\"nv-style-blockquote\">Quoted thought</p>" +
                "<p class=\"nv-style-poetry\">Line A<br/>Line B</p>" +
                "<ul><li>Bullet item</li></ul>" +
                "<ol><li>Number item</li></ol>" +
                "<p><b>Bold</b> <i>Italic</i> <b><i>Both</i></b> <s>Strike</s><sup class=\"nv-fn\" data-fn-id=\"fn1\">1</sup></p>" +
                "<p>这是一个非常长的中文段落用来测试自动换行功能确保文字不会超出页面边距</p>"),
            ("S2", "<p>Second scene prose.</p>"));
        scenes[0].Footnotes = [new SceneFootnote { Id = "fn1", Number = 1, Text = "PDF note" }];

        // 1. PDF with LargePrint / exact line-height preset
        var pdfExact = PathIn("exact.pdf");
        await BuildExportService().ExportAsync(new ExportOptions
        {
            Format = ExportFormat.Pdf,
            Title = "Big Title",
            Author = "Jane Doe",
            IncludeTitlePage = true,
            PresetId = "custom-lineheight",
            SelectedChapterGuids = [chapter.Guid]
        }, pdfExact);
        using (var loaded = PdfReader.Open(pdfExact, PdfDocumentOpenMode.Import))
            Assert.True(loaded.PageCount >= 4); // title + front matter + chapter + back matter

        // 2. PDF with fallback preset & Shunn SMF preset (tests both title-page branches)
        var pdfFallback = PathIn("fallback.pdf");
        await BuildExportService().ExportAsync(new ExportOptions
        {
            Format = ExportFormat.Pdf,
            Title = "Fallback Title",
            Author = "Author",
            IncludeTitlePage = true,
            PresetId = "custom-fallback",
            SelectedChapterGuids = [chapter.Guid]
        }, pdfFallback);
        Assert.True(File.Exists(pdfFallback));

        var pdfSmf = PathIn("smf.pdf");
        await BuildExportService().ExportAsync(new ExportOptions
        {
            Format = ExportFormat.Pdf,
            Title = "SMF Title",
            Author = "Author",
            IncludeTitlePage = true,
            PresetId = "custom-smf-blank",
            SelectedChapterGuids = [chapter.Guid]
        }, pdfSmf);
        Assert.True(File.Exists(pdfSmf));

        // 3. DOCX styles honor LargePrint (Verdana 16pt = 32 half-points) & fallback & Shunn "#"
        var docxLarge = PathIn("large.docx");
        await BuildExportService().ExportAsync(new ExportOptions
        {
            Format = ExportFormat.Docx,
            Title = "Large",
            PresetId = ExportPresets.LargePrintId,
            SelectedChapterGuids = [chapter.Guid]
        }, docxLarge);
        var largeStyles = ReadZipEntry(docxLarge, "word/styles.xml");
        Assert.Contains("w:ascii=\"Verdana\"", largeStyles);
        Assert.Contains("<w:sz w:val=\"32\"/>", largeStyles);

        var docxFallback = PathIn("fallback.docx");
        await BuildExportService().ExportAsync(new ExportOptions
        {
            Format = ExportFormat.Docx,
            Title = "FB",
            PresetId = "custom-fallback",
            SelectedChapterGuids = [chapter.Guid]
        }, docxFallback);
        Assert.Contains("w:ascii=\"Georgia\"", ReadZipEntry(docxFallback, "word/styles.xml"));
        Assert.Contains("~ ~ ~", ReadZipEntry(docxFallback, "word/document.xml"));

        var docxSmf = PathIn("smf.docx");
        await BuildExportService().ExportAsync(new ExportOptions
        {
            Format = ExportFormat.Docx,
            Title = "SMF",
            PresetId = "custom-smf-blank",
            SelectedChapterGuids = [chapter.Guid]
        }, docxSmf);
        Assert.Contains("w:ascii=\"Courier New\"", ReadZipEntry(docxSmf, "word/styles.xml"));
        Assert.Contains("<w:t>#</w:t>", ReadZipEntry(docxSmf, "word/document.xml"));

        // 4. Markdown honors Front/Back matter + custom separator
        var mdPath = PathIn("matter.md");
        await BuildExportService().ExportAsync(new ExportOptions
        {
            Format = ExportFormat.Markdown,
            Title = "MD",
            IncludeTitlePage = false,
            PresetId = "custom-smf-blank",
            SelectedChapterGuids = [chapter.Guid]
        }, mdPath);
        var md = await File.ReadAllTextAsync(mdPath);
        Assert.Contains("For readers everywhere.", md);
        Assert.Contains("## Afterword", md);
        Assert.Contains("margin: 1.5em 0;\">#</p>", md);

        // 5. LaTeX honors Front/Back matter + custom separator
        var texPath = PathIn("matter.tex");
        await BuildExportService().ExportAsync(new ExportOptions
        {
            Format = ExportFormat.LaTeX,
            Title = "TEX",
            PresetId = "custom-smf-blank",
            SelectedChapterGuids = [chapter.Guid]
        }, texPath);
        var tex = await File.ReadAllTextAsync(texPath);
        Assert.Contains("\\clearpage", tex);
        Assert.Contains("For readers everywhere.", tex);
        Assert.Contains("\\chapter*{Afterword}", tex);
        Assert.Contains("\\#\\end{center}", tex);
    }

    // ── Bug 9: Scrivener & RTF <span style> inline formatting ──

    [Fact]
    public void ExportProse_PreservesSpanStyleBoldItalicAndStrikethrough()
    {
        var html =
            "<span style=\"font-weight: bold; font-style: italic; text-decoration: line-through\">Combo</span>" +
            "<span style=\"font-weight: 700\">NumBold</span>" +
            "<span style=\"font-weight: bolder\">Bolder</span>" +
            "<span style=\"font-weight: 400; malformed\">Normal</span>" +
            "<span style=\"font-style: oblique; text-decoration-line: underline line-through\">ObliqueStrike</span>";

        var segs = ExportProse.ParseInlineFormatting(html);
        Assert.Contains(segs, s => s.Text == "Combo" && s.Bold && s.Italic && s.Strike);
        Assert.Contains(segs, s => s.Text == "NumBold" && s.Bold && !s.Italic);
        Assert.Contains(segs, s => s.Text == "Bolder" && s.Bold);
        Assert.Contains(segs, s => s.Text == "Normal" && !s.Bold && !s.Italic && !s.Strike);
        Assert.Contains(segs, s => s.Text == "ObliqueStrike" && s.Italic && s.Strike);
    }

    // ── Bug 10: Manuscript Import Shift+Enter line breaks & inline formatting ──

    [Fact]
    public void ManuscriptReader_PreservesLineBreaksAndInlineRuns_AcrossDocxOdtEpubMarkdown()
    {
        // DOCX
        var docxPath = PathIn("import.docx");
        using (var zip = ZipFile.Open(docxPath, ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry("word/document.xml");
            using var w = new StreamWriter(entry.Open(), Encoding.UTF8);
            w.Write("""
                <w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">
                  <w:body>
                    <w:p>
                      <w:r><w:rPr><w:b/></w:rPr><w:t>Bold</w:t><w:br/><w:t>Next</w:t></w:r>
                      <w:r><w:rPr><w:b w:val="0"/><w:i w:val="true"/><w:strike/></w:rPr><w:cr/><w:tab/><w:t>ItStrike</w:t></w:r>
                      <w:r><w:br w:type="page"/><w:rPr><w:i w:val="false"/></w:rPr><w:t>Tail</w:t></w:r>
                      <w:del><w:r><w:t>Deleted</w:t></w:r></w:del>
                    </w:p>
                    <w:p><w:r><w:t>   </w:t></w:r></w:p>
                  </w:body>
                </w:document>
                """);
        }
        var docx = ManuscriptReader.Read(docxPath);
        var docxPara = Assert.Single(docx.Paragraphs);
        Assert.Contains("Bold\nNext\n\tItStrikeTail", docxPara.Text);
        Assert.DoesNotContain("Deleted", docxPara.Text);
        Assert.Contains(docxPara.Runs, r => r.Bold && r.Text == "Bold\nNext");
        Assert.Contains(docxPara.Runs, r => !r.Bold && r.Italic && r.Strike && r.Text.Contains("ItStrike"));

        // ODT
        var odtPath = PathIn("import.odt");
        using (var zip = ZipFile.Open(odtPath, ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry("content.xml");
            using var w = new StreamWriter(entry.Open(), Encoding.UTF8);
            w.Write("""
                <office:document-content
                  xmlns:office="urn:oasis:names:tc:opendocument:xmlns:office:1.0"
                  xmlns:text="urn:oasis:names:tc:opendocument:xmlns:text:1.0"
                  xmlns:style="urn:oasis:names:tc:opendocument:xmlns:style:1.0"
                  xmlns:fo="urn:oasis:names:tc:opendocument:xmlns:xsl-fo-compatible:1.0">
                  <office:automatic-styles>
                    <style:style style:name="T1" style:family="text">
                      <style:text-properties fo:font-weight="bold" fo:font-style="italic" style:text-line-through-style="solid"/>
                    </style:style>
                    <style:style style:name="TNone" style:family="text">
                      <style:text-properties style:text-line-through-style="none"/>
                    </style:style>
                  </office:automatic-styles>
                  <office:body><office:text>
                    <text:h text:outline-level="1">Ch 1</text:h>
                    <text:p>Start<text:line-break/><text:span text:style-name="T1">Styled</text:span><text:s text:c="2"/><text:s/><text:tab/>End</text:p>
                  </office:text></office:body>
                </office:document-content>
                """);
        }
        var odt = ManuscriptReader.Read(odtPath);
        Assert.Equal(2, odt.Paragraphs.Count);
        Assert.Equal(1, odt.Paragraphs[0].HeadingLevel);
        Assert.Contains("Start\nStyled   \tEnd", odt.Paragraphs[1].Text);
        Assert.Contains(odt.Paragraphs[1].Runs, r => r.Text == "Styled" && r.Bold && r.Italic && r.Strike);

        // EPUB
        var epubPath = PathIn("import.epub");
        using (var zip = ZipFile.Open(epubPath, ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry("ch1.xhtml");
            using var w = new StreamWriter(entry.Open(), Encoding.UTF8);
            w.Write("<html><body><p>First\nwrapped<br/><b>Bold</b> <i>Italic</i> <s>Strike</s></p></body></html>");
        }
        var epub = ManuscriptReader.Read(epubPath);
        var epubPara = Assert.Single(epub.Paragraphs);
        Assert.Contains("First wrapped\nBold Italic Strike", epubPara.Text);
        Assert.Contains(epubPara.Runs, r => r.Bold && r.Text == "Bold");
        Assert.Contains(epubPara.Runs, r => r.Italic && r.Text == "Italic");
        Assert.Contains(epubPara.Runs, r => r.Strike && r.Text == "Strike");

        // Markdown
        var md = ManuscriptReader.ReadMarkdown(
            "# **Heading**\n\nLine one\\\nLine two  \n***Both*** **Bold** *Italic* ~~Strike~~ tail\n\n* * *\n\nPlain.");
        Assert.Equal(4, md.Paragraphs.Count);
        Assert.Equal(1, md.Paragraphs[0].HeadingLevel);
        Assert.Contains(md.Paragraphs[0].Runs, r => r.Bold && r.Text == "Heading");
        Assert.Equal("Line one\nLine two\nBoth Bold Italic Strike tail", md.Paragraphs[1].Text);
        Assert.Contains(md.Paragraphs[1].Runs, r => r.Bold && r.Italic && r.Text == "Both");
        Assert.Contains(md.Paragraphs[1].Runs, r => r.Strike && r.Text == "Strike");
        Assert.True(md.Paragraphs[2].IsSceneBreak);
    }

    // ── Bug 11: Malformed JPEG guard, Normseiten XML escape, DOCX w:lang ──

    [Fact]
    public void DocxImageSize_HandlesValidFillRestartEoiAndMalformedZeroLength()
    {
        var valid = PathIn("ok.jpg");
        File.WriteAllBytes(valid, MinimalValidJpeg(400, 250));
        Assert.Equal((400, 250), ExportService.ImageSize(valid));

        var eoiOnly = PathIn("eoi.jpg");
        File.WriteAllBytes(eoiOnly, [0xFF, 0xD8, 0xFF, 0xD9, 0, 0, 0, 0, 0, 0, 0, 0]);
        Assert.Equal((600, 600), ExportService.ImageSize(eoiOnly));

        var zeroLen = PathIn("malformed.jpg");
        File.WriteAllBytes(zeroLen, [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x00, 0, 0, 0, 0, 0, 0, 0, 0]);
        Assert.Equal((600, 600), ExportService.ImageSize(zeroLen));
    }

    [Theory]
    [InlineData("de", "de-DE")]
    [InlineData("fr", "fr-FR")]
    [InlineData("es", "es-ES")]
    [InlineData("it", "it-IT")]
    [InlineData("pt", "pt-BR")]
    [InlineData("nl", "nl-NL")]
    [InlineData("pl", "pl-PL")]
    [InlineData("cs", "cs-CZ")]
    [InlineData("sk", "sk-SK")]
    [InlineData("ru", "ru-RU")]
    [InlineData("uk", "uk-UA")]
    [InlineData("ar", "ar-SA")]
    [InlineData("he", "he-IL")]
    [InlineData("fa", "fa-IR")]
    [InlineData("ur", "ur-PK")]
    [InlineData("ja", "ja-JP")]
    [InlineData("ko", "ko-KR")]
    [InlineData("zh-CN", "zh-CN")]
    [InlineData("en", "en-US")]
    [InlineData(null, "en-US")]
    public void DocxLanguageTag_MapsAllSupportedLanguages(string? lang, string expected)
    {
        Assert.Equal(expected, ExportService.DocxLanguageTag(lang));
    }

    [Fact]
    public async Task NormseitenDocx_EscapesFontFamilyInStylesXml()
    {
        var book = new BookData
        {
            Name = "Norm",
            ExportPresets =
            [
                new ExportPreset
                {
                    Id = "norm-special",
                    DisplayName = "NormSpecial",
                    NormseitenGrid = true,
                    BodyFontFamily = "Courier & \"Mono\""
                }
            ]
        };
        _project.ActiveBook.Returns(book);
        var (chapter, _) = SetupSingleChapter("Kapitel 1", ("S1", "<p>Hallo Welt.</p>"));

        var outPath = PathIn("norm.docx");
        await BuildExportService().ExportAsync(new ExportOptions
        {
            Format = ExportFormat.Docx,
            Title = "Norm",
            PresetId = "norm-special",
            SelectedChapterGuids = [chapter.Guid]
        }, outPath);

        var styles = ReadZipEntry(outPath, "word/styles.xml");
        XDocument.Parse(styles);
        Assert.Contains("Courier &amp; &quot;Mono&quot;", styles);
    }

    // ── Bug 12: EPUB NAV vs NCX box-set nesting, empty <ol>, back-matter epub:type ──

    [Fact]
    public async Task EpubNavigation_NestsBoxSetInNcx_AvoidsEmptyOl_AndMapsBackMatterType()
    {
        var ch1 = new ChapterData { Title = "V1 Ch1", Order = 1 };
        var sc1 = new SceneData { Title = "V1 Scene", Order = 1, ChapterGuid = ch1.Guid };
        var ch3 = new ChapterData { Title = "V3 Ch1", Order = 1 };
        var sc3 = new SceneData { Title = "V3 Scene", Order = 1, ChapterGuid = ch3.Guid };

        var book1 = new BookData
        {
            Id = "b1",
            Name = "Volume One",
            Chapters = [ch1],
            Matter =
            [
                new BookMatterElement { Kind = BookMatterKind.Custom, Placement = BookMatterPlacement.Front, Title = "Intro", Content = "Hi", InTableOfContents = true },
                new BookMatterElement { Kind = BookMatterKind.AboutTheAuthor, Placement = BookMatterPlacement.Back, Title = "About Me", Content = "Bio", InTableOfContents = true },
                new BookMatterElement { Kind = BookMatterKind.Afterword, Placement = BookMatterPlacement.Back, Title = "Afterword", Content = "End", InTableOfContents = true }
            ]
        };
        var book2Empty = new BookData { Id = "b2", Name = "Empty Volume", Chapters = [] };
        var book3 = new BookData { Id = "b3", Name = "Volume Three", Chapters = [ch3] };

        _project.CurrentProject.Returns(new ProjectMetadata { Name = "Set", Books = [book1, book2Empty, book3] });
        _project.ActiveBook.Returns(book1);
        _project.GetChaptersOrdered().Returns([ch1]);
        _project.GetScenesForChapter(ch1.Guid).Returns([sc1]);
        _project.ReadSceneContentAsync(ch1, sc1).Returns("<p>One.</p>");

        _project.LoadScenesManifestForAsync(book2Empty).Returns(new ScenesManifest());
        _project.LoadScenesManifestForAsync(book3).Returns(new ScenesManifest
        {
            Chapters = new Dictionary<string, List<SceneData>> { [ch3.Guid] = [sc3] }
        });
        _project.ReadSceneContentForAsync(book3, ch3, sc3).Returns("<p>Three.</p>");

        var outPath = PathIn("boxset.epub");
        await BuildExportService().ExportAsync(new ExportOptions
        {
            Format = ExportFormat.Epub,
            Title = "Box Set",
            TocDepth = 2,
            SelectedChapterGuids = [ch1.Guid],
            IncludedBookIds = ["b2", "b3"]
        }, outPath);

        var nav = ReadZipEntry(outPath, "OEBPS/nav.xhtml");
        var ncx = ReadZipEntry(outPath, "OEBPS/toc.ncx");
        var frontCustom = ReadZipEntry(outPath, "OEBPS/matter-1.xhtml");
        var backAbout = ReadZipEntry(outPath, "OEBPS/matter-2.xhtml");
        var backAfterword = ReadZipEntry(outPath, "OEBPS/matter-3.xhtml");

        XDocument.Parse(nav);
        XDocument.Parse(ncx);
        Assert.DoesNotContain("<ol>\n        </ol>", nav.Replace("\r\n", "\n"));
        Assert.Contains("Empty Volume</a></li>", nav);
        Assert.Contains("<meta name=\"dtb:depth\" content=\"3\"/>", ncx);
        Assert.Contains("epub:type=\"frontmatter\"", frontCustom);
        Assert.Contains("epub:type=\"backmatter\"", backAbout);
        Assert.Contains("epub:type=\"afterword\" role=\"doc-afterword\"", backAfterword);
    }

    // ── Bug 13: LaTeX images preamble & path normalization/escaping ──

    [Fact]
    public async Task LatexExport_IncludesGraphicxAndCaptionPackages_AndNormalizesEscapesImagePaths()
    {
        var (chapter, _) = SetupSingleChapter("Visuals",
            ("S1", "<p><img src=\"C:\\books\\my_images\\pic_1.png\" alt=\"A & B\"/></p>"));

        var outPath = PathIn("img.tex");
        await BuildExportService().ExportAsync(new ExportOptions
        {
            Format = ExportFormat.LaTeX,
            Title = "Img Tex",
            SelectedChapterGuids = [chapter.Guid]
        }, outPath);

        var tex = await File.ReadAllTextAsync(outPath);
        Assert.Contains("\\usepackage{graphicx}", tex);
        Assert.Contains("\\usepackage{caption}", tex);
        Assert.Contains("\\includegraphics[width=\\linewidth]{C:/books/my\\_images/pic\\_1.png}", tex);
        Assert.Contains("\\caption*{A \\& B}", tex);
    }

    // ── Bug 15: Scrivener folder intro prose & single-doc Draft/Book mapping ──

    [Fact]
    public void ScrivenerReader_EmitsFolderIntroBeforeChildren_AndImportsLeafDraftAndBookMappings()
    {
        var scrivDir = PathIn("sample.scriv");
        var dataDir = Path.Combine(scrivDir, "Files", "Data");
        foreach (var id in new[] { "CH1", "SC1", "LEAF-DRAFT", "LEAF-BOOK" })
        {
            Directory.CreateDirectory(Path.Combine(dataDir, id));
            File.WriteAllText(Path.Combine(dataDir, id, "content.rtf"),
                @"{\rtf1\ansi " + id + " prose}");
        }

        var scrivxPath = Path.Combine(scrivDir, "sample.scrivx");
        File.WriteAllText(scrivxPath, """
            <?xml version="1.0" encoding="UTF-8"?>
            <ScrivenerProject Version="2.0">
              <Binder>
                <BinderItem UUID="DRAFT" Type="DraftFolder">
                  <Title>Manuscript</Title>
                  <Children>
                    <BinderItem UUID="CH1" Type="Folder">
                      <Title>Chapter One</Title>
                      <Children>
                        <BinderItem UUID="SC1" Type="Text"><Title>Child Scene</Title></BinderItem>
                      </Children>
                    </BinderItem>
                  </Children>
                </BinderItem>
                <BinderItem UUID="LEAF-DRAFT" Type="Text"><Title>Alt Draft Leaf</Title></BinderItem>
                <BinderItem UUID="LEAF-BOOK" Type="Text"><Title>Bonus Book Leaf</Title></BinderItem>
              </Binder>
            </ScrivenerProject>
            """);

        var mapping = new Dictionary<string, ScrivenerDestination>
        {
            ["LEAF-DRAFT"] = ScrivenerDestination.Draft,
            ["LEAF-BOOK"] = ScrivenerDestination.Book
        };

        var project = ScrivenerReader.Read(scrivxPath, mapping);
        var mainScenes = project.Scenes.Where(s => s.TargetKind == ScrivenerTargetKind.Manuscript).ToList();
        Assert.Equal(2, mainScenes.Count);
        Assert.Equal("Chapter One", mainScenes[0].Title); // intro prose precedes child scene!
        Assert.Equal("Child Scene", mainScenes[1].Title);

        Assert.Contains(project.Scenes, s => s.TargetKind == ScrivenerTargetKind.Draft && s.Html.Contains("LEAF-DRAFT prose"));
        Assert.Contains(project.Scenes, s => s.TargetKind == ScrivenerTargetKind.Book && s.Html.Contains("LEAF-BOOK prose"));
    }

    // ── Bug 16: Folder Import containment/symlink, .txt paragraphs, World Bible attach, JPEG EOI ──

    [Fact]
    public async Task FolderImport_EnforcesRootContainment_ChecksSymlinks_AndSplitsTxtParagraphs()
    {
        var root = PathIn("import-root");
        var sub = Path.Combine(root, "sub");
        Directory.CreateDirectory(sub);

        Assert.True(FolderImportService.IsWithinRoot(sub, root));
        Assert.False(FolderImportService.IsWithinRoot(_dir.Path, root));
        Assert.False(FolderImportService.IsSafeContainedPath(Path.Combine(root, "..", "escape.png"), root, _ => null));
        Assert.False(FolderImportService.IsSafeContainedPath(Path.Combine(sub, "img.png"), root, p => p == sub ? _dir.Path : null));
        Assert.False(FolderImportService.IsSafeContainedPath(Path.Combine(sub, "img.png"), root, p => p == sub ? string.Empty : null));
        Assert.True(FolderImportService.IsSafeContainedPath(Path.Combine(sub, "img.png"), root, p => p == sub ? Path.Combine(root, "real") : null));

        // Real project for end-to-end FolderImportService test
        var files = new FileService();
        var projects = new ProjectService(files);
        var projDir = PathIn("proj");
        await projects.CreateProjectAsync(projDir, "ImpProj", "Book");

        // Place an image in parent of import root (must NOT be copied!) and a .txt scene with blank lines
        await File.WriteAllBytesAsync(PathIn("parent-leak.png"), OnePixelPng);
        await File.WriteAllTextAsync(Path.Combine(root, "scene.txt"), "First line\ncontinued.\n\nSecond paragraph.");
        await File.WriteAllTextAsync(Path.Combine(root, "empty.txt"), "   ");
        await File.WriteAllTextAsync(Path.Combine(root, "hero.md"), "---\nname: Hero\n---\n![Leak](../parent-leak.png)\nBody.");

        var service = new FolderImportService(projects, files);
        service.Scan(root);
        service.Configure("scene", [], "Imported", "imp");
        while (!(await service.ImportBatchAsync(10)).Done) { }

        var chapter = Assert.Single(projects.GetChaptersOrdered());
        var scene = Assert.Single(projects.GetScenesForChapter(chapter.Guid), s => s.Title == "scene");
        var html = await projects.ReadSceneContentAsync(chapter, scene);
        Assert.Equal("<p>First line<br>continued.</p><p>Second paragraph.</p>", html);
        var emptyScene = Assert.Single(projects.GetScenesForChapter(chapter.Guid), s => s.Title == "empty");
        Assert.Equal("<p></p>", await projects.ReadSceneContentAsync(chapter, emptyScene));

        // Verify character import rejects parent-directory image
        var charRoot = PathIn("char-root");
        Directory.CreateDirectory(charRoot);
        await File.WriteAllTextAsync(Path.Combine(charRoot, "ada.md"), "# Ada\n![Leak](../parent-leak.png)\nBio.");
        var charService = new FolderImportService(projects, files);
        charService.Scan(charRoot);
        charService.Configure("character", [], "Notes", "imp");
        while (!(await charService.ImportBatchAsync(10)).Done) { }

        var ada = Assert.Single(await new EntityService(projects).LoadCharactersAsync());
        Assert.Empty(ada.Images);
    }

    [Fact]
    public async Task StructuredImport_AttachesImagesToWorldBibleEntity_AndAcceptsJpegWithTrailingData()
    {
        var files = new FileService();
        var projects = new ProjectService(files);
        await projects.CreateProjectAsync(PathIn("wb-proj"), "WorldProj", "Book");

        var entities = new EntityService(projects);
        var wbChar = new CharacterData { Name = "World Hero", IsWorldBible = true };
        await entities.SaveCharacterAsync(wbChar);

        var structured = new StructuredImportService(projects, files, "Imported");

        // JPEG with trailing bytes after FF D9 must succeed; JPEG without FF D9 must fail
        byte[] jpegWithTrailer = [.. MinimalValidJpeg(), 0x00, 0x00, 0x42];
        var uploaded = await structured.UploadImageAsync(jpegWithTrailer, "image/jpeg");
        Assert.Equal(64, uploaded.ImageId.Length);

        byte[] truncatedJpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x02];
        await Assert.ThrowsAsync<ArgumentException>(() => structured.UploadImageAsync(truncatedJpeg, "image/jpeg"));

        var attached = await structured.AttachImagesAsync("character", wbChar.Id, [new ImportImageReference(uploaded.ImageId, "Portrait")]);
        Assert.Equal(1, attached.Added);

        var reloaded = Assert.Single(await entities.LoadCharactersAsync());
        Assert.True(reloaded.IsWorldBible);
        Assert.Single(reloaded.Images);

        // Missing entity in both book and World Bible throws KeyNotFoundException
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            structured.AttachImagesAsync("character", Guid.NewGuid().ToString("D"), []));
    }

    // ── Bug 17: Narration scene-scoped segment keys ──

    [Fact]
    public void NarrationScript_ScopesSegmentKeysBySceneId_WhileKeepingLineKeyOverridesWorking()
    {
        var html = "<p>Silence fell. \"Wait,\" she said.</p>";
        var lang = new NarrationLanguageContext(
            DialogueAttributor.BuildLanguage(null),
            EmotionDirector.BuildLanguage(null),
            UtteranceLanguage.None);
        var unscoped = NarrationScript.Build(html, [], lang);
        var narLineKey = unscoped[0].LineKey;
        var dlgLineKey = unscoped[1].LineKey;

        var overrides = new Dictionary<string, string> { [narLineKey] = "tense", [dlgLineKey] = "angry" };
        var s1 = NarrationScript.Build(html, [], lang, new SceneNarrationSettings { SceneId = "sc-1", DirectionOverrides = overrides });
        var s2 = NarrationScript.Build(html, [], lang, new SceneNarrationSettings { SceneId = "sc-2", DirectionOverrides = overrides });

        Assert.StartsWith("sc-1:", s1[0].Key);
        Assert.StartsWith("sc-2:", s2[0].Key);
        Assert.NotEqual(s1[0].Key, s2[0].Key);
        Assert.NotEqual(s1[1].Key, s2[1].Key);
        Assert.Equal(narLineKey, s1[0].LineKey);
        Assert.Equal("tense", s1[0].Direction.Key);
        Assert.Equal("angry", s1[1].Direction.Key);
    }

    // ── Bug 18: AudiobookPackager WebP cover codec & >24h Timestamp ──

    [Theory]
    [InlineData("cover.jpg", "copy")]
    [InlineData("cover.JPEG", "copy")]
    [InlineData("cover.png", "copy")]
    [InlineData("cover.webp", "mjpeg")]
    [InlineData("cover.bmp", "mjpeg")]
    public void AudiobookPackager_CoverCodec_TranscodesNonJpegPngToMjpeg(string path, string expected)
    {
        Assert.Equal(expected, AudiobookPackager.CoverCodec(path));
    }

    [Fact]
    public void AudiobookPackager_Timestamp_SupportsOver24HoursWithoutWrapping()
    {
        Assert.Equal("0:00:00.000", AudiobookPackager.Timestamp(0));
        var ms = TimeSpan.FromHours(25).TotalMilliseconds + TimeSpan.FromMinutes(1).TotalMilliseconds + 1234;
        Assert.Equal("25:01:01.234", AudiobookPackager.Timestamp(ms));
    }

    [Fact]
    public async Task AudiobookPackager_UsesMjpegForWebpCover_InM4bAndMp3()
    {
        var wav = PathIn("ch1.wav");
        await File.WriteAllBytesAsync(wav, WaveAudio.Write(new WaveFormat(24000, 1, 16), new byte[4800]));
        var cover = PathIn("cover.webp");
        await File.WriteAllBytesAsync(cover, [0x01, 0x02, 0x03]);

        var encoder = new RecordingEncoder();
        var packager = new AudiobookPackager(encoder);
        var chapters = new[] { new NarrationChapterAudio("ch1", "One", "ch1.wav", 100, 0, false) };
        var meta = new AudiobookMetadata { Title = "Book", CoverPath = cover };

        await packager.PackageAsync(_dir.Path, chapters, AudiobookFormat.M4b, PathIn("out.m4b"), meta);
        await packager.PackageAsync(_dir.Path, chapters, AudiobookFormat.Mp3PerChapter, PathIn("mp3out"), meta);

        Assert.Equal(2, encoder.Calls.Count);
        Assert.All(encoder.Calls, args =>
        {
            var idx = args.ToList().IndexOf("-c:v");
            Assert.True(idx >= 0 && idx + 1 < args.Count);
            Assert.Equal("mjpeg", args[idx + 1]);
        });
    }

    private sealed class RecordingEncoder : IMediaEncoder
    {
        public List<IReadOnlyList<string>> Calls { get; } = [];
        public Task<bool> AvailableAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<(int ExitCode, string Output)> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken = default)
        {
            Calls.Add(arguments);
            var outPath = arguments[^1];
            Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
            File.WriteAllBytes(outPath, [1, 2, 3]);
            return Task.FromResult((0, string.Empty));
        }
    }

    // ── Bug 21: Resampling, Arabic ？ & 1-letter sentence split, ClipCache atomic write & Clear ──

    [Fact]
    public async Task NarrationRenderJob_ResamplesMismatchedSampleRatesAndChannels_AndSkipsUnsupportedBitDepth()
    {
        var mono24 = WaveAudio.Write(new WaveFormat(24000, 1, 16), new byte[2400 * 2]);
        var stereo48 = WaveAudio.Write(new WaveFormat(48000, 2, 16), new byte[4800 * 4]);
        var mono48 = WaveAudio.Write(new WaveFormat(48000, 1, 16), new byte[4800 * 2]);
        var stereo24 = WaveAudio.Write(new WaveFormat(24000, 2, 16), new byte[2400 * 4]);
        var eightBit = WaveAudio.Write(new WaveFormat(24000, 1, 8), new byte[2400]);

        static NarrationSegment Seg(int idx, string key, string text) => new(
            idx, NarrationSegmentKind.Narration, key, key, text, null,
            DialogueConfidence.None, [], new VoiceDirection("neutral", new Dictionary<string, double>(), DirectionSource.None), 0, text.Length);

        var sheet = new VoiceCastSheet { NarratorVoiceId = "v1" };
        var ctx = new NarrationRenderContext(sheet, new Dictionary<string, byte[]> { ["v1"] = [1] }, VoiceEngineFeatures.None, "en");
        var settings = new NarrationRenderSettings { JoinCharacters = 0 };

        // Case 1: 24kHz mono base + 48kHz stereo (downmix+resample) + 48kHz mono (resample) + 8-bit (unsupported -> missed)
        var payloads1 = new Queue<byte[]>([mono24, stereo48, mono48, eightBit]);
        var job1 = new NarrationRenderJob(PathIn("render1"), (req, ct) => YieldPayloads(req, payloads1, ct));
        var ch1 = new NarrationRenderChapter("c1", "Ch1",
        [
            new NarrationRenderScene("s1", [Seg(0, "k0", "One."), Seg(1, "k1", "Two."), Seg(2, "k2", "Three."), Seg(3, "k3", "Four.")])
        ]);
        var out1 = await job1.RunAsync([ch1], ctx, settings);
        Assert.True(out1.Completed);
        Assert.Equal(1, Assert.Single(out1.Chapters).Missing); // only the 8-bit clip is missed

        // Case 2: 24kHz stereo base + 48kHz mono (upmix+resample)
        var payloads2 = new Queue<byte[]>([stereo24, mono48]);
        var job2 = new NarrationRenderJob(PathIn("render2"), (req, ct) => YieldPayloads(req, payloads2, ct));
        var ch2 = new NarrationRenderChapter("c2", "Ch2",
        [
            new NarrationRenderScene("s1", [Seg(0, "k0", "One."), Seg(1, "k1", "Two.")])
        ]);
        var out2 = await job2.RunAsync([ch2], ctx, settings);
        Assert.True(out2.Completed);
        Assert.Equal(0, Assert.Single(out2.Chapters).Missing);
    }

    private static async IAsyncEnumerable<NarrationClip> YieldPayloads(
        NarrationRequest request, Queue<byte[]> payloads, [EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var seg in request.Segments)
        {
            ct.ThrowIfCancellationRequested();
            yield return new NarrationClip { Key = seg.Key, Audio = payloads.Dequeue(), AudioFormat = "wav", DurationMs = 100 };
            await Task.Yield();
        }
    }

    [Fact]
    public void NarrationScriptUtterances_SplitsArabicQuestionAndSingleLetterWords_KeepsInitialsIntact()
    {
        static string[] Split(string text) =>
            [.. NarrationScript.Utterances(text, 0, text.Length).Select(r => text[r.Start..r.End])];

        Assert.Equal(["كيف حالك؟", "بخير."], Split("كيف حالك؟ بخير."));
        Assert.Equal(["He knew I.", "She left."], Split("He knew I. She left."));
        Assert.Equal(["Это был я.", "Потом ушёл."], Split("Это был я. Потом ушёл."));
        Assert.Equal(["J. R. R. Tolkien wrote."], Split("J. R. R. Tolkien wrote."));
        Assert.Equal(["I. M. Pei designed it."], Split("I. M. Pei designed it."));
        Assert.Equal(["A. I. Smith spoke."], Split("A. I. Smith spoke."));
    }

    [Fact]
    public async Task NarrationClipCache_AtomicWriteCleansTempOnFailure_AndClearSurvivesLockedFile()
    {
        var cache = new NarrationClipCache(PathIn("clip-cache"));
        Directory.CreateDirectory(cache.Root);

        // Collision with a directory forces File.Move to throw, exercising finally temp cleanup
        Directory.CreateDirectory(Path.Combine(cache.Root, "abcd1234.wav"));
        await Assert.ThrowsAnyAsync<Exception>(() => cache.WriteAsAsync("abcd1234.wav", [1, 2, 3, 4]));
        Assert.Empty(Directory.GetFiles(cache.Root, "*.tmp"));

        // Clear survives a file held open exclusively
        var saved = await cache.WriteAsync([5, 6, 7, 8], "wav");
        using (var lockStream = new FileStream(Path.Combine(cache.Root, saved), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            cache.Clear();
        }
        cache.Clear();
        Assert.False(File.Exists(Path.Combine(cache.Root, saved)));
    }

    [Fact]
    public async Task ExportCoverage_HandlesEmptyOpenerMultiVolumeCloseAndMultilinePdfFootnote()
    {
        var ch1 = new ChapterData { Title = "Chapter 1", Order = 1 };
        var sc1 = new SceneData
        {
            Title = "S1",
            Order = 1,
            ChapterGuid = ch1.Guid,
            Footnotes = [new SceneFootnote { Id = "fn1", Number = 1, Text = "Line one\n\nLine two" }]
        };
        var ch2 = new ChapterData { Title = "Chapter 2", Order = 1 };
        var sc2 = new SceneData { Title = "S2", Order = 1, ChapterGuid = ch2.Guid };
        var ch3 = new ChapterData { Title = "Chapter 3", Order = 1 };
        var sc3 = new SceneData { Title = "S3", Order = 1, ChapterGuid = ch3.Guid };

        var book1 = new BookData
        {
            Id = "vol-1",
            Name = "Volume I",
            Chapters = [ch1],
            ExportPresets =
            [
                new ExportPreset { Id = "dropcap-empty", DisplayName = "DropCap", DropCap = true, LeadInSmallCapsWords = 2 }
            ]
        };
        var book2 = new BookData { Id = "vol-2", Name = "Volume II", Chapters = [ch2] };
        var book3 = new BookData { Id = "vol-3", Name = "Volume III", Chapters = [ch3] };
        var meta = new ProjectMetadata { Name = "Series", Books = [book1, book2, book3] };

        _project.CurrentProject.Returns(meta);
        _project.ActiveBook.Returns(book1);
        _project.GetChaptersOrdered().Returns([ch1]);
        _project.GetScenesForChapter(ch1.Guid).Returns([sc1]);
        _project.ReadSceneContentAsync(ch1, sc1)
            .Returns("<p><sup class=\"nv-fn\" data-fn-id=\"fn1\">1</sup></p>");
        _project.LoadScenesManifestForAsync(book2).Returns(new ScenesManifest
        {
            Chapters = new Dictionary<string, List<SceneData>> { [ch2.Guid] = [sc2] }
        });
        _project.ReadSceneContentForAsync(book2, ch2, sc2).Returns("<p>Second volume prose.</p>");
        _project.LoadScenesManifestForAsync(book3).Returns(new ScenesManifest
        {
            Chapters = new Dictionary<string, List<SceneData>> { [ch3.Guid] = [sc3] }
        });
        _project.ReadSceneContentForAsync(book3, ch3, sc3).Returns("<p>Third volume prose.</p>");

        // 1. EPUB: DropCap fallback on footnote-only opener + multi-volume NAV/NCX closing.
        var epubPath = PathIn("multi-vol-opener.epub");
        await BuildExportService().ExportAsync(new ExportOptions
        {
            Format = ExportFormat.Epub,
            Title = "Multi Volume",
            PresetId = "dropcap-empty",
            SelectedChapterGuids = [ch1.Guid],
            IncludedBookIds = ["vol-2", "vol-3"]
        }, epubPath);

        var nav = ReadZipEntry(epubPath, "OEBPS/nav.xhtml");
        var ncx = ReadZipEntry(epubPath, "OEBPS/toc.ncx");
        Assert.Contains("Volume I", nav);
        Assert.Contains("Volume II", nav);
        Assert.Contains("Volume III", nav);
        Assert.Contains("Volume I", ncx);
        Assert.Contains("Volume II", ncx);
        Assert.Contains("Volume III", ncx);

        // 2. PDF: multi-line footnote with blank line exercises WordWrap multi-line splitting.
        var pdfPath = PathIn("multiline-note.pdf");
        await BuildExportService().ExportAsync(new ExportOptions
        {
            Format = ExportFormat.Pdf,
            Title = "Notes Book",
            SelectedChapterGuids = [ch1.Guid]
        }, pdfPath);
        Assert.True(File.Exists(pdfPath));
        Assert.True(new FileInfo(pdfPath).Length > 0);
    }
}
