import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react'
import { useTranslation } from 'react-i18next'
import { rpc } from '../../rpc/client'
import { useShellStore } from '../../stores/shellStore'
import { useWikiStore } from '../../stores/wikiStore'
import { useBookScope, useProjectStore } from '../../stores/projectStore'
import { relationshipsWritten } from '../../stores/codexStore'
import { layoutGraph, parentMap, siblingMap, NODE_SIZE, type GraphCharacter, type GraphLayout } from './layout'
import { kinshipLabel, type KinshipRow } from './kinshipLabel'
import { layoutFamilyTree, TREE_NODE_HEIGHT, TREE_NODE_WIDTH, type TreeLayout } from './familyTree'

const BUILT_IN_KINDS = new Set(['character', 'location', 'item', 'lore', 'scene'])

/** Custom entity types present in the loaded graph nodes, sorted by display label. */
export function customKindsFrom(allNodes: GraphCharacter[]): { key: string; label: string }[] {
  const seen = new Map<string, string>()
  for (const node of allNodes) {
    if (BUILT_IN_KINDS.has(node.entityType) || seen.has(node.entityType)) continue
    seen.set(node.entityType, node.group || node.entityType)
  }
  return [...seen.entries()]
    .map(([key, label]) => ({ key, label }))
    .sort((a, b) => a.label.localeCompare(b.label))
}

/** Bounding box of whichever canvas (Family Tree or Graph) is currently shown. */
export function viewportBounds(
  layout: GraphLayout,
  tree: TreeLayout | null
): { minX: number; minY: number; maxX: number; maxY: number } | null {
  let minX = Number.POSITIVE_INFINITY
  let minY = Number.POSITIVE_INFINITY
  let maxX = Number.NEGATIVE_INFINITY
  let maxY = Number.NEGATIVE_INFINITY
  if (tree) {
    for (const n of tree.nodes) {
      minX = Math.min(minX, n.x)
      minY = Math.min(minY, n.y)
      maxX = Math.max(maxX, n.x + TREE_NODE_WIDTH)
      maxY = Math.max(maxY, n.y + TREE_NODE_HEIGHT)
    }
  } else {
    for (const n of layout.nodes) {
      minX = Math.min(minX, n.x)
      minY = Math.min(minY, n.y)
      maxX = Math.max(maxX, n.x + NODE_SIZE.width)
      maxY = Math.max(maxY, n.y + NODE_SIZE.height)
    }
    for (const b of layout.boxes) {
      minX = Math.min(minX, b.x)
      minY = Math.min(minY, b.y)
      maxX = Math.max(maxX, b.x + b.width)
      maxY = Math.max(maxY, b.y + b.height)
    }
  }
  return Number.isFinite(minX) ? { minX, minY, maxX, maxY } : null
}

