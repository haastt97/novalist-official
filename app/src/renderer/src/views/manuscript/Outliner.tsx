import { useCallback, useEffect, useRef, useState } from 'react'
import { ScenePresenceBadge } from '../../collaboration/ScenePresenceBadge'
import { useTranslation } from 'react-i18next'
import { useManuscriptStore } from '../../stores/manuscriptStore'
import { persistPendingWrite, registerPendingWrite } from '../../stores/pendingWrites'
import type { PlanningSection } from '../../stores/planningTypes'
import { useProjectStore } from '../../stores/projectStore'
import { handleSceneClick, useSelectionStore } from '../../stores/selectionStore'
import { useTargetStore } from '../../stores/targetStore'
import { useManuscriptPropsStore } from '../../stores/manuscriptPropsStore'
import { SharedPropertyField } from '../../collaboration/SharedPropertyField'
import { metadataBinding, SharedMetadataField } from '../../collaboration/SharedMetadataField'
import { MetadataInput } from '../../collaboration/MetadataInput'
import { useSharedProjectRevision } from '../../collaboration/sharedProjectNotifications'
import { ScenePlanningText } from '../../collaboration/ScenePlanningText'
import { SceneSynopsisField } from '../../shell/SceneSynopsisField'
import { LazyBlock } from '../../shell/LazyBlock'
import { EAGER_SECTIONS } from './ManuscriptFrame'

const OUTLINER_ROW_HEIGHT = 34

interface OutlinerProps {
  sections?: PlanningSection[]
  onSetPov?: (chapterGuid: string, sceneId: string, value: string) => Promise<void>
  onSetGoalOutcome?: (chapterGuid: string, sceneId: string, goal: string, outcome: string) => Promise<void>
}

