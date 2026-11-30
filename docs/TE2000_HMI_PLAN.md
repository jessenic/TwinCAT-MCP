# TwinCAT HMI (TE2000) support for the TwinCAT MCP server: implementation plan

## 1. Summary

**What the agent will be able to do**
- Discover a TE2000 HMI project: its mode, engineering server, packages, script style and house conventions.
- Look up controls, attributes, types, functions and symbols for the project's exact package versions.
- Create, edit, rename and delete views, contents and user controls (including their parameters), and functions and code-behind.
- Compile TypeScript and build the project.
- Check the result visually. A headless browser renders the page from the HMI engineering server and returns a PNG plus structured findings: layout issues, console and binding errors, missing resources and blocked writes. `edit_hmi_page` can return the screenshot in the same call, so one call covers edit plus check.

**Core design decision**
The base is the hybrid that the three judges converged on. Each part comes from the design that had it most correct.

- **IDE interop and registry ownership (design 1).** When an XAE has the project loaded, the IDE is the only writer of the registry files: `.hmiproj`, `Properties/tchmiconfig.json`, `tsconfig*.json` and `tchmi.*.Schema.json`. We drive it through `DTE.GetObject("Beckhoff.TcHmi.1.12")`, using per-interface `[ComImport, InterfaceIsIDispatch]` declarations with explicit DISPIDs. This was verified: inherited members fail when called late-bound.
- **File safety and preview safety (design 2).**
  - A lossless span editor for pages and JSON.
  - An atomic write protocol that checks the hash again after the dirty designer tab has been saved and closed. Designs 1 and 3 lost data at this step.
  - An ownership matrix.
  - A runtime WebSocket write guard in the preview browser, built on an allow-list.
- **Agent loop (design 3).**
  - A compact outline format for reading pages.
  - Patch operations that can chain a screenshot (`preview=true`).
  - A conventions digest drawn from existing pages.
  - Fixed-template DOM inspection instead of free JavaScript.
  - Fetch rules that allow loopback hosts only.
  - Scratch copies that apply changes back only after a hash check.

**Reasons**
- The IDE rebuilds `tchmiconfig.json` from its project tree and discards edits made on disk, so registry changes have to go through the IDE.
- Page markup can safely be written on disk once the editor tab is closed. This was verified: an on-disk edit shows up in the preview after a reload. Writing on disk also avoids two problems with `SetSource`: it rewrites the whole file through HtmlAgilityPack, and it saves the DTE project as a side effect.
- Rendering a page connects to the real PLC and can run `onAttached` or symbol-triggered writes. A static scan of the page is therefore not enough, and every preview runs under a runtime guard.

## 2. How TE2000 works

Legend: **V** = verified hands-on on a real 14.x HMI project (the reference project), **D** = traced in decompiled TE2000 sources or the typelib, **U** = unverified (tested in Phase 0 or noted as an open question).

**Project structure**
- An HMI project (`HMI/HMI.hmiproj`) contains:
  - `Properties/tchmiconfig.json`: views, content, userControls, userFunctions, dependencyFiles, themes, languages, startupView, `symbols.internal` and `creatorSettings.viewport`.
  - `packages.config`.
  - `tsconfig.tpl.json` and `tsconfig.json`.
  - Pages: `*.view`, `*.content` and `*.usercontrol` (each user control has a dependent `*.usercontrol.json`).
  - Functions: `*.ts` or `*.js` with a dependent `*.function.json`.
  - Themes, localization files and `Server/**`. **D**
- Pages are HTML fragments: nested `div[data-tchmi-type]` elements with kebab-case `data-tchmi-*` attributes. Complex values (object or array types) go in `<script data-tchmi-target-attribute="…" type="application/json">` blocks. **D**
- Binding syntax: `%s%…%/s%`, `%i%`, `%pp%` (user-control parameter), `%ctrl%Id::Attr%/ctrl%`, `%ctx%`, `%f%`, `%tr%` and `%l%`. Triggers are JSON action lists: WriteToSymbol, StaticValue, Condition, Function, JavaScript and others. **D**
- Registration requirements:
  - A user control must be listed in `tchmiconfig.userControls[]`, or the runtime reports "Required TargetUserControl … is missing". **D**
  - A function needs its `.js`, its `.function.json` and a `userFunctions[]` entry. **D**
- Control catalog: each package has `runtimes/native1.12-tchmi/Manifest.json`, and each control has a `Description.json` listing attributes and events. Inheritance follows `base` back to Framework `Controls/System/*`. Type refs use `tchmi:framework`, `tchmi:general` and `tchmi:project`. **D**

**Files the IDE owns**
- `tchmiconfig.json` is rebuilt from the project tree on about 50 triggers. Disk edits made while the project is loaded are lost. **D**
- `tsconfig.json` is regenerated from `tsconfig.tpl.json`. **D**
- `engineering.html` is designer output. **D**
- `tchmi.project.Schema.json` is used for designer typing only and is regenerated when the project loads. **D**
- Writing `.hmiproj` on disk while the project is loaded raises a modal reload prompt. **D**
- After `ITcHmiProject.AddContent`, `tchmiconfig content[]` is updated immediately. The `.hmiproj` item is written on the next project save. **V**
- `ProjectItem.Delete()` removes the file and, after a save, the `.hmiproj` item, but leaves the `content[]` entry stale. **V**
- `__iterateFilesRemoved` never marks tchmiconfig as dirty. **D**
- `ChangeStartupView(x)` calls `__triggerConfigChange`, which unconditionally calls `SaveResync` and then `FillPartials`. That rebuilds content, views and userControls. **D** Whether it works this way live is **U** (Phase 0).

**Automation interface**
- From an external .NET 10 process, the ROT gives `dte.GetObject("Beckhoff.TcHmi.1.12")`, which returns `ITcHmiAutomation`. `GetHmiProject_2("HMI")` works late-bound. **V**
- Members that an interface declares itself work late-bound: `AddContent`, `GetSource` and `SetSource`. **V**
- Inherited members fail late-bound: `ITcHmiError.LastError` and `ITcHmiItem.LookupChild`, `Remove` and `Name`. **V**
  - These need per-IID `[ComImport, InterfaceIsIDispatch]` declarations with `[DispId]`. The CLR then does a QI and invokes through that interface's own IDispatch. **V**
  - DISPIDs collide across interfaces: `0x6002000D` is `ITcHmiItem.DeleteChild` but `ITcHmiProject.AddNuGetPackage`. The existing ComMember default-typeinfo route must therefore never be used. **D**
- The `_2` names are the dispatch names of overloads (`GetHmiProject_2`, `AddItem_2`, `AddExistingItem_2`). **V/D**
- `SetSource(text)` writes the file to disk immediately as UTF-8 without BOM, keeps CRLF, and saves the DTE project as a side effect. **V** It returns true even when the write fails; the error goes only to the Error List. **D**
- `ITcHmiFile` caches its parsed DOM, so a fresh `LookupChild` is needed on every call. **D**
- `Add*` on an existing target opens a modal FileAlreadyExists prompt that ignores `SuppressUI`. **D**
- `AddExistingItem_2` copies the source file into place and throws "Target file already exist" if the target exists. Scripts therefore have to be staged elsewhere first. **D**
- The item wizard (`AddItem_2` with function templates) forces `IncludeAs=JavascriptModule` and calls `ModifyNuGetConfigForCurrentUser`. **D**
- The HMI interface IIDs are registered only under WOW6432Node. Cross-process QI still worked on this machine, but it is **U** on a clean install.

**Engineering server and preview**
- The IDE starts `TcHmiSrv.exe` from the `Beckhoff.TwinCAT.HMI.Server.Engineering` NuGet package with these arguments: `--endpoint http://127.0.0.1:<HmiCommunicationServerPort> --forceAuthEndpoint <auth> --storageDir=<HMI dir> --storageName=Server …`. **D**
  - The port can move when the configured one is busy (FindUnusedPort), so the endpoint is always read from the live command line.
- The loopback endpoint needs no login (it runs as `__SystemUser`). **V**
- `http://127.0.0.1:<port>/engineering.html?TargetPartial=<path>` renders a view, content or user control standalone in a plain browser: live PLC values, green designer outlines, `TcHmi.Server.isWebsocketReady()` true, and controls queryable through `[data-tchmi-type]`. **V**
- In engineering mode, non-preloaded content is fetched from the IDE designer channel, so without an IDE that path hangs. **D**
- A runtime-style page generated from `Default.tpl` (LiveView_and_Build) and served at `/__mcp/preview.html` through CDP Fetch is **U**.
- The preview connects to the real PLC through the server's ADS extension (when the ADS extension is not READ_ONLY). Whether triggers run in designer mode is **U**.
- `Server/TcHmiSrv/TcHmiSrv.Config.default.json` contains private keys and password hashes. `TcHmiUserManagement.Config.default.json` and `tchmipublish.config.json` are also sensitive. These files are never echoed. **V**

**NuGet, TypeScript, build and publish**
- `packages.config` plus the solution `Packages/` folder, which is git-ignored. Restore runs through the IDE or through TE2000 `bin\nuget\nuget.exe`. Add and remove go through `ITcHmiProject.AddNuGetPackage` and `RemoveNuGetPackage`; the IDE then re-syncs VIRTUALDIRECTORIES, tsconfig and schemas, and restarts the server. **D**
- TypeScript compiles only at build time: `node Packages/Microsoft.TypeScript.MSBuild.<v>/tools/tsc/tsc.js -p <HMI>` writes the `.js` next to each `.ts`. The engineering server serves the source folder, so the `.js` must exist. **D** A standalone tsc run worked headless in a scratch test. Where node comes from on a typical machine is **U**.
- `module:none` projects need namespace-style scripts using `registerFunctionEx`. The 14.19 ESM template compiles cleanly there but fails at load. **D**
- Build: `ITcHmiProject.Build(config, updateUi)` or the IDE build. Headless msbuild needs full-framework MSBuild and the IDE's liveview file to produce `bin/Default.html` (**U**, not offered).
- Publish uploads to remote servers with stored credentials. It is out of scope.

