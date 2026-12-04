import { useEffect, useRef, useState } from 'react'
import { useTranslation } from 'react-i18next'
import { rpc } from '../../rpc/client'
import { useBookScope, useProjectStore } from '../../stores/projectStore'
import { useStageStore } from '../../stores/stageStore'
import { useShellStore } from '../../stores/shellStore'
import { flushPendingWrites, persistPendingWrite } from '../../stores/pendingWrites'
import {
  codexLabels, ENTITY_KINDS, FORMATS, type Content, type EntityOption,
  type ExtensionFormatDto, type PresetDto, type PreviewDto
} from './exportTypes'

function useExportScope(): string {
  const bookScope = useBookScope()
  const workspaceEpoch = useProjectStore((s) => s.workspaceEpoch)
  return `${bookScope}|${workspaceEpoch}`
}

/**
 * The book's description of its cover, edited under the cover toggle and
 * saved with the book on leaving the field. Offered only when the book has a
 * cover: a description of nothing would be a field that changes nothing.
 */
function useCoverAltText(exportScope: string) {
  const [hasCover, setHasCover] = useState(false)
  const [coverAltText, setCoverAltText] = useState('')
  useEffect(() => {
    let current = true
    void Promise.all([
      rpc.request<string | null>('dashboard/getCover'),
      rpc.request<string>('dashboard/getCoverAltText')
    ])
      .then(([cover, text]) => {
        if (!current) return
        setHasCover(Boolean(cover))
        setCoverAltText(text)
      })
      .catch(() => {
        if (current) setHasCover(false)
      })
    return () => {
      current = false
    }
  }, [exportScope])
  const saveCoverAltText = (): Promise<void> =>
    persistPendingWrite('export:coverAltText', () =>
      rpc.request('dashboard/setCoverAltText', [coverAltText])
    )
  return { hasCover, coverAltText, setCoverAltText, saveCoverAltText }
}

function useExportOptions(exportScope: string) {
  const projectName = useProjectStore((s) => s.projectName)
  const activeBookName = useProjectStore(
    (s) => s.books.find((b) => b.id === s.activeBookId)?.name ?? s.projectName ?? ''
  )
  const [content, setContent] = useState<Content>('manuscript')
  // One remembered format per content, so switching across and back does not
  // silently reset the writer's choice.
  const [formats, setFormats] = useState<Record<Content, string>>({
    manuscript: 'Epub',
    codex: 'Codex',
    data: 'Csv',
    report: 'SynopsisReport'
  })
  const format = formats[content]
  const setFormat = (next: string): void => setFormats({ ...formats, [content]: next })
  const [presetId, setPresetId] = useState('default')
  const [presets, setPresets] = useState<PresetDto[]>([])
  const [extFormats, setExtFormats] = useState<ExtensionFormatDto[]>([])
  const [title, setTitle] = useState(activeBookName)
  const [author, setAuthor] = useState('')
  const [includeTitlePage, setIncludeTitlePage] = useState(true)
  // Off for Shunn: a submission manuscript does not carry a cover.
  const [includeCover, setIncludeCover] = useState(true)
  // A world page that lists the villain's real name beside everything else
  // is worse than no world page at all.
  const [forReaders, setForReaders] = useState(false)
  const [tocDepth, setTocDepth] = useState(1)
  const [tocTitle, setTocTitle] = useState('')
  const [referenceDoc, setReferenceDoc] = useState('')
  const [retailers, setRetailers] = useState<{ key: string; name: string }[]>([])
  const [retailerKey, setRetailerKey] = useState('')
  const [reviewOpen, setReviewOpen] = useState(false)

  useEffect(() => {
    setTitle(activeBookName)
  }, [exportScope, activeBookName])

  useEffect(() => {
    let current = true
    // The same list the layout editor writes to, so a layout the writer
    // authored is pickable here the moment it exists, and reloads on book switch.
    void rpc.request<PresetDto[]>('exportPresets/list').then((list) => {
      if (!current) return
      setPresets(list)
      setPresetId((prev) => (list.some((p) => p.id === prev) ? prev : 'default'))
    }).catch(() => {
      if (current) setPresets([])
    })
    void rpc.request<ExtensionFormatDto[]>('export/extensionFormats').then((list) => {
      if (current) setExtFormats(list)
    }).catch(() => {
      if (current) setExtFormats([])
    })
    return () => {
      current = false
    }
  }, [exportScope])

  // The stores this book has links for, so a build can be made for one.
  useEffect(() => {
    let current = true
    void rpc
      .request<{ key: string; name: string }[]>('export/retailers')
      .then((list) => {
        if (!current) return
        setRetailers(list)
        setRetailerKey((prev) => (list.some((r) => r.key === prev) ? prev : ''))
      })
      .catch(() => {
        if (!current) return
        setRetailers([])
        setRetailerKey('')
      })
    return () => {
      current = false
    }
  }, [exportScope])

  const isData = content === 'data' || content === 'report'
  const usesLayout = !isData && format !== 'EditableMarkdown'
  const chaptersVisible = content !== 'codex'
  const activePreset = presets.find((preset) => preset.id === presetId)
  return {
    projectName, content, setContent, format, setFormat, presetId, setPresetId,
    presets, setPresets, extFormats, title, setTitle, author, setAuthor,
    includeTitlePage, setIncludeTitlePage, includeCover, setIncludeCover, ...useCoverAltText(exportScope),
    forReaders, setForReaders, tocDepth, setTocDepth, tocTitle, setTocTitle,
    referenceDoc, setReferenceDoc, retailers, retailerKey, setRetailerKey,
    reviewOpen, setReviewOpen, isData, usesLayout, chaptersVisible, activePreset
  }
}

