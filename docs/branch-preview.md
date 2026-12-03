# Testing a desktop preview build

The quickest way to get a build is the **Test builds** comment on the pull
request: it links the download for each computer, built from the newest commit.
You must be signed in to GitHub. Artifacts expire after 14 days.

The same builds are in GitHub Actions: open [Desktop previews](https://github.com/Novalist-Project/novalist-official/actions/workflows/desktop-preview.yml),
select a run for the pull request or branch, and under **Artifacts** download
the `novalist-preview-...` artifact for your computer.

Extract the downloaded artifact ZIP. It contains the application package,
`BUILD.txt` identifying the branch, commit, and version, and these instructions.
The application bundles its runtime; Node.js and .NET do not need to be installed.

| Computer | Package | Launch |
| --- | --- | --- |
| Windows x64 | `novalist-preview-windows-x64.zip` | Extract this inner ZIP completely, then open `Novalist.exe`. No installer is needed. |
| macOS Intel | `novalist-preview-macos-x64.dmg` | Open the DMG, copy Novalist into a separate test folder, then open it there. |
| macOS Apple Silicon | `novalist-preview-macos-arm64.dmg` | Open the DMG, copy Novalist into a separate test folder, then open it there. |
| Linux x64 | `novalist-preview-linux-x86_64.AppImage` | Run `chmod +x novalist-preview-linux-x86_64.AppImage`, then `./novalist-preview-linux-x86_64.AppImage`. |

Quit your installed Novalist before launching the preview. These builds share
its settings and cannot run alongside it. Keep the macOS preview in a separate
folder so it does not replace the installed application. Windows previews are
unsigned. macOS signing and notarization use the repository's Developer ID
credentials when configured; unsigned macOS builds may be blocked by Gatekeeper.

Use a dummy project or a disposable copy of a backed-up project. Include the
commit from `BUILD.txt`, your OS, and reproduction steps when reporting issues
on the pull request or issue tracker.

Maintainers: pull requests touching desktop sources build previews automatically,
and the workflow can also be dispatched for any branch. Each successful packaging
job uploads its own artifact, even if another platform fails. These builds are
not published as GitHub releases or sent to app stores.