## 3. Architecture

### Components

**`src/TwinCatMcp.Hmi`** (new; net10.0; no COM; unit-testable; added to `TwinCatMcp.slnx`; registered with `WithToolsFromAssembly`). Contents:

- **Model**
  - `HmiProjectModel` parses `.hmiproj`, `tchmiconfig.json`, `packages.config` (with the restore state of each package) and the tsconfig `module` setting.
  - It recognises the 1.12 and 14.x project generations. Legacy 1.10 projects are treated as read-only.
  - It skips `Packages`, `bin`, `obj`, `backup_*`, `.engineering_servers` and `Server_1.10_backup`.
- **`HmiMarkupDocument`**
  - A hand-written lossless tokenizer with span-based `TextEdit`s, built on the invariant `Serialize(Parse(t)) == t`.
  - Only the nodes an edit touches are serialized again.
  - `HmiStyleProfile` holds the attribute order, sibling separators and script-block JSON format. It is learned from the corpus and from the decompiled TcHmiCore serializer.
- **Span editors**
  - `JsonTextEditor` addresses values by JSON pointer and keeps property order and indent.
  - `HmiProjectFileEditor` edits `.hmiproj` XML spans. It writes backslash paths, keeps CRLF, and never uses `XDocument.Save`.
  - Both are used only in Files mode and for dependent JSON files.
- **Catalog and analysis**
  - `HmiControlCatalog` merges the `base` chain, resolves `tchmi:*` refs and adds project user controls from `*.usercontrol.json`. Results are cached per `packages.config` hash. When packages are not restored, it falls back to HTTP GET from a running server.
  - `HmiBindingAnalyzer` checks binding expressions and trigger actions.
  - `HmiValidator` produces diagnostics with a code.
  - `HmiConventions` builds the house-style digest from existing pages.
- **Scripts**
  - `HmiScriptTemplates` provides the namespace and ESM templates.
  - `TscRunner` locates node (TE2000 install, then the VS-bundled node, then PATH), runs `--listEmittedFiles`, and parses diagnostics.
- **Discovery and secrets**
  - `HmiEngineeringServerLocator` uses WMI Win32_Process to find TcHmiSrv processes whose `--storageDir` is the project directory. It reads the endpoint and the parent XAE PID, with `.engineering_servers/<Proj>/TcHmiSrv.lock.pid` as a fallback, and probes `GET /`.
  - `HmiSecretsFilter` is an allow-list reader and the only code that opens `Server/**` or `tchmipublish.config.json`. It never materialises CERTIFICATE, KEY, SELFSIGNEDROOTCA*, PASSWORD or SALT.
  - `HmiServerClient` is a WebSocket client that sends allow-listed read commands only (ListSymbols, Diagnostics, GetCurrentUser).
- **Preview**
  - `HmiPreviewBrowser` (singleton) runs headless Edge with `--headless=new --remote-debugging-port=0` and a user-data-dir under `%LOCALAPPDATA%\TwinCatMcp\hmi-edge`. It speaks raw CDP over `ClientWebSocket` and keeps a warm target per (endpoint, viewport) that is closed after 10 minutes idle.
  - `PreviewGuard.js` and `HmiLayoutAnalyzer` are described under "Safety" and in §4.
  - `PreviewPageGenerator` builds the runtime look and the scratch-server entry page.
- **`HmiScratchServers`** manages scratch servers and implements `IAsyncDisposable`. It kills the process trees it started on stop and on MCP shutdown.

**`src/TwinCatMcp.Automation`** (COM, STA):

