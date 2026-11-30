# TwinCAT HMI (TE2000): verified behaviour

What the TwinCAT HMI tools rely on, checked hands-on, by topic. The tools are described in
[AUTOMATION.md](AUTOMATION.md#twincat-hmi-te2000), their safety rules in [SAFETY.md](SAFETY.md#twincat-hmi-te2000) and
the plan in [TE2000_HMI_PLAN.md](TE2000_HMI_PLAN.md).

**Test bed.** TE2000 14.19.60.1, TcXaeShell 64-bit, Server.Engineering 22.0.7983 (server 14.5.73), Framework 14.4.5,
TypeScript 5.9.2, on scratch copies of a real 14.x HMI project (tsconfig `module: none`), each opened
only in an XAE the MCP server launched, with its ADS runtimes set READ_ONLY. ES module facts come from a TE2000 starter
project (tsconfig `ES2022`, Framework 14.8.48, Server.Engineering 25.0.319) created in such an XAE. Facts marked
*(not verified)* are open.

## Automation object and interop

- `DTE.GetObject("Beckhoff.TcHmi.1.12")` returns `ITcHmiAutomation` (`Version` 1), also from an external process
  through the ROT. Every Ide-mode call checks `Version == 1` and reads `GetProcessId()` for the dialog watch.
- The type library exports every interface as a dual dispinterface **without inheritance**, and DISPIDs repeat
  across interfaces (`0x6002000D` is `ITcHmiItem.DeleteChild` but `ITcHmiProject.AddNuGetPackage`). A project
  object's default IDispatch only knows `ITcHmiProject`, so inherited members (`ITcHmiItem.LookupChild`, `name`,
  `ITcHmiError.LastError`) fail late-bound.
- `src/TwinCatMcp.Automation/Hmi/TcHmiInterop.g.cs` declares each interface as `[ComImport, InterfaceIsIDispatch]`
  with explicit DispIds, generated from the installed `TcHmiAutomation.tlb` by `scripts/gen-hmi-interop.ps1`. A cast
  queries the object for that interface and invokes through its own IDispatch. `HmiInteropTests` checks every declared
  DispId against the installed type library (skipped without TE2000); regenerate when it fails.
- Overload dispatch names carry a `_2` suffix (`GetHmiProject_2(name)`, `AddItem_2`, `AddExistingItem_2`).
- The project is found through `GetHmiProjects()` by name or by `GetProjectInformation().ProjectDirectory`, then
  `IsReady()` is polled for up to 30 s. No RCW is kept across calls.
