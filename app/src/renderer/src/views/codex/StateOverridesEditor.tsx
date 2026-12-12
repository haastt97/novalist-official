import { useEffect, useRef, useState } from 'react'
import { useTranslation } from 'react-i18next'
import { Plus, Trash2 } from 'lucide-react'
import { rpc } from '../../rpc/client'
import { useProjectStore } from '../../stores/projectStore'
import type { ChapterDto } from '../../stores/projectTypes'
import { useCodexStore } from '../../stores/codexStore'
import { SharedMetadataField, metadataBinding } from '../../collaboration/SharedMetadataField'
import { proseBinding } from '../../collaboration/sharedMarkdown'
import { MarkdownEditor } from '../../shell/MarkdownEditor'

interface StateOverride {
  id?: string
  act: string | null
  chapter: string | null
  scene: string | null
  name: string | null
  description: string | null
  fields: Record<string, string> | null
  note: string | null
  /** From here the entry is out of the story: dead, departed, destroyed. */
  gone: boolean
}

// Mirror EntityStateScopes. A missing ID or ambiguous legacy title stays
// visible until the writer chooses its replacement.
function legacyMatch<T extends { title: string }>(items: T[], key: string | null): T | undefined {
  if (!key || /^[\da-f]{8}-?[\da-f]{4}-?[\da-f]{4}-?[\da-f]{4}-?[\da-f]{12}$/i.test(key)) return
  const matches = items.filter(item => item.title.toUpperCase() === key.toUpperCase())
  return matches.length === 1 ? matches[0] : undefined
}

function chapterFor(chapters: ChapterDto[], chapter: string | null, scene: string | null): ChapterDto | undefined {
  return (scene ? chapters.find(c => c.scenes.some(s => s.id === scene)) : undefined)
    ?? chapters.find(c => c.guid === chapter)
    ?? legacyMatch(chapters, chapter)
}

