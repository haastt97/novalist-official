import { useCallback, useEffect, useRef, useState } from 'react'
import { useTranslation } from 'react-i18next'
import { Plus, X, Sparkles, Loader2 } from 'lucide-react'
import { rpc } from '../../rpc/client'
import { RELATIONSHIP_WRITES, relationshipsWritten, useCodexStore } from '../../stores/codexStore'
import { persistPendingWrite, registerPendingWrite } from '../../stores/pendingWrites'
import { MarkdownEditor } from '../../shell/MarkdownEditor'
import { contentDirection } from '../../shell/contentDirection'
import type { CustomTypeDefinition } from './CustomTypeManager'
import { useEntitySections } from './useEntitySections'
import { useEntityFieldSuggestions } from './useEntityFieldSuggestions'
import { proseBinding } from '../../collaboration/sharedMarkdown'
import { SharedMetadataField, metadataBinding } from '../../collaboration/SharedMetadataField'
import { EntityAliases } from './EntityAliases'

interface RelationshipRow {
  role: string
  target: string
  /**
   * What kind of tie this is. The graph colours by it, and it was previously
   * guessed from keywords in the role - which only ever worked in English.
   */
  category?: string
  inverseRole?: string
  /**
   * What the inverse box showed when the row was read, or was last written:
   * the role on the target's own row that points back here. It goes with the
   * save so that changing the box changes that row, where it used to add a
   * second one beside it. Asked for separately from the entry and never part
   * of what is stored on it.
   */
  loadedInverse?: string
}

/** A row as it was read or written, and what its inverse box shows after that. */
interface KnownInverse {
  role: string
  target: string
  /** Absent for a row that is not stored: one with neither a role nor a target. */
  shown?: string
}

/** One row as it is sent to be written. */
interface RelationshipWrite {
  role: string
  target: string
  inverseRole: string
  category: string
  loadedInverseRole: string
}

type ChangeRows = (
  next: RelationshipRow[] | null | ((previous: RelationshipRow[] | null) => RelationshipRow[] | null)
) => void

/**
 * How long after a field is left a relationship row is written.
 *
 * Long enough that crossing a row is one save rather than three. It is not
 * short enough to land before somebody navigates away, and was never going to
 * be: leaving writes at once, and whatever reads entries back waits for it.
 */
const SAVE_SETTLE_MS = 350

/** The kinds the picker offers. Blank is allowed: not every tie has a kind. */
const TIE_KINDS = ['', 'family', 'ally', 'rival', 'member', 'owner', 'place']

/** Built-in types always carry relationships; custom types opt in through their schema. */
const RELATIONSHIP_TYPES = ['character', 'location', 'item', 'lore']

