import { type MapViewState } from './mapViewState'
import { MAP_WRITE_KEY } from './mapViewTypes'
import { useCallback, useEffect } from 'react'
import { rpc } from '../../rpc/client'
import { persistPendingWrite, registerPendingWrite, retainPendingWrite } from '../../stores/pendingWrites'
import { type MapDataT, type MapWindow } from './mapModel'

type MapPersistenceContext = Pick<MapViewState, 'iframeRef' | 'saveTimer' | 'readyRef' | 'setMapModel' | 'ownsScope'>

export function useMapPersistence(context: MapPersistenceContext) {
  const {
    iframeRef, saveTimer, readyRef, setMapModel, ownsScope
  } = context
  const getWin = useCallback((): MapWindow | null => {
    return (iframeRef.current?.contentWindow as MapWindow | null) ?? null
  }, [])

  const persist = useCallback((json: string): Promise<void> => {
    if (!ownsScope()) return Promise.resolve()
    return persistPendingWrite(MAP_WRITE_KEY, () =>
      ownsScope() ? rpc.request('maps/save', [json]) : Promise.resolve()
    )
  }, [ownsScope])

  const retain = useCallback((json: string): void => {
    if (!ownsScope()) return
    retainPendingWrite(MAP_WRITE_KEY, () =>
      ownsScope() ? rpc.request('maps/save', [json]) : Promise.resolve()
    )
  }, [ownsScope])

  const flushPendingMapSave = useCallback(async (): Promise<void> => {
    if (saveTimer.current) clearTimeout(saveTimer.current)
    saveTimer.current = null
    if (!ownsScope()) return
    const win = getWin()
    if (!win || !readyRef.current || typeof win.getMapData !== 'function') return
    // Read the iframe rather than React state: a final pointer event can reach
    // the map before its postMessage reaches the host.
    await persist(win.getMapData())
  }, [getWin, ownsScope, persist])

  useEffect(() => registerPendingWrite(flushPendingMapSave), [flushPendingMapSave])

  useEffect(
    () => () => {
      if (saveTimer.current) clearTimeout(saveTimer.current)
      saveTimer.current = null
      if (!ownsScope()) return
      const win = getWin()
      if (!win || !readyRef.current || typeof win.getMapData !== 'function') return
      const json = win.getMapData()
      retain(json)
    },
    [getWin, ownsScope, retain]
  )

  const commitMap = useCallback(
    (mutate: (data: MapDataT) => void, debounceSaveMs?: number): void => {
      if (!ownsScope()) return
      const win = getWin()
      if (!win || typeof win.getMapData !== 'function') return
      let data: MapDataT
      try {
        data = JSON.parse(win.getMapData()) as MapDataT
      } catch {
        return
      }
      mutate(data)
      const json = JSON.stringify(data)
      win.setMapData(json)
      setMapModel(data)
      if (debounceSaveMs) {
        if (saveTimer.current) clearTimeout(saveTimer.current)
        saveTimer.current = setTimeout(() => {
          saveTimer.current = null
          retain(json)
        }, debounceSaveMs)
      } else {
        retain(json)
      }
    },
    [getWin, ownsScope, retain]
  )

  const refreshModelFromView = useCallback((): void => {
    const win = getWin()
    if (!win || typeof win.getMapData !== 'function') return
    try {
      setMapModel(JSON.parse(win.getMapData()) as MapDataT)
    } catch {
      /* ignore malformed */
    }
  }, [getWin])
  return { getWin, persist, retain, flushPendingMapSave, commitMap, refreshModelFromView }
}