function useExportStages(exportScope: string) {
  const ready = useProjectStore(s => s.isLoaded && !s.workspaceBusy)
  const stages = useStageStore(s => s.stages)
  const [result, setResult] = useState<{ scope: string; success: boolean } | null>(null)
  useEffect(() => {
    if (!ready) return
    let active = true
    void useStageStore.getState().load().then(
      () => { if (active) setResult({ scope: exportScope, success: true }) },
      () => { if (active) setResult({ scope: exportScope, success: false }) }
    )
    return () => { active = false }
  }, [ready, exportScope])
  const current = ready && result?.scope === exportScope
  return { stages: current && result.success ? stages : [], stageLoadFailed: current && !result.success }
}

function useExportSelection(options: ReturnType<typeof useExportOptions>, exportScope: string) {
  const { setTitle, setContent, setIncludeTitlePage } = options
  const chapters = useProjectStore((s) => s.chapters)
  const pendingChapter = useShellStore((s) => s.pendingExportChapter)
  const bookScope = useBookScope()
  const books = useProjectStore((s) => s.books)
  const activeBookId = useProjectStore((s) => s.activeBookId)
  const otherBooks = books.filter((b) => b.id !== activeBookId)
  const [stageFilter, setStageFilter] = useState<Set<string>>(new Set())
  const stageOptions = useExportStages(exportScope)
  const [selected, setSelected] = useState<Set<string>>(new Set())
  const [initializedScope, setInitializedScope] = useState<string | null>(null)
  const [extraBooks, setExtraBooks] = useState<Set<string>>(new Set())

  // Clear cross-book selection whenever the active project/book/draft/workspace changes.
  useEffect(() => {
    setExtraBooks(new Set())
    setStageFilter(new Set())
  }, [exportScope])

  // A binder action selects just that chapter, even when Export is already open.
  useEffect(() => {
    if (pendingChapter) {
      const chapter = chapters.find((c) => c.guid === pendingChapter)
      setSelected(new Set(chapter ? [chapter.guid] : []))
      if (chapter) setTitle(chapter.title)
      setContent('manuscript')
      setExtraBooks(new Set())
      setIncludeTitlePage(false)
      setInitializedScope(exportScope)
      useShellStore.setState({ pendingExportChapter: null })
      return
    }
    if (initializedScope !== exportScope) {
      if (chapters.length === 0) {
        setSelected(new Set())
        return
      }
      const remembered = window.novalist.isMobile
        ? useShellStore.getState().mobileExportSelection
        : null
      const selection =
        remembered?.scope === bookScope ? remembered.chapters : chapters.map((c) => c.guid)
      setSelected(new Set(selection.filter((id) => chapters.some((c) => c.guid === id))))
      setInitializedScope(exportScope)
    }
  }, [chapters, initializedScope, pendingChapter, bookScope, exportScope, setTitle, setContent, setIncludeTitlePage])

  useEffect(() => {
    if (window.novalist.isMobile && initializedScope === exportScope && !pendingChapter) {
      useShellStore.setState({
        mobileExportSelection: { scope: bookScope, chapters: [...selected] }
      })
    }
  }, [selected, initializedScope, pendingChapter, bookScope, exportScope])

  const toggle = (guid: string, checked: boolean): void => {
    setSelected((prev) => {
      const next = new Set(prev)
      if (checked) next.add(guid)
      else next.delete(guid)
      return next
    })
  }

  return {
    chapters, otherBooks, stageFilter, setStageFilter, ...stageOptions,
    selected, setSelected, extraBooks, setExtraBooks, toggle
  }
}

