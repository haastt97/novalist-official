import { SCHEME, type ProjectDeepLink } from '../../../main/deeplink'
import { useProjectStore, type SceneTabRef } from '../stores/projectStore'

export function localSceneLink(target?: SceneTabRef): string | null {
  const state = useProjectStore.getState()
  const { projectPath: project, activeBookId: book, activeDraftId: draft } = state
  const chapter = target?.chapterGuid ?? state.openChapterGuid
  const scene = target?.sceneId ?? state.openSceneId
  if (window.novalist.isMobile || !state.isLoaded || !project || !book || !draft || !chapter || !scene) return null
  const query = new URLSearchParams({ project, book, draft, chapter, scene })
  return `${SCHEME}://open?${query}`
}

export async function followProjectLink(link: ProjectDeepLink): Promise<void> {
  const read = useProjectStore.getState
  const current = read()
  if (current.projectPath !== link.project) await current.openProject(link.project, link.book)
  else if (link.book && current.activeBookId !== link.book) await current.switchBook(link.book)

  const matchesBook = (): boolean => read().projectPath === link.project && (!link.book || read().activeBookId === link.book)
  if (!matchesBook() || !link.chapter || !link.scene) return
  if (link.draft && read().activeDraftId !== link.draft) await read().switchDraft(link.draft)
  if (!read().activeDraftId) await read().loadDrafts()
  if (!matchesBook() || (link.draft && read().activeDraftId !== link.draft)) return
  await read().openScene(link.chapter, link.scene)
}
