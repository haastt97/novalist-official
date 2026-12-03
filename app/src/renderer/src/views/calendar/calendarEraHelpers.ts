export function nextUniqueEraStartYear(eras: readonly { startYear: number }[]): number {
  if (eras.length === 0) return 0
  const used = new Set(eras.map((e) => e.startYear))
  let candidate = Math.max(...eras.map((e) => e.startYear)) + 1
  while (used.has(candidate)) candidate++
  return candidate
}

export function duplicateEraStartYears(eras: readonly { startYear: number }[]): Set<number> {
  const seen = new Set<number>()
  const duplicates = new Set<number>()
  for (const era of eras) {
    if (seen.has(era.startYear)) duplicates.add(era.startYear)
    else seen.add(era.startYear)
  }
  return duplicates
}