function useExportEntities(content: Content, format: string, exportScope: string) {
  const isCodex = content === 'codex'
  const entitiesVisible = isCodex || format === 'Json'
  // Null means every part, which is what a codex export always carried.
  const [codexParts, setCodexParts] = useState<Set<string>>(
    new Set(['images', 'fields', 'relationships', 'sections'])
  )
  const [sectionTitles, setSectionTitles] = useState<string[]>([])
  const [pickedSections, setPickedSections] = useState<Set<string>>(new Set())
  const [entities, setEntities] = useState<Record<string, EntityOption[]>>({})
  const loadedScopeRef = useRef<string | null>(null)
  const [selectedEntities, setSelectedEntities] = useState<Set<string>>(new Set())
  const [entityQuery, setEntityQuery] = useState('')
  // Load (and reload on book/project/workspace change) the codex entities whenever
  // a codex format is picked; every entry starts selected by default.
  useEffect(() => {
    if (!entitiesVisible || loadedScopeRef.current === exportScope) return
    let current = true
    void Promise.all(
      ENTITY_KINDS.map(async ({ kind }) => {
        const list = await rpc
          .request<{ id: string; name: string }[]>('entities/list', [kind])
          .catch(() => [])
        const sorted = list
          .map((e) => ({ key: `${kind}:${e.id}`, name: e.name }))
          .sort((a, b) => a.name.localeCompare(b.name, undefined, { sensitivity: 'base' }))
        return [kind, sorted] as const
      })
    ).then((loaded) => {
      if (!current) return
      loadedScopeRef.current = exportScope
      setEntities(Object.fromEntries(loaded))
      setSelectedEntities(new Set(loaded.flatMap(([, list]) => list.map((e) => e.key))))
    })
    return () => {
      current = false
    }
  }, [entitiesVisible, exportScope])

  // The titles this project actually uses, so the picker names them rather than
  // asking for them to be typed the same way twice.
  useEffect(() => {
    if (!isCodex) return
    let current = true
    void rpc
      .request<string[]>('export/codexSections')
      .then((titles) => {
        if (!current) return
        setSectionTitles(titles)
        setPickedSections(new Set(titles))
      })
      .catch(() => {
        if (current) setSectionTitles([])
      })
    return () => {
      current = false
    }
  }, [isCodex, exportScope])

  const allEntities = ENTITY_KINDS.flatMap(({ kind }) => entities[kind] ?? [])
  // Same grouping and name order the export itself writes, filtered by the search box.
  const needle = entityQuery.trim().toLocaleLowerCase()
  const visibleEntities = ENTITY_KINDS.map(({ kind, labelKey }) => ({
    kind,
    labelKey,
    list: (entities[kind] ?? []).filter((e) => e.name.toLocaleLowerCase().includes(needle))
  })).filter((group) => group.list.length > 0)
  const visibleKeys = visibleEntities.flatMap((group) => group.list.map((e) => e.key))
  const toggleEntity = (key: string, checked: boolean): void => {
    setSelectedEntities((prev) => {
      const next = new Set(prev)
      if (checked) next.add(key)
      else next.delete(key)
      return next
    })
  }

  return {
    isCodex, entitiesVisible, codexParts, setCodexParts, sectionTitles,
    pickedSections, setPickedSections, selectedEntities, setSelectedEntities,
    entityQuery, setEntityQuery, allEntities, visibleEntities, visibleKeys, toggleEntity
  }
}

type ExportInputs = ReturnType<typeof useExportOptions>
  & ReturnType<typeof useExportSelection>
  & ReturnType<typeof useExportEntities>