export function useRelationshipsView() {
  const { t } = useTranslation()
  const rawBookScope = useBookScope()
  const workspaceEpoch = useProjectStore((s) => s.workspaceEpoch)
  const bookScope = `${rawBookScope}|${workspaceEpoch}`
  // Which entry the graph is centred on, and how far out it reaches. A whole
  // Codex on one canvas proves the links exist and answers nothing; the
  // question a writer has is "what is this one connected to".
  const [rootId, setRootIdState] = useState<string | null>(null)
  // A force layout answers "what is connected to what" and puts a grandmother
  // wherever there is room, so three generations read as a cloud. A tree puts a
  // generation on a line, which is the one thing a family view has to do.
  const [asTree, setAsTree] = useState(false)
  const [ancestorDepth, setAncestorDepth] = useState(3)
  const [descendantDepth, setDescendantDepth] = useState(3)
  const [treeHorizontal, setTreeHorizontal] = useState(false)
  /**
   * How each person is related to the one the view is centred on.
   *
   * The lines were always drawable and never readable: a writer could see that
   * two characters connect through three others and still not know that makes
   * one of them a great-aunt. Only asked for when a root is chosen, because
   * without one there is nothing to be related to.
   */
  const [depth, setDepth] = useState(2)
  // Scenes as nodes. Novalist always knew which entities appear in which scene
  // and never drew that edge, so "where do these two meet" had no answer here.
  const [withScenes, setWithScenes] = useState(false)

  const prevScopeRef = useRef(bookScope)
  useEffect(() => {
    if (prevScopeRef.current === bookScope) return
    prevScopeRef.current = bookScope
    setRootIdState(null)
    setAsTree(false)
  }, [bookScope])

  const {characters, allNodes, kinship, typeOf, chapterOf} = useRelationshipData(rootId, depth, withScenes, bookScope, t)
  const {search, setSearch, filterGroup, setFilterGroup, filterRole, setFilterRole, hideWorldBible, setHideWorldBible, types, setTypes, availableGroups, availableRoles, hasActiveFilter, clearFilters, filtered} = useRelationshipFilters(characters, allNodes, bookScope)

  const setRootId = useCallback(
    (next: string | null) => {
      setRootIdState(next)
      if (!next) return
      const targetType = allNodes.find((n) => n.id === next)?.entityType
      if (targetType) {
        setTypes((prev) => (prev.includes(targetType) ? prev : [...prev, targetType]))
      }
    },
    [allNodes, setTypes]
  )
  const openEntity = useCallback((id: string): void => {
    // Ignore the click that ends a pan drag; only a genuine tap opens the article.
    if (movedRef.current) return
    const type = typeOf.current.get(id) ?? 'character'
    // A scene is not a Codex entry, so it opens in the editor rather than
    // sending the writer to an article that does not exist.
    if (type === 'scene') {
      const chapterGuid = chapterOf.current.get(id)
      if (chapterGuid) void useProjectStore.getState().openScene(chapterGuid, id)
      return
    }
    useShellStore.getState().setMainView('wiki')
    // A node knows what it is, so a location opens its own article rather than
    // a character article that does not exist.
    void useWikiStore.getState().openArticle(type, id)
  }, [])

  /**
   * Recentres on a node rather than leaving the view.
   *
   * Following a thread meant opening an article and coming back, which loses
   * the shape you were reading. Now the graph moves with you.
   */
  const recentre = useCallback((id: string): void => {
    if (movedRef.current) return
    setRootId(id)
  }, [setRootId])

  const layout = useMemo(() => layoutGraph(filtered), [filtered])
  // Built from every node rather than the filtered set: a tree with a
  // generation missing is not a shorter tree, it is a wrong one.
  const tree = useMemo(
    () =>
      asTree && rootId
        ? layoutFamilyTree(
            allNodes,
            parentMap(allNodes),
            rootId,
            {
              ancestors: ancestorDepth,
              descendants: descendantDepth,
              horizontal: treeHorizontal
            },
            siblingMap(allNodes)
          )
        : null,
    [asTree, rootId, allNodes, ancestorDepth, descendantDepth, treeHorizontal]
  )

  const {zoom, setZoom, pan, setPan, dragRef, movedRef, viewportRef, fitToGraph} = useRelationshipViewport(layout, tree)

  const selected = allNodes.find((node) => node.id === rootId)

  return { fitToGraph, t, search, setSearch, filterGroup, setFilterGroup, availableGroups, filterRole, setFilterRole, availableRoles, types, setTypes, hideWorldBible, setHideWorldBible, rootId, setRootId, allNodes, asTree, depth, setDepth, setAsTree, ancestorDepth, setAncestorDepth, descendantDepth, setDescendantDepth, setTreeHorizontal, treeHorizontal, withScenes, setWithScenes, hasActiveFilter, clearFilters, zoom, viewportRef, pan, setZoom, setPan, dragRef, movedRef, tree, openEntity, recentre, kinship, layout, selected }
}

function useRelationshipData(rootId: string | null, depth: number, withScenes: boolean, bookScope: string, t: ReturnType<typeof useTranslation>['t']) {
  const [characters, setCharacters] = useState<GraphCharacter[]>([])
  const [allNodes, setAllNodes] = useState<GraphCharacter[]>([])
  const [kinship, setKinship] = useState<Record<string, string>>({})
  const typeOf = useRef(new Map<string, string>())
  // Scene nodes carry the chapter they are in, so one can be opened rather
  // than only looked at.
  const chapterOf = useRef(new Map<string, string>())
  useEffect(() => {
    if (!rootId) {
      setKinship({})
      return
    }
    // Recentring quickly puts two of these in flight too, and the answers are
    // about different people.
    let current = true
    void rpc
      .request<KinshipRow[]>('relationships/kinship', [parentMap(allNodes), rootId])
      .then((rows) => {
        if (!current) return
        const next: Record<string, string> = {}
        for (const row of rows) next[row.entityId] = kinshipLabel(t, row)
        setKinship(next)
      })
      .catch(() => current && setKinship({}))
    return () => {
      current = false
    }
  }, [rootId, allNodes, t])

  useEffect(() => {
    // Centring on somebody and then widening the reach puts two fetches in
    // flight. Without this the older one can land last and win, so the graph
    // snaps back to the narrower view it was already leaving.
    let current = true
    // Arriving from a Codex entry, the row just typed there is still on its way
    // to the backend. Asking first drew the graph from before it, with the two
    // entries unconnected, and nothing ever asked again.
    void relationshipsWritten()
      .then(() => rpc.request<GraphCharacter[]>('relationships/graph', [rootId, depth, withScenes]))
      .then((all) => {
        if (!current) return
        typeOf.current = new Map(all.map((n) => [n.id, n.entityType]))
        chapterOf.current = new Map(
          all.filter((n) => n.chapterGuid).map((n) => [n.id, n.chapterGuid!])
        )
        setCharacters(all)
      })
    return () => {
      current = false
    }
  }, [rootId, depth, withScenes, bookScope])

  // Every entry, only to fill the "centre on" picker: the graph itself may be
  // showing a neighbourhood, and you have to be able to jump out of it.
  useEffect(() => {
    let current = true
    void relationshipsWritten()
      .then(() => rpc.request<GraphCharacter[]>('relationships/graph', [null, 4, false]))
      .then((nodes) => {
        if (current) setAllNodes(nodes)
      })
      .catch(() => {
        if (current) setAllNodes([])
      })
    return () => {
      current = false
    }
  }, [bookScope])

  return {characters, allNodes, kinship, typeOf, chapterOf}
}

