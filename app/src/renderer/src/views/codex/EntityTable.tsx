import { useState } from 'react'
import { useTranslation } from 'react-i18next'
import { rpc } from '../../rpc/client'
import { useCodexStore, type EntitySummary } from '../../stores/codexStore'
import { useHostBridgeStore } from '../../stores/hostBridgeStore'
import type { CustomTypeDefinition } from './CustomTypeManager'
import { SharedFieldControl } from './SharedFieldControl'
import { metadataBinding, SharedMetadataField } from '../../collaboration/SharedMetadataField'
import { proseBinding } from '../../collaboration/sharedMarkdown'
import { MarkdownEditor } from '../../shell/MarkdownEditor'
import { contentDirection, syncContentDirection } from '../../shell/contentDirection'
import { CodexPresence } from '../../collaboration/CodexPresence'

/**
 * One editable column of the table.
 *
 * `field` is the property name the update RPC writes, which is not always what
 * the list calls it: every type reports a "detail", and that detail is a role
 * on a character and a description on everything else.
 */
export interface Column {
  key: string
  field: string
  labelKey: string
  label?: string
  /** Reads the current value out of a list row. */
  read: (entity: EntitySummary) => string
}

const NAME: Column = {
  key: 'name',
  field: 'name',
  labelKey: 'codexTable.name',
  read: (e) => e.name
}

const CHARACTER_FIRST_NAME: Column = {
  key: 'name',
  field: 'name',
  labelKey: 'entityEditor.name',
  read: (e) => (e.surname ? (e.firstName ?? '') : e.name)
}

const CHARACTER_SURNAME: Column = {
  key: 'surname',
  field: 'surname',
  labelKey: 'entityEditor.surname',
  read: (e) => e.surname ?? ''
}

const GROUP: Column = {
  key: 'group',
  field: 'group',
  labelKey: 'codexTable.group',
  read: (e) => e.group ?? ''
}

/**
 * The columns for a type. Characters get separate first name + surname + role
 * (so editing a character's name in place never duplicates their surname),
 * places get a parent, items/lore get a description, and custom types edit
 * their actual first non-reference field instead of a phantom 'description'.
 */
export function columnsFor(type: string, customDef?: CustomTypeDefinition): Column[] {
  const detail = (field: string, labelKey: string, label?: string): Column => ({
    key: 'detail',
    field,
    labelKey,
    label,
    read: (e) => e.detail ?? ''
  })

  if (type === 'character') {
    return [CHARACTER_FIRST_NAME, CHARACTER_SURNAME, detail('role', 'codexTable.role'), GROUP]
  }
  if (type === 'location') {
    return [
      NAME,
      detail('description', 'codexTable.description'),
      { key: 'parent', field: 'parent', labelKey: 'codexTable.parent', read: (e) => e.parent ?? '' },
      GROUP
    ]
  }
  if (type === 'item' || type === 'lore') {
    return [NAME, detail('description', 'codexTable.description'), GROUP]
  }
  const primary = customDef?.defaultFields.find((f) => f.type !== 'EntityRefList')
  return primary
    ? [NAME, detail(primary.key, '', primary.displayName), GROUP]
    : [NAME, GROUP]
}

/**
 * Every entry of a type at once, editable in place.
 *
 * The Codex edited one form at a time, so filing forty characters into their
 * houses meant forty round trips through a detail pane - and comparing two
 * entries meant remembering the first one. A table is the shape that work
 * actually has.
 */
export function EntityTable({ customDef }: { customDef?: CustomTypeDefinition } = {}): React.JSX.Element {
  const { t } = useTranslation()
  const entityType = useCodexStore((s) => s.entityType)
  const entities = useCodexStore((s) => s.entities)
  const [resetVersion, setResetVersion] = useState(0)
  const columns = columnsFor(entityType, customDef)

  const commit = (entity: EntitySummary, column: Column, value: string): void => {
    if (column.read(entity) === value) return
    void rpc
      .request('entities/update', [entityType, entity.id, { [column.field]: value }])
      .then(() => useCodexStore.getState().refresh())
      .catch((error: unknown) => {
        setResetVersion((v) => v + 1)
        const message = String(error)
        useHostBridgeStore.getState().pushToast(
          message.includes('entity-locked') ? t('codexHub.lockedNotice') : message
        )
      })
  }

  if (entities.length === 0) {
    return <div className="binder-placeholder">{t('codexTable.empty')}</div>
  }

  return (
    <div className="codex-table-wrap">
      <table className="codex-table">
        <thead>
          <tr>
            {columns.map((column) => (
              <th key={column.key}>{column.label ?? t(column.labelKey)}</th>
            ))}
          </tr>
        </thead>
        <tbody>
          {entities.map((entity) => (
            <tr key={entity.id}>
              {columns.map((column) => {
                const heading = column.label ?? t(column.labelKey)
                return (
                  <td key={column.key}>
                    <TableCell entity={entity} column={column} label={`${entity.name} ${heading}`}
                      resetVersion={resetVersion}
                      commit={value => commit(entity, column, value)} />
                    {column.key === 'name' && <CodexPresence fields={entity.sharedFields} prose={entity.sharedProse} compact />}
                  </td>
                )
              })}
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  )
}

function TableCell({ entity, column, label, resetVersion, commit }: {
  entity: EntitySummary; column: Column; label: string; resetVersion: number; commit(value: string): void
}): React.JSX.Element {
  const shared = entity.sharedFields
  const itemId = shared?.fields[column.field]
  const value = column.read(entity)
  const prose = proseBinding({ sharedProse: entity.sharedProse }, column.field)
  if (prose && !entity.locked) return <MarkdownEditor shared={prose} value={value} onChange={commit} ariaLabel={label} minRows={1} />
  const metadata = shared?.metadata?.[column.field] ? metadataBinding(entity, column.field) : undefined
  if (metadata) return <SharedMetadataField binding={metadata} value={value} onChange={commit}>
    {field => <input dir={contentDirection(field.value)} className="codex-table-input" aria-label={label} value={field.value} readOnly={!field.editable}
      disabled={entity.locked} onChange={event => field.change(event.target.value)}
      onKeyDown={event => { if (event.key === 'Enter') event.currentTarget.blur() }} />}
  </SharedMetadataField>
  if (shared && itemId) return <SharedFieldControl binding={{ sessionId: shared.sessionId, itemId }}
    value={value} label={label} disabled={entity.locked} />
  return <input key={`${entity.id}:${column.key}:${value}:${resetVersion}`} dir={contentDirection(value)} className="codex-table-input" defaultValue={value} aria-label={label}
    readOnly={!!shared} disabled={entity.locked} onInput={event => syncContentDirection(event.currentTarget)} onBlur={event => commit(event.target.value)}
    onKeyDown={event => {
      if (event.key === 'Enter') event.currentTarget.blur()
      if (event.key === 'Escape') { event.currentTarget.value = value; event.currentTarget.blur() }
    }} />
}
