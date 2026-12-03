# Editor

The desktop Editor is one continuous rich-text writing surface with **Scene**, **Chapter**, and **Manuscript** scopes. Each pane remembers its own scope; new panes start in Manuscript, which covers the active book and draft. Split the main area to keep different scopes or places side by side. Scene files remain separate, and comments, footnotes, page view, and typewriter scrolling remain available.

Shortcuts below are written with `Ctrl`; on macOS use `Cmd`.

Arabic and other right-to-left prose choose their direction paragraph by paragraph, so Arabic and English can share a scene. Headings and lists follow their content; editor controls and the scene information rail follow the selected interface language. Choosing Arabic in Settings places the rail on the right. Explicit direction and alignment in imported or pasted text are retained. When automatic direction guesses wrong, for example an Arabic paragraph that begins with a Latin name, set the paragraph's direction yourself: in the Arabic interface the writing bar has **Right-to-left** and **Left-to-right** buttons, and the command palette offers **Left-to-right**, **Right-to-left** and **Automatic direction** in every interface language. Changing the interface language does not change the proofing language.

The scope buttons sit above the writing toolbar. Toggle **Scene information** beside them to hide or show the entire scene column. Each pane remembers this choice for the project. Manuscript opens as a continuous document with the book title, draft, act names, and chapter headings. Beside each scene, a compact rail shows its number, editable name and stage, word count, and an optional collapsed **Synopsis**. Click a scene, chapter, or act name to rename it; Enter or Save commits, and Escape or Cancel discards the draft. The rail stays visible while scrolling through its scene. **Focus scene** isolates that scene and reveals the caret if it was inside it, or the scene's beginning otherwise. **Manuscript** returns to the full document. Scene names stay outside the prose. **Page view** on the scope bar and in Editor settings controls the same saved setting, including project overrides. When the editor is the only pane in the window, **Open in its own window** at the end of the scope bar opens it in a [separate window](02-interface-overview.md#opening-a-pane-in-its-own-window). **+ Scene** and **+ Chapter** beside the paragraph-style selector create structure at the caret.

Book, act, and chapter headings align with the prose column. In page view, scene information starts beside the text inside the page, and the surrounding canvas keeps its normal background.

Paragraph styles are also available in the floating **Quick edit** toolbar beside selected text. Choose Body, Heading, Subheading, Blockquote, or Verse without losing the selection. A selection containing different paragraph styles shows **Mixed styles**. At a lone caret or empty paragraph, use **Quick edit** in the context menu or command palette; the style picker receives keyboard focus, and `Escape` returns focus to the text. These styles format prose; they do not create scenes or chapters.

Opening a name field without changing it does not block other work. If an unfinished rename prevents a structural action or closing the app, Novalist brings that field into view and asks you to **Save** or **Cancel** it. Cancel discards only the name draft; your prose stays intact.

![A scene open in the editor with the Context inspector](images/editor.png)

## Opening a scene

Click any scene in the **binder**. The main area switches to Write and reveals that scene in the same editor, preserving the pane's scope. It is highlighted in the binder; desktop scene navigation does not create tabs. If the scene lies outside a selected or filtered run, navigation clears that restriction so the destination is visible.

The Editor is the first entry in **Write**; `Ctrl+1` returns to its remembered scope. **Manuscript** in the Go menu or `Ctrl+5` opens Write in Manuscript scope. Use the scope selector to focus on the active scene or chapter without discarding edits or undo history. In an empty book, use **New chapter** to begin. iPhone and iPad retain their existing scene-writing and Manuscript views.

Selecting, copying, formatting, and deleting prose can cross scene boundaries. Ordinary edits keep scene containers intact. Use **Scene break** or **Chapter heading** at a collapsed caret to create structure; paragraph styles only format text. Scene names remain in the information rail, navigation, and planning. The writing margin shows word counts and collapsible synopses, with a toolbar control for synopsis visibility.

Each synopsis sits below its scene's word count and starts collapsed. Scene information panels share the same width and height within a writing pane, using spare space beside the prose. Opening or closing a synopsis keeps the panel dimensions and manuscript layout stable. **Focus scene** moves directly below the synopsis toggle when collapsed. The synopsis grows within its reserved space; longer text scrolls inside it. Expansion is remembered locally for your project, book, draft, and scene. The synopsis visibility control hides or shows the margin's synopses together. Narrow panes put the scene information above its prose and open the synopsis in a popover.

## Creating scenes and chapters while writing

Place the caret where the new section should begin, with no text selected:

- **Scene break** keeps the preceding prose in the current scene and moves the trailing prose into a new scene. Its generated title appears in navigation, while the original synopsis stays with the original scene.
- **Chapter heading** starts a new chapter with the trailing prose and moves the current chapter's later scenes into it. The new chapter inherits the current act.
- **Insert chapter** between chapters or at the end opens the **New chapter** prompt and creates a chapter with one empty scene. Check the displayed act destination before confirming. Cancel leaves the book unchanged. A filtered view does not offer an insertion button across a gap containing hidden chapters.
- Inline **+ Scene** controls insert an empty scene at the displayed boundary. Inline **+ Chapter** between chapters inserts a fresh chapter with an empty scene. These controls also appear at the end of a writing scope when the corresponding boundary is available; filtered gaps do not offer ambiguous insertion targets.

Each structural change is one undoable action. Heading and Subheading in the paragraph-style picker continue to format text without creating structure.

## Moving through the manuscript

