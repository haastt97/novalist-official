import { ChevronRight, Pin } from 'lucide-react'
import { ScenePresenceBadge } from '../collaboration/ScenePresenceBadge'

import type { BinderState } from './binderState'
import { MotionPresence } from './MotionPresence'

export function BinderPinned({ state }: { state: BinderState }): React.JSX.Element {
  const { t, binderTab, pinnedOpen, setPinnedOpen, openSceneId, openScene, pinned, pinnedChapters, setCollapsed, setMenu } = state
  const totalPinned = pinnedChapters.length + pinned.length
  return <>
        {/* Shown only when something is pinned. An empty "Pinned" heading is
            a permanent reminder of a feature, not a feature. */}
        {binderTab === 'chapters' && totalPinned > 0 && (
          <div className="binder-pinned">
            <button className="binder-pinned-head" onClick={() => setPinnedOpen((o) => !o)}>
              <ChevronRight
                size={13}
                strokeWidth={2}
                className={`icon-directional binder-chevron${pinnedOpen ? ' open' : ''}`}
              />
              {t('binder.pinned', { count: totalPinned })}
            </button>
            <MotionPresence collapse>
            {pinnedOpen && <div>
              {pinnedChapters.map((chapter) => (
                <div key={`pin-chapter-${chapter.guid}`} className="binder-scene-wrap">
                  <button
                    className="binder-scene-row"
                    onClick={() => {
                      setCollapsed((c) => ({ ...c, [chapter.guid]: false }))
                      if (chapter.scenes[0]) void openScene(chapter.guid, chapter.scenes[0].id)
                    }}
                    onContextMenu={(e) => {
                      e.preventDefault()
                      setMenu({ x: e.clientX, y: e.clientY, chapterGuid: chapter.guid, sceneId: null })
                    }}
                  >
                    <Pin size={11} strokeWidth={2} className="binder-pin-icon" />
                    <span className="binder-scene-title" title={chapter.title}>{chapter.title}</span>
                    <span className="binder-pin-chapter">{t('binder.pinnedChapter')}</span>
                  </button>
                </div>
              ))}
              {pinned.map(({ chapter, scene }) => (
                <div key={`pin-${scene.id}`} className="binder-scene-wrap">
                  <button
                    className={`binder-scene-row${openSceneId === scene.id ? ' active' : ''}`}
                    onClick={() => void openScene(chapter.guid, scene.id)}
                  >
                    <Pin size={11} strokeWidth={2} className="binder-pin-icon" />
                    <span className="binder-scene-title" title={scene.title}>{scene.title}</span>
                    <ScenePresenceBadge sceneId={scene.id} />
                    {/* Which chapter it came from - a pinned list with no
                        context is a list of titles floating free of the book. */}
                    <span className="binder-pin-chapter">{chapter.title}</span>
                  </button>
                </div>
              ))}
            </div>}
            </MotionPresence>
          </div>
        )}
  </>
}