function useExportPreview(model: ExportInputs, exportScope: string) {
  const { chaptersVisible, isData, selected, presetId, stageFilter, extraBooks, format } = model
  const [preview, setPreview] = useState<PreviewDto | null>(null)
  // What the current selection would actually produce. Recomputed whenever a
  // choice that changes it changes, including box-set volumes and book switches.
  useEffect(() => {
    // A metadata sheet has no pages and no compiled word count, and reporting
    // the manuscript's would be answering a question nobody asked.
    if (!chaptersVisible || isData) {
      setPreview(null)
      return
    }
    let current = true
    const includedBooks = extraBooks.size > 0 ? [...extraBooks] : null
    void rpc
      .request<PreviewDto>('export/preview', [[...selected], presetId, [...stageFilter], includedBooks, format])
      .then((result) => {
        if (current) setPreview(result)
      })
      .catch(() => {
        if (current) setPreview(null)
      })
    return () => {
      current = false
    }
  }, [chaptersVisible, isData, selected, presetId, stageFilter, extraBooks, format, exportScope])

  return preview
}

function useExportRun(model: ExportInputs) {
  const { t } = useTranslation()
  const {
    extFormats, format, title, author, includeTitlePage, chaptersVisible, selected,
    presetId, entitiesVisible, selectedEntities, isCodex, includeCover, stageFilter,
    tocDepth, tocTitle, referenceDoc, codexParts, pickedSections, sectionTitles,
    retailerKey, extraBooks, forReaders, hasCover, saveCoverAltText
  } = model
  const extFormat = extFormats.find((entry) => entry.formatKey === format)
  const [busy, setBusy] = useState(false)
  const [result, setResult] = useState<string | null>(null)
  const run = async (): Promise<void> => {
    if (busy) return
    let output: string | null = null
    setBusy(true)
    setResult(null)
    try {
      const extension =
        extFormat?.fileExtension ?? FORMATS.find((f) => f.format === format)?.extension ?? ''
      output = await window.novalist.saveFile(`${title || 'manuscript'}${extension}`)
      if (!output) return
      // The cover description as it reads now, even if the field still has focus.
      if (hasCover) await saveCoverAltText()
      await flushPendingWrites()
      await useProjectStore.getState().flushPendingSave()
      const exported = await rpc.request<{ outputPath: string; success: boolean }>('export/run', [
        format,
        output,
        title,
        author,
        includeTitlePage,
        chaptersVisible ? [...selected] : [],
        presetId,
        entitiesVisible ? [...selectedEntities] : null,
        isCodex ? codexLabels(t) : null,
        includeCover,
        [...stageFilter],
        tocDepth,
        tocTitle,
        referenceDoc,
        isCodex ? [...codexParts] : null,
        // Naming every title is the same as naming none, and sending null keeps
        // the payload the size it was.
        isCodex && pickedSections.size < sectionTitles.length ? [...pickedSections] : null,
        retailerKey || null,
        chaptersVisible && extraBooks.size > 0 ? [...extraBooks] : null,
        forReaders
      ])
      if (!exported.success) {
        setResult(t('export.exportFailed'))
      } else if (window.novalist.isMobile) {
        if (!window.novalist.shareExport) throw new Error('Export sharing is unavailable')
        const shared = await window.novalist.shareExport(output)
        setResult(t(shared === 'handed-off' ? 'export.shareHandedOff' : shared ? 'export.exportSuccess' : 'export.exportCancelled'))
      } else {
        setResult(t('export.exportSuccess'))
      }
    } catch {
      setResult(t('export.exportFailed'))
    } finally {
      if (output && window.novalist.releaseExport) {
        // A cleanup error must not change the result of a completed share.
        await window.novalist.releaseExport(output).catch(() => {})
      }
      setBusy(false)
    }
  }

  return { busy, result, run }
}

export function useExportModel() {
  const exportScope = useExportScope()
  const options = useExportOptions(exportScope)
  const selection = useExportSelection(options, exportScope)
  const entities = useExportEntities(options.content, options.format, exportScope)
  const model = { ...options, ...selection, ...entities }
  const preview = useExportPreview(model, exportScope)
  const execution = useExportRun(model)
  const exportDisabled = execution.busy
    || (model.chaptersVisible && model.selected.size === 0)
    || (model.entitiesVisible && model.allEntities.length > 0 && model.selectedEntities.size === 0)
  return { ...model, ...execution, preview, exportDisabled, isAudiobook: model.format === 'Audiobook' }
}

export type ExportModel = ReturnType<typeof useExportModel>