- `XaeShellSession.WithHmiAsync` runs TE2000 calls on the STA thread and `WithIdeWatchAsync` runs DTE calls for HMI
  documents; both watch for modal dialogs (see [Dialogs](#dialogs)).
- The HMI interface IIDs are registered only under WOW6432Node; cross-process QI from the 64-bit MCP worked on the test
  machine *(not verified on a clean install)*.

### DISPID table

Generated from `TcHmiInterop.g.cs` (307 members on 35 interfaces). The members the tools call:

| Interface | Member | DISPID | Used by |
|---|---|---|---|
| `ITcHmiAutomation` | `Version` | 0x60020000 | every Ide-mode HMI call (must be 1) |
| `ITcHmiAutomation` | `GetProcessId` | 0x60020005 | every Ide-mode HMI call (process for the dialog watch) |
| `ITcHmiAutomation` | `GetHmiProjects` | 0x60020007 | every Ide-mode HMI call (find the project) |
| `ITcHmiProject` | `IsReady` | 0x60020001 | every Ide-mode HMI call |
| `ITcHmiProject` | `build` | 0x60020004 | `build_hmi_project` |
| `ITcHmiProject` | `GetNuGetSources` | 0x6002000C | `manage_hmi_packages` |
| `ITcHmiProject` | `AddNuGetPackage` | 0x6002000D | `manage_hmi_packages` add, update |
| `ITcHmiProject` | `RemoveNuGetPackage` | 0x6002000E | `manage_hmi_packages` remove |
| `ITcHmiProject` | `GetConfigValue` | 0x60020013 | `set_hmi_project_config` (read back), `delete_hmi_item` and `rename_hmi_item` (startup view, login page, resync) |
| `ITcHmiProject` | `ChangeTheme` | 0x60020015 | `set_hmi_project_config` |
| `ITcHmiProject` | `ChangeLocale` | 0x60020016 | `set_hmi_project_config` |
| `ITcHmiProject` | `ChangeStartupView` | 0x60020018 | `set_hmi_project_config`; `delete_hmi_item`, `rename_hmi_item` (registry resync, startup view follows a move) |
| `ITcHmiProject` | `ChangeLoginPage` | 0x6002001C | `set_hmi_project_config`, `rename_hmi_item` |
| `ITcHmiProject` | `GetProjectInformation` | 0x6002001D | every Ide-mode HMI call |
| `ITcHmiProject` | `GetServerInterface` | 0x60020020 | `map_hmi_symbol` |
| `ITcHmiProject` | `AddView`, `AddContent`, `AddUserControl` | 0x60020034, 0x60020035, 0x60020036 | `create_hmi_item` (also through `apply_hmi_scratch_changes`) |
| `ITcHmiProjectInformation` | `ProjectDirectory` | 0x60020001 | every Ide-mode HMI call |
| `ITcHmiItem` | `name` | 0x60020000 | every Ide-mode HMI call (get); `rename_hmi_item` in place (put) |
| `ITcHmiItem` | `PathName` | 0x60020002 | `create_hmi_item`, `create_hmi_function` (read back) |
| `ITcHmiItem` | `LookupChild` | 0x60020007 | `create_hmi_item`, `create_hmi_function` (existence preflight), `delete_hmi_item`, `rename_hmi_item` |
| `ITcHmiItem` | `AddFolder` | 0x60020008 | `create_hmi_item`, `create_hmi_function`, `rename_hmi_item` (move) |
| `ITcHmiItem` | `AddExistingItem_2` | 0x6002000C | `create_hmi_function`, `rename_hmi_item` (move, function rename) |
| `ITcHmiItem` | `DeleteChild` | 0x6002000D | `delete_hmi_item`, `rename_hmi_item` (move, function rename) |
| `ITcHmiError` | `LastError` | 0x60020000 | every Ide-mode write (error text after a call) |
| `ITcHmiServer` | `GetMappedSymbols` | 0x60020008 | `map_hmi_symbol` |
| `ITcHmiServer` | `MapSymbol` | 0x6002000A | `map_hmi_symbol` |
| `ITcHmiMappedSymbol` | `Domain`, `MappedName`, `ReadOnly`, `type` | 0x60020002, 0x60020004, 0x60020005, 0x60020006 | `map_hmi_symbol` |
| `ITcHmiNuGetSource` | `name`, `source` | 0x60020002, 0x60020003 | `manage_hmi_packages` |

Declared and never called: everything else in the file, among them `ITcHmiFile.GetSource`/`SetSource`/`AddControl*`
(pages are written on disk instead, see [Page files](#page-files-and-designer-tabs)), `ITcHmiItem.Remove`, `AddItem*`
and `AddExistingItem`, `ITcHmiAutomation.SuppressUi`, `SaveAllFiles`, `CloseSolution`, `CreateHmiProject` and
`GetHmiProject_2`, `ITcHmiProject.Publish*` and `Clean`, and `ITcHmiServer.WriteSymbol`/`WriteSymbols`/
`WriteSymbolJson`/`UnMapSymbol`/`Shutdown`/`Start`. The generator declares the whole type library so that the DISPID
test covers it; no tool calls a publish, symbol write, unmap or server start/stop member.

Besides TE2000's interfaces the tools use DTE late-bound: `Documents` (`Saved`, `Close`) to save and close a designer
tab, `ItemOperations.OpenFile` to reopen it or to refresh `engineering.html`, `Project.Save(<own full name>)` after a
create (late binding cannot leave out its optional `FileName`), `ProjectItem.Properties.Item("IncludeAs")` for an ES
module script, `SolutionBuild.BuildProject` as the build fallback, and the Error List and Output pane for `IdeErrors`.

## Ownership matrix

Who writes which file of an HMI project. "IDE" means only through TE2000 calls; "MCP" means the MCP writes the file
itself with the [page write protocol](AUTOMATION.md#write-protocols) or a registry span edit.

| File | IDE owns | MCP in Ide mode | MCP in Files mode | Never written by the MCP |
|---|---|---|---|---|
| Pages: `*.view`, `*.content`, `*.usercontrol` | designer tabs (saved and closed before a write) | page protocol | page protocol | |
| `*.usercontrol.json`, `*.function.json` | | page protocol | page protocol | |
| Scripts `*.ts`, `*.js`; styles `*.css`, `*.theme`; `*.localization` | | page protocol (new scripts staged and added by the IDE) | page protocol | |
| tsc output (`.js`, `.d.ts`, `.js.map` next to a `.ts`) | build | `compile_hmi_scripts`, `create_hmi_function` | same | outside the project, in never-written folders |
| `*.hmiproj` | yes (writes it on project save) | no | span edits as MSBuild `AddItem` writes them | |
| `Properties/tchmiconfig.json` | yes (rebuilt from the project tree) | no | span edits (`views`, `content`, `userControls`, `userFunctions`, `dependencyFiles`, `startupView`, `activeTheme`, `loginPage`) | |
| `tsconfig.json`, `tsconfig.tpl.json` | yes (`files` list) | no | span edits of `files` | |
| `tchmi.project.Schema.json` | yes (designer typing, regenerated on load) | no | no | yes (no tool writes it) |
| `engineering.html`, `liveview_*.html` | yes (designer output) | | | yes |
| `packages.config`, `Packages/` | IDE and NuGet (`AddNuGetPackage`, restore) | `manage_hmi_packages` through `AddNuGetPackage`/`RemoveNuGetPackage` | `restore_hmi_packages` runs `nuget.exe`, which fills `Packages/` | yes (the MCP itself never edits them) |
| `Server/**` (server config, keys, user management) | IDE and server | | | yes; read through an allow-list only. Scratch copies get their own edited copy |
| `tchmipublish.config.json`, `tchmi.framework.Schema.json` | yes | | | yes |
| `bin`, `obj`, `.engineering_servers`, `node_modules`, `.vs`, `.git`, `backup_*`, `Server_1.10_backup` | build, server, IDE | | | yes |
| `mcp-preview-*.html`, `mcp-preview-host-*.view` | | | generated into scratch copies only | |

Side effects of the IDE that look like agent changes: opening a project while another instance serves it moves the
engineering server port, and the IDE writes the new port into the `.hmiproj` (`HmiCommunicationServerPort`,
`HmiCommunicationServerAuthPort`) and `Server\TcHmiSrv\TcHmiSrv.Config.default.json`.

## Dialogs

TE2000 raises modal prompts that `SuppressUI` does not silence and that block the IDE's STA thread (every COM call
then waits). The tools never answer, click or close one: a `WM_CLOSE` on the overwrite prompt was observed to
**overwrite the existing page with the empty template**, so "cancel" is not safe either.

| Action | Prompt | How the tools avoid it |
|---|---|---|
| `AddView`/`AddContent`/`AddUserControl`/`AddExistingItem_2` over an existing file | "A file with the same name … already exists. Do you want to overwrite it?" (`#32770`, Yes/No) | Preflight on disk and with `LookupChild` for the file and every dependent; `create_hmi_item`, `create_hmi_function` and rename targets refuse an existing path |
| Disk write to a file open in a designer tab with unsaved changes | "The file has unsaved changes inside this editor and has been changed externally. Do you want to reload it …" (Yes / Yes to All / No / No to All) | The tab is saved and closed before every write and the file re-hashed; a clean tab reloads silently, but tabs are closed anyway |
| Disk write to a file open in a second XAE | The same reload prompt in the other XAE, which no watchdog sees | `IdeShared` and `IdeElsewhere` refuse writes |
| Writing the `.hmiproj` on disk while the project is loaded | Reload prompt (traced in TE2000 sources) | Never written in Ide mode |
| Closing a page while the designer is still loading it | "TwinCAT HMI: The designer is still loading. Please wait and try again in few seconds." (OK) | `refreshDesigner` leaves the page it opened in its tab |
| `AddNuGetPackage` of a package with a licence | Licence acceptance *(not observed; a PDFViewer update raised none)* | Watched and reported, never accepted |
| tsc writing an output that is open in XAE | Reload prompt | Outputs open with unsaved changes refuse the emit; a dialog after tsc is reported |
| `open_xae_project` | Any modal during the open | Reported as an error with its text; a stall times out after `Automation:OpenTimeoutSeconds` |

**Detection.** `HmiIdeGuard.FindModalDialogs(pid)` lists visible windows of the XAE process whose owner window is
disabled, which covers Win32 (`#32770`) and WPF modal windows, with title, text and button labels, read without
touching them. `WithHmiAsync` and `WithIdeWatchAsync` poll it every 1.5 s while a call runs, and the lifecycle tools
keep polling during the waits after a TE2000 call (registry, `packages.config`, server restart, Error List). When one
appears the tool returns `Blocked` (title, text, buttons) and `MayHaveApplied` where the call had started. The blocked
call stays on the STA thread, so later HMI calls fail fast with the same report and other XAE tools queue behind it
until the user answers the dialog in XAE. A DTE call for HMI documents is not made at all when the XAE's process id is
unknown (a dialog could not be detected).

## Items: create, delete, rename, move

- `AddUserControl("Folder/X")` creates the `.usercontrol` and `.usercontrol.json`, the `.hmiproj` Content items with
  `DependentUpon` (written on project save), the `tchmiconfig.userControls[]` entry and the type in
  `tchmi.project.Schema.json`. No dialog. `AddContent` writes the `tchmiconfig` entry at once and the `.hmiproj` item
  on the next project save.
- `AddContent("Sub\\X")` and `LookupChild` take `\`; paths are stored with `/` in `tchmiconfig.json`.
- `AddContent` into a folder that is not in the project yet works after `ITcHmiItem.AddFolder` for each missing folder.
- `AddView("Folder\Name")` for a view in a subfolder wrote `Folder\Name.view.view` (twice, with two different names);
  a view at the root, and contents and user controls in a folder, are named correctly.
- A new view or content whose name is already the id of a control on another page gets the root id `<name>_1`.
- TE2000's item templates (`Templates\ItemTemplates\TwinCAT HMI\*_Hmi`) write the root start tag one attribute per
  line and an empty element (`></div>`). A new content is a fixed 800x640 px root; a new user control 100 % x 100 % with
  a 500x500 creator viewport; a new view content-sized with a 100 % minimum.
- `root.DeleteChild("Folder\\X.content")` (a relative path on the project root) removes the file and the project item
  permanently but leaves the `tchmiconfig` entry; `ChangeStartupView(<current startup view>)` makes the IDE resync it
  away, and after a project save `.hmiproj` and `tchmiconfig.json` are back to their bytes from before the item was
  created. `DeleteChild` of a `.usercontrol` removes its `.usercontrol.json`; of a folder, the folder item and
  everything under it. `ProjectItem.Delete()` (DTE) also leaves the entry stale.
- Setting `ITcHmiItem.name` renames the file on disk and the project item in place (a user control with its
  `.usercontrol.json` and `DependentUpon`), no dialog; the page is served at the new URL at once.
- A move: `AddFolder` for a new folder, `AddExistingItem_2(name, staged, [dependents])` into it (registered like
  `AddContent`; a user control in `userControls[]` and the schema regenerated), then `DeleteChild` of the original and
  the resync: no stale entry, no dialog. `AddExistingItem_2` throws "Target file already exist" over an existing file.
- `AddExistingItem_2` on the project root itself copies the file but registers nothing (returns null): moves into the
  root are refused.
- Moving the startup view: `AddExistingItem_2` of the copy, `ChangeStartupView(<copy>)` while the original still
  exists, then `DeleteChild` of the original. No dialog. `ChangeLoginPage` the same way *(not verified live)*.
- A function renamed by staging the `.ts` and `.function.json` under the new name, `AddExistingItem_2` in the same
  folder and `DeleteChild` of the original: `userFunctions[]`, `tsconfig.json` and `tsconfig.tpl.json` follow, the
  `.hmiproj` lists only the new item, the rewritten `%f%` call and the carried-over `.js` serve with HTTP 200, and a
  build reports no new errors.
- References rewritten on disk (closed tabs) render in the next preview without a build: a region's
  `data-tchmi-target-content` after a move, a page's `%f%` call after a function rename.

## Registries: what the IDE writes

Captured byte for byte from Ide-mode calls on scratch copies (snapshots of `.hmiproj`, `tchmiconfig.json`,
`tsconfig.json` and `tsconfig.tpl.json` after every call); Files mode (`HmiFilesRegistry`, `HmiFilesItemRegistry`)
reproduces them.

- **`.hmiproj` on add.** One `<Content Include="Folder\Name.ext">` with `<SubType>Content</SubType>`; a
  `.usercontrol.json` or `.function.json` also with `<DependentUpon>Folder\Name.usercontrol</DependentUpon>` (or the
  `.ts`); a folder new to the project gets `<Folder Include="Folder\" />` (trailing backslash; `Pages\` and
  `Pages\Sub\` for a nested one; none when the project already has items in it). Each element goes where MSBuild's
  `AddItem` puts it: in the first item group with that item type, before the first item whose Include sorts after it,
  else after the last one.
- **Sort order is ordinal ignoring case**, so `Area1b\` sorts before `Area1\` (`B` is 0x42, `\` 0x5C) in the `.hmiproj`,
  while in `tchmiconfig.json` `Area1/Motors.content` sorts before `Area1b/Overview.content` (`/` is 0x2F).
- **`tchmiconfig.json` on add.** An entry in `content` (`url`, `preload`, `keepAlive`, `loadSync`, `preloadBindings`,
  all false), `views` (the same without `loadSync`) or `userControls` (`url` only), before the first entry whose url
  sorts after it; two-space indent, CRLF, no final newline. `ChangeStartupView` replaces the value in place.
- **A function through staged `AddExistingItem_2`.** `.hmiproj`: the `.function.json` (with `DependentUpon` of the
  `.ts`) and the `.ts` as Content items in sorted place, no `IncludeAs`. `tchmiconfig.json`: `{"url": "F/Name.js"}` in
  `userFunctions` in url order, `{"name": "F/Name.js", "description": "", "type": "JavaScript"}` in `dependencyFiles`.
  `"F/Name.ts"` appended to `files` in both tsconfig files. A code-behind gets the `.ts` item, the `dependencyFiles`
  entry and the tsconfig entry only. `%APPDATA%\NuGet\NuGet.Config` stays unchanged.
- **`dependencyFiles` order depends on the IDE session.** Entries the file had when the project was loaded stay first;
  scripts added in the same session are kept sorted among themselves after them. For the first script after a load
  that is "append", which is what Files mode does.
- **Rename in place** keeps the `.hmiproj` element where it is with the new Include (so it can end up out of sort
  order); `content`, `views`, `userControls` and `userFunctions` entries move to their sorted place; a `dependencyFiles`
  entry is renamed where it is.
- **Move or function rename** re-inserts the `.hmiproj` elements in sorted place (the old folder's Folder item stays);
  a renamed `.ts` leaves tsconfig `files` and is appended with its new path; the `dependencyFiles` entry keeps its place
  with the new name. Phase 5 once saw the old `.js` `dependencyFiles` entry stay after a function rename; the later
  18-step capture did not.
- **Delete** of a content, user control (with its JSON), function (with `.function.json`, `userFunctions`,
  `dependencyFiles` and tsconfig entries) or code-behind leaves no registry entry; the folder's Folder item stays.
- **`.usercontrol.json` from the template**: `$schema` is `./` plus the path from the JSON's folder to
  `Packages\Beckhoff.TwinCAT.HMI.Framework.<v>\runtimes\native1.12-tchmi`, then `/Schema/UserControlConfig.Schema.json`.
- **`tchmi.project.Schema.json`**: the IDE adds a definition per user control it adds; neither a disk write nor
  `SetSource` of a `.usercontrol.json` refreshes it (regenerated on project load, used for designer typing only).
  Files mode does not write it, and opening and saving the project did not add Files-mode user controls either.
  Nothing reads it at runtime.
- **Golden fixtures.** `tests/TwinCatMcp.Hmi.Tests/Fixtures/IdeCreate` holds the page, `.usercontrol.json` and
  registry elements TE2000 wrote for a view at the root, a content in a new folder and a user control in that folder
  (UTF-8 without BOM, CRLF, a final newline in page files and `.usercontrol.json`, none after a tchmiconfig entry);
  `Fixtures/IdeLifecycle` replays the 18-step script and lifecycle sequence with neutral names.
- **Result.** After each of six creates and a startup view change, and after each of 18 script and lifecycle steps,
  Files mode gave the same SHA-256 as the IDE for `.hmiproj`, `tsconfig.json` and `tsconfig.tpl.json` (the IDE's port
  line aside) and for `tchmiconfig.json` except the session order of `dependencyFiles`. Opening a Files-mode copy in an
  XAE and saving it changed none of the files. `validate_hmi_project` gave the same counts on both copies. Files Files
  mode removed were in the Recycle Bin afterwards (SHFileOperation with FOF_ALLOWUNDO, no dialog).

## Page files and designer tabs

- A disk write while the file's designer tab is clean: silent reload, the buffer has the new text, no dialog. Dirty:
  the blocking reload prompt (see [Dialogs](#dialogs)).
- A page written on disk while its tab is closed shows in the next preview without a build; reopened with
  `ItemOperations.OpenFile` the tab shows the new text.
- `SetSource(text)` writes the file at once as UTF-8 without BOM, keeps CRLF and saves the DTE project as a side
  effect; per the TE2000 sources it returns true even when the write fails (the error goes only to the Error List). It
  brings nothing over a disk write and is not used.
- Per the TE2000 sources `ITcHmiFile` caches its parsed DOM, so a fresh `LookupChild` is needed per call.

## User controls

- **Parameter names.** TE2000's user control editor writes a parameter as `"name": "data-tchmi-" + the lower-case
  property name` without dashes (`TextFontSize` → `data-tchmi-textfontsize`), then `displayName`, `visible`, `type`,
  `category`, `description`, `defaultValue` (when set), `requiredOnCompile`, `readOnly`, `bindable`, `heritable`,
  `propertyName`, `propertySetterName` (`set<Name>`), `propertyGetterName` (`get<Name>`) and `refTo`. Every user
  control in the local project repositories follows this. A host carries the value as an attribute of that name.
- **Host markup.** A placed user control is `<div id="<Name>_<n>" data-tchmi-type="TcHmi.Controls.System.TcHmiUserControlHost" …>`
  with the other attributes sorted by name (`data-tchmi-target-user-control` among them), the parameter values
  (defaults included) as attributes, and an empty body (`>`, blank line, `</div>`).
- **A `.usercontrol.json` written on disk** is used by the next preview at once (a host rendered a new parameter
  value without reloading the project).
- A user control must be listed in `tchmiconfig.userControls[]`, or the runtime reports "Required TargetUserControl …
  is missing".

## Scripts and TypeScript

- **Staged `AddExistingItem_2`** with a `.ts` and its `.function.json` registers the function (above) with no prompt.
  A staged **`.js`** with its `.function.json` was copied but `AddExistingItem_2` returned no item and nothing was
  registered, so only TypeScript is created.
- **Dependency type comes from `Include As`.** The `.js` is registered with the type of the `.ts` item's `IncludeAs`
  property, not the type in the `.function.json`; without it the type is `JavaScript`, and in an ES module project the
  browser then fails with "Cannot use import statement outside a module". `IncludeAs` is an enum
  (`TcHmiCore.Html.Generator.ModuleFileType`: Javascript 0, JavascriptModule 1, DoNotInclude 2); setting
  `ProjectItem.Properties.Item("IncludeAs").Value = 1` through DTE (a string is refused) made the IDE register
  `EsModule`, and the function's `%f%` binding rendered in the starter project.
- **Item templates.** TE2000 14.19 ships only ES module function and code-behind templates (`Functions\FunctionTs_Hmi`,
  `Code Behind\CodeBehind_Ts`, `import … from 'Beckhoff.TwinCAT.HMI.Framework/index.esm.js'`, `EsModule`). The item
  wizard (`AddItem_2`) forces `IncludeAs=JavascriptModule` and edits the user's NuGet.Config; the tools bypass it. For
  `module: none` the namespace form of the 1.12 generation (`module TcHmi.Functions.<ns>` + `registerFunctionEx`,
  dependency type `JavaScript`) compiles with zero diagnostics, registers, and `TcHmi.Functions.getFunction` finds it.
- **`.function.json`** must follow the Framework's `FunctionDescription.Schema.json`: a `version` block, the function
  under a `function` object, `required` as a boolean. A flat hand-written file was rejected at load ("Response is no
  valid function JSON", function not registered) although a `%f%` expression calling the script still rendered.
- **Compiling.** TypeScript compiles only when tsc runs: `node Packages\Microsoft.TypeScript.MSBuild.<v>\tools\tsc\tsc.js
  -p <HMI> --listEmittedFiles --pretty false` writes `.js`, `.d.ts` and `.js.map` next to the `.ts` in about 1 s per
  function, and the engineering server serves the new `.js` at once. Node comes from Visual Studio's
  `MSBuild\Microsoft\VisualStudio\NodeJs\node.exe` or PATH, as the TypeScript MSBuild targets probe; TcXaeShell ships
  none.
- **Starter project.** `DTE.Solution.AddFromTemplate` with `StarterPrj_PackagesConfig\StarterPrj.vstemplate` (wizard
  `TcHmiWizardGeneral.TcHmiWizGeneral`) in a hidden XAE created a project without any dialog in about 45 s, restored
  its packages and started its engineering server.

## Engineering server and previews

- **Command line** of a server an XAE started: the package's `runtimes\win-x64\native\TcHmiSrv.exe
  --endpoint="http://127.0.0.1:<p>" --forceAuthEndpoint="http://127.0.0.1:<p+10000>" --requireAuth=1 --silent=true
  --creator=true --storage=TcHmiTextStorage --storageDir="<HMI>" --storageName=Server --extensionDir="all=<native
  folder>"`, working directory `<solution>\.engineering_servers\<Project>`. The loopback endpoint needs no login.
- **The port moves** when the configured one is busy (3003 → 3004 for a second copy), and the IDE writes the new port
  into the project (see [Ownership matrix](#ownership-matrix)). Read the endpoint from the running server's command
  line, never from the project.
- **Locating servers.** A leftover `TcHmiSrv.exe` can keep the command line of a server whose IDE is gone (parent
  missing, no listening port); servers are matched by parent XAE process and listening port. Ending an XAE the MCP
  launched (`disconnect_xae_shell terminate=true`) can leave its server running; `close_project` first stops it.
- **An IDE can hold a project without a server.** XAE keeps no file of a loaded solution open (the Restart Manager
  found none of 5715 files held), but titles its main window `<solution> - TcXaeShell`, hidden or not; `GetWindowText`
  reads that without attaching. Files mode, `restore_hmi_packages` and deleting a scratch copy check window titles and
  command lines besides the servers.
- **`engineering.html?TargetPartial=<path>`** renders a view, content or user control on its own in a plain browser
  while the IDE runs. `engineering.html` is written by the designer when a page is opened; a project never opened in
  the designer has none. It keeps the port it was generated with; the preview guard points the page's WebSocket back at
  the server that served the page.
- **Designer look** (`TCHMI_DESIGNER`): TcHmi registers no triggers (`TriggerManager.register` returns at once), writes
  no bindings back and reads no PLC symbol; the markup comes from the IDE designer through server events
  (`CreateEvent` on the designer domain). Project scripts load through static `<script src="/<path>.js" defer>` tags
  that the designer writes when it opens a page; a function registered later logs `Function "…" is not registered`
  until a page is opened again. All pages of the test project loaded under the preview guard with no legitimate
  frame blocked; every designer command other than registering and asking for content is blocked.
- **Runtime look.** The framework always starts with `startupView` from `tchmiconfig.json`, whatever the page body
  holds (`TCHMI_TARGET_PARTIAL` is used only with `TCHMI_DESIGNER`), and `TCHMI_CONFIG_OVERRIDE` only overrides
  `basePath` and the socket in engineering mode. `TcHmi.View.load(url)` after `onInitialized` loads any view file,
  registered or not. Desktop.view rendered with 0.6 % of pixels different from the designer look; a content in a
  region kept the designer layout (theme background instead of the designer's white canvas and outlines).
- **A server no XAE started is a runtime server.** Started on a copy (its own package, free ports) TcHmiSrv loads
  every extension and listens, but answers every HTTP request with **460 License Expired** on a machine without a
  TF2000 license: the engineering server is licensed through the IDE. Without the `TcHmiUserManagement.*.json` files it
  starts with its default users; with the copy's ADS runtimes disabled the ADS extension logs "Connected to the local
  TwinCAT system" and reads no PLC. Serving pages from such a server *(not verified: no licensed machine)*.
- **Headless Edge 158**: `--force-webrtc-ip-handling-policy` has no effect (a seeded `Default\Preferences` with
  `webrtc.ip_handling_policy` does); `Target.createTarget` puts pages in one window as hidden tabs unless
  `newWindow:true` (hidden tabs never produce full-page captures and throttle timers); `window.open` works without a
  user gesture.
- Timing on the test project: cold preview 6.3 s, reload 2.7 s, unchanged page 0.25 s.

## Build, packages and symbols

- `ITcHmiProject.Build(Type.Missing, false)` returns after about 9 s with no dialog; right afterwards the IDE rejects
  DTE calls for a moment (`RPC_E_CALL_REJECTED` reading the Output pane), so the Error List and pane are read again
  until they answer.
- `AddNuGetPackage("C:\ProgramData\Beckhoff\NuGetPackages", "Beckhoff.TwinCAT.HMI.PDFViewer", "14.6.4")` updated the
  pinned 14.4.1 in place without a dialog: `packages.config` rewritten, the package restored into `Packages`, the
  engineering server listening again within the call; the IDE then rejects DTE calls for a few seconds.
- `GetNuGetSources()` returns the user's NuGet.Config sources plus "Microsoft Visual Studio Offline Packages". TE2000's
  offline feed is `C:\ProgramData\Beckhoff\NuGetPackages` (flat `.nupkg` files of many versions). The automation
  interface has no restore member; restore runs through the IDE (on load and build) or TE2000's `bin\nuget\nuget.exe`.
- `ITcHmiServer.MapSymbol(name, mapping, "ADS")` returns false (LastError "server request") while the ADS runtime is
  unreachable, with the mapping as stored (`PLC1::MAIN::bStart`) and with the dotted name alike: the server resolves
  the symbol from the running PLC. Existing mappings store `NAME` "PLC1.A.B" with `MAPPING` "PLC1::A::B". That failed
  call still adds an access entry for the name to `USERGROUPS/__SystemUsers/SYMBOLS` of `TcHmiSrv.Config.default.json`,
  which the IDE writes on the next project save. A mapping with a reachable runtime *(not verified)*.

## Server configuration

- `Server/TcHmiSrv/TcHmiSrv.Config.default.json` holds private keys, certificates and password hashes;
  `TcHmiUserManagement.Config.default.json`, `TcHmiUserManagement.Config.remote.json` (the publish target's users and
  hashes), `TcHmiUserManagement.Storage.json` and `tchmipublish.config.json` are sensitive too.
- **Other extensions reach the PLC on their own.** `TcHmiEventLogger.Config.default.json` (and its `.remote.json`
  profile) has `TARGET_SYSTEMS.<name>.ADDRESS` = the PLC's AMS Net ID with `ENABLED: true` in every 14.x project; the
  event logger connects to it directly, not through the ADS extension, subscribes to its alarms and can confirm them.
  Scratch copies therefore disable every `TARGET_SYSTEMS` entry and name any other extension whose config still holds
  something that looks like an AMS Net ID or an `opc.tcp://` URL.

## Phase 0 experiments

The spike that settled the interop and the write strategy (scratch copy, owned XAE):

| # | Question | Result |
|---|---|---|
| a | Inherited members through the generated interfaces | **Works**: `name`, `PathName`, `ChildCount` (17; `Childs` returns 16), `LookupChild`, `ITcHmiFile.IsOpen`, `LastError`, `GetConfigValue(StartupView)` |
| b | `AddUserControl` | **Works**, no dialog (see [Items](#items-create-delete-rename-move)) |
| c | Function via staged `AddExistingItem_2` | **Works**, no dialog, NuGet.Config unchanged |
| d | `DeleteChild` and registry resync | Resync through `ChangeStartupView(current)` works |
| e | Add over an existing file | Modal overwrite prompt; `WM_CLOSE` overwrote the page. Never add over a file, never close a dialog |
| f | `.usercontrol.json` on disk vs `SetSource` | Neither refreshes `tchmi.project.Schema.json`; `SetSource` dropped |
| g | Disk write under an open tab | Clean: silent reload. Dirty: blocking reload prompt. Save and close first |
| h | Path separators | `\` works in `AddContent` and `LookupChild`; stored with `/` |
