# Engineering automation tools

These tools extend the existing XAE connection/session and run COM work on its STA
thread. They work with either a server-created IDE or an attached interactive IDE.
They use late binding plus minimal raw COM interface declarations, so building does
not require TwinCAT interop assemblies. The APIs were cross-checked against
[TcAutomation](https://github.com/Beckhoff-USA-Community/TcAutomation) and Beckhoff's
[Automation Interface documentation](https://infosys.beckhoff.com/content/1033/tc3_automationinterface/index.html).
TcAutomation is not added as a dependency or vendored into this repository.

## Tool reference

| Area | Tools |
|---|---|
| Solutions and TwinCAT projects | `create_xae_solution`, `add_twincat_project`, `list_twincat_projects`, `select_twincat_project` |
| Project configuration | `get_xae_tree_xml`, `get_xae_target_net_id`, `set_xae_target_net_id`, `set_xae_target_platform` |
| EtherCAT | `create_ethercat_master` (also TE1111 simulation devices), `create_ethercat_box`, `get_device_adapter`, `set_device_adapter`, `export_ethercat_eni`, `import_ethercat_eni` |
| Variable mappings | `get_mapping_info`, `apply_mapping_info`, `link_xae_variables`, `unlink_xae_variables`, `generate_xae_mappings`, `check_xae_variable_links` |
| Real-time tasks and CPU settings | `create_realtime_task`, `add_task_image_variable`, `get_xae_task_settings`, `configure_xae_task`, `configure_xae_realtime_cores` |
| PLC projects and libraries | `add_plc_project`, `add_plc_library`, `add_plc_placeholder`, `remove_plc_reference`, `set_plc_library_parameter` |
| PLC sources and tasks | `import_plc_source_files`, `add_plc_task`, `check_plc_objects`, `set_plc_boot_project` |
| Visualizations | `list_visualizations`, `read_visualization`, `render_visualization`, `set_visualization_properties` |

The existing source editing, PLC object CRUD/PLCopen import/export, build/clean,
save, configuration activation and restart tools remain available.

### PLC objects and members

`create_plc_object` creates any of these kinds; the parent decides where it goes:

| Kind | Parent | Options |
|---|---|---|
| `Folder`, `Program`, `Function`, `FunctionBlock` | project node or folder | `returnType` (function), `extends`, `implements` (program, FB) |
| `Interface` | project node or folder | `extends` |
| `Struct`, `Enum`, `Union`, `Gvl`, `ParameterList` | project node or folder | `declaration` (complete text) |
| `Alias` | project node or folder | `baseType` (e.g. `STRING(80)`) or `declaration` |
| `Action` | program or FB | |
| `Method` | program, FB or interface | `returnType`, `accessModifier` |
| `Property` | program, FB or interface | `returnType` (required), `accessModifier`, `accessors` (`GetSet` default, `Get`, `Set`, `None`) |
| `PropertyGet`, `PropertySet` | property | `accessModifier` |
| `Transition` | SFC program or FB | |

TwinCAT creates a property without its Get and Set, so the tool adds them and returns
their tree paths in `Children`. Write member code with `write_plc_object_declaration` /
`write_plc_object_implementation` on the returned paths (for example
`...^FB_Motor^P_Speed^Get`), then save. `pouType` with kind `Pou`, and `Dut`, still work.
The arguments TwinCAT expects for each kind were checked against TwinCAT 3.1.4026 in both
the 32-bit and 64-bit XAE Shell; Beckhoff's own method sample does not work.

### Graphical languages (FBD, LD, SFC, CFC)

- **Create**: `create_plc_object` takes `language` (`ST` default, `FBD`, `LD`, `SFC`, `CFC`,
  `IL`) for programs, functions, function blocks, methods, actions, property accessors and
  transitions.
- **Read**: `read_plc_object_code` (XAE) and `read_pou_source` (file) report
  `ImplementationLanguage` and an `ImplementationView`: the logic rendered as ST-like text.
  FBD/LD networks become statements (`S=`/`R=` for set/reset coils, parallel LD branches as
  `OR`, EN boxes and EXECUTE boxes as `IF ... THEN`), CFC becomes box calls and output
  assignments traced through the connections, SFC an outline of steps, transitions and
  jumps. CFC pins that use the block's default names are not stored in the project and are
  shown as `in1`/`out1`. `search_plc_source` also searches these views.
- **Edit**: read with `includeGraphicalXml=true`, edit the XML, and write it back with
  `write_plc_object_implementation`. Only the same storage format is accepted (FBD and LD
  are both `NWL`; `DefaultViewMode` picks the editor view); ST text never replaces a
  diagram, and malformed XML is refused. PLCopen XML through `import_plc_object` is the
  standard alternative for new logic; it lands at the path recorded in the file.

The view was checked against about 400 real FBD, LD and CFC bodies from project
repositories without a failure; it is for reading only, the XML stays authoritative.

### Visualizations

XAE's automation interface exposes no visualization content, so these tools work on the
`.TcVIS` file:

- **List and read**: `list_visualizations` lists the visualizations of the solution's PLC
  projects. `read_visualization` lists each element with its type, text, position and PLC
  variables; with `element` it lists all of that element's properties.
- **Property names**: a property is stored by Id, the CRC-32 of the element's member path
  (`m_StaticPosition.iX`). About 120 paths from TwinCAT's element descriptions are
  recognised, with aliases for the common ones (`Text`, `Tooltip`, `X`, `Y`, `Width`,
  `Height`, `Variable`, `Image`, `ShowFrame`, `FillColor`, ...). Others are shown and edited
  by Id (`#2477733581`).
- **Edit**: `set_visualization_properties` takes a batch of `{element, property, value}`.
  Values keep their kind: text is written without quotes, numbers are checked against their
  type, booleans take `true`/`false`. Style colors (lists) and adding or removing elements
  are not supported. Run it with `dryRun=true` first to see the before and after values.
- **With XAE attached**: the tool saves all documents, edits a staged copy, deletes the
  visualization from the tree and imports the copy into the same folder, then saves again
  and checks the values on disk. The GUID and project registration stay the same. If the
  import fails, the original file is imported back.
- **Without XAE**: the file is edited directly. Close the visualization in any IDE first.

An unchanged file is written back byte-for-byte, and an edit changes only the edited
values. This was checked on 60 project visualizations, and end to end on a copy of a
project in XAE 4026.

**Render for layout checks.** XAE has no API to render or screenshot a visualization, so
`render_visualization` draws it from the file. It returns the image to the agent, with each
element outlined and numbered. The numbers match `Items` (identifier, type, bounds, text).
`Issues` lists texts that don't fit their element and elements that reach outside the
display. The PNG, the annotated PNG and a layout JSON stay in `outputDirectory`.

- The display size comes from the visualization manager (the first client with a
  specified size). Group children are placed relative to their group.
- Fonts come from the element's font description or style font: size in pixels, and a
  style color such as White. Images are resolved through the project's image pools.
- Text fields show their format (`%d mm`) as the editor does; `sampleValues=true` shows
  sample numbers instead.
- Variables have no values, and lamps are drawn off. Frames and rare element types are
  hatched placeholders. Styles are approximate, since the purpose is checking the layout.

Checked against XAE editor screenshots of two pages and rendered without error for all
185 visualizations in the project repositories (about 70 ms each).

### Disk writes and open editor tabs

XAE offers to reload a file changed on disk only while it is open in a tab, and an open
tab would write its old text back on the next save. Before `write_pou_declaration`,
`write_pou_implementation` or a file-mode `set_visualization_properties` writes a file,
the server closes that file's tab in the attached XAE. A tab with unsaved edits is saved
first, so the change applies on top of them. The result says when a tab was closed.
Without an attached XAE nothing happens.

### Mixed solutions and source scope

Solutions may hold non-PLC projects (TwinCAT OPC UA Server, HMI, Measurement, TwinSAFE);
project listing skips anything it can't read instead of failing. When a solution is opened
or attached, the file-based source tools index only the folders of the PLC projects the
solution references (`.sln` → `.tsproj` → `PrjFilePath` in its `.xti`), not every `.TcPOU`
under the repository, so copies of other PLCs in the same repository no longer make names
ambiguous.

Tool errors now carry their cause (for example `Invalid argument: ...` or the COM error),
not just "An error occurred invoking".

## Results, dry runs and persistence

Every mutation is audited with its operation and target. New mutations return:

- `Applied`, `Succeeded`: true after successful execution.
- `DryRun`: true for policy-only previews, which never invoke COM or touch files.
- `SafetyReason`: the audit/policy decision.
- `Value`: the resulting path, project/item information, or method result.
- `Error`: the error on failure.
- `MayHaveApplied`: true if execution failed after entering the operation; COM
  operations are not transactional, so inspect the IDE before retrying.

An allowed dry run returns `Succeeded=true`, `Applied=false`. It checks policy only;
it does not validate arguments, paths, installed components or IDE availability.
A blocked call returns `Succeeded=false`, `Applied=false` without invoking COM.
Cancellation propagates as cancellation; a COM call already executing cannot be
interrupted safely and may have changed the project.

`check_plc_objects` returns the compiler's boolean verdict in `Value`;
`Succeeded` reports whether the call completed. `check_xae_variable_links` reports
command completion, not a validation verdict. Use `get_build_errors` for diagnostics.

Configuration edits normally affect the IDE's in-memory project. Call `save_project`
to persist and `build_project` to compile. Solution creation saves the new .sln;
ENI exports write their output file immediately. Existing solution/export files and
nonempty new-project directories are refused rather than overwritten.

`set_plc_boot_project` requires `AllowDownloads` because it invokes
`GenerateBootProject(true)` on the selected target. Build first. Other new tools
are audit-only and issue no configuration activation, restart, live core-isolation
command or ADS write. No general-purpose COM/IDE-command or ConsumeXml execution
endpoint is exposed.

## Typical workflows

### Work on an existing solution

1. Use `list_xae_shell_instances` and `attach_xae_shell`, or `open_xae_project`.
2. Call `list_twincat_projects`, then `select_twincat_project` if necessary.
3. Use the configuration tools, then `save_project` and `build_project`.

Selection applies to all system-manager operations, including existing tree and
activation tools. Source tools continue to index the whole solution folder.
The selected project resets when the solution changes or the session disconnects.
The XAE target Net ID and the MCP ADS target are independent.

### Create a project

1. Start disconnected; call `create_xae_solution` with a new absolute .sln path.
2. Call `add_twincat_project` with a project name and the full path to an installed
   `TwinCAT Project.tsproj` template. The new project becomes selected.
3. Call `add_plc_project` with an installed template name, normally
   `Standard PLC Template` or `Empty PLC Template`.
4. Import `.TcPOU`, `.TcGVL`, `.TcDUT` files using `import_plc_source_files`,
   or use the existing PLC object creation/editing tools.
5. Save and build.

### Configure EtherCAT and mappings

1. Create an EtherCAT master, then couplers/terminals using installed ESI product
   identifiers, e.g. EK1100 and EL1008. No physical scan is performed.
2. Configure the adapter GUID and 12-digit hexadecimal MAC using `set_device_adapter`.
3. Configure tasks; save and build the PLC so process-image symbols exist.
4. Link exact variable tree paths, or apply a `VarLinks` XML document.
5. Generate/check mappings if supported by the installed shell, then save/build.

ENI import targets TE1111 simulation devices and requires that integration to be
installed. Mapping-generation commands can be unavailable in some XAE versions;
those errors are returned. Commands select the chosen project in Solution Explorer
before executing, and fail if selection is unavailable instead of acting on an
unrelated focused project.

### Configure tasks

Create a real-time task with or without process image. `configure_xae_task` accepts
positive `cycleTimeUs`, priority 1..255 and zero-based `coreId` 0..63. Omitted
settings are preserved. Task XML uses 100 ns units; module-context cycle times use
nanoseconds. `configure_xae_realtime_cores` updates project CPU counts and per-core
base times; it never applies isolation directly to the running target.

For a referenced PLC task, create the real-time task first with `withImage=false`,
then call `add_plc_task` with the PLC project, task and program names.

### Run TcUnit tests

The PLC project needs the [TcUnit](https://tcunit.org) library and a program that
calls `TCUNIT_RUN()`. Point the XAE project at a test or simulation target, not
production.

1. `run_tcunit_tests` with `plcName` (or without it if boot-project autostart is
   already on). It builds, stops on build errors, activates the configuration,
   restarts TwinCAT and waits up to `timeoutSeconds` (default 120) for TcUnit's
   "TESTS FINISHED RUNNING" summary in the XAE error list. It needs `AllowDownloads`
   and `AllowRuntimeStateChanges` and refuses a target on `Safety:BlockedNetIds`.
   `dryRun=true` reports the safety decisions only.
2. The result has totals, `Passed`, each suite and test with its status and assert
   message, and the `FAILED TEST ...` assertion lines.
3. `get_tcunit_results` parses whatever is in the error list now (the latest run
   only), without running anything.

Per-test detail needs TcUnit's extended results (`LogExtendedResults`, on by default
since TcUnit 1.2). Without them only the totals and failure lines are reported.

## Verification

Run automated tests without the existing hardware-affecting E2E tests:

```powershell
dotnet test TwinCatMcp.slnx --filter 'FullyQualifiedName!~XaeShellAutomationE2eTests'
```

After building Debug, verify actual stdio tool discovery and dry-run/policy paths:

```powershell
python tests/configuration_mcp_smoke.py
```

Add `--live` for read-only checks against the first accessible running shell.
Add `--template 'C:/path/to/TwinCAT Project.tsproj'` to create a separate scratch
solution and test configuration mutations. Scratch outputs/logs remain under
`obj/mcp-smoke/`. The script performs no activation, boot-project generation,
runtime state change or ADS write. Run with the same Windows user/elevation as XAE.
