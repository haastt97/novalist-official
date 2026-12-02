declare const __NOVALIST_STEAM_BUILD__: boolean
declare const __NOVALIST_FORK_BUILD__: boolean

export const isForkBuild = __NOVALIST_FORK_BUILD__

export const selfUpdateDisabled =
  __NOVALIST_STEAM_BUILD__ ||
  isForkBuild ||
  (process as NodeJS.Process & { mas?: boolean }).mas === true ||
  process.env.NOVALIST_DISABLE_SELF_UPDATE === '1'