- **`Hmi/TcHmiInterop.cs`** is generated once by `scripts/gen-hmi-interop.ps1` from the installed `TcHmiAutomation.tlb` (LoadTypeLibEx with REGKIND_NONE) and checked in.
  - As built (`Hmi/TcHmiInterop.g.cs`): the whole type library (35 interfaces, 307 members, the enums), so that the DISPID test covers every declaration. The members the tools call are listed in [HMI.md](HMI.md#dispid-table).
  - Key DISPIDs come from tlb.txt:
    - ITcHmiItem: `Remove` 0x60020006, `LookupChild` 0x60020007, `AddExistingItem_2` 0x6002000C, `DeleteChild` 0x6002000D.
    - ITcHmiProject: `IsReady` 0x60020001, `Build` 0x60020004, `ChangeStartupView` 0x60020018, `AddView`/`AddContent`/`AddUserControl` 0x60020034–36.
    - ITcHmiAutomation: `GetHmiProject_2` 0x6002000C.
  - `ITcHmiServer.WriteSymbol*`, `Publish*`, `UnMapSymbol` and the server start/stop members are declared by the generator but never called.
  - `HmiInteropTests` asserts that every declared DISPID exists under the same name in the installed tlb (skipped without TE2000). There is no runtime DISPID check; every call checks `Version == 1`.
- **`XaeShellSession.Hmi.cs`** (partial) runs on the existing STA dispatcher.
  - `GetHmiAutomation()` is called fresh on each tool call; no RCW is cached across calls. It checks `Version == 1`.
  - It finds the project with `GetHmiProject_2(name)` or by matching `ProjectInformation.ProjectDirectory`, then polls `IsReady()` for up to 30 s.
  - RCWs are released in `finally`.
- **`HmiIdeGuard`** is the dialog watchdog.
  1. Before every mutating COM call, snapshot the XAE PID's top-level windows.
  2. A timer polls every 1.5 s for new owned modal windows: `#32770` or an owned WPF HwndWrapper. It reads their title and text through UI Automation.
  3. If one appears, return `Blocked=true` with the dialog title and text, and set the session to `IdeBlocked`.
  4. While `IdeBlocked`, HMI COM calls fail fast with "XAE shows dialog '<title>': answer it in XAE, then retry". RetryIfComBusy's 60 s wait is skipped.
  5. Never click a dialog.
- **`HmiErrorCollector`** returns the delta of the Error List and the "TwinCAT HMI" Output pane, recorded before and after each mutation.
- **`HmiWriteCoordinator`** resolves the mode and picks the write mechanism. Tool classes as built, all in `src/TwinCatMcp.Automation/Hmi`: `HmiTools` (read and catalog), `HmiPreviewTools`, `HmiAuthoringTools`, `HmiScriptTools`, `HmiLifecycleTools`, `HmiScratchTools`.

**`src/TwinCatMcp.Safety`:** no new live toggles. The existing `AllowAdsWrites`, `AllowDownloads` and `BlockedNetIds` are reused (BlockedNetIds is configuration-only).
- `SafetyGate.CheckHmiPreview(netId, allowWrites)`.
- `CheckSourceEdit("hmi:<rel>")`.
- `CheckAutomationOperation("Hmi<Op>", rel)` for the operations HmiCreateItem, HmiSetItemProperty, HmiDeleteItem, HmiRename, HmiConfig, HmiBuild, HmiPackage, HmiMapSymbol, HmiScratch, HmiCompile and HmiOpenDocument; `CheckHmiServerTargets` for `map_hmi_symbol`. As built, see [SAFETY.md](SAFETY.md#twincat-hmi-te2000).
- Results use the existing Mutate shape: Applied, Allowed, DryRun, Reason, MayHaveApplied.

### Modes

`HmiModeResolver` resolves the mode on every call, and every result reports it as `Mode`.

| Mode | Condition | Registry files | Page and script files |
|---|---|---|---|
| **Ide** | Attached XAE has the `.hmiproj` and `IsReady()` | Through IDE API calls only | Disk write protocol; dependents through `SetSource` |
| **IdeElsewhere** | A TcHmiSrv on this storageDir has a parent XAE that is not the attached one, or another ROT shell has the solution | Refused. The error names the PID and says to call `attach_xae_shell(instanceId)` | Refused (no `allowForeignIde`). Reads and previews are allowed |
| **IdeShared** (added in Phase 3, reported as `Ide`) | The attached XAE has it and another XAE's server also serves the folder | Refused: a disk write would raise the other XAE's reload prompt | Refused. Reads and previews are allowed |
| **Files** | No IDE or server holds the project | MCP span editors | MCP writes directly |
| **Scratch** | `project='scratch:<id>'` | Files mode against the copy | Files mode against the copy |

- **No silent IDE launch.** When nothing has the project loaded, mutating tools fail and offer two choices: `open_xae_project` (an existing tool; 20–60 s; it starts an engineering server that connects to the PLC, so the agent must ask the user), or `ideMode:'files'`.
- **Files mode** is for CI, scratch copies and machines without XAE. Its registry output is golden-tested so that the IDE re-sync on the next open produces a zero diff (Phase 6).

### Write protocols

**Page or script file, all modes.** `.view`, `.content`, `.usercontrol`, `.ts`, `.js`, `.css`, `.theme` and `.localization`.
1. Take the per-project `SemaphoreSlim`.
2. Read the file and compute sha256. If it does not match `expectedHash`, return a conflict.
3. Ide mode only: `CloseIfOpenAsync` (saves a dirty tab, then closes it). **Re-read and re-hash.** If saving the designer changed the file, refuse with `conflict:true, currentHash`. This ordering fixes the data-loss bug in designs 1 and 3.
4. Apply the `TextEdit`s to the fresh text and validate the result.
5. Write atomically: a temp file in the same folder, then `File.Move` with overwrite. Keep UTF-8 without BOM and the original newline style.
6. Read back, compare the hash, and re-parse.
7. If the tab was open and `reopen=true`, reopen it with DTE `ItemOperations.OpenFile`.
8. Audit.

**Dependent JSON.** `.usercontrol.json` and `.function.json` use the same disk write protocol. Phase 0 (f) showed that neither a disk write nor `SetSource` refreshes `tchmi.project.Schema.json` (designer typing only, regenerated on project load), so `SetSource` is not used. `.function.json` is generated from the TE2000 item template and validated against `FunctionDescription.Schema.json` before writing; Phase 0 showed the framework silently drops an invalid one.

**Create in Ide mode.**
1. Preflight: normalise the path, reject `..` and absolute paths, and require that neither the target nor its dependents exist on disk or as a `LookupChild`. This avoids the modal FileAlreadyExists prompt.
2. Pages and user controls: `AddView`, `AddContent` or `AddUserControl(relPathNoExt)` under `HmiIdeGuard`. Then write the requested markup through the page protocol.
3. Functions and code-behind: stage the files in `%LOCALAPPDATA%\TwinCatMcp\hmi-stage\<guid>\`, then call `folderItem.AddExistingItem_2(name, stagedPath, [stagedFunctionJson])`.
   - This bypasses the wizard's forced `IncludeAs` setting and its NuGet.Config edit.
   - `OnAfterAddFilesEx` still registers userFunctions and dependencyFiles.
4. Save the DTE project.
5. Verify: the file is on disk, the `.hmiproj` item exists, the tchmiconfig entry exists (re-read from disk), and `GET <endpoint>/<path>` returns 200.

**Delete in Ide mode.**
1. Scan references and refuse if any exist (unless `force`). Refuse to delete the startup view or login page.
2. Back up the file and its dependents to `%LOCALAPPDATA%\TwinCatMcp\hmi-trash\<ts>\`. This is a durable location, not `%TEMP%`.
3. Call `parent.DeleteChild(name)`. This is a permanent removal from storage, which the tool says plainly.
4. Force the re-sync with `ChangeStartupView(GetConfigValue(StartupView))`.
5. Save, then verify that tchmiconfig and `.hmiproj` no longer list the item. If an entry is still there, report `STALE_REGISTRY_ENTRY`.
6. Files mode instead moves the files to the Recycle Bin and removes the registry entries in one transaction.

**Never written by the MCP, in any mode:** `Server/**`, `engineering.html`, `liveview_*.html`, `bin`, `obj`, `Packages`, `packages.config`, `tchmipublish.config.json` and `tchmi.framework.Schema.json`. In Ide mode, `tchmiconfig.json`, `tsconfig*.json`, `.hmiproj` and `tchmi.project.Schema.json` are also never written.

### Safety

- **Preview write guard.** `PreviewGuard.js` is installed with `Page.addScriptToEvaluateOnNewDocument` before any navigation.
  - It wraps `WebSocket.prototype.send` with a **read allow-list**: commands without `writeValue` whose symbol is on the list, plus subscriptions. Any write or unknown command is dropped and recorded.
  - It also wraps `TcHmi.Symbol.write*` and `TcHmi.Server.write*`.
  - Dropped writes are returned as `blockedWrites`.
  - The guard is lifted only when `AllowAdsWrites=true` **and** the call passes `allowPreviewWrites:true`.
  - The allow-list is built in Phase 2 from the traffic recorded on the reference project's pages.
- **Network rules.** CDP Fetch fails any request to a host other than `127.0.0.1`, `[::1]` or `localhost`. The preview never uses the forceAuth port and never logs in.
- **No input.** The browser never receives `Input.*` CDP events. `inspect_hmi_preview` runs only fixed templates whose getter names are checked against Description.json. Arbitrary JavaScript is not accepted.
- **Blocked targets.** A live preview is refused when the ADS extension's NetId (read through the secrets filter) is in `BlockedNetIds`.
- **Unguarded URLs.** `get_hmi_preview_url` returns a URL for a plain browser, which is unguarded. The result says so, and it lists any startup write triggers found by the static scan.
- **Scratch copies** go to `%LOCALAPPDATA%\TwinCatMcp\hmi-scratch\` (per-user ACL).
  - The copy leaves out `tchmipublish.config.json` and `TcHmiUserManagement.Config.default.json`.
  - The ADS extension is disabled or set READ_ONLY in the copy.
  - Packages are copied (only the restored versions in `packages.config`, marked read-only), never junctioned.
  - The copy is deleted on stop.
- Publish is not exposed. The interop declares no symbol-write member.

## 4. Tool catalogue

This is the catalogue as designed. The shipped tools, their parameters and defaults are in [AUTOMATION.md](AUTOMATION.md#twincat-hmi-te2000), which is authoritative. Differences from this design: the project parameter is `project` (also `scratch:<id>`); `create_hmi_item` takes no `parameters` (use `set_hmi_usercontrol_parameters`); `write_hmi_file` does not compile (use `compile_hmi_scripts`); `set_hmi_project_config` has no internal symbols or localization entries; `screenshot_hmi_page` has no `regionContents`; `rename_hmi_item`, `delete_hmi_item`, `manage_hmi_packages`, `map_hmi_symbol`, `apply_hmi_scratch_changes` and `restore_hmi_packages` default to dry runs.

Every mutating tool takes `dryRun` and returns `{Applied, Mode, Files:[{path, action, sha256Before/After, diff}], Registry, IdeErrors, Warnings, Blocked?}`.

### Discovery

| Tool | Purpose | Key parameters | Mechanism | Safety |
|---|---|---|---|---|
| `get_hmi_project` | One-call orientation: projects, mode, server, preview availability, settings, packages, script style, conventions | `include?:['registries','packages','conventions','preview']` | HmiProjectModel; locator (endpoint, server PID, owner XAE PID, wsReady); Ide: `GetConfigValue`, `IsReady`; conventions digest (page and user-control folders, id prefixes, common types, fonts, colours, button size, grid step, viewport); orphans and unregistered items; interop capability and TcHmiCore version | Read-only; secrets filter |
| `list_hmi_items` | Project tree with registration state | `kind?`, `folder?` | Ide: `ITcHmiItem.Childs` walk; Files: `.hmiproj`; joined with disk and tchmiconfig; flags `onDiskOnly`, `notInTchmiconfig`, `open`, `dirty` | Read-only |
| `read_hmi_page` | Page as an outline (one line per control, defaults hidden), a model (JSON) or the source; with hash | `path`, `format:'outline'\|'model'\|'source'`, `control?`, `depth?` | HmiMarkupDocument from disk; warns `UnsavedInDesigner` from DTE `Document.Saved`; user control parameters included | Read-only; returns `Sha256` |
| `find_hmi_references` | Where a page, user control, id, symbol, parameter or function is used | `target:{page\|userControl\|controlId\|symbol\|parameter\|function}` | Parses all pages and tchmiconfig | Read-only |
| `validate_hmi_project` | Static checks, also usable as a CI gate | `paths?`, `checks?:['schema','bindings','ids','registries','usercontrols','scripts','layout']` | Catalog, analyzer and symbols; codes such as UNKNOWN_ATTRIBUTE, COMPLEX_INLINE, UNKNOWN_SYMBOL, UNKNOWN_PARAMETER, UNREGISTERED_USERCONTROL, UNREGISTERED_FUNCTION, STALE_REGISTRY_ENTRY, TS_NOT_COMPILED, ESM_IN_MODULE_NONE, STARTUP_WRITE_TRIGGER, OUTSIDE_PARENT | Read-only |

### Catalog

| Tool | Purpose | Key parameters | Mechanism | Safety |
|---|---|---|---|---|
| `list_hmi_control_types` | Controls placeable with the project's package versions, plus user controls | `category?`, `search?` | Manifest.json and Description.json; toolbox metadata | Read-only; `restoreNeeded` hint |
| `describe_hmi_control_type` | Attributes (inline or script block), events and defaults with the base chain merged; or resolve a type ref | `type` \| `ref`, `filter?`, `verbose?` | Catalog merge plus schema resolver; one line per attribute; trimmed schema plus an example for a ref | Read-only |
| `list_hmi_functions` | Framework, package and project functions with signatures; typings search | `search?`, `name?`, `typings?:string` | `*.function.json` from manifests and the project; index of `TcHmi.d.ts` and `dist/API/*.d.ts` | Read-only |
| `list_hmi_symbols` | Symbols usable in `%s%` | `search?`, `source:'auto'\|'mapped'\|'tmc'\|'config'` | Ide: `GetServerInterface().GetMappedSymbols(false)`; WebSocket ListSymbols; config SYMBOLS keys through the filter; TMC from `HmiTmcFiles`, marked mapped or unmapped | Read-only |

### Pages and controls

| Tool | Purpose | Key parameters | Mechanism | Safety |
|---|---|---|---|---|
| `create_hmi_item` | Create a view, content or user control (with parameters), registered | `kind`, `path` (no extension), `width?`, `height?`, `ops?`, `parameters?` (user control), `copyFrom?` | Preflight; Ide: `AddView`/`AddContent`/`AddUserControl` under the guard, then the page protocol; Files: template plus span-edited registries; verifies disk, registry and HTTP 200; returns `PreviewUrl` | Audited; never overwrites; refused in IdeElsewhere |
| `edit_hmi_page` | Main design tool: atomic batch of operations | `path`, `expectedHash?`, `ops:[add\|add_usercontrol\|set\|move\|resize\|remove\|rename\|duplicate\|set_trigger\|replace_markup]`, `validate:'error'\|'warn'`, `preview?:bool`, `reopen=true` | Keys accepted as propertyName, kebab or `data-tchmi-*`, resolved by the catalog; complex values go in script blocks; page write protocol; `preview=true` chains `screenshot_hmi_page` | Audited; all-or-nothing; diff when `dryRun`; hash re-checked after the tab closes |
| `write_hmi_file` | Whole-text escape hatch for page, script, css, theme, localization or dependent JSON | `path`, `content`, `expectedHash` (required), `compile?` | Parse check, then the page protocol (`SetSource` for dependents in Ide mode) | Audited; refuses IDE-owned and never-written paths |
| `delete_hmi_item` | Delete a page, user control, function or folder | `path`, `confirm:bool`, `dryRun=true`, `force?`, `ideMode?` | References, backup; Ide: `DeleteChild`, `ChangeStartupView(current)` re-sync, verify; Files: registry entries removed and files sent to the Recycle Bin in one transaction | Defaults to dryRun; needs `confirm`; agent asks the user before applying |
| `rename_hmi_item` | Rename or move, updating references | `path`, `newPath`, `updateReferences=true`, `ideMode?` | Ide: `ITcHmiItem.Name` put (SaveResync); a cross-folder move is stage, `AddExistingItem_2`, then `DeleteChild`; Files: files moved (staged copies for a move, originals to the Recycle Bin) and registries renamed as the IDE renames them; references rewritten by the page protocol | Audited; target pre-checked |

### User controls

| Tool | Purpose | Key parameters | Mechanism | Safety |
|---|---|---|---|---|
| `set_hmi_usercontrol_parameters` | Add, change or remove parameters; optionally update hosts | `path`, `upsert?`, `remove?`, `updateHosts=false` | JsonTextEditor on `.usercontrol.json` (UserControlConfig schema, `data-tchmi-<kebab>` names); reports undeclared `%pp%` and broken hosts; host edits use the `edit_hmi_page` internals | Audited; validated against the schema |

### Scripts

| Tool | Purpose | Key parameters | Mechanism | Safety |
|---|---|---|---|---|
| `create_hmi_function` | Function or code-behind in the style the project compiles; registered and compiled | `kind:'function'\|'codebehind'`, `path`, `language='ts'`, `namespace?`, `arguments?`, `returnType?`, `body`, `compile='tsc'` | tsconfig `module` picks the style (none: namespace plus `registerFunctionEx`, type JavaScript; ES20xx: ESM, EsModule); Ide: staged `AddExistingItem_2`; Files: registry writer; then TscRunner; verifies userFunctions and `GET .js`=200 | Audited; refuses an existing target; never edits tsconfig.json in Ide mode |
| `compile_hmi_scripts` | Fast type-check and emit without a build | `files?`, `noEmit?` | `node tsc.js -p <HMI> --listEmittedFiles`; diagnostics; lints namespace mismatch and ESM in module:none | Writes only the tsc outputs; audited as HmiCompile |

### Build, configuration and packages

| Tool | Purpose | Key parameters | Mechanism | Safety |
|---|---|---|---|---|
| `build_hmi_project` | Official IDE build | `configuration?` | Ide only: `Build(cfg, updateUi:false)` under the guard, plus the Error List delta | Audited |
| `set_hmi_project_config` | Startup view, theme, locale, login page, internal symbols, localization | named fields | Ide: `Change*`, `AddInternalSymbol`, `AddLocalizationEntry`, then tchmiconfig re-read; Files: JsonTextEditor | Audited; the target must exist |
| `manage_hmi_packages` | List, restore, add, update or remove HMI packages | `action`, `id?`, `version?`, `source?`, `dryRun=true` | list: config, restore state, offline feed, version skew; restore: explains (TE2000 has no restore call; the IDE restores on load and build); add/remove: Ide only, through `AddNuGetPackage`/`RemoveNuGetPackage`, then wait for the server port | Audited; the watchdog catches licence prompts (never answered) |
| `restore_hmi_packages` | Restore the pinned packages without an IDE | `project?`, `nuget?` | An existing `nuget.exe restore <packages.config> -PackagesDirectory <Packages>` (never downloaded) | Audited; Files mode and scratch copies |
| `map_hmi_symbol` | Map a PLC symbol into the server | `mapName`, `internalName?`, `domain='ADS'`, `dryRun=true` | Ide: `ITcHmiServer.MapSymbol`, verified with `GetMappedSymbols`; Files: refused | Audited (HmiMapSymbol); server configuration change |

### Preview and verification

| Tool | Purpose | Key parameters | Mechanism | Safety |
|---|---|---|---|---|
| `screenshot_hmi_page` | Render a page and return PNG plus findings, like `render_visualization` | `target`, `look:'designer'\|'runtime'` (default designer in Ide mode, runtime in scratch), `width?`/`height?` (page size, then viewport), `regionContents?`, `control?` (clip), `annotated=true`, `waitMs=15000`, `allowPreviewWrites=false` | Guard and Fetch rules installed, `setDeviceMetricsOverride`, navigate, poll `isWebsocketReady()` until the `[data-tchmi-type]` count is stable, harvest rects, console and 404s, HmiLayoutAnalyzer (overflow, overlap, outside parent or viewport, zero size, touch target under 32 px), numbered overlay, `captureScreenshot`; returns text JSON plus an ImageContentBlock | No input; write guard; BlockedNetIds; loopback only |
| `inspect_hmi_preview` | Fixed read-only queries on the rendered page | `target`, `controlIds?`, `properties?` (getters), `styles?`, `include?:['console','config']` | Fixed `Runtime.evaluate` templates (`TcHmi.Controls.get(id).get<Prop>()`, computed style) | Getter names validated; no free JavaScript |
| `get_hmi_preview_url` | URL for the user or the built-in browser | `target?` | Locator endpoint plus `engineering.html?TargetPartial=<path>`, URL-encoded | Read-only; warns that a plain browser is unguarded and lists startup write triggers |
| `start_hmi_scratch_server` / `stop_hmi_scratch_server` | Private no-PLC server on a copy | `noPlc=true` / `id`, `deleteCopy=true` | Copy (see Safety); package `TcHmiSrv.exe` with the IDE argument template on free ports, cwd `<copy>\.engineering_servers\<Proj>`; previews use the generated runtime page | Audited; refuses a storageDir that is already served; kills only its own processes |
| `apply_hmi_scratch_changes` | Bring verified scratch edits back | `id`, `paths?`, `dryRun=true` | Diff against baseline hashes; refuse when the original changed; apply through the real project's mode (create, then page protocol); never copies `Server/**` | Audited per file |

## 5. Agent workflow examples

Written before the build; the shipped workflows are in [AUTOMATION.md](AUTOMATION.md#typical-workflows). Where these differ: `regionContents` was not built (render the view after the region targets the content), user control parameters are set with `set_hmi_usercontrol_parameters` after `create_hmi_item`, and scripts are compiled with `compile_hmi_scripts`, not `write_hmi_file`.

**A. Content page "Pages/Motors"**
1. `get_hmi_project` returns Mode=Ide, endpoint `127.0.0.1:3003`, viewport 1366x768, script style namespace, pages in `Pages`, user controls in `Controls`, and the button and font conventions.
   - If the mode is IdeElsewhere, call `attach_xae_shell(pid)`.
   - If nothing has the project loaded, ask the user before calling `open_xae_project`.
2. `read_hmi_page Desktop.view format=outline` shows the region that hosts contents. Then `list_hmi_control_types search='Button|Textblock|Ellipse'`, `describe_hmi_control_type TcHmiButton filter='Text|Color'` and `list_hmi_symbols search='PLC1.MAIN.Motor'`.
3. `create_hmi_item {kind:'content', path:'Pages/Motors', width:1366, height:668, ops:[…], dryRun:true}` returns the plan and the diff. Run it again without dryRun.
4. `edit_hmi_page {path, expectedHash, ops:[add TcHmiButton btnStart with Text 'Start'; set_trigger onPressed WriteToSymbol %s%PLC1.MAIN.bStart%/s%; add TcHmiTextblock with Text '%s%PLC1.MAIN.rSpeed%/s%'], preview:true}` returns the diff, validation and an annotated screenshot.
5. Read the issues (for example "#4 text overflows", "#6 overlaps #7") and `blockedWrites` (expected to be empty). Use `inspect_hmi_preview {controlIds:['tbSpeed'], properties:['Text']}` when the image alone does not explain something.
6. Repeat `edit_hmi_page` with move, resize or set operations and `preview:true` until there are no issues and no new console errors.
7. `screenshot_hmi_page {target:'Desktop.view', regionContents:{ContentRegion:'Pages/Motors.content'}}` checks the page in context.

**B. User control "Controls/Motor"**
1. `create_hmi_item {kind:'usercontrol', path:'Controls/Motor', width:300, height:120, parameters:[{name:'Name', type:'String'}, {name:'State', type:'INT', bindable:true}], ops:[…uses %pp%Name%/pp% and %pp%State%/pp%…]}`.
2. `screenshot_hmi_page target='Controls/Motor.usercontrol'` renders it standalone, which was verified to work with TargetPartial.
3. `edit_hmi_page` on the host page: `{op:'add_usercontrol', userControl:'Controls/Motor.usercontrol', parameters:{Name:'M1', State:'%s%PLC1.M1.iState%/s%'}, preview:true}`. Validation confirms the userControls[] registration and the required parameters.
4. A later interface change: `set_hmi_usercontrol_parameters … updateHosts:true`, then `validate_hmi_project checks=['usercontrols']`.

**C. Function "Functions/FormatSpeed"**
1. `create_hmi_function {kind:'function', path:'Functions/FormatSpeed', arguments:[{name:'value', type:'Number'}], returnType:'String', body:'return value.toFixed(1) + " m/min";'}`. The project is module:none, so the tool produces the namespace style, stages the files, adds them with `AddExistingItem_2`, compiles with tsc, and returns diagnostics.
2. Fix any diagnostics with `write_hmi_file {path:'Functions/FormatSpeed.ts', compile:true}`.
3. `edit_hmi_page set Text '%f%TcHmi.Functions.HMI.FormatSpeed(%s%PLC1.MAIN.rSpeed%/s%)%/f%' preview:true`. The screenshot shows "12.3 m/min", and the console has no "function not found".
4. Code-behind works the same way with `kind:'codebehind'`. Check its onInitialized marker with `inspect_hmi_preview include=['console']`.

**Finish**
- `validate_hmi_project` must report zero errors.
- Run `build_hmi_project` if bin output is wanted, then `save_project`, then show git diff and the final screenshot to the user.
- Never publish.
- If a result has `Blocked=true`, give the user the dialog title and text, and retry after they have answered it in XAE.

## 6. Delivery phases

**Test bed for every phase.** Each phase is accepted on a **scratch copy of a real HMI project** under `%LOCALAPPDATA%\TwinCatMcp\hmi-scratch\` (never under the user's project folders), with the ADS extension set READ_ONLY or disabled before the solution is opened and the solution file renamed when another XAE has one of the same name open. The copy is opened only in an XAE started by `open_xae_project`, never in the user's XAE, and is deleted afterwards. The real project is never opened, attached or written.

**Status.** Phases 0 to 6 are delivered and merged; Phase 7 is delivered on branch hmi-p7. Each phase below lists what was delivered, how it was accepted and its limits; the original scope is kept for reference.

**Phase 0: Interop and behaviour spike (done, see [HMI.md](HMI.md))**
- Delivered: `scripts/gen-hmi-interop.ps1` and the generated `Hmi/TcHmiInterop.g.cs` (all TE2000 interfaces), `HmiIdeGuard`, `XaeShellSession.WithHmiAsync`/`ListHmiProjectsAsync`/`FindHmiProject`, `HmiInteropTests` (DispIds vs installed type library) and `HmiAutomationE2eTests` (`TWINCAT_E2E_HMI`).
- (a)–(d) and (h) behave as the plan assumed; the delete resync through `ChangeStartupView(current)` works.
- Changes to the plan from the results:
  - (e) Closing the overwrite prompt with WM_CLOSE overwrote the existing page. The existence preflight is mandatory and the watchdog only reports; nothing ever closes or answers an IDE dialog.
  - (f) `SetSource` is dropped for dependent JSON; disk writes are equivalent.
  - (g) A disk write against a dirty tab raises a blocking reload prompt, so the page protocol's save-and-close step is required, not optional.
  - The engineering server port moves when busy and the IDE writes the moved port into `.hmiproj` and the server config. Tools must warn when a project is opened while another instance serves it, and report those two files as IDE side effects rather than agent changes.
  - `engineering.html` does not exist until a page has been opened in the designer. Phase 2 opens one page through DTE (or generates the entry page) before the first preview of such a project.
  - Node for tsc is found like the TypeScript MSBuild targets do: Visual Studio's `MSBuild\Microsoft\VisualStudio\NodeJs`, then PATH.
- Original scope and questions, kept for reference:
- Scope: `gen-hmi-interop.ps1`, `TcHmiInterop.cs`, `GetHmiAutomation`, `HmiIdeGuard`, and integration tests in `tests/TwinCatMcp.Automation.IntegrationTests` (category HmiIde, skipped without TE2000).
- Settle these questions:
  - (a) Does `LookupChild`, `Childs`, `Name`, `LastError` and `Remove` work through the IIDs? Does the DISPID guard test pass?
  - (b) Does `AddUserControl` create the `.usercontrol` and `.usercontrol.json` files and the userControls[] entry?
  - (c) Does a staged `AddExistingItem_2` with a `.ts` and its `.function.json` produce DependentUpon, no IncludeAs and a userFunctions entry, with no prompt and no NuGet.Config change?
  - (d) Does `DeleteChild` followed by `ChangeStartupView(current)` remove the content[] entry?
  - (e) An `AddContent` on an existing path: does the watchdog report the dialog, and does the session recover after the dialog is dismissed by hand?
  - (f) A disk write versus `SetSource` on `.usercontrol.json`: is `tchmi.project.Schema.json` refreshed in both cases?
  - (g) Disk write behaviour against an open tab that is clean and one that is dirty.
  - (h) Do path arguments want `/` or `\`?
- Acceptance: every item is recorded in `docs/HMI.md` as verified or failed, and the plan is adjusted.

**Phase 1: Read-only foundation (done)**
- Delivered: `src/TwinCatMcp.Hmi` (Markup, Catalog, Project, Symbols, Analysis) and the nine read-only tools in `src/TwinCatMcp.Automation/Hmi/HmiTools.cs`, documented in [AUTOMATION.md](AUTOMATION.md). Built as four parallel components, each adversarially reviewed; then the integrated tools were reviewed by four finder lenses with three skeptics per finding (40 confirmed findings, all fixed and re-checked against a set of real HMI projects).
- Results on the reference project: every corpus page round-trips byte-identically; validate reports 0 errors and real warnings only (orphan scripts, missing project items, a repeated attribute, an unmapped symbol); a 65-control start page outlines in 66 lines; mapped struct members are offered with their `::` binding; user controls are placed at the size their instances use.
- Modes verified live: `Ide` after `attach_xae_shell` to an XAE with the scratch copy open (endpoint 127.0.0.1:3004 owned by that XAE, live symbols from its server), `IdeElsewhere` for a project open in another XAE, `Files` with no XAE.
- `open_xae_project` stall (mitigated): on the HMI-only scratch solution it stalled twice (no dialog, solution never loaded) in the hidden XAE the server launches. It did not reproduce afterwards: the server path, the session E2E test and a trial harness with the server's exact settings (SuppressUI, hidden, automation-controlled) all opened it in 25–40 s, from either working directory. The persisted window state was maximized, ruling out the minimized-window hypothesis, and no credential-protected NuGet feed is configured; a slow package check while opening fits but is unproven. The server now watches the open: a modal dialog is reported at once, a stall returns a timeout error after `Automation:OpenTimeoutSeconds` (300 s) naming the process, `get_project_status` answers "(still opening)" without queueing, and `disconnect_xae_shell terminate=true` ends an XAE the server launched (never an attached one), which frees the COM thread. Verified live with the timeout at 30 s.
- Original scope, kept for reference:
- Scope: `TwinCatMcp.Hmi` model, markup tokenizer, catalog, analyzer, validator, conventions, locator and secrets filter. Tools: `get_hmi_project`, `list_hmi_items`, `read_hmi_page`, `find_hmi_references`, `validate_hmi_project`, `list_hmi_control_types`, `describe_hmi_control_type`, `list_hmi_functions` and `list_hmi_symbols`.
- Tests:
  - An opt-in corpus round trip (`TWINCAT_MCP_HMI_CORPUS=<folder of HMI projects>`): 100 % byte-identical over all 372 deduplicated pages plus the JSON and `.hmiproj` files.
  - Fixture unit tests with secrets stripped.
  - `TcHmiButton` inherits the TcHmiControl attributes.
  - A grep test: no `KEY`, `SALT`, `PASSWORD` or `CERTIFICATE` in any tool output.
- Acceptance on the scratch copy:
  - Mode=Ide with the correct endpoint and owner PID.
  - Validation reports the known orphan scripts and no UNKNOWN_TYPE.
  - The outline of the start content page stays under about 80 lines.

**Phase 2: Visual loop (designer look first) (done)**
- Delivered: `src/TwinCatMcp.Hmi/Preview` (CDP client and pooled headless Edge, write guard with its recorded allow-list, layout harvest, analyzer and numbered overlay) and the tools `screenshot_hmi_page`, `inspect_hmi_preview` and `get_hmi_preview_url` in `src/TwinCatMcp.Automation/Hmi/HmiPreviewTools.cs`, with `SafetyGate.CheckHmiPreview`. The browser core, the layout analysis and the guard were each built and then attacked by a reviewer; the reviews confirmed and fixed 10 core defects (malformed CDP messages, a stalled send, hidden-tab capture, dialogs, WebRTC UDP, unbounded captures …), 7 layout defects (a password value in the harvest, parent cycles, overlap blow-up …) and 10 ways past the first guard (forged readyState, patched built-ins, duplicate JSON keys, the native WebSocket constructor, about:blank frames, popups, WebSocketStream, method changes between check and send, form posts, a faked report), each with a failing test first.
- Designer look, as recorded on the scratch copy: `engineering.html` registers no triggers and reads no PLC symbol; it gets its markup from the IDE designer through server events. All pages of the reference project load under the guard with 0 frames blocked (only `JSON.stringify` output, so the strict frame check blocks nothing legitimate); every designer command other than registering and asking for content is blocked. A write through TcHmi's own API is dropped with `BLOCKED_BY_PREVIEW_GUARD` and the request queue keeps going (live test against the scratch server).
- Acceptance on the scratch copy (scratch XAE, server on 3004, ADS runtime READ_ONLY): `Desktop.view` (140 controls, the start page in its region), a content page (`Pages/Overview.content`) and a user control (`Controls/Motor.usercontrol`, 240x100, its own size) render as in the IDE; findings are real (six 120x26 buttons under the 32 px touch size); console errors of the scratch copy's broken test function show up. Timing: cold 6.3 s, reload 2.7 s (navigate 0.8 s, settle 1.7 s), warm unchanged page 0.25 s (the page is reused while no project file changed; `reload=true` forces it). `allowPreviewWrites` is refused while AllowAdsWrites is off.
- Not done: the runtime look (live values and triggers through a generated entry page), `regionContents`, opening a page through DTE when `engineering.html` is missing (the tools say to open one page in XAE once), CDP auto-attach for worker sockets. The guard is client-side: server extensions and scheduled server events run regardless.
- Original scope, kept for reference:
- Scope: `HmiPreviewBrowser`, `PreviewGuard.js` (allow-list derived from recorded traffic), Fetch loopback rules, `HmiLayoutAnalyzer`, `screenshot_hmi_page` (designer look), `inspect_hmi_preview`, `get_hmi_preview_url` and `CheckHmiPreview`. The runtime look through the generated page is experimental and off by default.
- Tests:
  - Golden layout-analyzer cases.
  - A traced session contains no `Input.*` calls.
  - Requests to external hosts fail.
- Acceptance:
  - PNGs of `Desktop.view`, one content and a user control (`Controls/Motor.usercontrol`) match the IDE by eye.
  - A test page with `onAttached WriteToSymbol` to a scratch symbol lists the write in `blockedWrites`, and `read_symbol` shows the value unchanged.
  - A warm screenshot takes under 2 s.

**Phase 3: Page authoring in Ide mode (done)**
- Delivered: `src/TwinCatMcp.Hmi/Authoring` (`HmiPageEditor` span-edit operations, `HmiWriteCoordinator` write protocol with pluggable modes, `HmiPathPolicy`, `HmiUnifiedDiff`), `HmiErrorCollector`, `XaeShellSession.HmiAuthoring` and the tools `create_hmi_item`, `edit_hmi_page`, `write_hmi_file`, `set_hmi_project_config` in `src/TwinCatMcp.Automation/Hmi/HmiAuthoringTools.cs`, documented in [AUTOMATION.md](AUTOMATION.md). Golden-diff tests per operation, the designer-save conflict test, never-written and traversal tests, and a gated create/edit E2E test. A smoke run on a scratch copy created two contents and a user control, edited a content three times with previews, and after closing and reopening the solution the `.hmiproj` and `tchmiconfig` listed every item and validation reported no errors.
- Acceptance: covered by the smoke run above (create, three edits with previews, registries consistent after closing and reopening, no validation errors) and by the Phase 6 golden runs (`.hmiproj` and `tchmiconfig.json` byte-identical to the IDE's after every create). No separate run against the list below was recorded.
- Original scope, kept for reference:
- Scope: `HmiWriteCoordinator` (protocols, dirty-project check), `create_hmi_item`, `edit_hmi_page` (including `preview:true`), `write_hmi_file`, `set_hmi_project_config` and `HmiErrorCollector`.
- Tests:
  - Golden diffs per operation that touch only the expected lines.
  - A concurrent designer edit between read and write gives a conflict, and the designer text survives.
- Acceptance:
  - Create "Pages/McpTest" with five controls and edit it three times.
  - After closing and reopening the solution, tchmiconfig, `.hmiproj` and the schema are consistent.
  - The screenshot reflects each edit without a build.
  - `git diff` contains only the expected files.

**Phase 4: User controls and scripts (done)**
- Delivered: `src/TwinCatMcp.Hmi/Scripts` (`HmiScriptTemplates` namespace and ES module functions and code-behind with the `.function.json` of TE2000's item template, `HmiTscRunner`, `HmiScriptLint`, `HmiJsonSchema` and `HmiFrameworkSchemas` for the Framework package's own schemas), `src/TwinCatMcp.Hmi/UserControls` (`HmiUserControlConfigEditor` span edits of `.usercontrol.json`, `HmiUserControlAnalysis`), the `add_usercontrol` operation and host-aware `set` in `HmiPageEditor`, validator checks (`UNKNOWN_PARAMETER` on hosts, `REQUIRED_PARAMETER_MISSING`, `INVALID_FUNCTION_JSON`, `FUNCTION_DEPENDENCY_TYPE`, `FUNCTION_NAMESPACE_MISMATCH`), `XaeShellSession.HmiScripts` (staged `AddExistingItem_2`, open documents) and the tools `set_hmi_usercontrol_parameters`, `create_hmi_function`, `compile_hmi_scripts` in `src/TwinCatMcp.Automation/Hmi/HmiScriptTools.cs`, documented in [AUTOMATION.md](AUTOMATION.md). Golden tests for every generated text, schema and lint tests, a real-compiler test of both script styles (module none and an ES2022 tsconfig fixture, zero diagnostics), and gated E2E tests (`HmiScriptsE2eTests`, `HmiStarterProjectE2eTests`).
- Smoke run on a scratch copy (module none, Mode Ide, own XAE): a namespace function was added through `AddExistingItem_2`, registered by the IDE (`userFunctions`, `dependencyFiles` JavaScript, tsconfig `files`, `.hmiproj`), compiled with zero diagnostics in under 1 s and served with HTTP 200; after the designer entry page was refreshed a `%f%` textblock rendered "12.3 m/min"; a user control got two parameters, rendered standalone and inside a host placed with `add_usercontrol` and parameter values; code-behind was registered in `dependencyFiles`. See [HMI.md](HMI.md).
- Changes to the plan from the results: previews load scripts from `engineering.html`, which only the designer writes, so the script tools can open one small page in the designer after adding or compiling a script (`refreshDesigner=true`; closing it again while it loads raised a modal "The designer is still loading" message, so it stays open; by default they only say that a page must be opened). Parameter markup names follow the designer (`data-tchmi-<lower-case name>`, no dashes), not kebab case. `build_hmi_project` belongs to Phase 5; the IDE Error List delta (`IdeErrors`) stands in for it.
- ES2022: a TE2000 starter project created from the installed template in an own XAE (no dialog) got an ES module function: registered as `EsModule` after setting the `.ts` item's `IncludeAs` to JavascriptModule through DTE (`AddExistingItem_2` alone registers `JavaScript`, which fails at the first import), compiled with zero diagnostics, HTTP 200, and its `%f%` binding rendered "12.3 m/min".
- Review fixes: `updateHosts` plans every host edit before the `.usercontrol.json` is written and reports a later host failure as `HostsNotUpdated` ("Partly applied"); it removes unknown parameter attributes too. Schema problems are compared per parameter name. Hosts passing a removed parameter are found without the catalog. Function bodies keep multi-line template literals as given. `compile_hmi_scripts` asks tsc for the program and options first and refuses outputs in never-written folders, outside the project or redirected by `outDir`/`declarationDir`/`outFile`; outputs of imported files are checked against dirty XAE tabs; dialogs after tsc are reported. The designer refresh is opt-in (`refreshDesigner`) and audited, as are `HmiCompile` and the `IncludeAs` change.
- Open items: JavaScript functions are refused when applying (a staged `.js` was copied by `AddExistingItem_2` but not registered; still to find out whether setting `IncludeAs` or the item type first, or adding the `.js` as the dependent of the `.function.json`, makes the IDE register it). `updateHosts` does not set missing required parameters (there is no value to invent). Code-behind has no lint for duplicate top-level names in ES module projects. `compile_hmi_scripts` with `files` compiles those files' whole import graph (and whatever the tsconfig `include` matches).
- Acceptance: met by the smoke runs. module none (reference scratch copy): the function was registered, compiled with zero diagnostics, its `.js` returned 200 and its `%f%` binding rendered "12.3 m/min"; the user control rendered standalone and inside a host with its parameters. ES2022 (starter project): the same for an ES module function. `build_hmi_project` (Phase 5) reported no new errors after a function rename. The Phase 7 end-to-end run repeats the module none part in one sequence.
- Limits: the open items above; see also [AUTOMATION.md](AUTOMATION.md#limits).
- Original scope, kept for reference:
- Scope: `set_hmi_usercontrol_parameters`, `add_usercontrol` op, `create_hmi_function`, `compile_hmi_scripts`, and the script and user-control validation checks.
- Acceptance on the reference project (module:none) and on a new TE2000 starter project (ES2022):
  - The function is registered, compiles with zero diagnostics, and its `.js` returns 200.
  - A `%f%` binding renders the expected text in a screenshot.
  - `build_hmi_project` reports no errors.
  - The user control renders standalone and inside a host with its parameters.

**Phase 5: Lifecycle and IDE extras (done; symbol mapping not verified with a reachable runtime)**
- Delivered: `src/TwinCatMcp.Hmi/Lifecycle` (`HmiItemLifecycle` item inventory with delete and rename plans, `HmiReferenceRewriter` whole-URL span edits, `HmiTrash` durable backups with a manifest, `HmiPackageInventory` offline package and source report), `HmiControlCatalog.Invalidate`, `SafetyGate.CheckHmiServerTargets`, `XaeShellSession.HmiLifecycle` (DeleteChild with resync, `ITcHmiItem.Name` rename, staged `AddExistingItem_2` move, Build, NuGet and MapSymbol calls) and the tools `delete_hmi_item`, `rename_hmi_item`, `build_hmi_project`, `manage_hmi_packages` and `map_hmi_symbol` in `src/TwinCatMcp.Automation/Hmi/HmiLifecycleTools.cs` behind a pluggable per-mode item host (Ide only). Documented in [AUTOMATION.md](AUTOMATION.md), verified facts in [HMI.md](HMI.md). Unit tests for the planners, the rewriter (golden text), the trash, the package inventory and the safety check; a gated E2E test.
- Smoke run on a scratch copy (Mode Ide): a referenced content was refused for delete; an unreferenced one deleted with a backup and no stale entry; the referenced content renamed in place and then moved to a new folder, the region's target content followed both times and the page rendered; a folder delete left `tchmiconfig.json` byte-identical to before; the build reported no new errors; PDFViewer was updated 14.4.1 → 14.6.4 from TE2000's offline feed and the server came back.
- Review fixes: the delete scan also finds URLs and function names in any attribute text (JavaScript actions), folder-relative URLs in stylesheets and themes, and script calls of a function; rename closes and re-hashes every page it will rewrite before the IDE moves anything, reports a page that still fails as a partial result, keeps every later IDE failure inside the report, moves the startup view and login page to the copy before `DeleteChild`, renames functions (description, code, compiled `.js`, page calls) and HTML pages and images, and is a dry run unless `confirm=true`; package sources are redacted; `remove` refuses core packages (including Controls and Functions), packages others depend on, and packages pages use unless forced; the post-call waits watch for dialogs. The unused DTE command helpers were removed.
- Limits: Files mode (delete to the Recycle Bin, registry span-writers, `nuget.exe` restore) was left to Phase 6 and is wired in "Phases 4 to 6 integrated" below. Deferred: `restore` explains instead of acting, because TE2000 has no restore call and running an IDE command found by name is not a safe substitute; references in scripts and stylesheets are reported, not rewritten. Verified live after the review: a function rename (calls rewritten, build clean) and a startup view move to a folder; moves into the project root are refused (TE2000 does not register them). Not verified live yet: `ChangeLoginPage` to the copy and the dialog watch after a package call; `MapSymbol` needs the ADS runtime reachable (with the scratch copy's PLC offline it returns false and the tool reports it); a mapped symbol's value cannot be shown in the designer-look screenshot (no live values there; the runtime look is Phase 6).
- Acceptance: deletes leave no stale entry and the backup exists: **met** (smoke run, and the 18-step golden run of Phases 4 to 6). A rename updates references: **met** (region target content, `%f%` calls). A package update through the API: **met in part**: `packages.config` rewritten, the package restored, the server listening again and the catalog cache dropped; regenerated VIRTUALDIRECTORIES, tsconfig and schemas were not compared. A mapped symbol resolves in a screenshot: **not met**: `MapSymbol` needs a reachable ADS runtime (the scratch copy's PLC is offline or read-only, and the call returns false), and the designer look shows no live values.
- Original scope, kept for reference:
- Scope: `delete_hmi_item` (with re-sync), `rename_hmi_item`, `build_hmi_project`, `manage_hmi_packages` and `map_hmi_symbol`.
- Acceptance:
  - Deletes leave no stale entry and the backup exists.
  - A rename updates references.
  - A package update through the API regenerates VIRTUALDIRECTORIES, tsconfig and the schemas; the server comes back and the catalog cache is invalidated.
  - A mapped symbol resolves in a screenshot.

**Phase 6: Files mode, scratch server and CI (done; standalone-server rendering unverified for lack of a license)**
- Delivered: `src/TwinCatMcp.Hmi/Files` (`HmiJsonText` and `HmiProjectFileText` span editors, `HmiFilesRegistry` registry writers, `HmiItemTemplates`, `HmiFilesEditorHost`, `HmiFilesModeGuard`, `HmiNuGetRestore`), `src/TwinCatMcp.Hmi/Scratch` (`HmiScratchStore` manifests and `scratch:<id>`, `HmiScratchCopier`, `HmiScratchServers` with a kill-on-close job object, `HmiScratchServerCommands`, `HmiScratchDiff`, `HmiScratchApplyPlan`, `HmiScratchSolution`), `Preview/HmiPreviewPageGenerator`; Files mode in the four authoring tools (`ideMode:'files'`, `HmiAuthoringTools.Files.cs`), `look` on `screenshot_hmi_page` (`HmiPreviewTools.Look.cs`), and `start_hmi_scratch_server`, `stop_hmi_scratch_server`, `apply_hmi_scratch_changes`, `restore_hmi_packages` in `HmiScratchTools.cs`; `scripts/hmi-ci.ps1` and `docs/ci/hmi-ci.sample.yml`. Golden tests for the span writers, copier, diff, apply plan, server command and generated pages, plus fixtures captured byte for byte from Ide-mode creates (`Fixtures/IdeCreate`); a gated E2E test compares the Files-mode registries, page files and `.usercontrol.json` with the IDE's output.
- Verified (smoke run on scratch copies, [HMI.md](HMI.md)): Ide and Files mode give the same SHA-256 for `.hmiproj` and `tchmiconfig.json` after each of five creates and a startup view change; opening the Files-mode copy in XAE and saving changes neither; the runtime look of `Desktop.view`, a content and a user control renders through the generated page (Desktop.view 0.6 % of pixels different from the designer look); stop leaves no process and no copy; apply brought a new content and an edited page back in Files mode.
- Acceptance run (two scratch copies, server over stdio): (a) six creates (content in an existing folder, content in a new folder, view at the root, two user controls in a new folder, a nested-folder content with a design size) and a startup view change gave the same SHA-256 for `.hmiproj`, `tchmiconfig.json` and every new file in Ide mode (own XAE) and in Files mode after every step, byte-identical at the end; the IDE also changed `tchmi.project.Schema.json` (expected; not written in Files mode). Opening the Files-mode copy in an own XAE and saving it changed no registry entry: the only diff is the IDE's `HmiCommunicationServerPort` rewrite (3004 to 3005/3006 when it picked another port) and the matching endpoint in the server config. (b) `start_hmi_scratch_server` copied, started `TcHmiSrv` on a free loopback port, got HTTP 460 and stopped it (`LicenseRequired`); rendered through an own XAE on the copy's `.scratch.sln` instead: `Desktop.view` designer look 0.00 % of pixels different from the Phase 2 designer shot, runtime look 0.61 % (the designer's live-value outlines); contents and user controls keep the layout and differ by the designer's white canvas against the theme background. (c) `stop_hmi_scratch_server` left no process and no copy; `apply_hmi_scratch_changes` brought a new content back in Files mode byte-identically; `restore_hmi_packages` restored a removed package from the offline feed with the TE2000 `nuget.exe`; `scripts/hmi-ci.ps1` passed (render skipped: LicenseRequired). Fixes from the run: `stop_hmi_scratch_server` no longer keeps a copy whose changes are already in the original, a repeated apply reports them as "already in the original" instead of conflicts, the license refusal names the stopped server (endpoint and PID), a screenshot of a scratch copy without a server says why, and a parse error in `hmi-ci.ps1`.
- Review fixes: apply lists every change it does not reproduce (tchmiconfig keys other than the three settings and new registry entries, .hmiproj items no create adds, a cleared login page) as Skipped and reports each action's outcome even when one throws; a Files-mode create puts every file back when a write fails; Files mode refuses a project an orphaned but listening server serves, or that an IDE has open with no server (IDE window titles and command lines); scratch copies disable the event logger's target systems and leave out every `TcHmiUserManagement.*.json`; stop keeps a copy with unapplied changes unless deleteCopy=true; the scratch server's PID is recorded as soon as it starts.
- Limits: a standalone `TcHmiSrv` is a runtime server and answers HTTP 460 without a TF2000 license on the machine, so `start_hmi_scratch_server` reports `LicenseRequired` and keeps the copy; it then renders through an XAE this MCP launches on the copy's `.scratch.sln`. **Acceptance (b) and (c) through `start_hmi_scratch_server` (rendering and the runtime look on a standalone scratch server) are unverified**: no licensed or trial machine was available; the runtime look was checked only through an owned XAE. The CI render step reports `render SKIPPED (LicenseRequired)` on an unlicensed agent (`-RequireRender` makes it a failure). The scratch server starts before it joins its kill-on-close job (microseconds; a child started in that window would escape the job). `tchmi.project.Schema.json` is not written in Files mode. `locale` is not settable in Files mode. `apply_hmi_scratch_changes` does not apply functions and code-behind made in a copy (they are listed as Skipped; create them in the original with `create_hmi_function`), nor deletions.
- Scope: registry span-writers, `start_hmi_scratch_server`/`stop_hmi_scratch_server`, `apply_hmi_scratch_changes`, `PreviewPageGenerator` (runtime look), the nuget.exe restore path, and a sample CI job (validate, compile, render).
- Acceptance:
  - Create the same page in Files mode and in Ide mode on two scratch copies, then open both in XAE. The `.hmiproj` and tchmiconfig files are identical, and the first SaveResync produces a zero diff.
  - Scratch-server screenshots match the Phase 2 screenshots apart from live values (pixel diff under threshold).
  - No processes and no copy remain after stop.

**Phases 4 to 6 integrated (branch hmi-p456, done)**
- The three phases were built in parallel from Phase 3 and merged in order (p4, p5, p6). Conflicts were only in the
  docs and in `HmiAuthoringTools.Coordinator` (Phase 6 made it choose the Files host; the Phase 4 and 5 tools call it).
- Cross-phase wiring: `set_hmi_usercontrol_parameters`, `create_hmi_function`, `delete_hmi_item` and
  `rename_hmi_item` take `ideMode:'files'` (and work on `scratch:<id>` projects). `edit_hmi_page` `add_usercontrol` and
  `compile_hmi_scripts` needed nothing (disk writes and tsc). New core: `HmiFilesItemRegistry` (script registration,
  removal, in-place rename and move for `.hmiproj`, `tchmiconfig.json` and the tsconfig files),
  `HmiProjectFileText.RemoveItems`/`RenameItemsInPlace`, `HmiJsonText.RemoveFromArray`/`InsertRawIntoArray`,
  `HmiFilesTransaction` (writes, copies and moves undone together) and `HmiRecycleBin` (SHFileOperation, no UI); in
  the Automation project `HmiFilesItemHost` (the Files implementation of Phase 5's `IHmiItemHost`) and
  `HmiScriptTools.Files.cs`. Build, package changes and symbol mapping say that they need TE2000 in Files mode.
- Golden check against the IDE (two fresh scratch copies, server over stdio, snapshots after every call): 18 steps (a
  function in a new folder, one in an existing folder, a code-behind, a function in a folder that sorts first; a
  function rename and a function move; two contents, an in-place rename and a move to a new folder; a user control
  created, renamed in place and moved; deletes of a content, a function, a user control, a folder with a content and
  a code-behind) in Ide mode (own XAE) and in Files mode. `.hmiproj`, `tsconfig.json` and `tsconfig.tpl.json` were
  byte-identical after every step (the IDE's port line aside); `tchmiconfig.json` too, except the order of
  `dependencyFiles` entries the IDE added within one session, which it sorts among themselves (Files mode appends,
  as the IDE does after a load). The first Files run found one difference, fixed before the second: the IDE renames
  a `.hmiproj` element in place on an in-place rename, while a move re-inserts it sorted. `validate_hmi_project`
  gave the same counts on both copies. Opening the Files-mode copy in an own XAE and saving it changed none of the
  four files. `Fixtures/IdeLifecycle` replays the sequence with neutral names.
- Limits: the ES module form of a Files-mode function (`IncludeAs` metadata) was not compared with IDE output (no ES
  module project on a scratch copy); the session-dependent `dependencyFiles` order is not reproduced; a drive without
  a Recycle Bin deletes permanently (the result says so; the hmi-trash backup exists either way).

**Phase 7: Docs and agent playbook (docs done; playbook left as a follow-up; final screenshot awaits review)**
- Delivered: `docs/AUTOMATION.md` has one "TwinCAT HMI (TE2000)" section (modes including `IdeShared`, one table of all 28 tools, the common result shape, the write protocols, workflows and limits) in place of the per-phase sections; `docs/HMI.md` is reorganised by topic with a DISPID table generated from `TcHmiInterop.g.cs` (and the tools that call each member), an ownership matrix and the dialog behaviour; `docs/SAFETY.md` has an HMI section (preview guard and `allowPreviewWrites`, `BlockedNetIds`, never-written paths, trash and Recycle Bin, scratch copies, dialogs, audit operations); the README points to the HMI tools. `HmiDocsTests` fails when the AUTOMATION.md tool table misses an HMI tool or lists one that does not exist, or when any doc names an HMI tool that does not exist.
- Acceptance run (server over stdio, an own XAE on a no-PLC scratch copy made by `start_hmi_scratch_server server=false` from a copy of the reference scratch project, 12 calls in about 95 s after a 45 s open): `get_hmi_project` (Mode Ide, server on a free port), `create_hmi_item` user control 240x100, `set_hmi_usercontrol_parameters` (a `Caption` String parameter), `edit_hmi_page` on the user control (a textblock bound to `%pp%Caption%/pp%`, preview), `create_hmi_function` (namespace style, zero diagnostics, registered in `userFunctions`, `dependencyFiles` and tsconfig, HTTP 200, `refreshDesigner` opened a content page), `create_hmi_item` content 800x600, `edit_hmi_page` with `add_usercontrol` (`Caption: "Pump 1"`) and a textblock bound to `%f%TcHmi.Functions.HMI.P7Format(12.34)%/f%` (preview), `validate_hmi_project`, `build_hmi_project` (no new errors or warnings, 9 s), `screenshot_hmi_page` and `close_project`. The final screenshot shows "Pump 1" from the user control host and "12.3 m/min" from the function; the only blocked request was the read-only `ListDomains` call. `validate_hmi_project` reports no issue for the new page, user control or function; the project as a whole reports 1 error, `INVALID_FUNCTION_JSON` on the flat `.function.json` the Phase 0 spike left in the shared scratch base copy (not in the real project). No dialog appeared; the copy was deleted afterwards.
- Found by the run (limits): the runtime-look preview of a user control on its own (generated host, no parameters) shows `%pp%` bindings empty rather than the parameter defaults; the generated `mcp-preview-host-*.view` files in a scratch copy are reported as `UNREGISTERED_FILE` warnings by `validate_hmi_project`.
- Second acceptance run (agent driving only the MCP tools in Ide mode on an own copy of the reference scratch project, 16 calls in about 90 s after a 45 s open): `create_hmi_function` `Functions/FormatSpeed`, user control `Controls/MotorTile` (`MotorName` String, `Speed` Number; name and `%f%TcHmi.Functions.HMI.FormatSpeed(%pp%Speed%/pp%)%/f%`), content `Pages/MotorsOverview` with a title and two `add_usercontrol` hosts (Pump 1 / 42.5, Fan 2 / 7). `validate_hmi_project` reported nothing for the new items (pre-existing: the same `INVALID_FUNCTION_JSON` plus 11 warnings), `build_hmi_project` no new errors or warnings, and the screenshot shows "Pump 1 / 42.5 m/min" and "Fan 2 / 7.0 m/min". It found that `read_hmi_page` could not read a `.usercontrol.json` although `set_hmi_usercontrol_parameters` and `write_hmi_file` pointed there for `expectedHash`; `format=source` now reads scripts, resources and dependent JSON (never-written paths refused), and the `validate_hmi_project` description lists every code it reports.
- Agent playbook: an agent skill or playbook for workflows A–C is left as a follow-up; it is not part of this repository.
- Original scope, kept for reference:
- Scope: a "TwinCAT HMI (TE2000)" section in `docs/AUTOMATION.md`, `docs/HMI.md` (DISPID table, verified facts, ownership matrix, dialog behaviour) and `docs/SAFETY.md` entries.
- Consider an agent skill or playbook that encodes workflow A–C.
- Acceptance: an end-to-end agent run on the scratch copy builds a page with a user control and a function, with zero validation errors, and the user reviews the final screenshot.

## 7. Risks and mitigations

| Risk | Mitigation |
|---|---|
| The automation API is undocumented and pinned to "Beckhoff.TcHmi.1.12"; DISPIDs may shift between builds | Interop generated from the installed tlb; startup guard test; `Version==1` check; Ide-mode mutations disabled on mismatch; TcHmiCore version reported |
| Cross-process QI despite WOW6432Node-only registration may fail elsewhere | Test on a clean TE2000 machine in Phase 0; Files mode as fallback |
| A modal dialog hangs the STA thread, and every PLC tool with it | Preflight existence checks; never write IDE-owned files; watchdog with fast-fail `IdeBlocked`; residual: dialogs the watchdog cannot see (tested in Phase 0e) |
| False success from `SetSource` and `Add*`; stale DOM cache | Disk, registry and HTTP read-back; Error List delta; fresh `LookupChild` per call; `SetSource` limited to dependents |
| Overwriting unsaved designer work | Re-hash after CloseIfOpen and refuse on change; refuse `SetSource` while the project is dirty |
| The delete re-sync depends on a `ChangeStartupView` side effect | Verified in Phase 0d; otherwise `STALE_REGISTRY_ENTRY` with a validator fix-up path |
| Preview writes to a live PLC (onAttached, symbol-changed triggers, `%f%` functions, code-behind) | Runtime allow-list guard plus `TcHmi.Symbol.write` wrappers; double opt-in; BlockedNetIds; scratch with noPlc; test bed with ADS READ_ONLY. Residual: server-side logic (extensions, scheduled events) is not covered by a client-side guard and is documented |
| The allow-list breaks rendering (internal locale or settings writes) | Built from recorded reference-project traffic; blocked items always reported; allow-list kept as data with tests |
| The runtime-look generated page differs from the real runtime | Designer look (verified) is the default in Ide mode; runtime look gated by a Phase 6 pixel-diff acceptance |
| Files-mode registries diverge from IDE output | Refused whenever an IDE or server holds the project; golden zero-diff test |
| Creator formatting is not reproduced, giving reformat diffs | Span edits touch only edited nodes; corpus-derived style profile; golden comparison with IDE-created items |
| Secrets leak (keys in Server config, scratch copies) | Allow-list reader only; never-write list; scratch under LocalAppData, sensitive configs omitted, deleted on stop; grep tests |
| node or tsc missing; ESM template in a module:none project | Node lookup order and a clear error; style chosen from tsconfig; wizard bypassed; validator lint plus console check |
| Large pages flood the agent's context | Outline default, `depth` and `control` filters, findings as numbered lines |
| Opening a project while another XAE serves it moves the server port and the IDE writes it into `.hmiproj` and `TcHmiSrv.Config.default.json` (verified) | Read the endpoint from the live server; `get_hmi_project` warns about a second instance; results list these files as IDE side effects |
| Unicode and space paths (`Motor Übersicht.content`) | Tests for `\` in `.hmiproj`, `/` in tchmiconfig, and percent-encoding in URLs |
| Headless Edge blocked by policy | Configurable `Hmi:BrowserPath` (Chrome accepted); status shown by `get_hmi_project include=['preview']` |

## 8. Open questions to settle early

1. **Re-sync after delete.** Does `DeleteChild` followed by `ChangeStartupView(current)` reliably rebuild tchmiconfig? *Test:* Phase 0d on the scratch copy; diff tchmiconfig before and after; repeat for view, content and user control.
2. **Staged `AddExistingItem_2`.** Does it avoid prompts, leave IncludeAs unset, register userFunctions and dependencyFiles, and leave `%APPDATA%\NuGet\NuGet.Config` untouched? *Test:* Phase 0c; hash NuGet.Config before and after; inspect `.hmiproj` and tchmiconfig.
3. **Disk write or `SetSource` for `.usercontrol.json` and `.function.json`.** Does the IDE file watcher refresh the schema and the registries? *Test:* Phase 0f; write each way, then check `tchmi.project.Schema.json` and a host's designer property grid.
4. **Do triggers run in designer mode (`engineering.html`)?** *Test:* with the guard active, render a page with `onAttached WriteToSymbol` and check whether the write appears in `blockedWrites`.
5. **The preview read allow-list.** Which WebSocket commands does a normal page load send? *Test:* record CDP `Network.webSocketFrameSent` over all pages of the reference project with every write blocked; classify the commands.
6. **Watchdog coverage.** Does it detect every HMI modal (VsShellUtilities message boxes, WPF MessageBox, TcHmiHelper.ShowException)? Does `SuppressUI` silence any of them? *Test:* provoke FileAlreadyExists, a `.hmiproj` reload prompt and a dirty-document reload in Phase 0e.
7. **Scratch server.** Does TcHmiSrv start with the ADS extension disabled in the copy and without an IDE or Engineering licence? Is a copy of the restored package versions enough (what size)? *Test:* Phase 6 spike; start, `GET /`, ListSymbols, render.
8. **node availability.** Does TE2000 or XAE ship node.exe (how does TcHmiEmittedList find it)? *Test:* inspect the TE2000 install and process command lines during an IDE build.
9. **Compiled `.js` as Content items.** Should the emitted `.js` also be a Content item so publish includes it? *Test:* compare three real `.hmiproj` files of different generations and a build's file list.
10. **Older project generations.** Do 1.12-generation projects (packages 12.7xx, no Server.Engineering package) expose the same automation object and TargetPartial behaviour? *Test:* run Phase 1 and 2 tools on one local 1.12 project.
11. **Multiple HMI projects.** How should HMIs in a separate `.sln` (for example ExampleHmi.sln next to ExamplePlc.sln) and solutions with several HMI projects be located and disambiguated? *Test:* locator unit tests over a local projects tree, and a user decision on whether sibling solutions are searched automatically.
