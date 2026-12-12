# Novalist MCP

An optional desktop extension for connecting an MCP client to the open manuscript and Timeline. Version 0.2.0 requires a direct desktop build with the SDK's `IExtensionAutomationService` and manuscript proposal support. Compatibility with a host is checked when the extension loads.

## Build and install

Run `dotnet build Novalist.Extensions.Mcp/Novalist.Extensions.Mcp.csproj -c Release` from the repository root. In Novalist, go to **Extensions → Installed → Install from Folder** and select `Novalist.Extensions.Mcp/bin/Release/net10.0`. To distribute an installable package, zip the Release output with `extension.json` at the archive root and name it `com.novalist.fork.mcp.zip`.

Open a book draft, choose **Local MCP client** under **Collaborate → Connection type** to open the setup panel. You can also open **MCP Connection** from **Plan → From extensions**. Turn on sharing and copy the client configuration. The server binds to loopback and generates a fresh bearer token when sharing starts. Keep the token private. Closing or switching the project, book or draft, or disabling the extension, ends the session.

## Tool access

- A new session can list chapters and shareable scenes and read saved prose and eligible scene-scoped Codex context.
- **Propose only** enables `propose_scene_edits`. The author reviews each change in the [Inbox](../docs/manual/22-context-sidebar.md#mcp-proposals).
- **Allow scene text edits** enables `replace_scene_text` for direct, revision-checked replacements in saved scenes. Each change is saved without individual review. Novalist creates a snapshot before editing.
- **Planning access** grants read access to the project's manual timeline, the open book's premise and plotlines, and timeline CSV export. **Read planning data and edit timelines** also grants track and event changes, templates, and CSV import. Timeline edits require the current revision.

Scene proposals and direct edits are mutually exclusive. Each new session starts read-only. Refresh the client's tool list after changing access. Refresh the timeline before retrying an edit after a stale revision or a timeout.

## Sending proposals

Read each saved scene with `read_scene`. Call `propose_scene_edits` with an `edits` array containing 1–20 replacements. Each item needs the following fields.

- `chapterId`, `sceneId` and `sceneRevision` identify the saved scene you read.
- `originalText` must appear exactly once. An empty string can start a blank scene.
- `replacementText` supplies the new text. An empty string deletes the passage.
- `reason` describes the change in up to 500 characters.

Both text fields must be single lines of up to 4,000 characters. Use distinct, non-overlapping passages. A stale revision, an unsaved scene or an invalid replacement rejects the whole batch. A successful response includes a `batchId` and the number of `pending` items submitted. The Inbox holds up to 100 pending proposals.

The client cannot approve a proposal. Pending changes stay in memory, outside the draft, word counts and exports. Only the author can accept, revise or reject the wording in the Inbox. Each acceptance rechecks the scene and takes a snapshot before saving. Changes to that scene outside the batch invalidate the old revision. Read it again before resubmitting.

Stopping sharing leaves proposals available to the author in the same draft. Switching drafts or books, closing the project or quitting Novalist clears them.