/** A character's richer profile already lives in the chapter overrides editor. */
export function StateOverridesEditor(props: {
  entityType: string
  entityId: string
}): React.JSX.Element {
  const { t } = useTranslation()
  const [overrides, setOverrides] = useState<StateOverride[]>([])
  const chapters = useProjectStore((s) => s.chapters)
  const record = useCodexStore(state => state.selectedRecord)

  const previous = useRef<StateOverride[]>([])
  const loadedFor = useRef('')
  const saveRevision = useRef(0)
  useEffect(() => {
    if (record?.id !== props.entityId) {
      let active = true
      void rpc.request<StateOverride[]>('entities/getStateOverrides', [props.entityType, props.entityId])
        .then(rows => { if (active) setOverrides(rows) })
      return () => { active = false }
    }
    const incoming = Array.isArray(record.stateOverrides) ? record.stateOverrides as StateOverride[] : []
    const owner = `${props.entityType}:${props.entityId}`
    if (loadedFor.current !== owner) {
      saveRevision.current++
      setOverrides(incoming)
    }
    else {
      const before = previous.current
      setOverrides(current => [
        ...incoming.map(row => {
          const local = current.find(candidate => candidate.id === row.id)
          const saved = before.find(candidate => candidate.id === row.id)
          return local && saved && JSON.stringify(local) !== JSON.stringify(saved) ? local : row
        }),
        ...current.filter(row => !incoming.some(candidate => candidate.id === row.id) && !before.some(candidate => candidate.id === row.id))
      ])
    }
    previous.current = incoming
    loadedFor.current = owner
  }, [props.entityType, props.entityId, record])

  const save = async (next: StateOverride[]): Promise<void> => {
    const revision = ++saveRevision.current
    setOverrides(next)
    const saved = await rpc.request<StateOverride[]>('entities/setStateOverrides', [
        props.entityType,
        props.entityId,
        next.map(row => ({ ...row, description: row.id && proseBinding(record, `state:${row.id}:description`) ? null : row.description,
          note: row.id && proseBinding(record, `state:${row.id}:note`) ? null : row.note }))
      ])
    if (revision !== saveRevision.current) return
    previous.current = saved
    // Returning to this entry can remount the editor from the cached record.
    // Live sessions publish their own record with bindings for newly added rows.
    if (record?.id === props.entityId && !record.sharedFields) {
      useCodexStore.setState(state => state.selectedRecord === record
        ? { selectedRecord: { ...record, stateOverrides: saved } } : {})
    }
    setOverrides(current => current.map(row => {
      const submitted = next.find(candidate => candidate.id === row.id)
      return submitted && JSON.stringify(submitted) === JSON.stringify(row)
        ? saved.find(candidate => candidate.id === row.id) ?? row : row
    }))
  }

  const edit = (index: number, patch: Partial<StateOverride>): void => {
    setOverrides(overrides.map((o, i) => (i === index ? { ...o, ...patch } : o)))
  }

  const add = (): void => {
    setOverrides([
      ...overrides,
      {
        id: crypto.randomUUID(),
        act: null,
        chapter: chapters[0]?.guid ?? '',
        scene: null,
        name: null,
        description: null,
        fields: null,
        note: null,
        gone: false
      }
    ])
  }

  return (
    <div className="match-settings">
      <div className="match-hint">{t(props.entityType === 'character' ? 'stateOverride.character' : 'stateOverride.intro')}</div>

      {overrides.map((override, index) => {
        const chapter = chapterFor(chapters, override.chapter, override.scene)
        const chapterBinding = override.id ? metadataBinding(record, `state:${override.id}:chapter`) : undefined
        // Shared chapter and scene values are locked independently. Clear
        // the scene explicitly before changing the chapter in a live session.
        const clearFirst = !!chapterBinding && !!override.scene
        const markerOnly = props.entityType === 'character' && !override.name && !override.description
        const keepNote = !!override.gone && !!override.note?.trim() && !override.name && !override.description &&
          !Object.keys(override.fields ?? {}).length
        return (
          <div key={override.id ?? index} className="state-override">
            <div className="match-row">
              <SharedMetadataField<string | null> binding={chapterBinding}
                value={override.chapter} onChange={next => void save(overrides.map((row, i) => i === index ? { ...row, chapter: next, scene: null } : row))}>
                {({ value, editable, change }) => {
                  const selected = chapterFor(chapters, value, override.scene)
                  return (
                    <select
                      className="inspector-input"
                      aria-label={t('unifiedWriting.chapter')}
                      value={selected?.guid ?? ''} aria-disabled={!editable || clearFirst}
                      disabled={clearFirst}
                      onChange={event => change(event.target.value)}
                    >
                      {!selected && <option disabled value="">{t('stateOverride.unresolved')} {value}</option>}
                      {chapters.map((chapter, i) => (
                        <option key={chapter.guid} value={chapter.guid}>{i + 1}. {chapter.title}</option>
                      ))}
                    </select>
                  )
                }}
              </SharedMetadataField>
              <SharedMetadataField<string | null> binding={override.id ? metadataBinding(record, `state:${override.id}:scene`) : undefined}
                value={override.scene} onChange={next => void save(overrides.map((row, i) => i === index
                  ? { ...row, chapter: chapter?.guid ?? row.chapter, scene: next } : row))}>
                {({ value, editable, change }) => {
                  const scenes = chapter?.scenes ?? []
                  const selected = scenes.find(scene => scene.id === value) ?? legacyMatch(scenes, value)
                  return (
                    <select
                      className="inspector-input"
                      aria-label={t('unifiedWriting.scene')}
                      value={selected?.id ?? value ?? ''} aria-disabled={!editable}
                      onChange={event => change(event.target.value || null)}
                    >
                      <option value="">{t('stateOverride.wholeChapter')}</option>
                      {value && !selected && <option disabled value={value}>{t('stateOverride.unresolved')} {value}</option>}
                      {scenes.map((scene, i) => (
                        <option key={scene.id} value={scene.id}>{i + 1}. {scene.title}</option>
                      ))}
                    </select>
                  )
                }}
              </SharedMetadataField>
              <button
                className="dialog-button"
                title={t('stateOverride.remove')}
                onClick={() => void save(overrides.filter((_, i) => i !== index))}
              >
                <Trash2 size={14} />
              </button>
            </div>

            {clearFirst && <div className="match-hint">{t('stateOverride.clearFirst')}</div>}
            {!markerOnly && <SharedMetadataField<string | null> binding={override.id ? metadataBinding(record, `state:${override.id}:name`) : undefined}
              value={override.name} onChange={next => edit(index, { name: next })}>
              {({ value, editable, change }) => <input className="inspector-input" value={value ?? ''} readOnly={!editable}
                placeholder={t('stateOverride.namePlaceholder')} onChange={event => change(event.target.value || null)}
                onBlur={() => { if (!override.id || !metadataBinding(record, `state:${override.id}:name`)) void save(overrides) }} />}
            </SharedMetadataField>}
            {(['description', 'note'] as const).filter(key => !markerOnly || (key === 'note' && override.gone)).map(key => <MarkdownEditor key={key}
              shared={override.id ? proseBinding(record, `state:${override.id}:${key}`) : undefined}
              value={override[key] ?? ''} placeholder={t(`stateOverride.${key}Placeholder`)}
              onChange={next => edit(index, { [key]: next || null })}
              onBlur={() => { if (!override.id || !proseBinding(record, `state:${override.id}:${key}`)) void save(overrides) }} />)}
            {/* Novalist tracked what an entry was like at a point and never that
                it had stopped being in the story, so nothing could notice a
                character standing two chapters after their own funeral. */}
            <SharedMetadataField<boolean | null> binding={override.id ? metadataBinding(record, `state:${override.id}:gone`) : undefined}
              value={override.gone} onChange={next => void save(overrides.map((row, i) => i === index ? { ...row, gone: next ?? false } : row))}>
              {({ value, editable, change }) => <label className="state-override-gone">
                <input type="checkbox" checked={value ?? false} disabled={keepNote} aria-disabled={!editable || keepNote} onChange={event => change(event.target.checked)} />
                {t('stateOverride.gone')}
              </label>}
            </SharedMetadataField>
            {keepNote && <div className="match-hint">{t('stateOverride.keepNote')}</div>}
          </div>
        )
      })}

      <div className="match-row">
        <button className="dialog-button" disabled={chapters.length === 0} onClick={add}>
          <Plus size={14} /> {t('stateOverride.add')}
        </button>
      </div>
    </div>
  )
}
