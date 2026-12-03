import { useEffect } from 'react'
import { useHostBridgeStore } from '../stores/hostBridgeStore'
import { useShellStore } from '../stores/shellStore'
import { useProjectStore } from '../stores/projectStore'
import { handleMobileBack } from './backNavigation'

export function useAndroidWelcomeBack(): void {
  useEffect(() => {
    if (window.novalist.platform !== 'android') return
    const back = (event: Event): void => {
      if (useProjectStore.getState().closingProject) {
        event.preventDefault()
        return
      }
      const shell = useShellStore.getState()
      const appScoped = shell.mainView === 'settings' || shell.mainView === 'extensions' || shell.mainView === 'about'
      if (!appScoped) return
      event.preventDefault()
      if (!window.dispatchEvent(new Event('novalist-mobile-nav-back', { cancelable: true }))) return
      if (!window.dispatchEvent(new Event('novalist-mobile-detail-back', { cancelable: true }))) return
      shell.guardLeave(() => {
        useShellStore.getState().setMainView('dashboard')
      })
    }
    window.addEventListener('novalist-android-back', back)
    return () => { window.removeEventListener('novalist-android-back', back) }
  }, [])
}

export function useAndroidBack(inspectorOpen: boolean, setInspectorOpen: (open: boolean) => void,
  planningOpen: boolean, setPlanningOpen: (open: boolean) => void): void {
  useEffect(() => {
    if (window.novalist.platform !== 'android') return
    const back = (event: Event): void => {
      event.preventDefault()
      if (useProjectStore.getState().closingProject) return
      if (inspectorOpen) { setInspectorOpen(false); return }
      if (planningOpen) { setPlanningOpen(false); return }
      if (!window.dispatchEvent(new Event('novalist-mobile-nav-back', { cancelable: true }))) return
      if (!window.dispatchEvent(new Event('novalist-mobile-detail-back', { cancelable: true }))) return
      useShellStore.getState().guardLeave(() => {
        void handleMobileBack().catch((error: unknown) => useHostBridgeStore.getState().pushToast(String(error)))
      })
    }
    window.addEventListener('novalist-android-back', back)
    return () => { window.removeEventListener('novalist-android-back', back) }
  }, [inspectorOpen, setInspectorOpen, planningOpen, setPlanningOpen])
}
