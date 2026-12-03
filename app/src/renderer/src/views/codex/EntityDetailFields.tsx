import { useEffect, useId, useState } from 'react'
import { useTranslation } from 'react-i18next'
import { rpc } from '../../rpc/client'
import type { CustomTypeDefinition } from './CustomTypeManager'
import { MarkdownEditor } from '../../shell/MarkdownEditor'
import { proseBinding } from '../../collaboration/sharedMarkdown'
import { SharedFieldControl } from './SharedFieldControl'
import type { SharedEntityFields } from '../../collaboration/FocusedField'
import { EntityReferenceList } from './EntityReferenceList'
import { useEntityFieldSuggestions } from './useEntityFieldSuggestions'
import { SharedEntityReferenceList } from './SharedEntityReferenceList'
import { ContentSelect } from '../../shell/ContentSelect'
import { contentDirection, syncContentDirection } from '../../shell/contentDirection'
import { booleanChoices, selectedFieldChoice, type FieldChoice } from './fieldChoices'

const LORE_CATEGORIES = ['Organization', 'Culture', 'History', 'Other']
const refTargetType = (field: CustomTypeDefinition['defaultFields'][number]): string =>
  (field.enumOptions?.[0] || 'character').toLowerCase()

type Control = 'text' | 'textarea' | 'plainText' | 'refList' | 'category' | 'bool' | 'parent' | 'date' | 'ref' | 'group'

interface FieldSpec {
  key: string
  labelKey: string
  control: Control
}

interface Section {
  titleKey?: string
  fields: FieldSpec[]
}

/**
 * Every field key a built-in sheet can show, in the order Novalist ships them.
 * The arrange dialog needs the same list the sheet renders from, and reading
 * it from here is what keeps the two in step.
 */
export function builtInFieldKeys(entityType: string): string[] {
  return (BUILT_IN[entityType] ?? []).flatMap((section) => section.fields.map((f) => f.key))
}

/** The label each of those keys is shown under. */
export function builtInFieldLabelKeys(entityType: string): Record<string, string> {
  const labels: Record<string, string> = {}
  for (const section of BUILT_IN[entityType] ?? [])
    for (const field of section.fields) labels[field.key] = field.labelKey
  return labels
}

const BUILT_IN: Record<string, Section[]> = {
  character: [
    {
      titleKey: 'entityEditor.basicInfo',
      fields: [
        { key: 'name', labelKey: 'entityEditor.name', control: 'text' },
        { key: 'surname', labelKey: 'entityEditor.surname', control: 'text' },
        { key: 'gender', labelKey: 'entityEditor.gender', control: 'text' },
        { key: 'age', labelKey: 'entityEditor.age', control: 'text' },
        { key: 'role', labelKey: 'entityEditor.rolePlaceholder', control: 'text' },
        { key: 'group', labelKey: 'entityEditor.groupPlaceholder', control: 'group' }
      ]
    },
    {
      titleKey: 'entityEditor.physicalAttributes',
      fields: [
        { key: 'eyeColor', labelKey: 'entityEditor.eyeColor', control: 'text' },
        { key: 'hairColor', labelKey: 'entityEditor.hairColor', control: 'text' },
        { key: 'hairLength', labelKey: 'entityEditor.hairLength', control: 'text' },
        { key: 'height', labelKey: 'entityEditor.height', control: 'text' },
        { key: 'build', labelKey: 'entityEditor.build', control: 'text' },
        { key: 'skinTone', labelKey: 'entityEditor.skinTone', control: 'text' },
        {
          key: 'distinguishingFeatures',
          labelKey: 'entityEditor.distinguishingFeatures',
          control: 'textarea'
        }
      ]
    }
  ],
  location: [
    {
      fields: [
        { key: 'name', labelKey: 'entityEditor.name', control: 'text' },
        { key: 'type', labelKey: 'entityEditor.locationTypePlain', control: 'text' },
        { key: 'parent', labelKey: 'entityEditor.parentLocation', control: 'parent' },
        { key: 'description', labelKey: 'entityEditor.description', control: 'textarea' },
        { key: 'group', labelKey: 'entityEditor.groupPlaceholder', control: 'group' }
      ]
    }
  ],
  item: [
    {
      fields: [
        { key: 'name', labelKey: 'entityEditor.name', control: 'text' },
        { key: 'type', labelKey: 'entityEditor.itemType', control: 'text' },
        { key: 'origin', labelKey: 'entityEditor.origin', control: 'text' },
        { key: 'description', labelKey: 'entityEditor.description', control: 'textarea' },
        { key: 'group', labelKey: 'entityEditor.groupPlaceholder', control: 'group' }
      ]
    }
  ],
  lore: [
    {
      fields: [
        { key: 'name', labelKey: 'entityEditor.name', control: 'text' },
        { key: 'category', labelKey: 'entityEditor.category', control: 'category' },
        { key: 'description', labelKey: 'entityEditor.description', control: 'textarea' },
        { key: 'group', labelKey: 'entityEditor.groupPlaceholder', control: 'group' }
      ]
    }
  ]
}