Use the binder to jump between scenes in the current writing pane. Switching **Scene**, **Chapter**, or **Manuscript** preserves your place in the text, including the caret when it is visible. Scrolling elsewhere before switching uses the scene you are reading.

Use **Open in split** in the binder to keep another place alongside the current one. Each writing pane has its own scope and position. Mobile retains its existing scene navigation.

## Auto-save

Novalist saves automatically **two seconds** after the last keystroke. Pending changes are also flushed when you switch to another scene and when the app closes — there is no manual save step.

Desktop panes share the current scene documents, so changing scope or returning from Plan does not create a second copy of pending prose. If a save detects a conflicting version, navigation keeps your edits available until you resolve the conflict. Choosing either complete version preserves its rich-text structure.

When you return to Novalist after editing scene files in another application, it checks the active book for changes. Clean scenes reload in the editor and Manuscript, and outline word counts update, including for unopened scenes. If you also have unsaved edits, Novalist keeps them and opens the conflict dialog so you can choose what to keep.

On iPhone and iPad, backgrounding requests a save and retains pending edits for recovery in the same project, book and draft. Reopening uses the normal conflict check before writing recovered text. If the editor connection fails, editing pauses and a reload prompt lets you reopen saved work and retained drafts.

## Dictation

Press **Dictate** (the microphone on the writing bar) or use the Dictate command in the command palette. Speech appears directly at the caret, with no preview or acceptance step. Correct it in the normal editor and use Undo as usual. A selected passage is kept; dictation starts after it. When several speech providers are available, choose one in the dictation bar.

### Built-in system dictation

System dictation works without AI Assistant or Novalist-managed speech models. Find its information and language preparation under **Settings → Writing assistance → System dictation**. **Dictation settings** on the dictation bar opens this section when the system provider is selected.

- **Windows:** choose **Open Windows voice typing**. Novalist restores the editor caret and opens the Windows+H panel. Windows captures speech and inserts its text using Microsoft's online speech service, so an internet connection and enabled Windows speech permissions are required. English and German are supported. Windows owns the input language: switch with Windows+Space or in Windows language settings. Stop using the panel's microphone button or Windows+H before moving to another scene or app. Novalist's recording queue and Stop button do not control this panel.
- **macOS 26 or newer:** on supported hardware, Apple SpeechAnalyzer recognizes speech on the device. In System dictation settings, choose English or Deutsch and use **Prepare system language** if needed. Apple manages the language download; once installed, recognition works offline. Return to the editor, choose that language, and press **Start dictation**. Allow microphone access when prompted.
- **iPhone and iPad:** the app requires iOS/iPadOS 27 or newer and uses the same Apple language preparation and on-device recognition. Capture stops when the app goes into the background or the audio session is interrupted. Availability depends on Apple's support for the device and language.

System dictation inserts the recognized text. Automatic inference of character dialogue and quotation styling belongs to the optional AI Assistant provider; Apple's managed recordings also support explicit spoken speaker commands described below. Linux and older Macs can use an extension provider where supported.

### AI Assistant dialogue formatting

AI Assistant infers character dialogue, uses your **Quote Style** and custom quotation replacement pair, and starts each new dialogue turn on a new paragraph. Speech tags such as “she said”, “sagte sie”, or “hörte man eine Stimme rufen” remain outside the quotation marks. Continued speech after a tag stays with the same speaker; a different character's subsequent action starts a new narration paragraph. Narration and indirect speech stay unquoted. Dialogue detection can make mistakes, particularly when a phrase is ambiguous or a speaker changes without an attribution.

Choose **Formatting → Plain transcription** to insert the recognized words without inferred dialogue, added quotation marks, or dialogue paragraph decisions. With the updated AI Assistant, this mode loads only the speech model and releases a previously loaded dialogue model. **Automatic dialogue** remains the default. Model setup still prepares both installed models; the selected recording mode controls which ones run.

Pressing Start begins loading the models needed for the selected mode immediately while the microphone opens. You can speak during **Loading dictation models…**; captured clips wait until loading finishes. Stopping before you speak cancels loading. If loading fails after speech was captured, the recording is kept for retry.

Before the first AI Assistant recording, open **Settings → Extensions → AI Assistant → Dictation** (or **Dictation settings** on the dictation bar with AI Assistant selected):

1. Enable **local dictation** and choose a multilingual **Whisper** speech model (Base, Small, Medium, or **Large v3**) and a **Qwen3** dialogue model. Large v3 is about a 3.1 GB download. Larger models require more memory and processing time.
2. Choose **Acceleration**. **Automatic** selects NVIDIA CUDA, supported AMD ROCm hardware, or MLX on native Apple Silicon; otherwise it uses CPU. You can select a backend yourself. Apple Silicon requires macOS 14 or newer and the ARM64 Novalist build. CUDA and ROCm require a compatible GPU and graphics driver; smaller models need less GPU memory.
3. Press **Download / repair dictation models**. Novalist prepares its own runtime and downloads the selected models, with progress and cancellation. Repeat this after changing the accelerator. Internet is needed for setup; transcription and dialogue detection then run offline on the selected hardware. No Python installation, server, API key, Ollama or LM Studio configuration is needed. Download sizes vary by backend.
4. Return to the editor, refresh dictation availability, and allow microphone access when your operating system asks. Both recognition and dialogue detection happen on your computer. Chat-provider settings are independent of dictation.

### Vocabulary, spoken commands, and microphone feedback