export function Outliner({ sections: provided, onSetPov, onSetGoalOutcome }: OutlinerProps = {}): React.JSX.Element {
  const { t } = useTranslation()
  const stored = useManuscriptStore((s) => s.sections)
  const storedPov = useManuscriptStore((s) => s.setPov)
  const storedGoalOutcome = useManuscriptStore((s) => s.setGoalOutcome)
  const sections = provided ?? stored
  const setPov = onSetPov ?? storedPov
  const setGoalOutcome = onSetGoalOutcome ?? storedGoalOutcome
  const selectedIds = useSelectionStore((s) => s.sceneIds)
  const targets = useTargetStore((s) => s.targets)
  const definitions = useManuscriptPropsStore((s) => s.definitions)
  const sceneValues = useManuscriptPropsStore((s) => s.sceneValues)
  const chapters = useProjectStore(s => s.chapters)
  const revision = useSharedProjectRevision()
  const binding = (sceneId: string, key: string) => metadataBinding(chapters.flatMap(chapter => chapter.scenes).find(scene => scene.id === sceneId), key)

  useEffect(() => {
    void useTargetStore.getState().load()
    void useManuscriptPropsStore.getState().load()
  }, [revision])

  // The writer picks which of their fields is worth a column; a dozen fields
  // is not a dozen columns anybody wants to read.
  const columns = definitions.filter((d) => d.scope === 'Scene' && d.showInOutliner)
  // Every row uses the same readable column floors. A narrow pane scrolls the
  // whole grid instead of collapsing synopsis, goal and outcome to zero width.
  const grid = {
    gridTemplateColumns: `repeat(5, minmax(var(--nl-outliner-text-width), 1fr)) repeat(${3 + columns.length}, var(--nl-outliner-short-width))`,
    minWidth: `calc(5 * var(--nl-outliner-text-width) + ${3 + columns.length} * var(--nl-outliner-short-width) + ${7 + columns.length} * var(--nl-space-md))`
  }

  return (
    <div className="outliner">
      <div className="outliner-row outliner-head" style={grid}>
        <span>{t('shell.chapters')}</span>
        <span>{t('shell.scenes')}</span>
        <span>{t('sceneNotes.synopsisTitle')}</span>
        {/* Read down the two columns and a scene where nothing happens says so:
            the outcome repeats the goal, or there is no outcome at all. */}
        <span>{t('sceneNotes.goal')}</span>
        <span>{t('sceneNotes.outcome')}</span>
        <span>{t('common.povWatermark')}</span>
        <span>{t('shell.wordsTitle')}</span>
        <span>{t('targets.column')}</span>
        {columns.map((property) => (
          <span key={property.key}>{property.label}</span>
        ))}
      </div>
      {sections.map((section, index) => (
        <LazyBlock
          key={section.chapterGuid}
          eager={index < EAGER_SECTIONS}
          estimatedHeight={OUTLINER_ROW_HEIGHT * Math.max(1, section.scenes.length)}
        >
          {section.scenes.map((scene) => (
            <div
              key={scene.sceneId}
              className={`outliner-row${selectedIds.includes(scene.sceneId) ? ' selected' : ''}${
                scene.inactive ? ' inactive' : ''
              }`}
              style={grid}
            >
              <span className="outliner-cell">{section.chapterTitle}</span>
              <button
                className="outliner-cell outliner-scene-title"
                onClick={(e) => {
                  if (handleSceneClick(scene.sceneId, e)) return
                  void useProjectStore.getState().openScene(section.chapterGuid, scene.sceneId)
                }}
              >
                <span className="collaboration-scene-title">{scene.title}</span>
                <ScenePresenceBadge sceneId={scene.sceneId} />
              </button>
              <SceneSynopsisField chapterGuid={section.chapterGuid} sceneId={scene.sceneId}
                className="outliner-input"
              />
              <OutlinerGoalOutcomeFields
                chapterGuid={section.chapterGuid}
                sceneId={scene.sceneId}
                goal={scene.goal ?? ''}
                outcome={scene.outcome ?? ''}
                onSave={setGoalOutcome}
              />
              <SharedMetadataField<string | null> binding={binding(scene.sceneId, 'analysisOverrides.pov')} value={scene.pov} onChange={() => {}}>{field => <MetadataInput<string | null>
                className="outliner-input"
                value={field.value}
                editable={field.editable}
                change={field.change}
                format={value => value ?? ''}
                parse={value => value || null}
                placeholder={t('common.povWatermark')}
                onBlur={event => { if (!binding(scene.sceneId, 'analysisOverrides.pov')) void setPov(section.chapterGuid, scene.sceneId, event.target.value) }}
              />}</SharedMetadataField>
              <span className="outliner-cell outliner-words">
                {scene.wordCount.toLocaleString()}
              </span>
              {/* Editable in place: the Outliner is where a writer sets targets
                  across a run of scenes, and a dialog per scene would be worse. */}
              <SharedMetadataField<number | null> binding={binding(scene.sceneId, 'wordTarget')} value={targets.find(target => target.kind === 'scene' && target.id === scene.sceneId)?.target ?? null} onChange={() => {}}>{field => <MetadataInput<number | null>
                className="outliner-input outliner-target"
                type="number"
                min={0}
                value={field.value}
                editable={field.editable}
                change={field.change}
                format={value => value === null ? '' : String(value)}
                parse={value => Number(value) || null}
                placeholder={t('targets.none')}
                onBlur={event => { if (!binding(scene.sceneId, 'wordTarget')) void useTargetStore.getState().setScene(section.chapterGuid, scene.sceneId, Number(event.target.value) || null) }}
              />}</SharedMetadataField>
              {columns.map((property) => (
                <SharedPropertyField
                  key={property.key}
                  binding={binding(scene.sceneId, `properties:${property.key}`)}
                  className="outliner-input"
                  property={property}
                  value={sceneValues[scene.sceneId]?.[property.key] ?? ''}
                  onCommit={(value) =>
                    void useManuscriptPropsStore
                      .getState()
                      .setSceneValue(scene.sceneId, property.key, value)
                  }
                />
              ))}
            </div>
          ))}
        </LazyBlock>
      ))}
    </div>
  )
}