function useRelationshipFilters(characters: GraphCharacter[], allNodes: GraphCharacter[], bookScope: string) {
  const [search, setSearch] = useState('')
  const [filterGroup, setFilterGroup] = useState('')
  const [filterRole, setFilterRole] = useState('')
  const [hideWorldBible, setHideWorldBible] = useState(false)
  // Which kinds of entry are on the graph. Characters alone by default among
  // built-ins, plus custom entity types dynamically discovered from allNodes.
  const [types, setTypes] = useState<string[]>(['character'])
  const seenCustomTypesRef = useRef<Set<string>>(new Set())
  useEffect(() => {
    seenCustomTypesRef.current = new Set()
  }, [bookScope])
  useEffect(() => {
    const discovered = customKindsFrom(allNodes)
      .map((kind) => kind.key)
      .filter((key) => !seenCustomTypesRef.current.has(key))
    if (discovered.length === 0) return
    for (const key of discovered) seenCustomTypesRef.current.add(key)
    setTypes((prev) => [...prev, ...discovered.filter((key) => !prev.includes(key))])
  }, [allNodes])
  const availableGroups = useMemo(
    () =>
      [...new Set(characters.map((c) => c.group).filter((g) => g.trim().length > 0))].sort((a, b) =>
        a.localeCompare(b)
      ),
    [characters]
  )
  const availableRoles = useMemo(
    () =>
      [...new Set(characters.map((c) => c.role).filter((r) => r.trim().length > 0))].sort((a, b) =>
        a.localeCompare(b)
      ),
    [characters]
  )

  const hasActiveFilter =
    search.length > 0 || filterGroup.length > 0 || filterRole.length > 0 || hideWorldBible

  const clearFilters = (): void => {
    setSearch('')
    setFilterGroup('')
    setFilterRole('')
    setHideWorldBible(false)
  }

  const filtered = useMemo(
    () =>
      characters.filter(
        (c) =>
          types.includes(c.entityType) &&
          (!hideWorldBible || !c.isWorldBible) &&
          (filterGroup.length === 0 || c.group.toLowerCase() === filterGroup.toLowerCase()) &&
          (filterRole.length === 0 || c.role.toLowerCase() === filterRole.toLowerCase()) &&
          (search.length === 0 ||
            c.displayName.toLowerCase().includes(search.toLowerCase()) ||
            c.name.toLowerCase().includes(search.toLowerCase()))
      ),
    [characters, search, filterGroup, filterRole, hideWorldBible, types]
  )

  return {search, setSearch, filterGroup, setFilterGroup, filterRole, setFilterRole, hideWorldBible, setHideWorldBible, types, setTypes, availableGroups, availableRoles, hasActiveFilter, clearFilters, filtered}
}

function useRelationshipViewport(layout: GraphLayout, tree: TreeLayout | null) {
  const [zoom, setZoom] = useState(1)
  const [pan, setPan] = useState({ x: 0, y: 0 })
  const dragRef = useRef<{ startX: number; startY: number; panX: number; panY: number } | null>(
    null
  )
  const movedRef = useRef(false)
  const viewportRef = useRef<HTMLDivElement>(null)
  const fitPendingRef = useRef(false)
  // Fit-and-centre the graph or family tree in the viewport whenever it is rebuilt.
  const fitToGraph = useCallback(() => {
    const vp = viewportRef.current
    if (!vp) return
    const vw = vp.clientWidth
    const vh = vp.clientHeight
    if (vw <= 0 || vh <= 0) return
    const bounds = viewportBounds(layout, tree)
    if (!bounds) return
    const { minX, minY, maxX, maxY } = bounds
    const gw = Math.max(1, maxX - minX)
    const gh = Math.max(1, maxY - minY)
    const scale = Math.min(1.5, Math.max(0.2, Math.min((vw - 80) / gw, (vh - 80) / gh)))
    const cx = (minX + maxX) / 2
    const cy = (minY + maxY) / 2
    setZoom(scale)
    setPan({ x: vw / 2 - cx * scale, y: vh / 2 - cy * scale })
    fitPendingRef.current = false
  }, [layout, tree])

  useLayoutEffect(() => {
    fitPendingRef.current = true
    fitToGraph()
  }, [fitToGraph])

  // The viewport may still be measuring on first mount; refit once it has a size.
  useEffect(() => {
    const vp = viewportRef.current
    if (!vp) return
    const observer = new ResizeObserver(() => {
      if (fitPendingRef.current) fitToGraph()
    })
    observer.observe(vp)
    return () => observer.disconnect()
  }, [fitToGraph])

  return {zoom, setZoom, pan, setPan, dragRef, movedRef, viewportRef, fitToGraph}
}

export type RelationshipsViewState = ReturnType<typeof useRelationshipsView>
