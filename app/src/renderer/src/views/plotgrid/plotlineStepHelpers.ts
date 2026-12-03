export function createUniqueStepId(existingIds: readonly string[]): string {
  const taken = new Set(existingIds)
  let base =
    typeof crypto !== 'undefined' && typeof crypto.randomUUID === 'function'
      ? `step-${crypto.randomUUID()}`
      : `step-${Date.now()}-${Math.random().toString(36).slice(2, 10)}`
  let candidate = base
  let suffix = 1
  while (taken.has(candidate)) {
    candidate = `${base}-${suffix++}`
  }
  return candidate
}