With the updated AI Assistant, recognition automatically uses names and aliases from the book's Codex and World Bible, including custom Codex types. The hints refresh at the start of each recording, so edit names in Codex as usual. Only names and aliases go to recognition; manuscript prose and entity descriptions are never included. The hint list is bounded to 128 terms, 80 characters per term, and 2,000 characters including separators, so very large Codexes may not fit in full. Hints may improve spelling but do not guarantee it. Other providers do not receive them. If Codex names cannot be loaded, recording continues with ordinary recognition and shows a warning.

Expand **Recording options** in the dictation bar before starting:

- **Spoken paragraph and speaker commands** is off by default. Enable it to say **“new speaker”** or **“neuer Sprecher”** (also **“neue Sprecherin”**) as a standalone phrase to begin a new paragraph of quoted dialogue. **“new paragraph”** or **“neuer Absatz”** starts a new paragraph of narration. The command itself is omitted; the chosen dialogue/narration mode continues across clips until another command or a new recording. These commands work in plain transcription too. They must occupy a whole sentence or clip: a sentence such as “He wanted a new paragraph” stays prose. A command without subsequent speech creates no empty paragraph.
- **Microphone** selects an input device on desktop; **System default** follows the operating system's choice. **Refresh microphones** briefly requests microphone access and updates device names without recording dictation. The chosen device is remembered on this device. If it is disconnected, choose another device or System default; Novalist reports the unavailable selection rather than switching inputs silently. iPhone and iPad use the system audio route.

**Input level** stays visible in the dictation bar. It rests at zero when idle and responds to captured sound as soon as the microphone opens, including while dictation models are still loading. The pending count reports transcription progress. Windows voice typing owns its microphone, commands, and controls in the Windows panel; these Novalist recording options do not apply to that panel.

### Continuous recording with Apple speech or AI Assistant

Recording continues across pauses. Short clips are transcribed and inserted in order; **Stop dictation** releases the microphone and finishes the remaining clips, including the last phrase. The pending count shows the backlog. If the computer cannot keep up, recording stops after twelve pending clips so memory use stays bounded; captured speech still finishes processing.

Leaving the scene stops recording and holds pending speech for that scene. Return, place the caret, and choose **Resume pending speech at the caret**. Failed transcription also retains its audio for retry. If dialogue formatting fails, the original transcript is inserted instead. **Discard pending recordings** drops only speech that has not yet been inserted. Pending audio lives in memory, so finish or discard it before closing the application; it does not survive a crash.

The AI Assistant provider requires matching current versions of Novalist and AI Assistant and an edition that can load extensions. Built-in Apple dictation is independent of extension support, including in the Mac App Store edition.

## The writing bar

The strip above the page is the **writing bar**. It holds what acts on the paragraph the caret is in and on the open scene — structure rather than inline formatting — and, importantly, **it does not change as you select text**. A row of buttons that moved out from under you the moment you dragged across a word was a row nobody could learn.

From the left:

