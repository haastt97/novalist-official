import { editorPane, useProjectStore } from '../../stores/projectStore'
import type { SceneRef, WritingContext, WritingSelection } from './writingTypes'

/** Where an undo or redo leaves the writer, and where in the view that place stood before the keypress. */
export interface WritingHistoryReturn {
  context: WritingContext
  ref: SceneRef
  selection: WritingSelection
  viewportOffset?: number
}

const returns = new Map<string, WritingHistoryReturn>()
const receivers = new Map<string, () => void>()

/** Lets a mounted pane take positions handed to it after it became ready. */
export function receiveWritingHistoryReturn(paneId: string, receive: () => void): () => void {
  receivers.set(paneId, receive)
  return () => { if (receivers.get(paneId) === receive) receivers.delete(paneId) }
}

export function returnToWritingHistoryPosition(paneId: string, position: Omit<WritingHistoryReturn, 'context' | 'ref'>): void {
  const project = useProjectStore.getState()
  const sceneId = position.selection.focus.sceneId
  const chapterGuid = project.chapters.find(chapter => chapter.scenes.some(scene => scene.id === sceneId))?.guid
  const registry = project.getWritingRegistry()
  if (!chapterGuid || !registry) return
  // The scene the pane was anchored to can be the one the step removed, and a
  // scene or chapter scope must follow the caret into the scene it returns to.
  useProjectStore.setState(state => ({ editors: {
    ...state.editors, [paneId]: { ...editorPane(state, paneId), chapterGuid, sceneId }
  } }))
  const { bookId, draftId } = registry.context
  returns.set(paneId, { ...position, context: registry.context, ref: { bookId, draftId, chapterGuid, sceneId } })
  receivers.get(paneId)?.()
}

/** The waiting position, if it belongs to the workspace the pane now shows. */
export function takeWritingHistoryReturn(paneId: string, context: WritingContext): WritingHistoryReturn | null {
  const position = returns.get(paneId)
  if (!position) return null
  returns.delete(paneId)
  const same = position.context.workspaceId === context.workspaceId && position.context.workspaceEpoch === context.workspaceEpoch &&
    position.context.bookId === context.bookId && position.context.draftId === context.draftId
  return same ? position : null
}
