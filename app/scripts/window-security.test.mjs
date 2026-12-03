import test from 'node:test'
import assert from 'node:assert/strict'
import { mkdtempSync, mkdirSync, writeFileSync, symlinkSync, rmSync } from 'node:fs'
import { join } from 'node:path'
import { tmpdir } from 'node:os'
import {
  isAllowedAppNavigation,
  isAllowedExternalUrl,
  isDangerousExecutablePath,
  resolveAllowedLocalPath,
  resolveContainedFile,
  safeDecodeUriPath
} from '../src/main/window-security.ts'

test('isAllowedExternalUrl permits only http and https URLs', () => {
  assert.equal(isAllowedExternalUrl('https://novalist.app/docs'), true)
  assert.equal(isAllowedExternalUrl('http://example.com'), true)
  assert.equal(isAllowedExternalUrl('file:///C:/Windows/System32/calc.exe'), false)
  assert.equal(isAllowedExternalUrl('javascript:alert(1)'), false)
  assert.equal(isAllowedExternalUrl('ms-msdt:/id'), false)
  assert.equal(isAllowedExternalUrl('ftp://example.com/file'), false)
  assert.equal(isAllowedExternalUrl('not-a-url'), false)
})

test('isAllowedAppNavigation confines top-level navigation to renderer origin', () => {
  const renderer = 'file:///app/out/renderer/'
  assert.equal(isAllowedAppNavigation('file:///app/out/renderer/index.html', renderer), true)
  assert.equal(isAllowedAppNavigation('file:///app/out/renderer/index.html?sceneNotes=1', renderer), true)
  assert.equal(isAllowedAppNavigation('https://attacker.example/pwn.html', renderer), false)
  assert.equal(isAllowedAppNavigation('file:///C:/Windows/System32/calc.exe', renderer), false)
  assert.equal(
    isAllowedAppNavigation('http://localhost:5173/?pane=1', renderer, 'http://localhost:5173'),
    true
  )
  assert.equal(
    isAllowedAppNavigation('http://evil.example/?pane=1', renderer, 'http://localhost:5173'),
    false
  )
})

test('safeDecodeUriPath rejects malformed percent-encoding without throwing', () => {
  assert.equal(safeDecodeUriPath('/Images/cover%201.png'), '/Images/cover 1.png')
  assert.equal(safeDecodeUriPath('/Images/%E0%A4%A'), null)
})

test('isDangerousExecutablePath blocks executables and scripts', () => {
  assert.equal(isDangerousExecutablePath('C:\\foo\\calc.exe'), true)
  assert.equal(isDangerousExecutablePath('/tmp/run.sh'), true)
  assert.equal(isDangerousExecutablePath('/tmp/script.ps1'), true)
  assert.equal(isDangerousExecutablePath('/tmp/note.pdf'), false)
  assert.equal(isDangerousExecutablePath('/tmp/photo.png'), false)
})

test('resolveContainedFile blocks traversal and symlink escapes', () => {
  const base = mkdtempSync(join(tmpdir(), 'nl-sec-'))
  try {
    const project = join(base, 'project')
    const outside = join(base, 'outside')
    mkdirSync(join(project, 'Images'), { recursive: true })
    mkdirSync(outside, { recursive: true })
    const okFile = join(project, 'Images', 'a.png')
    const secretFile = join(outside, 'secret.txt')
    writeFileSync(okFile, 'png')
    writeFileSync(secretFile, 'secret')

    const ok = resolveContainedFile(project, '/Images/a.png')
    assert.equal(ok.ok, true)

    const trav = resolveContainedFile(project, '/../outside/secret.txt')
    assert.equal(trav.ok, false)
    if (!trav.ok) assert.equal(trav.status, 403)

    const missing = resolveContainedFile(project, '/Images/missing.png')
    assert.equal(missing.ok, false)
    if (!missing.ok) assert.equal(missing.status, 404)

    const linkPath = join(project, 'Images', 'leak.txt')
    let symlinkCreated = false
    try {
      symlinkSync(secretFile, linkPath)
      symlinkCreated = true
    } catch {
      // Symlink creation may require Developer Mode on Windows; skip only the symlink check if unavailable.
    }
    if (symlinkCreated) {
      const escaped = resolveContainedFile(project, '/Images/leak.txt')
      assert.equal(escaped.ok, false)
      if (!escaped.ok) assert.equal(escaped.status, 403)
    }
  } finally {
    rmSync(base, { recursive: true, force: true })
  }
})

test('resolveAllowedLocalPath blocks arbitrary absolute paths and executables while allowing project & app data', () => {
  const base = mkdtempSync(join(tmpdir(), 'nl-ext-'))
  try {
    const project = join(base, 'project')
    const appData = join(base, 'userdata')
    const outside = join(base, 'outside')
    mkdirSync(join(project, 'Attachments'), { recursive: true })
    mkdirSync(join(appData, 'logs'), { recursive: true })
    mkdirSync(outside, { recursive: true })

    const pdf = join(project, 'Attachments', 'doc.pdf')
    const exe = join(project, 'Attachments', 'payload.exe')
    const log = join(appData, 'logs', 'novalist.log')
    const externalExe = join(outside, 'calc.exe')
    writeFileSync(pdf, 'pdf')
    writeFileSync(exe, 'mz')
    writeFileSync(log, 'log')
    writeFileSync(externalExe, 'mz')

    assert.ok(resolveAllowedLocalPath('Attachments/doc.pdf', project, [appData]))
    assert.ok(resolveAllowedLocalPath(log, project, [appData]))
    assert.ok(resolveAllowedLocalPath(join(appData, 'logs'), project, [appData]))
    assert.equal(resolveAllowedLocalPath(externalExe, project, [appData]), null)
    assert.equal(resolveAllowedLocalPath('Attachments/payload.exe', project, [appData]), null)
    assert.ok(resolveAllowedLocalPath('Attachments/payload.exe', project, [appData], { allowExecutables: true }))
  } finally {
    rmSync(base, { recursive: true, force: true })
  }
})