- **Paragraph style** (drop-down) — what the paragraph under the caret *is*: Body, Heading, Subheading, Block quote or Verse. See [Paragraph styles](#paragraph-styles) below.
- **Bulleted list** and **Numbered list** — turn the paragraph into a list item, or turn a list back into paragraphs.
- **Align left / center / right / justify** — set paragraph alignment. Alignment is a property of the paragraph, not of the words you highlighted, so it lives here rather than on the toolbar that appears over a selection. In the Arabic interface the group reads Align right, center, left, justify from the right, so each icon sits on the side it aligns to. The highlighted button always matches what you see: an Arabic paragraph with default alignment highlights Align right.
- **Right-to-left / Left-to-right** — shown only in the Arabic interface, beside the alignment buttons. They set the reading direction of the paragraph under the caret (or of every paragraph in a selection) explicitly, the way Word's two paragraph-direction buttons do, independently of alignment: a paragraph with default alignment follows the direction you choose, and a paragraph you aligned to a side stays there. One of the two is always highlighted and shows the direction the paragraph reads in now. The same commands, plus **Automatic direction**, which hands the paragraph back to its content, are in the command palette and under **Paragraph direction** in the right-click menu, in every interface language.

At the right-hand end:

- **Scene snapshots** (clock icon) — the open scene's own history. See [Snapshots](17-snapshots.md).
- **Suggestion mode** (pen icon) — see [Suggesting edits](#suggesting-edits-instead-of-making-them) below.
- **Writing options** (sliders icon) — a menu holding:
  - **Mark hard-to-read sentences** — tints the sentences that fight the reader. See [Readability marking](#readability-marking) below.
  - **Dim other paragraphs**, **Typewriter scrolling** and **Page view**.
  - **Read aloud** — reads the scene back to you from the caret's paragraph. See [Read aloud](#read-aloud) below.
  - **More writing settings**, which opens the matching section of Settings and offers a link back to the scene when you are done.

When **read aloud** or **suggestion mode** is running, a bar under the writing bar says so and carries a single button to leave that mode, so there is never a mode you are in without being told and without an obvious way out.

The current paragraph style, list state, alignment and (in the Arabic interface) paragraph direction are highlighted on the bar.

### The selection toolbar

Selecting text pops up a small toolbar over it. This is the **only** place the inline marks live — they act on a selection, so nothing else carries a copy of them:

- **Bold** (`Ctrl+B`), **Italic** (`Ctrl+I`), **Underline** (`Ctrl+U`).
- **Strikethrough** — for a line you have cut but are not ready to delete. It **is** carried into exports: DOCX, EPUB, Markdown and LaTeX all render it struck, because a struck line was meant to be seen struck.
- **Highlight** — marks a passage to come back to. Pressing it again on a highlighted passage removes the mark. A highlight is a note to yourself, so it is **not** exported: the words come through, the colour does not.
- **Link** — asks for an address and links the selection. Leave the address empty to remove a link.
- **Comment** (`Ctrl+Shift+M`) — attaches a comment to the selected text. Commented passages are marked in the text; click the marker to read or edit the comment.
- **Footnote** — inserts a footnote. Footnotes are numbered sequentially within the scene and renumber automatically when one is deleted.

Comment and Footnote used to be here **and** on the writing bar **and** in the right-click menu. They are selection commands, so the toolbar that appears over a selection is the one they kept.

## Paragraph styles

Beyond inline formatting, a paragraph can carry a **named style**. Pick one from the drop-down at the left of the writing bar; it applies to every paragraph the selection touches, and shows what the paragraph under the caret currently is.

| Style | What it is for | In the editor |
| --- | --- | --- |
| **Body** | Ordinary prose. The absence of a style rather than a style of its own, so a manuscript you never styled carries no markup it did not ask for. | Normal |
| **Heading** | A section title inside a scene. | Larger and bold |
| **Subheading** | A section title one level down. | Slightly larger and semibold |
| **Block quote** | A letter, an inscription, an excerpt from another book. | Indented and italic |
| **Verse** | A poem, a song, an epigraph — anything whose line breaks are the writer's and must survive. | Indented, never justified, line breaks kept |

**Lists** are separate from paragraph styles because they are real structure rather than a look: the two list buttons turn the selected paragraphs into a bulleted or numbered list, and pressing the same button again turns them back into paragraphs.

### How styles reach the exported file

Every format understands every style, so a heading is a heading wherever the manuscript goes:

| | Heading / Subheading | Block quote | Verse | Lists |
| --- | --- | --- | --- | --- |
| **DOCX** | Word's Heading 2 / Heading 3 styles, so Word's navigation pane and table of contents find them | Word's Quote style | Indented, left-aligned | Real Word numbering — an editor can renumber and restyle them |
| **EPUB** | `<h2>` / `<h3>`, so a reading system's navigation works | `<blockquote>` | Its own class, line breaks preserved | `<ul>` / `<ol>` |
| **Markdown** | `#` / `##` | `>` | Indented block | `-` / `1.` |
| **LaTeX / PDF** | `\section*` / `\subsection*` | `quote` environment | `verse` environment | `itemize` / `enumerate` |
| **Normseiten** | Upper-cased and set off with blank lines | As body text — the layout is a fixed submission format | As body text | As body text |

Pasting a heading from a web page or a Word document keeps its structure in the editor. Set it to the style you actually want from the drop-down, so it exports the way you intend rather than however the source page happened to mark it up.

The [Exposé](32-expose.md) view has its own Title / Section / Body buttons, because that document type's structure depends on them differently.

### New paragraph or new line

**Enter** starts a new paragraph; **Shift+Enter** starts a new line inside the same paragraph, for an address, a sign, a letter's closing or a line of verse. Every export keeps the difference: the new line stays a line break in the same paragraph, without the paragraph spacing or first-line indent a new paragraph gets, and is never flattened into a space. A heading is the one exception: a heading is a single line in Markdown and on the Normseiten grid, so a line break inside one becomes a space there. See [Export](20-export.md#line-breaks-inside-a-paragraph) for how each format writes it.

To indent one line of dialogue, place the cursor before its opening quotation mark and press **Tab**. This inserts one tab character into the scene text. Press **Backspace** immediately afterward to remove it. When a completion, mention, or slash menu is open, **Tab** accepts the highlighted item.

## The editor context menu

Right-click inside the text. The menu is about **the thing under the pointer**, which is what a right-click menu is for:

- **Spelling and grammar suggestions** — on an underlined word or passage: the corrections, and **Add to Dictionary** for a name the spell check keeps flagging.
- **Cut / Copy / Paste / Select All** — pasting strips foreign formatting and keeps only basic bold/italic/underline and alignment. Pasted text keeps the paragraphs it had where it was copied and gains none: words copied from the middle of a sentence join the sentence at the caret, and the line breaks a web page or a word processor uses to lay out its own markup do not arrive as blank lines.
- **Peek at entity under caret** (`Ctrl+Shift+E`) — appears only when the caret is on a linked Codex name, and opens its [hover card](#entity-hover-cards). Hovering with the pointer still works; this is the way to reach the same card without one, which on a touch screen or by keyboard was previously not possible at all. It used to be a button on the writing bar that appeared and disappeared as the caret moved past names.

Then two named submenus, so a family of commands sits behind its name rather than lengthening the list:

- **Scene** — **Split scene here**, **Insert image**, and **Cut and keep** (with a selection).
- **Codex** — **Create entity from selection**, which makes a new [Codex](06-codex.md) entry named after the selected text (you pick the kind) and turns the selection into a mention of it; and **Add selection to entity**, which copies the passage into one of an existing entity's sections. Pick the entity from a searchable list, name the section (it defaults to **Notes** and is created if it does not exist yet), and confirm. Your prose is left exactly as it was — the passage is copied, not moved.

The Codex pair exists so that worldbuilding you invent mid-sentence can reach the Codex without breaking your writing flow. A description of a city you just wrote can become that location's "Appearance" section in two clicks.

Extensions add their own entries below these — see [Extensions](24-extensions.md#editor-contributions).

**Add comment** and **Add footnote** are no longer in this menu. They act on selected text, so they live on the [selection toolbar](#the-selection-toolbar).

## Cutting a paragraph without losing it

Deleted prose used to be recoverable only by opening a [snapshot](17-snapshots.md) of the whole scene and reading it for the paragraph that used to be there. But a paragraph you cut because it does not belong in *this* chapter is not a mistake to undo — it is writing looking for a different home, and there was nowhere to put it.

Select the prose, right-click, and choose **Scene → Cut and keep**. It leaves the scene and lands in **Cut and kept**, at the bottom of the Inspector's Inbox tab, alongside the scene it came from and the date.

Both halves happen in one action on purpose: cutting first and asking you to file it afterwards is exactly how the paragraph gets lost between the two.

In the panel each cut is shown **whole** rather than as a one-line preview, which would hide the reason it was worth keeping. You can search what you kept, add a note about why, copy it, or throw it away for good. Copy rather than a one-click reinsert, because a kept cut usually belongs somewhere other than wherever the caret happens to be.

The bin holds the most recent 500 cuts and lives with the project, so it travels with the book and survives being zipped.

## Splitting a scene

**Scene → Split scene here** in the right-click menu divides the scene at the caret: everything below it becomes a new scene directly after this one, carrying the date, stage, plotlines and POV that still describe it. See [Chapters and scenes](04-chapters-and-scenes.md#splitting-a-scene-in-two).

## Two scenes at once

The main area is a tree of [panes](02-interface-overview.md#splitting-the-main-area-into-panes), and every pane showing the editor holds its own scene. There is no separate "split editor" mode and no limit of two.

Two ways in:

- Right-click a scene in the binder and choose **Open in split** — the main area splits and the scene opens in the new pane.
- Split the pane yourself (`Ctrl+Alt+Right`, `Ctrl+Alt+Down`, or the split buttons in the pane header). The new writing pane starts in Manuscript scope; click a scene in the binder to jump there.

Every editor pane is fully editable, auto-saves independently, and keeps its own writing scope and position. Choose a pane, then select a scene in the binder to navigate that pane.

The inspector, status bar and find-and-replace follow the pane you are working in. The floating Scene Notes checklist follows the selected scene unless you turn off **Follow active scene**.

Common uses: referencing an earlier scene while writing a later one, editing two scenes in parallel, or keeping the Codex open beside the scene it describes.

## Entity mentions and autocomplete

Novalist recognises the names of your [Codex](06-codex.md) entities — characters, locations, items, and lore — as you write, matching both the primary name and any aliases.

Type `@` to open the **mention autocomplete**: a picker of matching entities (by name or alias) appears; choose one to insert its name. This is the quickest way to keep names spelled consistently across the manuscript.

### Creating an entity from the name you just typed

The picker never dead-ends on a name that does not exist yet. As soon as you have typed something after the `@`, the last row of the picker is **Create "<name>"** — pick it (click, or select it with the arrow keys and press Enter) and Novalist asks which kind of entry to make: Character, Location, Item, Lore, or any of your custom types. Choose one and:

- the entity is created in the [Codex](06-codex.md) with that name,
- the text you typed becomes a real mention linked to it, and
- the name is immediately recognised everywhere else — hover cards, the Inspector, the [Wiki](30-wiki.md) Appearances timeline, and future `@` picks.

You never leave the page or lose your place. If you cancel the type chooser, the text stays exactly as you typed it, as ordinary prose. Fill in the details later in the Codex — the point is to capture the name at the moment you invent it.

## Entity hover cards

In **Settings → Focus**, turn off **Show Focus Peek on hover** to stop automatic cards, or adjust **Hover delay (milliseconds)** (500 ms by default). This applies to both prose and Inspector cards. The context-menu command **Peek at entity under caret** and `Ctrl+Shift+E` remain available when hover is off.

When you hover over the name or alias of a codex entity in your prose (or over an inserted mention), an enriched **hover card** appears with, as available:

- The entity's **image** and **name**, plus a **type** label (Character / Location / Item / Lore).
- A short **detail** line.
- A couple of key **attribute chips** — for a character its role, gender, and age; for a location its type and parent; and so on.
- Up to a few **relationships** (`role: target`).
- The entity's **section** titles.
- An **Open entity** button that opens that entity's article in the [Wiki](30-wiki.md) (from there, **Edit in Codex** jumps to the editable record).

The card is enough to check a character's face, a relationship, or a location without leaving the editor. Move the pointer onto the card to keep it open. Entities are managed in the [Codex](06-codex.md).

## Spell check

**Check spelling as I write** in [Settings](23-settings.md) → Writing assistance underlines misspellings in red as you type. It is on by default and uses the spell checker your operating system already has, so it needs no server and no account, works with the network switched off, and nothing you write leaves the machine.

Right-click a red-underlined word for corrections, or for **Add to dictionary** to teach Novalist a name it keeps flagging. Words you add are stored with your settings rather than in the system dictionary, so they travel with you to another machine instead of having to be taught again. The list is shown under **Your dictionary** in the same settings section, where a word can also be removed.

Novalist uses the resolved writing language from your proofing settings, independently of the menu language. **Dictionaries** selects the spelling languages; leaving them all unticked follows the **Quote Style** writing language. Dictionaries from one language also select that language for grammar checking and the editor's language attribute. Quote punctuation continues to follow its own preset.

On macOS this is the system spell checker and is entirely local. On Windows and Linux the dictionary for a language is downloaded once, the first time it is used, and works offline from then on.

## Grammar check

When **Grammar & Spelling Check** is enabled in [Settings](23-settings.md) → Writing assistance, Novalist underlines grammar, spelling, and style issues inline. Click an underlined passage to see suggestions and apply one. Choose the **Grammar checker** in the same section:

- **Harper (offline, English)** checks English on your device for free. It is bundled with Novalist, works offline from the first check, and needs no account or download. Harper does not check other writing languages; choose LanguageTool for those.
- **LanguageTool** checks multiple languages through a server. It remains the default for existing and new installations.

By default the free public LanguageTool endpoint is used; the URL is configurable to point at a self-hosted server (to keep your text local), and Premium credentials, picky mode, and a mother-tongue setting for false-friend detection are available in the same settings section.

When all selected **Dictionaries** belong to one language, grammar checking uses that language, even if your **Quote Style** preset belongs to another. For British English, select **en-GB**; **en-GB-oxendict** also uses British English for grammar checking. With no dictionaries selected, or dictionaries from several languages, grammar follows your writing language and any matching regional dictionary. Conflicting variants, such as British and American English together, use that language's default variant unless the writing-language setting already specifies a region in that language.

**Add to dictionary** teaches both the native spell checker and the selected grammar checker. Once the word is saved, its spelling underlines clear in open editors even while the grammar server is still checking. Learned words are accepted on subsequent checks and after reopening the app, including with free LanguageTool accounts. Grammar and style suggestions about those words can still appear. Harper also accepts names from the project's Codex.

**Dismiss** ignores the selected occurrence, removes its underline, and updates the count so you can open the next remaining issue. Native spellchecking also stops marking that occurrence. Rechecking unchanged text keeps it dismissed. Editing the scene or reopening it resets dismissals; use **Add to dictionary** to accept a word permanently. Proofing marks are temporary and are not saved as part of your prose.

The provider choice can be overridden per project with the Writing assistance override switch. Switching to Harper keeps your LanguageTool settings for later; Harper does not use that server or account.

On desktop, the spelling and grammar counts and checking progress appear in the status bar below the workspace. Click a count to open an issue in the active scene; in split view, the counts follow the focused editor. On mobile, the counts sit below the writing area so they stay visible without covering your text.

## Slash commands

Typing **`/`** at the start of an empty line opens a menu of extension actions that work with nothing selected — chiefly, with the AI Assistant installed, continuing the prose from where you stopped or writing towards a beat you describe. Type to filter, arrow to choose, Enter to run; Escape closes it and leaves what you typed alone. See [Extensions](24-extensions.md#writing-from-the-caret-slash-commands).

A slash anywhere else is just a slash — "and/or" and "24/7" do not open anything.

## Auto-replacements

As you type, certain character sequences are converted automatically based on the **Quote Style** language preset in Settings → Writing assistance:

- `--` becomes an em-dash.
- `...` becomes an ellipsis.
- Straight quotes become the curly quotes of the selected preset (English curly quotes, German low quotes, French guillemets, and others).

Paired quote rules use word boundaries: an apostrophe between letters or numbers stays as typed, including inside dialogue. Opening quotes follow a gap or opening punctuation; closing quotes follow the quoted text and precede a gap, closing punctuation or the paragraph end. If the next letter reveals a contraction such as `don't`, a just-converted closing quote returns to an apostrophe. Accented letters and inline formatting are supported.

Replacements only fire as you type; pasted text is left alone.

### Your own rules

The list is yours to edit, under **Replacement rules** in Settings → Writing assistance. Picking a language fills it in with that language's own rules; everything after that is up to you. Each rule has:

- **Kind** — **Text** matches the characters you type. **Pattern** is a regular expression matched against the text ending at the cursor, and its replacement can put back what the pattern captured using `$1`, `$2` and so on. A rule of `(\d+)x(\d+)` becoming `$1×$2` turns `12x9` into `12×9` as you finish typing it.
- **When I type** — the characters, or the pattern.
- **Insert** — what lands instead.
- **Closing** — fill this in only for a rule that should alternate, the way an opening quote alternates with a closing one. Left empty, the rule produces the same thing every time. A pattern has no alternating form, so this is unavailable for one.

### Trying a rule out

Each rule has a **Try it on** box under its fields. Type a sentence there and the rule is run against it as you go, showing what the sentence becomes — and, for a pattern, what it matched and what each capture group holds. Nothing you type there is stored; it is scratch paper for building the rule.

The preview shows **typing-time** behaviour, which is what makes patterns hard to reason about otherwise: a rule fires the moment the last character of its match is typed, and only there. Clean up the manuscript applies the same rules to prose already written, where they replace every occurrence rather than only the one at the cursor.

**How matching and replacement work** below the table folds open into the full account — when a rule fires, how the order decides which one wins, how the Closing form alternates, how captures work — with a reference for the pattern pieces you are most likely to need: the character classes `\d`, `\w`, `\s` and `.`, your own sets `[abc]`, `[^abc]` and `[a-z]`, the word edge `\b`, the repeats `+`, `*` and `?`, the either-or `|`, the capture `(…)` and its `$1`, and `\.` for matching a symbol that would otherwise mean something.

### What is refused

Rules run in the order they are listed, so a later rule can act on what an earlier one produced. A pattern that is not valid, or that matches nothing at all, is refused when you enter it rather than saved and quietly skipped — the reason appears under the row while you are still looking at it. A pattern that turns out to be too slow to run while you type is set aside for the rest of the session, so it cannot hold up your typing.

Like the rest of Writing assistance, the list can differ per book.

To switch them off entirely, untick **Replace quotes and dashes as I type** in Settings → Writing assistance. Nothing is then substituted — every character you type is the character that lands — and the substitution rules in [Clean up the manuscript](21-find-replace.md#cleaning-up-a-whole-manuscript) are greyed out as well, so no later pass puts them back. The **Quote Style** picker stays where it is, because it is also the language your book is written in.


## Dialogue correction

When **Dialogue Punctuation Correction** is enabled in Settings → Writing assistance, common dialogue punctuation mistakes are fixed as you type, following the conventions of the selected quote-style language — for example a period before a dialogue tag becomes a comma. Disable it if you have your own house style.

## Typewriter scrolling and page styling

In [Settings](23-settings.md) → Editor:

- **Typewriter Scrolling** keeps the active line at a fixed vertical position (top, middle, or bottom) so you never write at the bottom edge of the window.
- **Page View** renders the editor as a book-style page (also toggleable under **Writing options** on the writing bar). The paper opens fitted to the pane. Zoom enlarges or reduces the whole sheet, preserving margins, line breaks and page breaks. Scroll horizontally if a magnified page exceeds the pane width.
- Enabling **Book Width** applies the selected format's text measure or custom text-block width and uses **Book Font** and **Book Font Size**, just as in the previous scene editor. Turning it off restores **Editor Font** and **Editor Font Size**. Page View uses A4 paper by default. With Book Width enabled, it uses the selected book format or a sheet sized around your custom text block.
- **Book Paragraph Spacing** adds book-like vertical spacing.
- **Font Family** and **Font Size** control the regular editing view. New projects start on Newsreader at 17px — the app's own text face, bundled so it is always available — but the field takes any family installed on your machine and suggests them all as you type. **Book Font** works the same way.

All of this is purely visual — it doesn't change what gets exported. For export styling see [Export](20-export.md).

## Keyboard shortcuts and zoom

The editor participates fully in the app's keyboard shortcuts even while the caret is inside the text: a global gesture (for example the command palette, focus mode, or find & replace) fires whether or not the editor has focus, so you never have to click out of the page first. See [Hotkeys](26-hotkeys.md) for the full list.

Hold `Ctrl` and scroll the mouse wheel over the desktop editor to **zoom the document text**, from 50% to 300%. Prose, book and chapter headings, and scene information grow together. Continuous writing reflows to the pane width. Page View magnifies the sheet. The fixed toolbars keep their size. The caret stays visible, including with Typewriter Scrolling. In continuous writing, smaller fonts receive enough zoom to display at roughly 22px or larger. Switching scenes, resizing the window and returning to the editor preserve any zoom you choose. Zoom is shared between writing panes for the current session and does not change saved font or print settings.

Zoom keeps the caret visible horizontally and preserves its vertical screen position where scrolling allows. With **Typewriter Scrolling** enabled, it places the caret at your chosen top, middle or bottom position instead, including in Focus Mode. Normal scrolling remains under your control.

## Status bar statistics

While a scene is open, the left of the status bar shows live figures for that scene, recomputed as you type:

- **Word count** and **character counts** (with and without spaces).
- Estimated **reading time** in minutes.
- A **readability badge** — a 0–100 score with a colour-coded label (Very easy, Easy, Moderate, Difficult, Very difficult). The score adapts to the writing language selected under Settings → Writing assistance.
- The **scene title**.
- **Language check** progress and issue counts when Grammar & Spelling Check is enabled. Click a count to open an issue; a checkmark means the check found no issues.

The centre of the status bar shows whole-project totals (words, chapters, scenes); click it for a project overview popover. The right side shows daily and project goal progress when goals are set (see [Dashboard](11-dashboard.md)).

## Images in the prose

Right-click in the editor and choose **Scene → Insert image**. Pick a file and Novalist asks what it shows, then places it on a line of its own after the paragraph your caret is in.

- The file is **copied into the book's `Images` folder**, so the project stays self-contained and moving it to another machine takes the pictures along. An image you have already used is not copied twice.
- The scene stores the path relative to the book, never an address on your disk — which is what makes the project portable.
- What you type when asked what the image shows becomes its **alt text**, and it travels into every export. Leaving it empty is allowed and means decorative; the question is asked at insert time because asking later means never.
- Images are carried into **EPUB** (packaged and manifested), **DOCX** (embedded, with the alt text as the picture description), **PDF** (drawn, scaled to the measure and never enlarged past its own size), **Markdown** and **LaTeX**.
- A picture whose file has gone is left out of the export rather than written as a broken reference.

Delete an image the way you delete anything else: put the caret after it and press Backspace.

## Readability marking

**Mark hard-to-read sentences**, under **Writing options** on the writing bar, tints each sentence Novalist judges hard to read: a light wash for **difficult**, a stronger one for **very difficult**. Everything easier is left alone on purpose — tinting every sentence produces a heat map you stop seeing, and what you actually want is the handful of sentences that fight the reader.

- Each sentence is graded on its own, with the same readability method the [style report](36-style-report.md) uses for the scene, chosen from your writing language.
- Sentences under four words are never marked. A two-word line is a beat or a piece of dialogue, not a readability signal.
- The marking updates as you type, shortly after you stop.
- Nothing is written to the scene: the tint is painted over the text, so a marked-up chapter is not a modified chapter.

The toggle is remembered, and can be pinned per project like the rest of the editor settings. It is a revision tool — a coloured page while drafting is the opposite of what drafting needs — so it starts off.

## Read aloud

**Read aloud**, under **Writing options** on the writing bar, reads the open scene aloud, starting from the paragraph your caret is in. The sentence being spoken is highlighted and the editor scrolls to keep it in view, so you can follow the reading with your eyes — which is what makes it useful for catching a sentence that does not land, not only for listening.

Stop it by pressing the button again (it becomes a stop square while reading), by pressing `Escape`, or simply by starting to type: typing over a passage being read back is you taking over.

**Settings → Editor** carries the speed and the voice. Left on **Match the writing language**, Novalist asks for a voice in the language the scene is written in, so a German scene is read in German. The voices are the ones your operating system has installed, and nothing leaves the machine.

The highlight is painted without touching the document, so listening to a chapter never marks it as edited.

## Focus mode

**Settings → Focus** lets you choose the page and surround colours or add a background image. **Use theme colour** resets a colour, and **Remove background image** restores the surround colour. These preferences apply only in Focus Mode and never affect exports.

`F11` fills the screen with the active page and hides the title and menu bars, navigation, pane headers and formatting tools. Other split panes keep their state. Reveal **Writing tools** at the top when needed; typing tucks the tools away again. Active writing-mode indicators remain visible. Zooming with `Ctrl` and the mouse wheel widens the page with the text, up to the available window width.

The hover areas fill the spare space beside the page on wider screens. Text zoom keeps the page and hover areas in place. Side panels slide gently from their own edge; your system's reduced-motion preference disables the animation. Scene context is prepared while hidden and kept ready between reveals, including after saved edits, so opening it does not rebuild its contents.

Move the mouse to the left edge to reveal the binder, or to the right edge for the inspector. They open over the page without taking the caret away. Move back to the page and the panel retreats; a field you are editing stays open until you leave it. The binder (`Ctrl+Alt+B`) and inspector (`Ctrl+Alt+I`) can also be opened with their shortcuts or toolbar buttons. Scene Notes (`Ctrl+Shift+N`) opens a separate floating checklist that can stay visible while writing or on another monitor. Those panels stay open until you close them with `Escape`, the same shortcut, **Return to writing**, or a click outside. Panels never reduce the page width. Inline selection tools, linked entities and Focus Peek remain available.

The command palette (`Ctrl+Shift+P`) still reaches every workspace. A visit to the Codex or another view offers **Return to the page**, keeping the editor mounted while you look something up. **Leave focus** or `F11` restores the normal split layout and your previous window state. If the window was already full screen, it stays full screen. The operating system may still reveal its menu or controls at the screen edge.

**Dim other paragraphs while writing** (Settings → Editor) fades every paragraph but the one your caret is in. It works everywhere, but it is what turns focus mode into a composition mode rather than a wider editor. The dimming follows the caret as you move, and fades rather than cutting, because a hard change between paragraphs is more distracting than the dimming solves.

## Suggesting edits instead of making them

The **pen** button on the writing bar turns on **suggestion mode**. With it on, typing does not change the prose — it proposes a change:

- Words you type go in as an **addition**, underlined and in the accent colour.
- Words you delete are **marked as a cut**, struck through but still readable, rather than removed.
- Typing over a selection does both: the old words are proposed for deletion and the new ones as an addition.
- Deleting something you just suggested takes it straight back out. Proposing to cut your own unaccepted addition is a round trip nobody wants to read.

The editor's left edge is marked while the mode is on, because a mode where nothing you type sticks is a confusing one to be in without noticing.

Suggestion mode is not remembered between sessions. It is how you are working right now, not a preference.

### Answering suggestions

Open the **Inbox** tab in the inspector. Every suggestion in the scene is listed with what it proposes, who proposed it, and two buttons: take it, or turn it down. **Take all** and **Turn all down** answer the whole scene at once. Clicking an edit's text takes you to it in the prose and marks it for a moment, so you can read the sentence around it before deciding.

Taking an addition keeps the words and drops the marks. Turning one down removes them. A cut is the mirror: taking it removes the words, turning it down puts them back as ordinary prose.

Below them, the same tab lists every other scene in the book with suggestions waiting, so an edit left in a scene you have not opened for a month is still findable. Clicking one opens that scene and takes you to its first edit. See [Inspector](22-context-sidebar.md#suggested-edits-in-this-scene).

### Who suggested what

Set **Your name on suggested edits** in [Settings → Writing assistance](23-settings.md). It is only worth filling in when more than one person is suggesting — which is exactly when an unattributed edit is useless.

### What counts as the book

A suggested addition nobody has turned down **is part of the book**: it is in the word count, in a search, and in an export, the way a word processor treats one. A suggested cut is not. Exports never contain the marks themselves — an exported book is a finished book.

One thing suggestion mode is deliberately careful about: a plain strikethrough you applied yourself is **formatting, not a suggested cut**. Novalist only treats marks it made as suggestions, so text you struck on purpose still prints struck.

## Where to go next

- [Chapters & Scenes](04-chapters-and-scenes.md) — the binder tree around the editor.
- [Interface Overview](02-interface-overview.md#splitting-the-main-area-into-panes) — splitting the main area, pane layouts, and opening a pane in its own window.
- [Exposé](32-expose.md) — the same writing surface with paragraph-style buttons and length counters.
- [Snapshots](17-snapshots.md) — revert a single scene to a previous state.
- [Find & Replace](21-find-replace.md) — search across scene, chapter, book, or project.
- [Settings](23-settings.md) — fonts, theme, writing assistance.
- [Accessibility](39-accessibility.md) — reading comfort, the High Contrast theme, read-aloud.
- [Dialogue](33-dialogue.md) — read one character's lines end to end, and edit them without leaving the list.
