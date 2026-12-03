declare const __NOVALIST_FORK_BUILD__: boolean

export const DEEP_LINK_SCHEME =
  typeof __NOVALIST_FORK_BUILD__ !== 'undefined' && __NOVALIST_FORK_BUILD__
    ? 'novalist-fork'
    : 'novalist'
