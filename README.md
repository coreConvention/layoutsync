# LayoutSync

LayoutSync keeps a `layouts/` directory of JSON files (layouts, sections, menus, manifests, seed entities, and so on) in sync with RavenDB, and edits each layout's `layout-manifest.json` (its route configuration and its section registry) without hand-editing the file.

It ships two programs:

- **`layoutsync`**: a command-line tool that syncs files to the database, validates them, and edits manifests.
- **`layoutsync-mcp`**: an [MCP](https://modelcontextprotocol.io) server that exposes the manifest read and edit operations as tools for AI agents such as Claude Code.

## Projects

| Project | What it is |
|---|---|
| `LayoutSync.Core` | Class library: sync, validation, and manifest-mutation services shared by both programs. |
| `LayoutSync` | The `layoutsync` CLI (System.CommandLine). |
| `LayoutSync.Mcp` | The `layoutsync-mcp` MCP server (stdio transport). |
| `LayoutSync.Tests` | xUnit test suite. |

## Build, test, publish

Requires the .NET 10 SDK.

```bash
dotnet test LayoutSync.sln
```

For local use, publish both programs into `release/` (gitignored) and put that directory on your `PATH`. Use the publish script (PowerShell 7.4 or later):

```bash
pwsh scripts/publish-release.ps1
```

Do not run `dotnet publish -o release` directly. Every session that started `layoutsync-mcp` keeps its files open, and Windows refuses to overwrite a file in use, so a direct publish fails partway and can leave `release/` with a mix of old and new files. The script builds both programs into a temporary folder and replaces only the files that changed: it moves each old copy into `release/.replaced-<timestamp>/` (Windows allows moving a file in use), copies the new one in, and puts the old files back if any step fails or you press Ctrl+C. If a run is killed outright, it leaves `release/.publish-incomplete`, and the next run compares every file instead of trusting `--version`, which repairs `release/`. It always publishes into the main checkout's `release/`, also when run from a worktree.

- `-WhatIf` builds and lists the files that would change, without touching `release/`.
- `-Version 1.2.5` stamps a version for a build of a release tag, so `layoutsync --version` reads `1.2.5+<commit>`. Without it the version is `1.0.0+<commit>`.
- Only one publish runs at a time: a second run is refused while `release/.publish.lock` is held.
- A run skips the swap when `release/` already reports the same version and commit as its build. `-Force` swaps anyway, for example to install uncommitted changes.
- `.replaced-*` folders can be deleted once the sessions that loaded the old files have exited. Each run deletes the ones no running session still uses.

The script does not create the short command names, so add two one-line wrappers to `release/` once. On Windows: `layoutsync.cmd` containing `@"%~dp0LayoutSync.exe" %*`, and `layoutsync-mcp.cmd` containing `@"%~dp0LayoutSync.Mcp.exe" %*`. On macOS or Linux, use symlinks or equivalent shell scripts. The `.mcp.json` example below runs the server by the name `layoutsync-mcp`. A running MCP server keeps using the binary it started with, so restart your MCP client after republishing.

Pushing a `v*` tag publishes a framework-dependent CLI tarball as a GitHub Release, for CI consumers (see `.github/workflows/release.yml`).

## CLI

Run `layoutsync --help` (and `layoutsync manifest --help`, then `--help` on any manifest subcommand) for the full option list. Common invocations:

```bash
layoutsync --sync-once --preserve-ids        # sync every layout once, then exit
layoutsync --layout dirt-life                # sync one layout, then keep watching and re-sync on every change
layoutsync manifest set-route /events --layout dirt-life --structural-section full-width-layout --dry-run
layoutsync manifest remove-route /messages/group-chats --layout dirt-life --dry-run
layoutsync manifest rename-section full-width-layout dirt-life-full-width-layout --layout dirt-life --dry-run
```

In Git Bash on Windows, a route argument such as `/events` is rewritten into a filesystem path before LayoutSync sees it. Write it as `//events`, set `MSYS_NO_PATHCONV=1`, or use PowerShell.

When `--layouts-path` is omitted, the CLI looks for a `layouts/` directory in the current directory and then in each parent directory, so running it from inside a checkout targets that checkout. `--json` on the `manifest` subcommands prints the same envelope the MCP mutation tools return (see [Responses](#responses)).

Exit codes:

| Code | Meaning |
|---|---|
| `0` | Success. |
| `1` | Error: bad configuration or input, an I/O failure, or a rejected manifest change. |
| `2` | `--strict` was set and the sync flagged a problem: a validator warning, a duplicate identifier, a document collision (two files that resolve to the same stored document), a [pinned id mismatch](#pinned-ids), or a write-policy file the API gave [no verdict on](#checking-write-policies). For `remove-route` and the section-registry subcommands, any warning counts. |
| `3` | Refused to write to a non-local RavenDB server. Pass `--allow-remote-sync` if you mean it. `--clean-records` is refused against a non-local server even then (see [Resetting a layout's records](#resetting-a-layouts-records)). |
| `4` | Refused because the current directory is inside a git worktree but the layouts path points outside that worktree. Pass `--allow-cross-worktree-sync` if you mean it. LayoutSync asks git whether the directory is in a linked worktree, so the worktree can live anywhere; when git is not installed or cannot answer, it recognizes only directories under `.claude/worktrees/<name>/`. |
| `5` | `--sync-once` finished, but one or more documents failed to sync: a layout file could not be read or parsed, the API [refused a write-policy file](#checking-write-policies), writing its document to RavenDB failed, or `--clean` could not delete an orphan (the orphan stays in the database, and the next `--clean` tries again). `--clean` deletes nothing from a collection that has an unreadable file. Returned with or without `--strict` (and under `--dry-run`, for unreadable files and refused write policies), and takes precedence over `2`. |

### Checking write policies

LayoutSync writes straight to RavenDB, so a write policy the API would refuse used to be stored with no error and then grant nothing. Before it syncs a `<layout>/write-policies/*.json` file, LayoutSync now sends the document it is about to store, layout id and resolved dates included, to the API's check call (`POST /api/write-policy-check`), which runs the API's own validator and stores nothing. This happens in `--dry-run` and in watch mode too (watch mode logs a refusal and keeps running; like every failure there, it does not change the exit code). `--validate-only` does not ask the API.

```bash
layoutsync --sync-once --preserve-ids --dry-run --api-url https://api.example.com
```

`--api-url` (or `SyncOptions:ApiUrl`) is the address of the API that serves the target database: scheme, host and port only, anything else exits `1`. The setting is used only while the run syncs the database in the settings: when `--raven-url` or `--database` names another one, pass `--api-url` as well. With no address, LayoutSync asks `http://localhost:7071` when the target is the default local database (`coreConvention` on `localhost:8080`), and nobody otherwise. It does not guess for any other database, because another API may be a different version with different rules.

| The API says | What happens |
|---|---|
| Valid | The file is synced. The summary adds `Write policies: <n> checked by <address> and accepted`. |
| Refused | The file is not synced (a stored document keeps its content), an error names the file and gives the API's messages, and a `--sync-once` run exits `5`. This applies to a file whose document is already stored unchanged, too. While any file is refused, `--clean` deletes no stored write policy. |
| No verdict | The file is not held back, and a warning says `<n> write-policy file(s) were NOT checked`, why, and which. The exit code does not change, unless `--strict` is set: then it is `2`. |

"No verdict" is anything that is not the check's own answer: no known address, an API that cannot be reached or does not have the call yet, a sign-in page, a server error. A busy or restarting API (`429`, `502`, `503`, `504`, a dropped connection) is asked up to three times, waiting as long as its `Retry-After` says (at most 70 seconds). An API that stays busy (`429`, `502`, `503`) is then asked once about each remaining file of that run, without waiting. Once an API turns out to be unavailable, the rest of that run is reported as not checked without asking again.

### Updating without creating

`--update-only` updates documents that are already stored and never creates one:

```bash
layoutsync --sync-once --preserve-ids --update-only
```

A file with no stored document is skipped, and its path is logged on a line of its own, `Skipped (update-only, no document): <path>` (`Would skip (update-only, no document): <path>` under `--dry-run`, never `Would CREATE`). The summary adds a line counting the skipped files, `Update-only: <n> file(s) skipped ...`, and leaves the `[check]` line as it is. A skip is not a failure, so it does not change the exit code. Everything else is unchanged: unchanged documents are not rewritten, changed ones are replaced in place, and validators, pinned id mismatches and `--strict` work as usual. The decision is made on the same lookup the write follows, so a document deleted after an earlier dry run is not created again. Cannot be combined with `--clean` (exit `1`).

### Resetting a layout's records

`--clean` deletes orphans (stored documents with no local file) from the static collections only. It never deletes entities or identities, because those are user data. To reset a **test** database so that one layout's records match its tree exactly, add `--clean-records`:

```bash
layoutsync --sync-once --preserve-ids --clean --clean-records --layout __conformance__
```

On top of the scoped clean, this deletes every entity and identity that belongs only to that layout and that no local file declares: records left by an earlier tree, and records an app created at runtime. A record belongs only to the layout when every layout it names in `layoutId`, `primaryLayoutId` and `layoutIds` is that layout, so an identity that is also a member of another layout is kept. A record counts as declared when its id or its `identifier` matches a local file. A record whose layout fields have an unexpected shape (a `layoutIds` that is not an array of strings, for example) is kept and reported. Each delete is made against the version the query read, so a record that changes in between, such as an identity that joins another layout, is not deleted.

Guards: it needs `--clean`, `--layout` and `--sync-once` (exit `1` otherwise, so watch mode never deletes records an app creates between file saves), and it runs only against a local RavenDB, even with `--allow-remote-sync` (exit `3`). `--dry-run` lists what it would delete. `--exclude-collection entities` or `identities` leaves that collection alone. If any file cannot be read, the record clean is skipped, since that file may declare a record. A failed delete or query is a failed result (exit `5`).

### Removing a route

`remove-route <route>` deletes one entry from `routeConfigs`. It takes the same options as `set-route` (`--layout`, `--layouts-path`, `--dry-run`, `--json`, `--strict`, `--allow-cross-worktree-sync`). It refuses a route that is not there and suggests the closest route keys. The sections the route used stay declared in `entities.sections`. Each one that no remaining route references is reported as a warning: if nothing else in the manifest names it, you can retire it with `remove-section`, and if another field still names it (for example `routing.notFoundSection`), the warning lists that field. With `--strict`, any such warning makes the exit code `2`, though the route is still removed.

### Manifest formatting

Every `manifest` subcommand rewrites only the values it changes; every other byte of `layout-manifest.json` stays as it was, so a block written on one line (for example a `themes.set` array of one-line objects) stays on one line. New values are written like their surroundings: on one line inside a one-line block or after a one-line sibling, otherwise expanded at the indentation around them. A UTF-8 BOM and the line ending (CRLF or LF) are kept. If the result would not read back as exactly the intended manifest, nothing is written and the command fails. It also fails, writing nothing, when the file changed on disk after the command read it (another session's manifest command, an editor save), so that change is never silently undone; run the command again.

### Pinned ids

A file can pin its document's id by declaring `@metadata.@id`, so that other documents can reference it by a fixed id. With `--preserve-ids`, a document is created under its pinned id; without the flag, or without a pin, it gets a generated one.

A pin applies only when the document is **created**. A document that already exists is found by its `identifier` and updated in place, so it keeps the id it has. If you add a pin to a file whose document is already in the database, or change an existing pin, no document ends up with the pinned id, and anything that references it finds nothing.

The sync reports this as a `Pinned id mismatch` warning that names the file, the pinned id, and the stored id. It is reported under `--dry-run` too, and `--strict` turns it into exit code `2`. To fix it, either change the pin (and whatever references it) to the stored id, or delete the stored document so the next `--preserve-ids` sync creates it under the pinned id. Identities are looked up by their id, so they are never affected.

### Section registry

`entities.sections` lists the sections a layout declares, and `set-route` accepts only identifiers declared there. Four subcommands change the list. They take the same options as `set-route` (`--layout`, `--layouts-path`, `--dry-run`, `--json`, `--strict`, `--allow-cross-worktree-sync`):

```bash
layoutsync manifest add-section events-page-header --layout dirt-life --description "Events header"
layoutsync manifest update-section events-page-header --layout dirt-life --description "Events header with filters" --dry-run
layoutsync manifest rename-section full-width-layout cream-pi-full-width-layout --layout cream-pi --dry-run
layoutsync manifest remove-section old-hero --layout dirt-life
```

- **`add-section`** appends an entry. `--type` defaults to `ui-schema-section`, and `--file` defaults to `sections/<identifier>.json`, relative to the layout directory. It refuses an identifier that is already declared. It warns, but still adds the entry, when the section file is missing or declares a different `identifier`.
- **`update-section`** changes an existing entry's `--description`, `--file` and/or `--type` (give at least one). The entry keeps its position and every other key. Only the changed values are rewritten in the file (a key the entry lacked is added after its last key, in the entry's own spacing), so the rest of the manifest keeps its formatting, compact one-line blocks included. It refuses an undeclared identifier, and warns when a new `--file` is missing or declares a different `identifier`. If the file changed on disk while the update ran, it refuses rather than write.
- **`rename-section`** changes three things in one step:
  - the entry's `identifier`;
  - every field in the manifest that references the section, all in a single write;
  - the section file's own top-level `identifier`, which is the name the sync gives the document.

  Only that one value in the section file changes. The rest of the file stays byte-for-byte, and the file keeps its name. `--manifest-only` leaves the section file alone and reports the mismatch as a warning.
- **`remove-section`** refuses while any field still references the section, and lists those fields. `--force` removes the entry anyway and reports each reference it leaves dangling as a warning. The section file is not deleted, so the sync keeps syncing it until you delete it.

A rename changes both files or neither:

- If the section file can't be updated (unreadable, not valid JSON, or declaring a different identifier), the rename refuses before writing anything. Fix the file, or use `--manifest-only`.
- A missing section file doesn't block the rename, because there is nothing to update. It is reported as a warning.
- If writing the section file fails, the manifest is put back.
- If even putting the manifest back fails, the command exits `1`. The error names the file that changed and says how to finish or undo the rename.

**What counts as a reference:** any string value outside `entities.sections` whose field name contains `section` and whose value is the identifier. That covers every field the layouts use today:

| Field | Used for |
|---|---|
| `routeConfigs.<route>.structuralSection` | a route's page structure |
| `routeConfigs.<route>.patches[].sectionIdentifiers[]` | the sections filling a route's slots |
| `routing.notFoundSection` | the section a 404 renders |
| `onboarding.structuralSection`, `onboarding.formSection` | onboarding |
| `authoring.targetSection`, `authoring.editableSections[]` | in-app authoring |

A new field that follows the same naming convention is covered automatically. If the identifier turns up in a field that doesn't follow it, rename and remove leave that value alone and warn, naming where it is.

References are reported as [JSON Pointers](https://www.rfc-editor.org/rfc/rfc6901), with `/` inside a route key written as `~1`. For example, `/routeConfigs/~1events~1list/structuralSection` is the `structuralSection` of the `/events/list` route.

## MCP server

### Configuration

Register the server in your MCP client. For Claude Code, add it to the project's `.mcp.json`:

```json
{
  "mcpServers": {
    "layoutsync": {
      "command": "layoutsync-mcp",
      "env": { "LAYOUTSYNC_LAYOUTS_PATH": "layouts" }
    }
  }
}
```

`LAYOUTSYNC_LAYOUTS_PATH` is required and sets the server's **default** `layouts/` directory. A relative value is resolved against the directory the client starts the server in; for Claude Code, that is the directory the session started in. The server refuses to start if the directory does not exist.

### Tools

| Tool | Reads or writes | Use it to |
|---|---|---|
| `manifest_list_sections` | reads | List the valid section identifiers (pick from these to avoid typos). |
| `manifest_list_routes` | reads | List every route with its structural section and filled slots. |
| `manifest_get_route` | reads | Get one route's full configuration. |
| `manifest_set_route` | writes | Create or change one route. Supports `dryRun`. |
| `manifest_remove_route` | writes | Remove one route (same as `remove-route`). Refuses a route that does not exist, and warns about each section no remaining route uses. Supports `dryRun`. |
| `manifest_apply_batch` | writes | Apply several route patches, either all-or-nothing (`onError: "abort"`) or skipping invalid ones (`onError: "skip"`). Supports `dryRun`. |
| `manifest_add_section` | writes | Declare a section in `entities.sections` (same as `add-section`). Supports `dryRun`. |
| `manifest_update_section` | writes | Change a declared section's `description`, `file` and/or `type` in place, keeping its position and the rest of the manifest's formatting (same as `update-section`). Supports `dryRun`. |
| `manifest_rename_section` | writes | Rename a section everywhere in the manifest, and in its section file unless `manifestOnly: true` (same as `rename-section`). Supports `dryRun`. |
| `manifest_remove_section` | writes | Remove a section. Refuses while it is referenced, unless `force: true` (same as `remove-section`). Supports `dryRun`. |

Every tool takes a `layoutId` and an optional `layoutsPath` (next section). Run a write with `dryRun: true` first: it returns the full before/after diff without touching the file.

### Working in more than one git worktree

The server chooses its default `layouts/` directory once, when it starts. If your session then edits a **different** git worktree (for example, it started in one checkout and created a new worktree for a fix), the default still points at the first checkout. Without further information the tools would read that checkout's manifests and write your changes into it, while the worktree you are actually editing never gets them.

The server cannot see which checkout you are editing, so the tools handle this in four ways:

1. **`layoutsPath` names the checkout.** Every tool accepts an optional `layoutsPath`. Pass it on every call whenever you edit a checkout other than the one the server was started in. It accepts either the checkout's `layouts/` directory or the checkout (worktree) root that contains `layouts/`. It must be an absolute path (on Windows, include the drive letter). A relative path is rejected, because it would be resolved against the server's start directory, which is the very default you are trying to override. The path is used exactly as given: the server does not search parent directories. Worktrees often live inside the primary checkout (`<primary>/.claude/worktrees/<name>`), so searching upward from a worktree with no `layouts/` of its own would silently land on the primary checkout's `layouts/`.
2. **Every response shows its target.** Each response includes `manifestPath`, the exact file that was read or written. Error messages include the path too.
3. **Writes without `layoutsPath` are flagged.** The write tools still run without `layoutsPath`, but they add a warning to `warnings` that names the file they used. If you dry-run first, you see that warning before anything is written. The tools warn instead of refusing because a refusal would also block the normal case, a session editing the checkout it started in, and would make `layoutsPath` required in practice.
4. **The default is announced up front.** During the MCP handshake the server sends instructions that state its default `layouts/` path. Claude Code shows these to the model, so an agent can compare the default with the checkout it is editing before its first call.

Example: a dry-run edit aimed at a worktree:

```json
{
  "layoutId": "dirt-life",
  "route": "/events/my-rsvps",
  "mainSections": ["my-rsvps-list"],
  "dryRun": true,
  "layoutsPath": "/src/app/.claude/worktrees/my-fix"
}
```

### Responses

The write tools return the same JSON envelope as the CLI's `--json` output:

```json
{
  "command": "manifest set-route",
  "layoutId": "dirt-life",
  "manifestPath": "/src/app/.claude/worktrees/my-fix/layouts/dirt-life/manifests/layout-manifest.json",
  "dryRun": true,
  "success": true,
  "changes": [
    {
      "route": "/events/my-rsvps",
      "status": "applied",
      "before": { "structuralSection": "sidebar-layout", "patches": [] },
      "after": {
        "structuralSection": "sidebar-layout",
        "patches": [ { "targetElementId": "main", "sectionIdentifiers": ["my-rsvps-list"] } ]
      },
      "patch": [
        { "op": "replace", "path": "/patches", "value": [ { "targetElementId": "main", "sectionIdentifiers": ["my-rsvps-list"] } ] }
      ],
      "error": null
    }
  ],
  "warnings": [],
  "errors": []
}
```

- `changes[].status` is `applied`, `skipped` (invalid, with `onError: "skip"`), or `aborted` (the batch was rejected).
- `before` and `after` are the route's configuration before and after the change, and `patch` is an RFC 6902 JSON Patch between them.
- `manifest remove-route` returns the same frame with one change: `after` is `null`, and `patch` is a single `remove` whose path starts at the manifest root (`/routeConfigs/~1messages~1group-chats`), because the route itself is what goes. A refused removal has no changes and one entry in `errors`.

The section tools, and the section subcommands with `--json`, return the same frame with section-specific fields:

```json
{
  "command": "manifest rename-section",
  "layoutId": "cream-pi",
  "manifestPath": "/src/app/layouts/cream-pi/manifests/layout-manifest.json",
  "dryRun": true,
  "success": true,
  "identifier": "full-width-layout",
  "newIdentifier": "cream-pi-full-width-layout",
  "before": { "identifier": "full-width-layout", "type": "ui-schema-section", "file": "sections/full-width-layout.json" },
  "after": { "identifier": "cream-pi-full-width-layout", "type": "ui-schema-section", "file": "sections/full-width-layout.json" },
  "patch": [
    { "op": "replace", "path": "/entities/sections/0/identifier", "value": "cream-pi-full-width-layout" },
    { "op": "replace", "path": "/routeConfigs/~1/structuralSection", "value": "cream-pi-full-width-layout" }
  ],
  "references": ["/routeConfigs/~1/structuralSection"],
  "filesChanged": [
    "/src/app/layouts/cream-pi/manifests/layout-manifest.json",
    "/src/app/layouts/cream-pi/sections/full-width-layout.json"
  ],
  "warnings": [],
  "errors": []
}
```

- `before` and `after` are the `entities.sections` entry, and are `null` on the side where it does not exist.
- `patch` is an RFC 6902 JSON Patch against the whole manifest. It is `null` when the change was refused and nothing was written.
- `references` lists the fields that named the section. A rename rewrote them; a remove is blocked by them, or leaves them dangling with `force`; an add resolves them.
- `filesChanged` lists every file written, including a rewritten section file. With `dryRun`, it lists the files that would be written.

The read tools return `layoutId`, `manifestPath`, and their own payload (`routes`, `sections`, or `route` / `found` / `config`). When a manifest cannot be found or parsed, a read tool returns an MCP tool error whose message names the path it tried.
