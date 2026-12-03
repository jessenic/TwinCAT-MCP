# Safety model

This server can read TwinCAT PLC project source, read/write live runtime variables and
state, and drive the XAE Shell's build/automation interface — including operations that
can disrupt a running physical system. Every operation that *changes* anything funnels
through one chokepoint, `TwinCatMcp.Safety.SafetyGate`, before it touches disk, the ADS
runtime, or the XAE Shell.

The model deliberately stays to three independent on/off toggles, changeable live. There
is no master "SafeMode" switch and no allow-lists — those added friction without buying
much, and settings are meant to be flipped mid-session, not edited in a config file.

Read/browse/search tools (`list_plc_objects`, `read_pou_source`, `search_plc_source`,
`get_project_structure`, `read_symbol`, `browse_symbols`, `describe_type`, `get_plc_state`,
`get_project_status`, `get_build_errors`, `list_hardware_configurations`, ...) are **never**
gated — they remain fully available regardless of the toggles.

## Configuration (`Safety` section)

Seed the defaults from `appsettings.json` or environment variables (`Safety__AllowAdsWrites=true`,
...), then change them live with the `set_safety_toggles` tool (see below).

| Option | Default | Effect |
|---|---|---|
| `AllowAdsWrites` | `false` | Allows `write_symbol` / `write_symbols_batch` — writing live PLC variable values via ADS. Also required to lift the TwinCAT HMI preview write guard (`allowPreviewWrites=true`, see [TwinCAT HMI](#twincat-hmi-te2000)). |
| `AllowDownloads` | `false` | Allows `activate_configuration` and `set_plc_boot_project` — configuration activation and writing/activating PLC boot projects on the selected target. |
| `AllowRuntimeStateChanges` | `false` | Allows `set_plc_state` (Run/Stop/Reset/Config) and `restart_twincat` (cold runtime restart). |

Everything else mutating is **not gated** by this policy: file-based source edits
(`write_pou_declaration` / `write_pou_implementation`), `write_plc_object_*`,
`edit_plc_object`, `edit_plc_network_elements`, `edit_cfc_elements`, `edit_sfc_chart`, `build_project`, `clean_project`, `save_project`, `create_plc_object`,
`delete_plc_object`, `import_plc_object`, `export_plc_object`. Those are the tools the
server exists to provide (especially source edits) — gating them would defeat the purpose.
They are still **recorded** to the audit log.

What the PLC code tools do beyond the change itself:

- `create_plc_object`, `write_plc_object_*`, `edit_plc_object_network`,
  `edit_plc_network_elements`, `edit_cfc_elements` and `edit_sfc_chart` save the file
  of the object they touch (only that file's documents), so the change is on disk at
  once and unsaved edits a user made to the same file in XAE are saved with it. Each
  write is read back and reported as failed when the object does not hold the text.
- `edit_plc_object` does the same for a declaration and an implementation together. With
  `verify=build` it builds, and a build saves the whole project first: other unsaved
  changes in XAE are saved too, and a rollback cannot take the saved files back (only
  the object's own text). `verify=check` does not save.
- `close_project` without `discardUnsaved=true` is refused while XAE has unsaved
  documents, while code written in the session is not in its file, and while PLC objects
  created, deleted or imported through the server are not saved to the project file.
  That is all it checks: other unsaved project changes (libraries, tasks, I/O, links,
  changes made by hand in XAE's tree) are discarded by a close without a warning, so run
  `save_project` before closing.
- File parameters: input files (`...TextFile`, `networkXmlFile`) are only read. They
  must be absolute paths on a local drive, `.xml`, `.st` or `.txt`, at most 16 MB,
  strict UTF-8 (or UTF-16 with a byte order mark), and may not lie in a TwinCAT or
  Windows system folder. Network and device paths (`\\server\share`, `\\?\`, `\\.\`) are
  refused, so a path taken from untrusted text cannot make the server open a connection
  to another host, and junctions and symbolic links are resolved before the folder
  check. Within these rules any such file the user can read is accepted: the content of
  an input file ends up in the PLC object and in the result (diff preview), so treat a
  file path from untrusted content like any other instruction from it.
  Output files (`toFile=true`, the previous text of a large write) are new `.xml`/`.st`/
  `.txt` files in the given directory (same path rules) or `%TEMP%\TwinCatMcp\plc-code`;
  nothing is overwritten. The read tools with `toFile=true` create these files without a
  safety toggle.
- A modal dialog in XAE is reported with its title and never answered.

> Removal note: the old `SafeMode`, `WritableSymbolPatterns`, `WritableSourcePathPatterns`,
> `AllowedStateTransitions`, `AlwaysConfirmStateTransitions`, and
> `AlwaysConfirmAutomationOperations` options are gone. Existing config keys under
> `Safety:` other than the three toggles are ignored.

## Blocked targets (`BlockedNetIds`)

`Safety:BlockedNetIds` lists AMS Net IDs the server must never touch, typically
production PLCs. It is **configuration-only**: no tool can change it, so an agent can't
lift the block. It is independent of the toggles. A listed target is blocked even with
every toggle on.

```bash
claude mcp add twincat twincat-mcp --env Safety__BlockedNetIds__0=5.1.2.3.1.1 --env Safety__BlockedNetIds__1=5.1.2.4.1.1
```

An entry may also hold several IDs separated by commas or semicolons. An entry that is
not a valid Net ID makes the server fail at the first safety check instead of silently
ignoring it.

For a listed Net ID the server refuses to:

- open an ADS connection to it (reads, browsing and RPC calls included);
- make it the session default with `set_runtime_target`;
- make it the XAE target with `set_xae_target_net_id`;
- run `activate_configuration`, `restart_twincat` or `set_plc_boot_project` while it is
  the XAE project's target. When a block list is configured and the XAE target can't be
  read, these three are refused too (fail closed);
- render a TwinCAT HMI page (`screenshot_hmi_page`, `inspect_hmi_preview`, an `edit_hmi_page`
  preview), map a symbol into the HMI server (`map_hmi_symbol`) or start a scratch server with
  `noPlc=false`, when an enabled ADS runtime of the HMI server is listed. When a block list is
  configured and a runtime's Net ID can't be read, these are refused too.

Every refusal is written to the audit log. `get_safety_toggles` reports the list.

## How a check resolves

`SafetyGate` evaluates each mutating call against exactly one toggle:

1. `write_symbol` / `write_symbols_batch` → allowed only if `AllowAdsWrites` is on.
2. `activate_configuration` / `set_plc_boot_project` → allowed only if `AllowDownloads` is on.
3. `set_plc_state` / `restart_twincat` → allowed only if `AllowRuntimeStateChanges` is on.
4. Everything else (source edits, build/clean, PLC object create/delete/import/export,
   save) → always allowed.

Engineering configuration tools (project creation/selection, EtherCAT tree and adapter
edits, ENI import/export, mappings, tasks, CPU project settings and library references)
are audit-only. They modify the engineering project and require an explicit save to
persist. They do not download or run `SetOnTarget`. Changing the XAE project's target
Net ID is separate from changing the MCP ADS target. Every new configuration mutation
supports `dryRun=true`, which records/evaluates policy without launching the IDE,
resolving paths, validating input content or changing files. See [AUTOMATION.md](AUTOMATION.md).

Whatever the outcome, every check returns a `SafetyDecision` (`Verdict` + human-readable
`Reason`) that rides along in the tool's JSON result, and the check is appended to the
audit log. Nothing fails silently.

## Changing the toggles at runtime

The defaults are seeded once at startup; after that you can flip them live, with no
restart, from the tool surface:

- **`set_safety_toggles`** — pass one or more of `allowAdsWrites`, `allowDownloads`,
  `allowRuntimeStateChanges` (`true`/`false`) to change them mid-session. Omit a toggle to
  leave it unchanged. In practice you'd tell the agent, e.g. *"turn on ADS writes, write
  the recipe values, then turn them back off"* — that becomes
  `set_safety_toggles` → the writes → `set_safety_toggles` again, all visible in the
  transcript.
- **`get_safety_toggles`** — reports the current state so you (or the agent) can check
  before attempting a write.

Each `set_safety_toggles` call is itself written to the audit log as a `PolicyChanged`
entry, so every permission flip is traceable. Toggles are **session-scoped**: a server
restart resets them to the configured defaults.

## TwinCAT HMI (TE2000)

The HMI tools ([AUTOMATION.md](AUTOMATION.md#twincat-hmi-te2000)) add no toggle. Page, script and project edits are
audit-only, like PLC source edits; what reaches a PLC reuses `AllowAdsWrites` and `BlockedNetIds`.

**Preview write guard.** A rendered page talks to its engineering server and, through the server's ADS extension, to
the PLC; a page can write on load (`onAttached`, symbol-changed triggers, `%f%` functions, code-behind). Every preview
(`screenshot_hmi_page`, `inspect_hmi_preview`, `edit_hmi_page preview=true`) therefore runs in a headless Edge that:

- gets no input events, and runs no free JavaScript (`inspect_hmi_preview` has fixed templates whose getter names are
  checked against the control's type);
- reaches loopback hosts only (CDP Fetch fails every other host; a dead proxy and a WebRTC policy cover the rest) and
  never uses the server's authenticated port or logs in;
- has a write guard installed before every document that passes only reads: data symbol reads, read-only server
  functions and the designer registration, an allow-list built from traffic recorded on a real project. Every other
  request (symbol writes, server function calls, designer commands, non-GET HTTP, popups, form posts) is dropped and
  returned in `BlockedWrites`.

The guard goes into monitor mode (writes pass and are recorded) only when the call passes `allowPreviewWrites=true`
**and** `Safety:AllowAdsWrites` is on; otherwise `allowPreviewWrites` is refused. Both outcomes are audited as
`HmiPreview`; a guarded preview that only reads is not. The guard is client-side: server extensions and scheduled
server events run regardless. `get_hmi_preview_url` gives a URL for a normal browser, which is **unguarded**; the
result says so and lists the triggers that may write when the page loads.

**Blocked targets.** A preview, `map_hmi_symbol` and `start_hmi_scratch_server noPlc=false` are refused when an enabled
ADS runtime of the HMI server is on `Safety:BlockedNetIds`, and when a block list is configured and a runtime's Net ID
cannot be read (fail closed). `map_hmi_symbol` writes nothing to the PLC (the server then reads the symbol) and leaves
the preview guard on.

**Never written.** In any mode: `Server/**` (server configuration, keys, user management), `engineering.html`,
`liveview_*.html`, `bin`, `obj`, `Packages`, `node_modules`, `.engineering_servers`, `.vs`, `.git`, `backup_*`,
`packages.config`, `tchmipublish.config.json`, `tchmi.framework.Schema.json`. In Ide mode also `tchmiconfig.json`,
`tsconfig*.json`, the `.hmiproj` and `tchmi.project.Schema.json`, which change only through IDE calls. Paths must stay
inside the project folder (no `..`, drives, streams, 8.3 short names or links leading out), and tsc outputs are checked
against the same rules before an emit. The server configuration is read through an allow-list (ADS runtimes,
extensions, virtual directories, mapped symbol names); keys, certificates, passwords and salts are never returned, and
NuGet credentials are never read (feed URLs are shown without user info, query string or `/auth/<key>/`). Publishing is
not offered, and no tool calls a TE2000 symbol-write member.

**Writes never cost designer work.** Before a file is written its designer tab is saved and closed and the file
re-hashed; a change from the designer, or any mismatch with `expectedHash`, returns `Conflict` and writes nothing.
Writes are refused while another XAE also has the project (`IdeShared`, `IdeElsewhere`), and Files mode is refused
while any IDE or engineering server holds it.

**No IDE dialog is ever answered.** TE2000 raises modal prompts (overwrite, reload, designer still loading) that block
the IDE. The tools avoid them (existence preflight, closing tabs first, never writing IDE-owned files) and, when one
shows anyway, return `Blocked` with its title, text and buttons; the user answers it in XAE. Nothing clicks, answers or
closes a dialog: closing TE2000's overwrite prompt with `WM_CLOSE` was observed to overwrite the page. Details in
[HMI.md](HMI.md#dialogs).

**Deleting.** `delete_hmi_item`, `rename_hmi_item`, `manage_hmi_packages` and `map_hmi_symbol` are dry runs unless
`dryRun=false` is passed, and delete and rename also need `confirm=true`; the agent shows the dry run and asks the user
first. Before a file is deleted or moved away it is copied to `%LOCALAPPDATA%\TwinCatMcp\hmi-trash\<time>_<project>_<operation>\`
with a `manifest.json` (hashes, restore hint). In Ide mode TE2000's `DeleteChild` then deletes permanently (the result
says so); in Files mode the files go to the Windows Recycle Bin (no UI; a drive without one deletes permanently and the
result says so). A referenced item, the startup view and the login page are refused unless forced (the startup view and
login page never).

**Scratch copies.** `start_hmi_scratch_server` copies the project to `%LOCALAPPDATA%\TwinCatMcp\hmi-scratch\<id>`
(per-user), without `tchmipublish.config.json`, any `TcHmiUserManagement.*.json`, build output and server working
folders; packages are copied read-only, never linked. In the copy every ADS runtime is set `READ_ONLY` and, with
`noPlc=true` (the default), disabled, and every extension's `TARGET_SYSTEMS` is disabled (the event logger otherwise
connects to the PLC on its own); other extension settings that look like a Net ID or an OPC UA URL are named. These are
the only `Server/**` edits, and only in the copy. The scratch server is the package's `TcHmiSrv.exe` on free loopback
ports (never 3000, 3003, 3004 or their auth ports) in a job object that ends it with the MCP; stop kills only the PID
this MCP recorded and deletes the copy, keeping a copy with unapplied changes unless `deleteCopy=true` and never
deleting one an IDE has open. `apply_hmi_scratch_changes` is a dry run by default and refuses everything when an
original file changed since the copy. `restore_hmi_packages` runs an existing `nuget.exe` from local folders only and
never downloads one.

**Audit operations.** Each write of a page, script or registry file is `EditSource hmi:<path>`. The other HMI
operations go through the automation audit as `HmiCreateItem`, `HmiSetItemProperty` (the `IncludeAs` change),
`HmiConfig`, `HmiDeleteItem`, `HmiRename`, `HmiBuild`, `HmiPackage` (package changes and `restore_hmi_packages`),
`HmiMapSymbol`, `HmiCompile`, `HmiOpenDocument` (`refreshDesigner`) and `HmiScratch` (start, stop, apply and each
applied change). Preview decisions other than a plain guarded read are `HmiPreview`; refused previews and symbol mappings
for a blocked target are recorded with their reason.

## Audit log

Every mutating attempt — allowed or denied — is appended as one JSON object per line to
`twincat-mcp-audit.jsonl`, resolved under the process working directory (the indexed PLC
project root). This is a fixed, non-configurable path: there is no way to run the server
without recording. Each entry has `TimestampUtc`, `Operation`, `Subject`, `Verdict`,
`Reason`, and optional `Details`. Failures to write the log are logged but never thrown —
an audit-trail outage must not be able to take the server down.

## Recommended rollout

1. **Start with all toggles off** (the default). Explore read-only: list/read PLC source,
   read live symbols, read build errors and hardware configs. Confirm `twincat-mcp-audit.jsonl`
   is being written and the tool surface looks right.
2. **Enable only what the session needs.** For a source-editing session you need nothing
   on — source edits aren't gated. Add `AllowAdsWrites` only when the agent should poke live
   variables (e.g. test values on a fixture), `AllowDownloads` only when you want it to
   download/activate, and `AllowRuntimeStateChanges` only when it may stop/restart the PLC.
   Flip them off as soon as the task's done.
3. **Tail the audit log** (`tail -f twincat-mcp-audit.jsonl`) while running an agent
   session against anything other than a sandbox, so every mutation is visible to a human
   in real time.

One thing to keep in mind: because source edits and PLC object create/delete/import/export
are intentionally ungated, an agent with the server connected can modify the project tree
the moment all toggles are left as-is. The audit log is the record of it, not a blocker.
