import { useTranslation } from 'react-i18next'
import type { ExportModel } from './useExportModel'
import { CONTENTS, FORMATS, type Content } from './exportTypes'

const BUILTIN_PRESET_KEYS: Record<string, { name: string; description: string }> = {
  default: { name: 'export.presets.default.name', description: 'export.presets.default.description' },
  'shunn-manuscript': { name: 'export.presets.shunnManuscript.name', description: 'export.presets.shunnManuscript.description' },
  'ebook-flow': { name: 'export.presets.ebookFlow.name', description: 'export.presets.ebookFlow.description' },
  'large-print': { name: 'export.presets.largePrint.name', description: 'export.presets.largePrint.description' },
  normseiten: { name: 'export.presets.normseiten.name', description: 'export.presets.normseiten.description' }
}

export function ExportFormatFields({ model }: { model: ExportModel }): React.JSX.Element {
  const { t } = useTranslation()
  const {
    content, setContent, format, setFormat, extFormats, usesLayout, presetId, setPresetId, presets,
    activePreset
  } = model
  return (
    <>
      <div className="export-field">
        <label className="inspector-label" htmlFor="export-content">
          {t('export.content')}
        </label>
        <select
          id="export-content"
          className="dialog-input"
          value={content}
          onChange={(e) => setContent(e.target.value as Content)}
        >
          {CONTENTS.map((c) => (
            <option key={c.key} value={c.key}>
              {t(c.labelKey)}
            </option>
          ))}
        </select>
      </div>

      <div className="export-field">
        <label className="inspector-label" htmlFor="export-format">
          {t('export.format')}
        </label>
        <select
          id="export-format"
          className="dialog-input"
          value={format}
          onChange={(e) => setFormat(e.target.value)}
        >
          {FORMATS.filter((f) => f.content === content).map((f) => (
            <option key={f.format} value={f.format}>
              {t(f.labelKey)}
            </option>
          ))}
          {/* An extension writes the manuscript out; nothing contributes a
            codex writer, so those belong under the manuscript only. */}
          {content === 'manuscript' &&
            extFormats.map((f) => (
              <option key={f.formatKey} value={f.formatKey}>
                {f.displayName}
              </option>
            ))}
        </select>
        {format === 'WorldJson' && <p className="settings-hint">{t('export.worldJsonHint')}</p>}
      </div>

      {/* A layout is page geometry and typography; a metadata file has
        neither, so offering one would be a control that changes nothing. */}
      {usesLayout && (
        <div className="export-field">
          <label className="inspector-label" htmlFor="export-preset">
            {t('export.preset')}
          </label>
          <select
            id="export-preset"
            className="dialog-input"
            value={presetId}
            onChange={(e) => setPresetId(e.target.value)}
          >
            {presets.map((p) => {
              const keys = !p.isCustom ? BUILTIN_PRESET_KEYS[p.id] : undefined
              return (
                <option key={p.id} value={p.id}>
                  {keys ? t(keys.name) : p.displayName}
                  {p.isCustom ? '' : ` (${t('layout.builtIn')})`}
                </option>
              )
            })}
          </select>
          {activePreset && (
            (!activePreset.isCustom && BUILTIN_PRESET_KEYS[activePreset.id]) || activePreset.description
          ) && (
            <span className="export-preset-desc">
              {!activePreset.isCustom && BUILTIN_PRESET_KEYS[activePreset.id]
                ? t(BUILTIN_PRESET_KEYS[activePreset.id].description)
                : activePreset.description}
            </span>
          )}
        </div>
      )}
    </>
  )
}

export function ExportTitleFields({ model }: { model: ExportModel }): React.JSX.Element | null {
  const { t } = useTranslation()
  const {
    title, setTitle, author, setAuthor, isData, includeTitlePage, setIncludeTitlePage, format,
    extFormats, includeCover, setIncludeCover, forReaders, setForReaders, hasCover,
    coverAltText, setCoverAltText, saveCoverAltText
  } = model
  if (format === 'EditableMarkdown') return null
  return (
    <>
      <div className="export-field">
        <label className="inspector-label" htmlFor="export-title">
          {t('export.title')}
        </label>
        <input
          id="export-title"
          className="dialog-input"
          value={title}
          onChange={(e) => setTitle(e.target.value)}
        />
      </div>

      <div className="export-field">
        <label className="inspector-label" htmlFor="export-author">
          {t('export.author')}
        </label>
        <input
          id="export-author"
          className="dialog-input"
          value={author}
          onChange={(e) => setAuthor(e.target.value)}
        />
      </div>

      {!isData && (
        <label className="relationships-toggle export-toggle">
          <input
            type="checkbox"
            checked={includeTitlePage}
            onChange={(e) => setIncludeTitlePage(e.target.checked)}
          />
          {t('export.includeTitlePage')}
        </label>
      )}

      {/* Shown only where a cover actually lands in the file. A control that
        changes nothing is worse than no control, so a contributed format has
        to say it can hold one. */}
      {(format === 'Epub' ||
        format === 'Pdf' ||
        extFormats.some((f) => f.formatKey === format && f.supportsCover)) && (
        <label className="relationships-toggle export-toggle">
          <input
            type="checkbox"
            checked={includeCover}
            onChange={(e) => setIncludeCover(e.target.checked)}
          />
          {t('export.includeCover')}
        </label>
      )}

      {/* The EPUB is the format that names its cover for a reader who cannot
        see it, so the description is asked for there, under the cover. */}
      {format === 'Epub' && includeCover && hasCover && (
        <div className="export-field">
          <label className="inspector-label" htmlFor="export-cover-alt">
            {t('export.coverAltText')}
          </label>
          <textarea
            id="export-cover-alt"
            className="dialog-input"
            rows={2}
            value={coverAltText}
            onChange={(e) => setCoverAltText(e.target.value)}
            onBlur={() => void saveCoverAltText().catch(() => {})}
          />
          <span className="export-preset-desc">{t('export.coverAltTextHint')}</span>
        </div>
      )}

      {/* Only on the formats that carry the world out of the app. On a
        manuscript export there is nothing for it to hide. */}
      {(format === 'WorldHtml' ||
        format === 'WorldJson' ||
        format === 'Json' ||
        format === 'Codex' ||
        format === 'CodexPdf' ||
        format === 'CodexCsv') && (
        <label className="relationships-toggle export-toggle">
          <input
            type="checkbox"
            checked={forReaders}
            onChange={(e) => setForReaders(e.target.checked)}
          />
          {t('export.forReaders')}
        </label>
      )}
    </>
  )
}