/** Aliases, sections, and relationships of the selected entity. */
export function EntityListsEditor({
  customDef
}: {
  customDef?: CustomTypeDefinition
}): React.JSX.Element | null {
  const { t } = useTranslation()
  const entityType = useCodexStore((s) => s.entityType)
  const selectedId = useCodexStore((s) => s.selectedId)
  const record = useCodexStore((s) => s.selectedRecord)
  const restoredRevision = useCodexStore((s) => s.restoredRevision)
  const includeRelationships =
    RELATIONSHIP_TYPES.includes(entityType) || !!customDef?.features.includeRelationships
  const includeSections =
    RELATIONSHIP_TYPES.includes(entityType) || !!customDef?.features.includeSections
  const [aliases, setAliases] = useState<string[]>([])
  const { sections, setSections, flushSections } = useEntitySections(entityType, selectedId, record)
  const [relationships, setRelationshipsState] = useState<RelationshipRow[]>([])
  // Whether any extension offers a generator at all. Without one the buttons
  // below would be a row of controls that do nothing, on an entry the writer is
  // filling in by hand.
  const [canGenerate, setCanGenerate] = useState(false)
  const [generating, setGenerating] = useState<number | null>(null)
  useEffect(() => {
    void rpc
      .request<boolean>('wiki/generatorAvailable')
      .then(setCanGenerate)
      .catch(() => setCanGenerate(false))
  }, [])
  /**
   * The rows as they stand right now, for the blur handlers.
   *
   * Every input persisted `relationships` from the closure it was created in.
   * A keystroke calls setState, which does not update that closure until React
   * has re-rendered - so typing a target and immediately clicking away saved
   * the array from *before* the typing, and the value was gone. Only the field
   * blurred a second time ever survived.
   */
  const rowsRef = useRef<RelationshipRow[]>([])
  const setRelationships = (next: RelationshipRow[]): void => {
    rowsRef.current = next
    setRelationshipsState(next)
  }
  /**
   * The entry whose rows have been typed into since they were last queued.
   *
   * Only a field losing focus queued a row, and a shortcut or the Go menu takes
   * the whole screen away without moving focus first. Whatever was in the box
   * at that moment - in practice the inverse role, the last one in the row -
   * was never queued, so leaving had nothing to write: the entry kept its role
   * and target and the one it named never got the other half.
   */
  const unqueuedOwner = useRef<{ selectedId: string; entityType: string } | null>(null)
  const editRelationships = (next: RelationshipRow[]): void => {
    setRelationships(next)
    if (selectedId) unqueuedOwner.current = { selectedId, entityType }
  }
  /**
   * Counts every time the rows stop being the rows they were: one added, one
   * removed, the entry reloaded or left. Anything that answers later - the
   * inverse suggested for a role, the reply to a save - was about a row at a
   * position, and after any of these that position may hold a different row.
   */
  const rowsEpoch = useRef(0)
  /** The role a row had when its box was entered, to tell an edit from a visit. */
  const roleAtFocus = useRef<{ index: number; role: string } | null>(null)
  /**
   * Takes what each box shows from a read or a write of these same rows.
   *
   * It is matched to a row by position, so it is only taken while the rows are
   * still those rows, and only for a row whose role and target are still what
   * was read or written.
   *
   * @param fill Also put it in a box that is still empty. True after a read:
   * that is the box being filled in. False after a write, where the box holds
   * whatever the writer has typed since.
   */
  const adoptInverses = useCallback((epoch: number, known: KnownInverse[], fill: boolean): void => {
    if (epoch !== rowsEpoch.current) return
    const next = rowsRef.current.map((row, index) => {
      const was = known[index]
      if (was?.shown === undefined || row.role !== was.role || row.target !== was.target) return row
      const inverseRole = fill && !row.inverseRole ? was.shown : row.inverseRole
      return row.loadedInverse === was.shown && row.inverseRole === inverseRole
        ? row
        : { ...row, inverseRole, loadedInverse: was.shown }
    })
    if (next.every((row, index) => row === rowsRef.current[index])) return
    rowsRef.current = next
    setRelationshipsState(next)
  }, [])
  const suggestions = useEntityFieldSuggestions(entityType, JSON.stringify([selectedId, restoredRevision]))

  /**
   * The entry these fields were last loaded for.
   *
   * Saving echoes the stored record back into the store, which re-ran this
   * effect and overwrote the fields from it. Blurring the role field to reach
   * the target field saved the role, and the reply - which has no target yet -
   * landed on top of the target being typed. The value never reached disk, on
   * any entry type. Reloading once per entry leaves editing alone.
   */
  const loadedFor = useRef<string | null>(null)

  useEffect(() => {
    if (!record || !selectedId) return
    const owner = `${selectedId}:${restoredRevision}`
    if (loadedFor.current === owner) return
    loadedFor.current = owner
    unqueuedOwner.current = null
    setAliases(Array.isArray(record.aliases) ? (record.aliases as string[]) : [])
    rowsEpoch.current += 1
    const stored = Array.isArray(record.relationships) ? (record.relationships as RelationshipRow[]) : []
    setRelationships(stored.map((r) => ({ ...r })))
    // The inverse of each row lives on the entry it names, and is read from
    // there rather than kept here. Coming back to an entry used to show the
    // box empty, which read as the inverse having been lost. A shared entry
    // is left as it was: its rows are one value several people write.
    if (stored.length === 0 || metadataBinding(record, 'relationships')) return
    const epoch = rowsEpoch.current
    void relationshipsWritten()
      .then(() => rpc.request<string[]>('entities/relationshipInverses', [entityType, selectedId]))
      .then((inverses) => {
        if (inverses.length !== stored.length) return
        adoptInverses(epoch, stored.map((r, index) => ({ role: r.role, target: r.target, shown: inverses[index] })), true)
      })
      .catch(() => {})
  }, [selectedId, record, restoredRevision, entityType, adoptInverses])

  /**
   * One save, once the edits have settled.
   *
   * Every field used to save the whole row set on blur, so crossing a row wrote
   * it three times. Each of those writes also authors the other end of every
   * tie it names, so three of them in flight over one row was a race with no
   * winner worth having - and the one that went missing was reliably the last,
   * which is the one carrying the inverse role. Queueing them made the order
   * right and did not make it reliable.
   *
   * Waiting for the typing to stop is both simpler and correct: whatever the
   * row finally says is what gets written, once.
   */
  const saveTimer = useRef<ReturnType<typeof setTimeout> | null>(null)
  const pendingRelationshipSave = useRef<{
    selectedId: string
    entityType: string
    rows: RelationshipWrite[]
    epoch: number
  } | null>(null)
  /**
   * The rows of the last save the backend answered. A save queued while that
   * one was still on its way was captured before its answer, and would say an
   * inverse corrected in that moment was new - adding a second row to the
   * other entry where the first should have been changed.
   */
  const lastAnswered = useRef<{ epoch: number; rows: KnownInverse[] } | null>(null)
  const queueRelationships = useCallback(
    (owner: { selectedId: string; entityType: string }): void => {
      unqueuedOwner.current = null
      pendingRelationshipSave.current = {
        ...owner,
        epoch: rowsEpoch.current,
        // Capture the owner and rows together. On a quick entry switch, the new
        // entry's rows must never be written through an old closure's id.
        rows: rowsRef.current.map((r) => ({
          role: r.role,
          target: r.target,
          inverseRole: r.inverseRole ?? '',
          category: r.category ?? '',
          loadedInverseRole: r.loadedInverse ?? ''
        }))
      }
    },
    []
  )

  /**
   * Hands the queued rows to the write registry before returning.
   *
   * This used to wait for a write already in flight before registering the
   * next one, so for that long nothing outside this editor could tell a write
   * was still owed. The registry orders writes to one entry itself, and
   * registering at once is what lets a reader wait for them.
   */
  const writeQueuedRelationships = useCallback((): Promise<void> => {
    if (saveTimer.current) clearTimeout(saveTimer.current)
    saveTimer.current = null
    const pending = pendingRelationshipSave.current
    if (!pending) return Promise.resolve()
    pendingRelationshipSave.current = null
    return persistPendingWrite(
      `${RELATIONSHIP_WRITES}${pending.entityType}:${pending.selectedId}`,
      async () => {
        const answered = lastAnswered.current?.epoch === pending.epoch ? lastAnswered.current.rows : []
        const rows = pending.rows.map((row, index) => {
          const before = answered[index]
          return before?.shown !== undefined && before.role === row.role && before.target === row.target
            ? { ...row, loadedInverseRole: before.shown }
            : row
        })
        const updated = await rpc.request<Record<string, unknown>>('entities/setRelationships', [
          pending.selectedId,
          rows,
          pending.entityType
        ])
        const codex = useCodexStore.getState()
        if (codex.selectedId === pending.selectedId && codex.entityType === pending.entityType) {
          useCodexStore.setState({ selectedRecord: updated })
        }
        // What each box would show if the entry were read again now is what an
        // edit made from here on is an edit of. Without it, correcting an
        // inverse typed a moment ago added a second row to the other entry.
        // The rows are written whether or not this can be asked, so failing
        // to ask is not failing to write.
        const inverses = await rpc
          .request<string[]>('entities/relationshipInverses', [pending.entityType, pending.selectedId])
          .catch(() => null)
        if (!inverses) return
        let position = 0
        const known = rows.map((row) => ({
          role: row.role,
          target: row.target,
          // A row with neither a role nor a target is not stored at all.
          shown: row.role.trim() || row.target.trim() ? inverses[position++] ?? '' : undefined
        }))
        lastAnswered.current = { epoch: pending.epoch, rows: known }
        adoptInverses(pending.epoch, known, false)
      }
    )
  }, [adoptInverses])

  /** Everything this editor holds, typed-and-left or still in the box. */
  const flushRelationships = useCallback((): Promise<void> => {
    if (unqueuedOwner.current) queueRelationships(unqueuedOwner.current)
    return writeQueuedRelationships()
  }, [queueRelationships, writeQueuedRelationships])

  const persistRelationships = (): void => {
    if (!selectedId) return
    queueRelationships({ selectedId, entityType })
    if (saveTimer.current) clearTimeout(saveTimer.current)
    // The timer writes what was queued and no more. A row still being typed is
    // left alone until the writer leaves it: a name half spelled can already be
    // somebody else's, and the reciprocal would be written onto them.
    saveTimer.current = setTimeout(
      () => void writeQueuedRelationships().catch(() => {}),
      SAVE_SETTLE_MS
    )
  }

  // Leaving the entry writes what was still settling, and what was still in a
  // box, rather than dropping either.
  useEffect(() => {
    return () => {
      void flushRelationships().catch(() => {})
      rowsEpoch.current += 1
    }
  }, [selectedId, flushRelationships])

  useEffect(
    () => registerPendingWrite(flushRelationships, undefined, RELATIONSHIP_WRITES),
    [flushRelationships]
  )

  if (!record || !selectedId) return null

  const sharedRows = metadataBinding(record, 'relationships')
  /**
   * The rows as they are this instant, whoever holds them.
   *
   * A shared entry's rows live in the shared field, which hands the current
   * ones to whoever changes them. Otherwise they live here, and what a change
   * is handed is the rows as they were when the screen was last drawn - which
   * is not now for anything that answers later.
   */
  const liveRows = (current: RelationshipRow[] | null): RelationshipRow[] =>
    sharedRows ? current ?? [] : rowsRef.current

  /**
   * Asks what the other side of a role is usually called, and offers it.
   *
   * The answer used to be applied to the rows as they stood when the question
   * was asked. Whatever had been typed while it was on its way - the target,
   * most often - was put back to what it had been, and a row removed in the
   * meantime came back. It fills the inverse box of the row it was asked for
   * and nothing else: not if the box has been typed in since, not if the row
   * now holds another role, and not if the rows are no longer those rows.
   */
  const suggestInverse = (
    index: number,
    row: RelationshipRow,
    count: number,
    change: ChangeRows
  ): void => {
    const role = row.role.trim()
    // Passing through a role box is not setting a role. Offering an inverse on
    // the way through would write one to the other entry that nobody asked for.
    const visited = roleAtFocus.current?.index === index && roleAtFocus.current.role.trim() === role
    roleAtFocus.current = null
    if (!role || row.inverseRole || visited) return

    const asked = rowsEpoch.current
    const offered = (rows: RelationshipRow[], inverse: string): RelationshipRow[] | null => {
      const now = rows[index]
      const sameRow = rows.length === count && now?.role.trim() === role
      return sameRow && !now.inverseRole
        ? rows.map((r, i) => (i === index ? { ...r, inverseRole: inverse } : r))
        : null
    }
    void rpc.request<string>('entities/inverseRole', [role]).then((inverse) => {
      if (!inverse || rowsEpoch.current !== asked) return
      if (!sharedRows && !offered(rowsRef.current, inverse)) return
      change((current) => offered(liveRows(current), inverse) ?? current)
      // Re-queue persistence after populating the inverse role so the 350ms
      // settle timer writes the reciprocal row even if the writer stays here.
      if (!sharedRows) persistRelationships()
    })
  }

  /**
   * Writes one section with the model, and leaves it in the editor.
   *
   * The result remains editable and saves through the same queue as typed prose.
   */
  const generateSection = async (index: number): Promise<void> => {
    if (!selectedId || generating !== null) return
    setGenerating(index)
    try {
      const result = await rpc.request<{ summary: string | null; error: string | null } | null>(
        'entities/generateSection',
        [entityType, selectedId, sections[index].title, sections[index].content]
      )
      if (result?.summary) {
        setSections((current) =>
          current.map((s, i) => (i === index ? { ...s, content: result.summary! } : s))
        )
      }
    } catch {
      // The notification surface belongs to whoever failed; a silent no-op here
      // beats a second error message about the same thing.
    } finally {
      setGenerating(null)
    }
  }

  const persistAliases = (nextAliases: string[]): void => {
    void rpc
      .request<Record<string, unknown>>('entities/updateLists', [
        entityType,
        selectedId,
        nextAliases,
        null,
        null
      ])
      .then((updated) => {
        const codex = useCodexStore.getState()
        if (codex.entityType === entityType && codex.selectedId === selectedId)
          useCodexStore.setState({ selectedRecord: updated })
      })
  }

  return (
    <div className="entity-lists">
      <EntityAliases key={selectedId} binding={metadataBinding(record, 'aliases')}
        values={metadataBinding(record, 'aliases') ? record.aliases as string[] ?? [] : aliases}
        onChange={next => { setAliases(next); persistAliases(next) }} />
      {includeRelationships && (
        <SharedMetadataField<RelationshipRow[] | null> binding={metadataBinding(record, 'relationships')}
          value={metadataBinding(record, 'relationships') ? record.relationships as RelationshipRow[] ?? [] : relationships}
          onChange={next => editRelationships(next ?? [])}>
          {({ value, editable, change }) => {
            const displayed = value ?? []
            return (
        <section data-entity-tab="relationships" className="codex-entry-section">
          <div className="inspector-label">{t('entityEditor.relationships')}</div>
          <datalist id="codex-rel-names">
            {(suggestions.names.relationshipNames ?? []).map((n) => (
              <option key={n} value={n} />
            ))}
          </datalist>
          <datalist id="codex-rel-roles">
            {(suggestions.names.relationshipRoles ?? []).map((r) => (
              <option key={r} value={r} />
            ))}
          </datalist>
          {displayed.map((rel, index) => {
            // Built from the live rows, so two edits landing before a re-render
            // do not overwrite each other.
            const patch = (p: Partial<RelationshipRow>): void =>
              change(current => liveRows(current).map((r, i) => (i === index ? { ...r, ...p } : r)))
            return (
              <div key={index} className="entity-rel-row">
                <input dir={contentDirection(rel.role)}
                  className="outliner-input"
                  list="codex-rel-roles"
                  onFocus={() => {
                    roleAtFocus.current = { index, role: rel.role }
                    suggestions.loadRelationships()
                  }}
                  title={suggestions.errors.relationships}
                  placeholder={t('entityEditor.rolePlaceholderRel')}
                  readOnly={!editable}
                  value={rel.role}
                  onChange={(e) => patch({ role: e.target.value })}
                  onBlur={() => {
                    const freshRows = sharedRows ? displayed : rowsRef.current
                    suggestInverse(index, freshRows[index] ?? rel, freshRows.length, change)
                    if (!metadataBinding(record, 'relationships')) persistRelationships()
                  }}
                />
                <input dir={contentDirection(rel.target)}
                  className="outliner-input"
                  list="codex-rel-names"
                  onFocus={suggestions.loadRelationships}
                  title={suggestions.errors.relationships}
                  placeholder={t('entityEditor.targetNames')}
                  readOnly={!editable}
                  value={rel.target}
                  onChange={(e) => patch({ target: e.target.value })}
                  onBlur={() => !metadataBinding(record, 'relationships') && persistRelationships()}
                />
                <select
                  className="outliner-input codex-rel-kind"
                  aria-label={t('entityEditor.tieKind')}
                  aria-disabled={!editable}
                  value={rel.category ?? ''}
                  onChange={(e) => {
                    const next = displayed.map((r, i) =>
                      i === index ? { ...r, category: e.target.value } : r
                    )
                    change(next)
                    if (!metadataBinding(record, 'relationships')) persistRelationships()
                  }}
                >
                  {TIE_KINDS.map((kind) => (
                    <option key={kind} value={kind}>
                      {t(`entityEditor.tieKind${kind}`)}
                    </option>
                  ))}
                </select>
                <input dir={contentDirection(rel.inverseRole)}
                  className="outliner-input codex-rel-inverse"
                  placeholder={t('entityEditor.inverseRole')}
                  list="codex-rel-roles"
                  onFocus={suggestions.loadRelationships}
                  title={suggestions.errors.relationships}
                  readOnly={!editable}
                  value={rel.inverseRole ?? ''}
                  onChange={(e) => patch({ inverseRole: e.target.value })}
                  onBlur={() => !metadataBinding(record, 'relationships') && persistRelationships()}
                />
                <button
                  className="binder-expand"
                  aria-label={t('explorer.contextDelete')}
                  onClick={() => {
                    rowsEpoch.current += 1
                    const next = displayed.filter((_, i) => i !== index)
                    change(next)
                    if (!metadataBinding(record, 'relationships')) persistRelationships()
                  }}
                >
                  <X size={12} strokeWidth={2} />
                </button>
              </div>
            )
          })}
          <button
            className="binder-rail-item codex-add-relationship"
            onClick={() => {
              rowsEpoch.current += 1
              change(current => [
                ...liveRows(current),
                { role: '', target: '', category: '', inverseRole: '' }
              ])
            }}
          >
            <Plus size={13} strokeWidth={2} />
            {t('entityEditor.addRelationship')}
          </button>
        </section>
            )
          }}
        </SharedMetadataField>
      )}

      {includeSections && (
      <section data-entity-tab="overview" className="codex-entry-section">
        <div className="inspector-label">{t('entityEditor.sections')}</div>
        {sections.map((section, index) => (
          <div key={section.id ?? index} className="entity-section">
            <div className="entity-section-head">
              <SharedMetadataField<string | null> binding={section.id ? metadataBinding(record, `section:${section.id}:title`) : undefined}
                value={section.title} onChange={next => setSections(current => current.map((s, i) => i === index ? { ...s, title: next ?? '' } : s))}>
                {({ value, editable, change }) => <input dir={contentDirection(value)} className="outliner-input entity-section-title"
                  value={value ?? ''} readOnly={!editable} onChange={event => change(event.target.value)}
                  onBlur={() => { if (!section.id || !metadataBinding(record, `section:${section.id}:title`)) void flushSections().catch(() => {}) }} />}
              </SharedMetadataField>
              {canGenerate && (
                <button
                  className="binder-expand"
                  title={
                    section.content.trim().length > 0
                      ? t('entityEditor.rerollSection')
                      : t('entityEditor.generateSection')
                  }
                  aria-label={
                    section.content.trim().length > 0
                      ? t('entityEditor.rerollSection')
                      : t('entityEditor.generateSection')
                  }
                  disabled={generating !== null || section.title.trim().length === 0}
                  onClick={() => void generateSection(index)}
                >
                  {generating === index ? (
                    <Loader2 size={12} strokeWidth={2} className="wiki-spin" />
                  ) : (
                    <Sparkles size={12} strokeWidth={2} />
                  )}
                </button>
              )}
              <button
                className="binder-expand"
                aria-label={t('explorer.contextDelete')}
                onClick={() => {
                  setSections((current) => current.filter((_, i) => i !== index))
                  void flushSections().catch(() => {})
                }}
              >
                <X size={12} strokeWidth={2} />
              </button>
            </div>
            <MarkdownEditor
              shared={section.id ? proseBinding(record, `section:${section.id}`) : undefined}
              value={section.content}
              ariaLabel={section.title}
              onChange={(next) =>
                setSections((current) =>
                  current.map((s, i) => (i === index ? { ...s, content: next } : s))
                )
              }
              onBlur={() => void flushSections().catch(() => {})}
            />
          </div>
        ))}
        <button
          className="binder-rail-item"
          onClick={() =>
            setSections((current) => [...current, { id: crypto.randomUUID(), title: t('section.newSection'), content: '' }])
          }
        >
          <Plus size={13} strokeWidth={2} />
          {t('entityEditor.addSection')}
        </button>
      </section>
      )}
    </div>
  )
}
