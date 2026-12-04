import { useTranslation } from 'react-i18next'
import { memo, useCallback, useEffect, useMemo, useRef, useSyncExternalStore } from 'react'
import createDOMPurify from 'dompurify'
import { createSceneSanitizer } from '../../../../shared/sceneSanitizer'
import { SceneSynopsisField } from '../../shell/SceneSynopsisField'
import { computeStats } from '../../shell/textStatistics'
import { writingCountText } from './writingPresentation'
import { getSharedWritingSession } from '../../collaboration/sharedWritingSessions'
import type { WritingDocumentRegistry } from '../../stores/writingDocuments'
import type { SceneRef } from './writingTypes'
import type { SceneStage } from '../../stores/stageStore'
import { ChevronDown, Scan } from 'lucide-react'
import { WritingSceneName, WritingSceneStage } from './WritingSceneMetadata'

const { sanitizeSceneFragment } = createSceneSanitizer(window, createDOMPurify(window))

export const WritingSceneMargin = memo(function WritingSceneMargin({ scene, expanded, onExpandedChange, wordCount, registry, number, title = '', stage, onFocus, narrow = false, synopsisVisible = true }: {
  scene: SceneRef; expanded: boolean; onExpandedChange(scene: SceneRef, expanded: boolean): void; wordCount: number
  registry: WritingDocumentRegistry
  narrow?: boolean
  synopsisVisible?: boolean
  number: number
  title?: string
  stage?: SceneStage
  onFocus?(scene: SceneRef): void
}): React.JSX.Element {
  const { t, i18n } = useTranslation()
  const subscribe = useCallback((listener: () => void) => registry.subscribe(scene, listener), [registry, scene])
  const snapshot = useSyncExternalStore(subscribe, () => registry.getSnapshot(scene))
  const owner = useMemo(() => snapshot?.shared ? getSharedWritingSession(snapshot.shared) : null, [snapshot?.shared])
  const subscribeShared = useCallback((listener: () => void) => owner?.subscribe(listener) ?? (() => {}), [owner])
  const html = useSyncExternalStore(subscribeShared, () => owner?.html ?? snapshot?.html)
  const anchor = useRef<HTMLButtonElement>(null)
  const count = useMemo(() => {
    if (html === undefined || snapshot?.revision === 0 && html === snapshot.html) return wordCount
    return computeStats(writingCountText(sanitizeSceneFragment(html)), i18n.language).wordCount
  }, [html, wordCount, i18n.language, snapshot?.revision, snapshot?.html])
  return <aside className={`writing-scene-margin${expanded && synopsisVisible ? ' expanded' : ''}`}>
    <span className="writing-scene-number">{t('unifiedWriting.sceneNumber', { number: String(number).padStart(2, '0') })}</span>
    <WritingSceneName scene={scene} title={title} context={registry.context} />
    <WritingSceneStage scene={scene} stage={stage} context={registry.context} />
    <small>{t('unifiedWriting.words', { count })}</small>
    {synopsisVisible && <button ref={anchor} type="button" aria-expanded={expanded} onClick={() => onExpandedChange(scene, !expanded)}>
      <ChevronDown size={13} className={expanded ? 'expanded' : ''} />{t('unifiedWriting.synopsis')}
    </button>}
    {narrow ? synopsisVisible && expanded && <SynopsisPopover scene={scene} anchor={anchor.current} onClose={() => onExpandedChange(scene, false)} /> :
      <div className="writing-synopsis-slot">
        {synopsisVisible && expanded && <SceneSynopsisField chapterGuid={scene.chapterGuid} sceneId={scene.sceneId} className="writing-synopsis-input" multiline />}
      </div>}
    {onFocus && <button type="button" className="writing-focus-scene" onClick={() => onFocus(scene)}><Scan size={13} />{t('unifiedWriting.focusScene')}</button>}
  </aside>
})

function SynopsisPopover({ scene, anchor, onClose }: { scene: SceneRef; anchor: HTMLElement | null; onClose(): void }): React.JSX.Element {
  const { t } = useTranslation()
  const element = useRef<HTMLDivElement>(null)
  useEffect(() => {
    const popover = element.current
    if (!popover || !anchor) return
    popover.showPopover()
    const viewport = anchor.ownerDocument.documentElement
    const place = (): void => {
      const anchorBounds = anchor.getBoundingClientRect()
      const { width, height } = popover.getBoundingClientRect()
      const left = Math.max(0, Math.min(anchorBounds.left, viewport.clientWidth - width))
      const top = Math.max(0, Math.min(anchorBounds.bottom, viewport.clientHeight - height))
      popover.style.left = `${Math.floor(left)}px`
      popover.style.top = `${Math.floor(top)}px`
    }
    place()
    const observer = new ResizeObserver(place)
    observer.observe(popover, { box: 'border-box' })
    observer.observe(viewport)
    return () => observer.disconnect()
  }, [anchor])
  return <div ref={element} popover="auto" className="writing-synopsis-popover" onToggle={event => { if (event.newState === 'closed') onClose() }}>
    <strong>{t('sceneNotes.synopsisTitle')}</strong>
    <SceneSynopsisField chapterGuid={scene.chapterGuid} sceneId={scene.sceneId} className="writing-synopsis-input" multiline />
    <button type="button" onClick={onClose}>{t('dialog.close')}</button>
  </div>
}
