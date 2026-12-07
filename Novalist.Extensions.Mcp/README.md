# Novalist MCP

An optional desktop extension for connecting an MCP client to the open manuscript and Timeline. It requires a direct desktop build that implements the SDK's `IExtensionAutomationService`. Compatibility with a host is checked when the extension loads.

## Build and install

Run `dotnet build Novalist.Extensions.Mcp/Novalist.Extensions.Mcp.csproj -c Release` from the repository root. In Novalist, go to **Extensions → Installed → Install from Folder** and select `Novalist.Extensions.Mcp/bin/Release/net10.0`. To distribute an installable package, zip the Release output with `extension.json` at the archive root and name it `com.novalist.fork.mcp.zip`.

Open a book draft, choose **Local MCP client** under **Collaborate → Connection type** to open the setup panel. You can also open **MCP Connection** from **Plan → From extensions**. Turn on sharing and copy the client configuration. The server binds to loopback and generates a fresh bearer token when sharing starts. Keep the token private. Closing or switching the project, book or draft, or disabling the extension, ends the session.

## Tool access

- A new session can list chapters and shareable scenes and read saved prose and eligible scene-scoped Codex context.
- **Allow scene text edits** grants exact, revision-checked replacements in saved scenes. Novalist creates a snapshot before editing.
- **Planning access** grants read access to the project's manual timeline, the open book's premise and plotlines, and timeline CSV export. **Read planning data and edit timelines** also grants track and event changes, templates, and CSV import. Timeline edits require the current revision.

Refresh the client's tool list after changing access. Refresh the timeline before retrying an edit after a stale revision or a timeout.
