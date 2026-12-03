import { useCallback, useEffect, useRef, useState } from 'react'
import { useTranslation } from 'react-i18next'
import { Plus, X } from 'lucide-react'
import { rpc } from '../../rpc/client'
import { type OverrideRelationship, type CharacterOverride, type Scope, apply } from './overrideModel'
import { OverrideMediaHeader } from './OverrideMediaHeader'
import { useEntityFieldSuggestions } from './useEntityFieldSuggestions'
import { RELATIONSHIP_WRITES, useCodexStore } from '../../stores/codexStore'
import { persistPendingWrite, registerPendingWrite } from '../../stores/pendingWrites'
import { SharedMetadataField, metadataBinding } from '../../collaboration/SharedMetadataField'

/** The entry and scope a list of override rows belongs to. */
interface RowsOwner {
  selectedId: string
  chapter: string
  scene: string | null
}

/** Per-scope override relationships editor. Mirrors the relationships block of
 * EntityListsEditor.tsx but persists to the override scope via
 * entities/setOverrideRelationships (null resets to inherit the base list). */
export function OverrideRelationships({
  selectedId,
  scope,
  override,
  baseRelationships
}: {
  selectedId: string
  scope: Scope
  override: CharacterOverride | undefined
  baseRelationships: OverrideRelationship[]
}): React.JSX.Element {
  const { t } = useTranslation()
  const record = useCodexStore(state => state.selectedRecord)
  const binding = metadataBinding(record, `override:${scope.chapter}:${scope.scene ?? ''}:relationships`)
  const overriding = Array.isArray(override?.relationships)
  const [rows, setRowsState] = useState<OverrideRelationship[]>([])
  /** The rows as they are now, for whatever writes them after this render. */
  const rowsRef = useRef<OverrideRelationship[]>([])
  const setRows = (next: OverrideRelationship[]): void => {
    rowsRef.current = next
    setRowsState(next)
  }
  /**
   * The entry and scope whose rows have been typed into since they were last
   * sent. Only a box losing focus sent them, and a shortcut or the Go menu
   * takes the screen away without moving focus - so the box being typed in was
   * never written at all.
   */
  const unsent = useRef<RowsOwner | null>(null)
  /** Saves handed over for the rows now loaded, and the last of them answered. */
  const saves = useRef({ sent: 0, answered: 0 })
  const loadedFor = useRef<string | null>(null)
  const suggestions = useEntityFieldSuggestions('character', JSON.stringify([selectedId, scope.chapter, scope.scene]))

  const effective = overriding ? (override!.relationships as OverrideRelationship[]) : baseRelationships
  const owner = `${selectedId}|${scope.chapter}|${scope.scene ?? ''}`

  /**
   * Takes the stored rows, unless these are ahead of them.
   *
   * Every save is answered with the record as that save left it, and the
   * answer used to replace the rows outright. Leaving the role box saved a row
   * with no target yet; its answer arrived while the target was being typed
   * and put the empty one back. While something typed has not been sent, or
   * something sent has not been answered, what is on screen is the newer.
   */
  useEffect(() => {
    const ahead = unsent.current !== null || saves.current.answered !== saves.current.sent
    if (loadedFor.current === owner && ahead) return
    if (loadedFor.current !== owner) saves.current = { sent: 0, answered: 0 }
    loadedFor.current = owner
    unsent.current = null
    setRows(effective.map((r) => ({ ...r })))
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [owner, overriding, JSON.stringify(effective)])

  const write = useCallback((to: RowsOwner, next: OverrideRelationship[] | null): Promise<void> => {
    unsent.current = null
    const mine = saves.current
    const turn = ++mine.sent
    // Keyed with the entry's other relationship writes, so opening an entry
    // waits for this the way it waits for those.
    return persistPendingWrite(
      `${RELATIONSHIP_WRITES}override:${to.selectedId}:${to.chapter}:${to.scene ?? ''}`,
      async () => {
        const updated = await rpc.request<Record<string, unknown>>('entities/setOverrideRelationships', [
          to.selectedId,
          to.chapter,
          to.scene,
          next?.map((r) => ({ role: r.role, target: r.target })) ?? null
        ])
        mine.answered = Math.max(mine.answered, turn)
        apply(updated)
      }
    )
  }, [])

  /** Whatever was typed and not yet sent, for the entry and scope it was typed on. */
  const flush = useCallback((): Promise<void> => {
    const to = unsent.current
    return to ? write(to, rowsRef.current) : Promise.resolve()
  }, [write])

  // Leaving the scope writes what was still in a box rather than dropping it.
  useEffect(() => {
    return () => {
      void flush().catch(() => {})
    }
  }, [owner, flush])

  useEffect(() => registerPendingWrite(flush, undefined, RELATIONSHIP_WRITES), [flush])

  const persistUnshared = (next: OverrideRelationship[] | null): void => {
    void write({ selectedId, chapter: scope.chapter, scene: scope.scene }, next).catch(() => {})
  }

  return <SharedMetadataField<OverrideRelationship[] | null> binding={binding}
    value={binding ? override?.relationships ?? null : rows} onChange={next => setRows(next ?? baseRelationships)}>
    {({ value, editable, change }) => {
      const rows = value ?? baseRelationships
      const overriding = value !== null
      const persist = (next: OverrideRelationship[] | null): void => { if (!binding) persistUnshared(next) }
      return (
    <div className="overrides-media">
      <OverrideMediaHeader
        labelKey="entityEditor.relationships"
        overriding={overriding}
        onReset={() => { change(null); if (!binding) persistUnshared(null) }}
      />
      <datalist id="codex-override-rel-names">
        {(suggestions.names.relationshipNames ?? []).map((n) => (
          <option key={n} value={n} />
        ))}
      </datalist>
      <datalist id="codex-override-rel-roles">
        {(suggestions.names.relationshipRoles ?? []).map((r) => (
          <option key={r} value={r} />
        ))}
      </datalist>
      {rows.map((rel, index) => {
        const patch = (p: Partial<OverrideRelationship>): void => {
          change(current => (binding ? current ?? baseRelationships : rowsRef.current).map((r, i) => i === index ? { ...r, ...p } : r))
          if (!binding) unsent.current = { selectedId, chapter: scope.chapter, scene: scope.scene }
        }
        return (
          <div key={index} className="entity-rel-row">
            <input
              className="outliner-input"
              list="codex-override-rel-roles"
              onFocus={suggestions.loadRelationships}
              title={suggestions.errors.relationships}
              placeholder={t('entityEditor.rolePlaceholderRel')}
              value={rel.role} readOnly={!editable}
              onChange={(e) => patch({ role: e.target.value })}
              onBlur={() => persist(binding ? rows : rowsRef.current)}
            />
            <input
              className="outliner-input"
              list="codex-override-rel-names"
              onFocus={suggestions.loadRelationships}
              title={suggestions.errors.relationships}
              placeholder={t('entityEditor.targetNames')}
              value={rel.target} readOnly={!editable}
              onChange={(e) => patch({ target: e.target.value })}
              onBlur={() => persist(binding ? rows : rowsRef.current)}
            />
            <button
              className="binder-expand"
              aria-label={t('explorer.contextDelete')}
              onClick={() => {
                const next = rows.filter((_, i) => i !== index)
                change(next)
                persist(next)
              }}
            >
              <X size={12} strokeWidth={2} />
            </button>
          </div>
        )
      })}
      <button
        className="binder-rail-item"
        onClick={() => change(current => [...(current ?? baseRelationships), { role: '', target: '' }])}
      >
        <Plus size={13} strokeWidth={2} />
        {t('entityEditor.addRelationship')}
      </button>
    </div>
      )
    }}
  </SharedMetadataField>
}