function OutlinerGoalOutcomeFields({
  chapterGuid,
  sceneId,
  goal,
  outcome,
  onSave
}: {
  chapterGuid: string
  sceneId: string
  goal: string
  outcome: string
  onSave: (chapterGuid: string, sceneId: string, goal: string, outcome: string) => Promise<void>
}): React.JSX.Element {
  const { t } = useTranslation()
  const [draft, setDraft] = useState({ goal, outcome })
  const draftRef = useRef({ goal, outcome })
  const savedRef = useRef({ goal, outcome })
  const submittedRef = useRef({ goal, outcome })
  const prevPropsRef = useRef({ goal, outcome })
  const dirtyRef = useRef({ goal: false, outcome: false })
  const sceneIdRef = useRef(sceneId)
  const chapterGuidRef = useRef(chapterGuid)
  const onSaveRef = useRef(onSave)
  onSaveRef.current = onSave

  useEffect(() => {
    if (sceneIdRef.current !== sceneId || chapterGuidRef.current !== chapterGuid) {
      sceneIdRef.current = sceneId
      chapterGuidRef.current = chapterGuid
      draftRef.current = { goal, outcome }
      savedRef.current = { goal, outcome }
      submittedRef.current = { goal, outcome }
      prevPropsRef.current = { goal, outcome }
      dirtyRef.current = { goal: false, outcome: false }
      setDraft({ goal, outcome })
      return
    }
    const prev = prevPropsRef.current
    prevPropsRef.current = { goal, outcome }
    const nextGoal = goal !== prev.goal && !dirtyRef.current.goal ? goal : draftRef.current.goal
    const nextOutcome =
      outcome !== prev.outcome && !dirtyRef.current.outcome ? outcome : draftRef.current.outcome
    if (goal !== prev.goal && !dirtyRef.current.goal) {
      savedRef.current.goal = goal
      submittedRef.current.goal = goal
    }
    if (outcome !== prev.outcome && !dirtyRef.current.outcome) {
      savedRef.current.outcome = outcome
      submittedRef.current.outcome = outcome
    }
    if (nextGoal !== draftRef.current.goal || nextOutcome !== draftRef.current.outcome) {
      draftRef.current = { goal: nextGoal, outcome: nextOutcome }
      setDraft({ goal: nextGoal, outcome: nextOutcome })
    }
  }, [chapterGuid, sceneId, goal, outcome])

  const commit = useCallback(async (): Promise<void> => {
    const snapshot = { ...draftRef.current }
    if (
      snapshot.goal === submittedRef.current.goal &&
      snapshot.outcome === submittedRef.current.outcome
    ) {
      return
    }
    const targetChapter = chapterGuidRef.current
    const targetScene = sceneIdRef.current
    submittedRef.current = snapshot
    try {
      await persistPendingWrite(`outliner-goal-outcome:${targetScene}`, () =>
        onSaveRef.current(targetChapter, targetScene, snapshot.goal, snapshot.outcome)
      )
      savedRef.current = snapshot
      if (draftRef.current.goal === snapshot.goal) dirtyRef.current.goal = false
      if (draftRef.current.outcome === snapshot.outcome) dirtyRef.current.outcome = false
    } catch (error) {
      submittedRef.current = { ...savedRef.current }
      throw error
    }
  }, [])

  useEffect(() => registerPendingWrite(() => commit()), [commit])

  useEffect(
    () => () => {
      if (
        draftRef.current.goal !== submittedRef.current.goal ||
        draftRef.current.outcome !== submittedRef.current.outcome
      ) {
        void commit().catch(() => {})
      }
    },
    [commit]
  )

  return (
    <>
      <ScenePlanningText sceneId={sceneId} field="goal" label={t('sceneNotes.goal')} value={goal}>
        <input
          className="outliner-input"
          value={draft.goal}
          placeholder={t('sceneNotes.goal')}
          onChange={(e) => {
            const value = e.target.value
            draftRef.current = { ...draftRef.current, goal: value }
            dirtyRef.current.goal = true
            setDraft({ ...draftRef.current })
          }}
          onBlur={() => void commit()}
        />
      </ScenePlanningText>
      <ScenePlanningText sceneId={sceneId} field="outcome" label={t('sceneNotes.outcome')} value={outcome}>
        <input
          className="outliner-input"
          value={draft.outcome}
          placeholder={t('sceneNotes.outcome')}
          onChange={(e) => {
            const value = e.target.value
            draftRef.current = { ...draftRef.current, outcome: value }
            dirtyRef.current.outcome = true
            setDraft({ ...draftRef.current })
          }}
          onBlur={() => void commit()}
        />
      </ScenePlanningText>
    </>
  )
}