export function EntityDetailFields({
  entityType,
  record,
  customDef,
  sheetVersion = 0,
  updateField
}: {
  entityType: string
  record: Record<string, unknown>
  customDef: CustomTypeDefinition | undefined
  sheetVersion?: number
  updateField: (key: string, value: string) => Promise<void>
}): React.JSX.Element {
  const { t } = useTranslation()
  const suggestions = useEntityFieldSuggestions(entityType, record.id)
  const refListId = useId()

  const [sheet, setSheet] = useState<{ hidden: string[]; order: string[] }>({
    hidden: [],
    order: []
  })

  // How this project arranges this type's sheet. Empty means the default:
  // every field, in the order Novalist ships them in.
  useEffect(() => {
    void rpc
      .request<{ hidden: string[]; order: string[] }>('sheets/get', [entityType])
      .then(setSheet)
      .catch(() => setSheet({ hidden: [], order: [] }))
  }, [entityType, sheetVersion])

  const custom = !['character', 'location', 'item', 'lore'].includes(entityType)
  const customFields = record.fields as Record<string, string> | undefined
  const locked = record.locked === true

  const readValue = (key: string, isCustom: boolean): string => {
    if (key === 'name') return String(record.name ?? '')
    if (isCustom) return String(customFields?.[key] ?? '')
    return String(record[key] ?? '')
  }

  const renderControl = (
    key: string,
    control: Control,
    isCustom: boolean,
    options?: FieldChoice[],
    label?: string,
    refType?: string
  ): React.JSX.Element => {
    const value = readValue(key, isCustom)
    const shared = record.sharedFields as SharedEntityFields | undefined
    const itemId = shared?.fields[key]
    if (control === 'refList') {
      if (shared && itemId) return <SharedEntityReferenceList key={itemId} binding={{ sessionId: shared.sessionId, itemId }}
        label={label ?? key} targetType={refType ?? 'character'} value={value} disabled={locked} />
      return <EntityReferenceList key={`${record.id}:${key}`} label={label ?? key}
        targetType={refType ?? 'character'} value={value} editable={!locked} onChange={(next) => updateField(key, next)} />
    }
    const commit = (v: string): void => {
      if (!locked && v !== value) void updateField(key, v)
    }
    if (control === 'textarea') {
      const prose = proseBinding(record, key)
      if (prose) return <MarkdownEditor key={prose.itemId} value={value} ariaLabel={label} shared={prose} readOnly={locked} onChange={() => {}} />
      return <MarkdownField key={key} value={value} ariaLabel={label} readOnly={locked} onCommit={commit} />
    }
    if (control === 'plainText') {
      if (shared && itemId) return <SharedFieldControl key={itemId} binding={{ sessionId: shared.sessionId, itemId }}
        value={value} label={label} multiline disabled={locked} />
      return <textarea dir={contentDirection(value)} className="dialog-input codex-field-input" aria-label={label} rows={5}
        key={`${record.id}:${key}:${value}`} defaultValue={value} disabled={locked} onInput={event => syncContentDirection(event.currentTarget)} onBlur={(event) => commit(event.target.value)} />
    }
    if (control === 'category' || (options && options.length > 0)) {
      const opts = options ?? LORE_CATEGORIES.map(category => ({ value: category, label: category }))
      if (shared && itemId) return <SharedFieldControl key={itemId} binding={{ sessionId: shared.sessionId, itemId }} value={value} label={label} options={opts} type={control} disabled={locked} />
      return (
        <ContentSelect
          className="dialog-input codex-field-input"
          aria-label={label}
          disabled={locked}
          value={selectedFieldChoice(value, opts, control === 'bool')}
          onChange={(e) => commit(e.target.value)}
        >
          {opts.map((option) => (
            <option dir={contentDirection(option.label)} key={option.value} value={option.value}>
              {option.label}
            </option>
          ))}
        </ContentSelect>
      )
    }
    const inputType = control === 'date' ? 'date' : 'text'
    const suggestionType = control === 'group' ? null : control === 'parent' ? 'location' : refType ?? 'character'
    const listId =
      control === 'parent'
        ? 'codex-location-names'
        : control === 'ref'
          ? `${refListId}-${key}`
          : control === 'group'
            ? 'codex-group-names'
            : undefined
    return (
      <>
        {shared && itemId ? <SharedFieldControl key={itemId} binding={{ sessionId: shared.sessionId, itemId }}
          value={value} label={label} type={inputType} list={listId} disabled={locked}
          onFocus={listId ? () => suggestions.load(suggestionType) : undefined} /> : <input
          dir={contentDirection(value)} className="outliner-input codex-field-input"
          type={inputType}
          aria-label={label}
          list={listId}
          disabled={locked}
          defaultValue={value}
          onInput={event => syncContentDirection(event.currentTarget)}
          key={`${key}:${value}`}
          onFocus={listId ? () => suggestions.load(suggestionType) : undefined}
          title={listId ? suggestions.errors[suggestionType ?? ''] : undefined}
          onBlur={(e) => commit(e.target.value)}
        />}
        {control === 'parent' && (
          <datalist id="codex-location-names">
            {(suggestions.names.location ?? []).map((n) => (
              <option key={n} value={n} />
            ))}
          </datalist>
        )}
        {control === 'ref' && (
          <datalist id={listId}>
            {(suggestions.names[refType ?? 'character'] ?? []).map((n) => (
              <option key={n} value={n} />
            ))}
          </datalist>
        )}
        {/* Offered rather than typed, so a faction is spelled the same way the
            second time and the group actually groups. */}
        {control === 'group' && (
          <datalist id="codex-group-names">
            {(suggestions.names[''] ?? []).map((n) => (
              <option key={n} value={n} />
            ))}
          </datalist>
        )}
      </>
    )
  }

  const customControl = (fieldType: string): Control => {
    switch (fieldType) {
      case 'Date':
        return 'date'
      case 'Bool':
        return 'bool'
      case 'EntityRef':
        return 'ref'
      case 'EntityRefList':
        return 'refList'
      case 'Text':
        return 'plainText'
      default:
        return 'text'
    }
  }

  const sections: Section[] = custom
    ? [
        {
          fields: [
            { key: 'name', labelKey: 'entityEditor.name', control: 'text' },
            ...(customDef?.defaultFields ?? []).map((f) => ({
              key: f.key,
              labelKey: '',
              control: customControl(f.type)
            })),
            // Templates can add fields beyond the type's shared schema.
            ...Object.keys(customFields ?? {})
              .filter(
                (key) => key !== 'name' && !customDef?.defaultFields.some((f) => f.key === key)
              )
              .map((key): FieldSpec => ({ key, labelKey: '', control: 'text' }))
          ]
        }
      ]
    : (BUILT_IN[entityType] ?? [])

  // The project's own arrangement, applied over the shipped one. A field the
  // order does not mention keeps its natural place, so a field added to
  // Novalist later is not invisible in a project arranged before it existed.
  const arranged = sections
    .map((section) => ({
      ...section,
      fields: section.fields
        .filter((field) => field.key === 'name' || !sheet.hidden.includes(field.key))
        .sort((a, b) => {
          const ai = sheet.order.indexOf(a.key)
          const bi = sheet.order.indexOf(b.key)
          if (ai < 0 && bi < 0) return 0
          if (ai < 0) return 1
          if (bi < 0) return -1
          return ai - bi
        })
    }))
    .filter((section) => section.fields.length > 0)

  return (
    <div className="codex-fields">
      {arranged.map((section, si) => (
        <div
          key={si}
          className="codex-field-section"
          data-entity-tab={si === 0 ? 'overview' : 'details'}
        >
          {section.titleKey && <div className="inspector-label">{t(section.titleKey)}</div>}
          {section.fields.map((field) => {
            const def = custom
              ? customDef?.defaultFields.find((f) => f.key === field.key)
              : undefined
            const options = def
              ? def.type === 'Enum'
                ? (def.enumOptions ?? []).map(option => ({ value: option, label: option }))
                : def.type === 'Bool'
                  ? booleanChoices(t)
                  : undefined
              : undefined
            const birthday =
              entityType === 'character' && field.key === 'age' && record.ageMode === 'date'
            const label = birthday
              ? t('entityEditor.birthDate')
              : field.labelKey
                ? t(field.labelKey)
                : (def?.displayName ?? field.key)
            return (
              <div key={field.key} className="codex-field">
                <dt>{label}</dt>
                <dd>
                  {renderControl(
                    birthday ? 'birthDate' : field.key,
                    birthday ? 'date' : field.control,
                    custom,
                    options,
                    label,
                    def && refTargetType(def)
                  )}
                  {/* The question that made the field worth having, kept where
                      the field is. The wizards carry it during creation and
                      then it disappears, which is the moment it stops helping. */}
                  {def?.prompt && <div className="codex-field-prompt">{def.prompt}</div>}
                </dd>
              </div>
            )
          })}
        </div>
      ))}
    </div>
  )
}

/**
 * Long-text entity fields commit on blur rather than on every keystroke, so the
 * draft is held here and only reaches the store when focus leaves - matching
 * the textarea this replaced.
 */
function MarkdownField({
  value,
  ariaLabel,
  readOnly = false,
  onCommit
}: {
  value: string
  ariaLabel?: string
  readOnly?: boolean
  onCommit: (next: string) => void
}): React.JSX.Element {
  const [draft, setDraft] = useState(value)
  // Adopt the stored value when a different entity is selected.
  useEffect(() => setDraft(value), [value])
  return (
    <MarkdownEditor
      value={draft}
      ariaLabel={ariaLabel}
      readOnly={readOnly}
      onChange={setDraft}
      onBlur={() => onCommit(draft)}
    />
  )
}
