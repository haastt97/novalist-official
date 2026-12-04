type FolderTargets = Record<string, string>

export function inheritedTarget(path: string, rules: FolderTargets): string | undefined {
  let slash = path.lastIndexOf('/')
  while (slash >= 0) {
    path = path.slice(0, slash)
    if (Object.hasOwn(rules, path) && rules[path]) return rules[path]
    slash = path.lastIndexOf('/')
  }
  return undefined
}

export function folderImportAssignments(suggestions: FolderTargets, choices: FolderTargets) {
  const overrides = Object.fromEntries(Object.entries(choices).filter(([path, target]) => path && target))
  const directTargets = Object.fromEntries(Object.entries(suggestions).filter(([path]) =>
    !Object.hasOwn(choices, path) && !inheritedTarget(path, overrides)))
  if (choices['']) directTargets[''] = choices['']
  return { overrides, directTargets }
}
