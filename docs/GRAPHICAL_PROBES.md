# Graphical probes: what XAE does with NWL, CFC and SFC bodies

`GraphicalProbeE2eTests` (in `tests/TwinCatMcp.Automation.IntegrationTests`) asks a real XAE how it stores,
compiles and exports graphical bodies. This page holds the answers. Each row names the TwinCAT build it was
seen on.

## Builds

| Mark | TwinCAT build | Shell | How |
|---|---|---|---|
| 4026 | 3.1.4026.27 | 64-bit, `TcXaeShell.DTE.17.0` | default version |
| 4024 | 3.1.4024.78 | 32-bit, `TcXaeShell.DTE.15.0` | scratch project pinned with `TcVersionFixed="true"` |
| 4026/32 | 3.1.4026.27 | 32-bit, `TcXaeShell.DTE.15.0` | default version; only the saving and editor probes |

"both" means 4026 and 4024 gave the same answer.

A pin to 3.1.4024.22 did not work: the first build of the scratch project never ended (more than 20 minutes,
no dialog). That build has no rows here.

## Running the probes

```powershell
$env:TWINCAT_E2E = '1'
$env:TWINCAT_E2E_PROGID = 'TcXaeShell.DTE.17.0'     # or TcXaeShell.DTE.15.0 for the 32-bit shell
$env:TWINCAT_E2E_TCVERSION = '3.1.4024.78'          # optional: pins the scratch project to this build
$env:TWINCAT_PROBE_OUT = 'C:\temp\probes'           # where the tables, bodies and exports go
dotnet test tests\TwinCatMcp.Automation.IntegrationTests --filter "FullyQualifiedName~GraphicalProbeE2eTests"
```

Each probe launches its own XAE, works in a scratch solution under
`%LOCALAPPDATA%\TwinCatMcp\plc-scratch\hardening-probes`, and ends that XAE by its process id. A dialog is never
answered: the probe records its title and ends its own XAE. Nothing is activated, downloaded or logged in.
Output goes to `<TWINCAT_PROBE_OUT>\shell<version>_<pin>\<probe>\` as `results.tsv`, `log.txt` and the bodies.

TwinCAT compiles only what a task reaches. A build alone says nothing about a POU that MAIN does not call, so
the probes call their programs from MAIN. The error list of an automation-launched shell stays empty; the
probes read the compiler lines from the Build output pane.

## 1. Flag bits (Q1)

A `Flags` object holds a bit set. The probe wrote each value in seven places, built, and exported to PLCopen.
Every write was stored as written (no bit was cleared or added). FBD and LD bodies were both NWL.

| Bit | Operand (contact) | InputFlags entry | Box node | Assign node | Coil (assign target) | FB output operand |
|---|---|---|---|---|---|---|
| 1 | negated input | negated block input | negated block output | negated value (4026 exports an extra NOT box) | negated coil | negated output |
| 2 | set (S) | set (FBD only) | set (FBD only) | not exported | set coil (S=) | set |
| 3 (1+2) | reset (R) | reset (FBD only) | reset (FBD only) | not exported | reset coil (R=) | reset |
| 4 | ignored | ignored | ignored | ignored | **jump**: the operand is the label name | ignored |
| 8 | ignored | ignored | ignored | ignored | **return**: the operand is not used | ignored |
| 16 | rising edge (R_EDGE) | rising edge | rising edge (FBD only) | rising edge on the value | rising edge (FBD only) | rising edge |
| 32 | falling edge (F_EDGE) | falling edge | falling edge (FBD only) | falling edge on the value | falling edge (FBD only) | falling edge |
| 64 | ignored | ignored | ignored | ignored | ignored | ignored |

- **R_EDGE is bit 16 (0x10). F_EDGE is bit 32 (0x20).** Both builds.
- Bits 2 and 3 are one two-bit field: 1 = negated, 2 = set, 3 = reset. Set and reset are spelled on every
  position by the export, also on inputs; only the coil and the operand have a set or reset meaning in the
  editor.
- Flag 4 on a coil whose operand is not a label fails the build: "No such label 'BOUT5' within the scope of the
  JMP statement" (both). Every other value built without errors (both).
- In LD (4026), a coil does not export flags 16/32, a box node does not export 2/3/16/32, and an InputFlags
  entry does not export 2/3. On 4024 the LD export also drops flags on InputFlags entries, on box nodes, on the
  assign node and on FB inputs. This is the exporter; the stored flag is the same on both builds.
- On 4024 the FBD export writes an edge on the assign node as `in(TRUE) AND[In0 edge, In1]` instead of 4026's
  `NOT[In0 edge] -> negated`. Same stored bits.

### Which negation encoding XAE writes for a new pin (Q2)

The probe imported PLCopen FBD with negated and edge pins and read the stored NWL (4026). On 4024 the operand
and coil flags were the same, but the import broke the networks with nested boxes (see below), and the
negation of a box-fed input landed on an operand with an empty name.

- A negated input fed by a variable: `Operand.Flags = 1` on that operand. The box's `InputFlags` entry stays 0.
- A negated input fed by another box: `BoxTreeBox.Flags = 1` on the box that feeds it.
- A negated output: `Flags = 1` on the coil (outVariable) or on the box (block output).
- An edge on an input: `Operand.Flags = 16` or `32`.
- `storage="set"` / `"reset"` on an outVariable: coil flags 2 / 3.

The import never wrote a non-zero `InputFlags` entry. XAE's own encoding for a new negated pin is the flag on
the item that feeds the pin.

### PLCopen import differences

| Finding | Build |
|---|---|
| PLCopen FBD import drops the second consumer of a fanned-out output, and reports success. | 4026 |
| PLCopen FBD import gives a body whose view is empty for some networks (`bOut7 := ?`). | 4024 |
| PLCopen LD import creates the new `LADDER` format (JSON model), not NWL. | 4026 |
| PLCopen LD import fails: "Creation of object ... failed. Object reference not set". | 4024 |
| CFC connector/continuation (connection mark) import fails ("element 2 could not be imported") but leaves a partly created object. | both |
| CFC import keeps only some connections; outputs, the jump and the return are left unconnected. TwinCAT's own CFC export writes no `connection` elements. | both |
| SFC transition conditions must be an `inVariable` wired into `<condition><connectionPointIn>` (the shape XAE exports). An inline ST condition or a `reference` is dropped, and the build fails. | 4026 |

## 2. Reactions to faults in a written body (Q3, Q4, Q5, Q14, Q15 partly)

The base is a seven-network FBD body built by the probe: an InputFlags list on the first box, a shared rung
condition (`BoxTreeDemux`) used twice in network 3, a TON call (ET unconnected, with the empty name the editor
writes), a jump, a label and a return. XAE stored it
byte for byte, it built with no errors, and CheckAllObjects passed (both). Each mutation was written through
the server (with `allowInputMismatch`), read back, built, checked and exported. "Logic" compares the PLCopen
export with the base.

Every row is the same on 4026 and 4024 unless the row says otherwise.

| Mutation | Server dry run | Stored | Build / check | Export | Logic |
|---|---|---|---|---|---|
| none (identity) | accepted | byte for byte | ok | ok | same |
| control: undeclared operand | accepted | as sent | fails: "Identifier 'bUndeclared' not defined" | ok | changed (expected) |
| minified body | accepted | re-laid out by XAE, same model | ok | ok | same |
| tab indentation | accepted | XAE's own layout, same model | ok | ok | same |
| duplicate Id (network 2 reuses an Id of network 1) | accepted with a warning | as sent, not renumbered | ok | ok | same |
| missing Id | accepted | as sent | fails: MAIN "Identifier 'PRG_React' not defined" (the POU no longer loads) | reports success but the POU is missing from the file | lost |
| `ValidIds=false` | accepted | as sent; Ids not renumbered | ok | ok | same |
| TypeList entry missing | accepted | setter applies; the tree item becomes unbound | fails: POU not defined | fails: "object GUID ... is not valid" | lost |
| TypeList GUID wrong | accepted | as above | fails, file read error: "type {...0001} could not be found" | fails | lost |
| `cet` says operand, item `t` says box | accepted | as sent | ok | ok | same |
| InputFlags one short | refused | as sent | fails: POU not defined | POU missing from the file | lost |
| InputFlags one long | refused | as sent | ok | ok | same |
| InputParam names swapped (IN, PT) | accepted | as sent | fails: "Cannot convert type 'BOOL' to type 'TIME'" | ok | changed: pins exported as PT, IN |
| InputParam names and types cleared | refused | as sent | ok | ok | changed: pins exported as In1, In2 |
| dangling `VarId` (999) | accepted | as sent | fails: "Identifier '__PRG_React__B999' not defined" | ok | same |
| duplicate `VarId` (network with the demux copied) | accepted with warnings | as sent | ok | ok | changed: the copied network runs twice |
| `BranchCounter=0` | accepted | as sent | ok | ok | same |
| duplicate label | accepted | as sent | fails: "The label 'LBLEND' is a duplicate" | ok, label on both networks | changed |
| comment with LF | accepted | raw CRLF in the file, read as LF | ok | ok | same |
| comment with CRLF (`&#xD;&#xA;`) | accepted | raw CRLF in the file, read as LF | ok | ok | same |
| comment with CR (`&#xD;`) | accepted | raw CR in the file, read as LF | ok | ok | same |
| title with raw inner quotes `"say "hi" now"` | accepted | as sent | ok | ok | same |
| title with doubled quotes `"say ""hi"" now"` | accepted | as sent | ok | ok | same |
| stale `Operand.Type` (INT on BOOL operands) | accepted | as sent, not refilled | ok | ok | same |
| `Operand.Type` filled | accepted | as sent | ok | ok | same |
| `Instance.Type` of the TON cleared | accepted | as sent, not refilled | ok | ok | same |

What this answers:

- **Q3.** XAE does not renumber Ids, does not reorder the `TypeList`, and keeps the sent indentation of a
  laid-out body when it is its own layout (both). A minified or differently indented body is re-laid out in
  XAE's layout; the model is the same. `ValidIds=false` is stored and changes nothing visible.
- **Q4.** XAE never refills `Operand.Type`, `Instance.Type` or the pin lists (both). The compiler does use the
  pin names when they are there: swapped names break the build. With the lists empty it falls back to the
  function block's interface. The type caches are not used by the compiler.
- **Q5 / Q14.** Inner quotes are stored as sent, raw or doubled. XAE writes line breaks in values as raw
  characters: CRLF stays CRLF and CR stays CR in the file, but any XML reader sees LF for all three. A sent LF
  comes back as CRLF in the file. So the difference is not kept for a reader.
- Faults that make the body unreadable (missing Id, short InputFlags, broken TypeList) are worse than a build
  error: the POU disappears from the compile and from the export, and the export still reports success for the
  first two. The broken TypeList also makes the tree item unbound, and the server's write refuses to restore
  it ("file ... could not be determined"); only the bare setter restored it.
- The server's dry run refuses the InputFlags and pin-list mismatches. It accepts the dangling and duplicate
  `VarId`, the duplicate label and the swapped names, which the compiler then rejects.

## 3. Saving (Q9, Q11)

| Question | Answer | Build |
|---|---|---|
| Does `check_plc_objects` (CheckAllObjects) save? | No. A new object is not in the .plcproj after the check, and an unsaved body stays unsaved. | both |
| Does a build save first? | Yes. The new object is in the .plcproj after the build, and an unsaved body is on disk. The option "save before build" read 0 (save all). | both |
| Does the bare implementation setter write the file at once? | Yes on 4026: the .TcPOU has the new body at once (64-bit and 32-bit shell). No on 4024: the document stays unsaved until a save or a build. | 4026, 4026/32, 4024 |

DTE also says that documents, projects and the solution are saved while the .plcproj does not yet list a new
object (4026). Do not trust the DTE saved flags for that.

## 4. A write while the graphical editor is open (Q10)

| Step | Result | Build |
|---|---|---|
| Open the FBD editor through `ProjectItem.Open` | opens | 4026, 4026/32 |
| Bare setter while the editor is open | the editor closes; model and file hold the new body | 4026, 4026/32 |
| Server write while the editor is open | the editor closes; model and file hold the new body; write verified | 4026, 4026/32 |
| Editor save and Edit.Undo afterwards | not possible: no editor is left open, so nothing stale can be saved | 4026, 4026/32 |
| Open the FBD editor through `ProjectItem.Open` | XAE crashes (ThreadStateException in `Control.SetAcceptDrops`; 3 of 3 runs) | 4024 |

So on 4026 the open editor does not follow the body: it is closed, and no stale copy remains. On 4024 the
question could not be tested through automation.

## 5. CFC execution order (Q7)

The CFC fixture imports elements with a shuffled `executionOrderId`. XAE stores the comment and the inputs
first, then every ordered element in execution order (fbT 0, bOut3 1, AND 2, bOut1 3, ...). The stored body has
no separate order field: **execution order is the position in the element list** among the ordered elements
(both).

## 6. Fixtures (Q6)

`tests/TwinCatMcp.Source.Tests/Fixtures/Graphical/<build>/` holds the bodies as XAE stored them (`*.xml`) and
TwinCAT's PLCopen export of the same object (`*.plcopen.xml`, with the header's vendor and time replaced).
Names are neutral.

| Fixture | Content | Compiles |
|---|---|---|
| `fbd-jump-label-return-eneno` | FBD: jump (coil flag 4), label, return (flag 8), TON with EN/ENO | yes |
| `ld-jump-label-return` | LD written as NWL: jump coil, label, return coil, negated contact, set coil | yes |
| `cfc-elements` | CFC: inputs, outputs, AND with a negated input and output, set and reset outputs, TON with EN, jump, label, return, comment, shuffled execution order | no: the import left pins unconnected |
| `sfc-step-transition-jump` | SFC: initial step, transitions, step, jump | yes |
| `sfc-alternative-branch` | SFC: alternative branch | yes |
| `sfc-parallel-branch` | SFC: parallel branch | yes |
| `sfc-action-association` | SFC: step with an N action | yes |
| `sfc-all-constructs` | SFC: all of the above in one chart | yes |
| `ld-negated-box-input-feeder` | LD: `bOut1 := NOT (bA OR bB) AND bC`, the negation in the OR box's `Flags` (section 14) | yes |
| `ld-negated-box-input-slot` | LD: the same, the negation in the AND box's `InputFlags` entry (section 14) | yes |
| `fbd-fb-output-empty-name` | FBD: TON with ET unconnected, stored with an empty name as the editor writes it (section 14) | yes |
| `fbd-fb-output-null-name` | FBD: the same with a null name (`<n n="Operand" />`); 4024 has no export of it (section 14) | 4026 only |
| `ld-import-negated-box-input` | 4024 only: what XAE stored after a PLCopen LD import of a negated box-fed input; the negation is gone (section 14) | yes |

Not captured: the CFC composer, selector and connection mark (no PLCopen form that XAE imports), and the 4024
LD import. `GraphicalFixtureTests` checks that every fixture parses, renders, survives a minify, lists every
type it uses, and that the FBD jump and return are coil flags 4 and 8.

## 7. Import, export, delete and restore (Q8, Q12, Q13, Q15, native import)

The probes in `GraphicalProbeE2eTests.ImportExport.cs` call the Automation Interface directly
(`PlcOpenExport`, `PlcOpenExport2`, `PlcOpenImport`, `CreateChild` with subtype 58), so they show what XAE does,
not what the server's pre-checks allow. Run them with `TWINCAT_PROBE_SCRATCH=<folder name>` to choose the scratch
folder. Rows marked "both" were seen on 4026 (64-bit) and 4024 (32-bit, pinned).

The type library (`TCatSysManagerLib`) defines `PLCIMPORTOPTIONS`: `NONE = 0`, `REPLACE = 1`, `RENAME = 2`,
`SKIP = 3`. It also declares `ITcPlcOpenImportExport2.PlcOpenExport2(file, selection, bSubTree)`.

### 7.1 Export (Q8)

The probe object is an FBD function block with an ST action, an ST method and a property with Get and Set. Each
body holds a marker text.

| Call | Result | Build |
|---|---|---|
| `PlcOpenExport(file, "FB")` (two arguments, what the server calls) | the POU with its action, method, property, both accessors and all bodies | both |
| `PlcOpenExport2(file, "FB", true)` | exists on both builds; the same content as the two-argument call (same size) | both |
| `PlcOpenExport2(file, "FB", false)` | only the POU and its own body; no action, method or property | both |
| `PlcOpenExport(file, "FB", true)` (a third argument) | fails: `DISP_E_BADPARAMCOUNT` (0x8002000E) | both |
| selection of a child (`FB.ActA`, `FB.MethA`), with either call | fails: "Couldn't create ExportObjects" | both |
| two objects, `FB;POUs.MAIN` | both POUs in one file | both |
| `FB;MAIN` (MAIN is in the POUs folder) | fails: "Selection 'MAIN' not found" | 4026 |
| target file exists (also read-only), either call | fails: "File ... already exists! Parameter name: bstrFile"; the file is left as it was | both |

- **The two-argument export already includes the children.** `bSubTree=true` is what it does; `false` drops them.
  So the server's export does not lose actions, methods or properties.
- **Export never overwrites.** XAE refuses an existing file. The server's `overwrite=true` therefore needs to
  delete or move the old file first; passing the call through fails.
- The 4026 export writes the declarations as plain text (`interfaceasplaintext`, 4 blocks) and the access
  modifiers. **The 4024 export writes neither.** See 7.3 for what that does on import.
- The export carries GUIDs: `<ObjectId>` for the POU and actions, an `ObjectId` attribute on methods and
  properties, and a `ProjectStructure` list with all of them. Property accessors have none.

### 7.2 PlcOpenImport on a name conflict (Q13)

Setup per option: an ST function block `v1` with action `ActOld` and method `MethOld`, saved and exported. The file
to import is that export with `v1` changed to `v2`, the method removed and a new action `ActNew` added. It is
imported with selection "" and `bSubTree=true`.

| Option | Call | Result | GUIDs | Build |
|---|---|---|---|---|
| 0 NONE | throws "Creation of object 'FB' failed. Reason: Import conflict!" | nothing changed | unchanged | both |
| 1 REPLACE | returns | the object is replaced in place. `MethOld`, which the file does not hold, **is deleted**. `ActNew` is added. Body is `v2`. | POU and `ActOld` keep their GUIDs | 4026 |
| 1 REPLACE | returns | as on 4026, but `ActOld` keeps its `v1` body | **the POU gets a new GUID**; `ActOld` keeps its GUID | 4024 |
| 2 RENAME | returns | a second object `FB_1` with the file's content; the original is untouched | all new GUIDs, not the file's | both |
| 3 SKIP | returns | nothing changed, no message | unchanged | both |
| 4 (not defined) | returns | behaves like RENAME | new GUIDs | both |

- No option raised a dialog.
- REPLACE removes children that are not in the file. After it, the server's save reported the method it had
  written as lost ("written code is missing"): the tracker sees the loss.
- REPLACE on 4024 changes the POU's GUID and does not replace an existing action's body. It is not an exact
  replace on that build.
- CheckAllObjects passed after every option.

### 7.3 Delete and restore (Q12)

The object: an FBD function block with an action, a method, a property with Get and Set, and `bLinked AT %I* :
BOOL`, called from MAIN. `MAIN.fbRest.bLinked` (PLC instance, `PlcTask Inputs`) is linked to an output variable of
a task image (`TIRT^ProbeTask^Outputs^bTaskOut`). A PLC input does not link to an input of a task image ("do not
match"). Before each route the project is saved, the `.TcPOU` file is copied and the object is exported. Then the
object is deleted, optionally built (the build fails: MAIN names an unknown type), and restored. "Same" compares
with the state before the delete.

| Route | Build between | Object, children | GUIDs | Body fingerprint | Declarations | Link | Build |
|---|---|---|---|---|---|---|---|
| native import of the saved `.TcPOU` (`CreateChild` 58) | no | same | same, all six | same | same | kept | both |
| native import of the saved `.TcPOU` | yes | same | same, all six | same | same | kept | both |
| PLCopen import of the export (option 0) | no | same | POU, action, method, property kept; **Get and Set get new GUIDs** | **changed** | same on 4026; **changed on 4024** | kept | both |
| PLCopen import of the export | yes | same | as above | changed (same as the first PLCopen copy) | as above | kept | both |

- **Only the native import of the saved file gives back an identical object.** XAE accepts the old GUID after the
  delete, with or without a build in between. Delete removes the `.TcPOU` from disk, so the copy must be taken first.
- PLCopen restores the tree and most GUIDs (it reads them from `ObjectId`), but the accessors get new GUIDs and the
  FBD body is converted: `Operand.Type` emptied, `LValue` false on the coil, `InputFlags` null, `EN`/`ENO` null,
  `Flags.Fixed` true, `ContainsExtensibleInputs` false, all element Ids renumbered.
- On 4024 the export has no plain-text declarations, so PLCopen import rebuilds them: `bIn : BOOL;` becomes
  `bIn: BOOL;`, and `PUBLIC` is dropped from the method, the property and the accessors.
- **The I/O link survived every route**, also a failing build between delete and import: the mapping XAE
  produces still names `MAIN.fbRest.bLinked`, and after the save it is in the `.tmc` and the instance `.xti`.
  Links are kept by symbol name, not by object GUID. Task assignments and visualisation references were not probed.

### 7.4 Several CDATA nodes (Q15)

The probe closed the solution, rewrote two `.TcPOU` files so that the declaration and the ST body are stored as
several nodes, and opened the solution again. One file has two CDATA nodes, split inside `arr[idx[1]]>0` (the text
holds `]]>`). The other has CDATA, a plain text node with `&amp;`, and CDATA.

| Question | Answer | Build |
|---|---|---|
| What `DeclarationText` and `ImplementationText` return | the concatenation of all nodes, in order, for both files | both |
| Does it compile | yes | both |
| How XAE writes such a body after a change and a save | it splits it itself: `<![CDATA[bA := arr[idx[1]]]]><![CDATA[> 0; ...]]>` | both |
| A file XAE did not write back | left as it was (CDATA + text + CDATA) | both |

So XAE reads several nodes as one text, and its own writer creates split CDATA whenever the text holds `]]>`. A
file reader must concatenate all text and CDATA nodes of the element.

### 7.5 Native import (CreateChild 58)

The import goes into the PLC project root. "Pre-check" is what the server's `NativeImportCheck` says; every file
below was refused there, and XAE was called anyway.

| Case | XAE | Build |
|---|---|---|
| a new Name with the GUID of an existing object | imported; **XAE gives it a new GUID**; the existing object keeps its own | both |
| `Name` in the file differs from the file name | imported under the `Name` in the file; the file on disk is renamed to it | both |
| a file whose POU has no `Id` | imported; XAE gives it a GUID | both |
| batch `[ok, not well-formed, ok]` | throws ("Cannot access a closed file" on 4026, "Object reference not set" on 4024); **nothing** of the batch is imported | both |
| batch `[ok, unknown object element, ok]` | throws "Object reference not set"; **the first and the third file are imported**, the broken one is not | both |
| a file whose Name is an existing object | **dialog: "TcXaeShell"**, text "A file of this name is already part of the project. Do you want to overwrite it?" (Yes / No). Recorded, not answered; the probe ended its own XAE. | both |

- A thrown error does not mean nothing was imported: the batch result must be read from the tree.
- XAE silently repairs a duplicate or missing GUID. A restore that relies on the GUID must check it after import.
- The name-conflict dialog has no disabled owner window while the IDE is hidden. The server's dialog watch
  (`HmiIdeGuard.FindModalDialogs`) looks only for such owned dialogs and did not see it; the call waited for more
  than 8 minutes. The probe adds its own watch for any visible dialog window of its XAE.

### 7.6 Restore of a deleted object through the server

`PlcWriteProtocolE2eTests` deletes an FBD function block with an FBD action, an ST method and an INT property
(Get and Set). The delete takes a backup with the native .TcPOU file. The restore imports that file under the old
parent with `CreateChild(null, 58, null, file)`.

| Question | Answer | Build |
|---|---|---|
| Does the object come back at its old tree path? | yes | 4026, 4026/32 |
| Does it keep its GUID? | yes | 4026, 4026/32 |
| Does every part have the hash it had before the delete? | yes (declarations and implementations of all six parts) | 4026, 4026/32 |
| Where does the file go? | XAE writes it into the PLC project folder, not into the backup folder | 4026, 4026/32 |

The project file lists the object only after a save. A deleted member (an action, method, property or
transition) has no proven route, so the server refuses to recreate it. 4024 was not run for this probe.

## 8. Not answered here

- The online part of Q9.
- Task assignments and visualisation references of a deleted object (Q12).
- 3.1.4024.22: the pinned build hung in the first build.
- Runtime behaviour: nothing was downloaded, so the flag meanings come from the export and the compiler, not
  from a running PLC.

## 9. What the server does with these results

- The view reads flags by the table in section 1: `R_EDGE` for 16, `F_EDGE` for 32, set and reset as one field
  with negation, a jump coil as `IF x THEN JMP lbl; END_IF;` and a return coil as `IF x THEN RETURN; END_IF;`.
  Bits that TwinCAT ignores are marked as ignored; only other bits are unknown.
- The validator refuses a duplicate label (C0116) and a jump to a label that no network has (C0117). Label texts
  that are not identifiers are only a warning: real projects that build hold such texts twice.
- `LValue=false` on an output operand is a note, not a refusal: the PLCopen import writes it and the body builds.
- A short `InputFlags` list is always refused, also with `allowInputFlagMismatch`: the POU drops out of the
  compile and the export.
- The type catalog has the CFC jump and label, the composer, selector, connection marks and in-out pin (section
  11), and the SFC types with the GUIDs XAE stored.
- A CFC body without a stored version may hold dangling connections (a warning), as XAE stores them.
- A CFC write refuses or warns by the reaction table of section 11.
- An SFC write is checked by the SFC rules of section 10 (`SfcValidator`), differentially, with the removal guard,
  and takes only the structural changes section 12 showed XAE builds as written.
  `TWINCATMCP_SFC_WRITE_RULE=attribute-values` switches back to the earlier rule (attribute values of the stored
  chart only), in case XAE rejects structure that the server generates.
- `GraphicalProbeResultTests` checks all of this on the fixtures of section 6.
- `restore_plc_object_backup` imports the native file of a deleted object that owns its file (the route above;
  proven for a function block) and refuses
  to recreate a deleted member.
- A restore writes through the bare setter, so an item that a broken TypeList unbound can be repaired.
- `import_plc_object` maps `onConflict` to the options of section 7: `skip` to 3, `rename` to 2, and `replace`
  to 1 only on 4026 and later, for a function block over a function block. `fail` refuses before XAE is called.
- `export_plc_object` always passes `true` for children and checks the file against the tree.
- The dialog watch of both import tools also reports ownerless dialogs.
- A failed replace is restored by the same delete and native import route.

## 10. SFC stored shape (from fixtures)

This section is read from the five SFC fixtures of section 6 on both builds. It was not probed live. What XAE
does with a body the server builds is still open (see the end of the section). Names below are archive field
names. GUIDs are the `AttributeId` values.

**Builds.** Both builds store the same shape. 3.1.4026.27 writes `ImplId` (2L) as the last field of the data
object. 3.1.4024.78 has no `ImplId`, so its Ids start one lower.

**Data object** (`SFCImplementationObject`): `Root` (an `SFCSegment`), three dictionaries and, on 4026, `ImplId`.
The dictionaries describe the attribute kinds: `Categories`, `Attributes` (`SFCAttributeDescription`) and
`EnumTemplates` (`EnumValueTemplate`). `EnumTemplates` need not hold every template in use. The
alternative-branch fixture uses the Monitoring template, lacks it, and compiles. The server never changes the
dictionaries.

**Segment** (`SFCSegment`): fields `ElementList` (an `SFCElementList` with `InnerList`), `Attributes`, `Id`,
`IdParent`. The root segment has no attributes and `IdParent` -1L. A branch's segment has Name, Comment and
Exclude.

**List typing.** A list whose items share one type carries it as `cet`, and the items have no `t`. A list with
several types has `t` on every item. An empty list has no `cet`. So the root list has `t` per item, a branch's
segment list has `cet="SFCSegment"`, and a step's action list has `cet="SFCActionAssociation"`.

**Elements and their attributes**, in stored order:

| Type | Attributes, in order |
|---|---|
| `SFCStep` | Name, Comment, Exclude, Symbol, InitStep, Duplication, MinTime, MaxTime, MainAction, EntryAction, ExitAction |
| `SFCTransition` | Name, Comment, Exclude, Symbol, Duplication, Monitoring |
| `SFCJump` | Name, Comment, Exclude |
| `SFCBranch` | Name, Comment, Exclude, Parallel |
| `SFCActionAssociation` | Name, Comment, Exclude, Symbol, Qualifier |

A step also has the embedded action fields (null in the fixtures), their property lists (empty) and an
`ElementList` with its action associations. A transition has `VariableName`, `EmbeddedTransition` (null) and
its property list (empty). A branch has an `ElementList` with its segments.

**What XAE adds on a reload.** Seen in the live acceptance on both builds. When XAE reloads an SFC POU (a
declaration write, a new action), it fills `VariableName` of each transition that has none, as
`<step>__to__<step>`, and may give the root segment the attributes Name, Comment and Exclude (empty, FALSE). A
new chart's transition gets `Init__to__Init` this way. `VariableName` only names the transition's variable: the
condition stays in Name. A changed Name with `VariableName` kept was stored, built and exported as the new
condition, so `sfc_set_transition` changes such a transition. `edit_plc_object` writes the declaration first; when
XAE stores the implementation anew in that step, the implementation is written on the body XAE stored, with a
warning, instead of failing as a conflict.

**Attributes.** Each is an object with `AttributeId` (`{guid}`), `Value`, `Id` and `IdParent`. `Value` is a
`StringValue`, `BoolValue` or `EnumValue` with `Value` and `DefaultValue`, both strings in double quotes. An
`EnumValue` also has `TemplateGuid` and a null `BaseType`. Booleans are `"TRUE"` and `"FALSE"`, enums a number
in quotes.

| Attribute | GUID starts with | Meaning |
|---|---|---|
| Name | 38391c6d | step name, transition condition (ST text), jump target, action of an association |
| Comment | 7d894980 | comment |
| Exclude | 01580b27 | exclude from build |
| Symbol | bc882c11 | symbol access, enum template 79a4fdd5: Unspecified, None, Read, Write, ReadWrite |
| InitStep | 6844a48e | initial step |
| Duplication | 62e1754b | copy implementations with the element |
| MinTime, MaxTime | cacf1a68, b693554c | step times |
| MainAction, EntryAction, ExitAction | 700a583f, a6b08bd8, a2621e18 | step actions by name |
| Monitoring | 8294df19 | transition monitoring, enum template 6ecff51c: None, Variable, Call |
| Parallel | 23bdaa98 | parallel (TRUE) or alternative (FALSE) branch |
| Qualifier | e174fc0d | IEC qualifier of an association ("N" in the fixtures) |

The full GUIDs are in `SfcAttributeIds` in `SfcDocument.cs`.

**Ids.** Elements and attributes share one Id space. XAE numbers depth first: an element, then its attributes,
then what it holds. `IdParent` is the Id of the owner: the segment for an element in a sequence, the branch for
a segment, the step for an association, the element for an attribute.

**Sequences.** A transition condition is the transition's Name, an ST expression stored as text. A jump is the
last element of its sequence and follows a transition. An alternative branch follows a step; each of its
branches starts with a transition and ends with a transition or a jump. A parallel branch follows a
transition; each of its branches starts and ends with a step. Both branch kinds are `SFCBranch`; only Parallel
tells them apart.

**TypeList.** Exactly the types the body uses. `SFCBranch` and `SFCActionAssociation` appear only when the
chart has one.

**Not in the fixtures, so not known:**

- Embedded actions and transitions. Every `Embedded*` field is null and every property list is empty. The view
  renders a nested NWL, CFC or SFC archive or a text value it finds there, and lists anything else in its footer.
- A qualifier with a time: answered in section 12. XAE builds `L T#2S` (a space), and a PLCopen import with
  duration T#2S stores the same text.
- A double quote in an attribute value. The editor refuses one.
- Whether XAE accepts structure the server builds (new steps, branches, jumps): answered in section 12.

**What the server does with this.** `SfcDocument` reads this shape and builds new elements with the fields,
attributes, defaults, Ids and list typing above. `SfcValidator` checks the chart rules (one initial step,
unique step names, the sequence rules above, jump targets, branch shapes, no empty condition, IEC qualifiers)
and the archive rules (fields per type, attribute forms, Ids, `IdParent`, list typing, `TypeList`). `SfcEditor`
offers `sfc_rename_step`, `sfc_delete_step`, `sfc_add_step_transition`, `sfc_set_transition`,
`sfc_add_branch`, `sfc_add_jump`, `sfc_set_action_association` and `sfc_set_initial_step`. Its result must pass
the validator without new violations.

## 11. CFC: new element types and reactions to a written body

Probes `Cfc_new_element_types` and `Cfc_reactions` in `GraphicalProbeE2eTests.CfcSfc.cs`, on 3.1.4026.27
(64-bit shell) and 3.1.4024.78 (32-bit shell). Each body was written with the server and with the bare setter,
then read back, built and exported. Both builds gave the same results.

**Element types.** XAE stored, built and exported a composer, a selector and a pair of connection marks written
with these GUIDs, and stored the same GUIDs after a PLCopen import of its own export:

| Type | GUID |
|---|---|
| `CFCComposerElement` | `{a4751422-6e5b-4ae2-a4e0-8fff1adc15a8}` |
| `CFCSelectorElement` | `{f7f87748-4e00-446f-a611-911d09ba7bcc}` |
| `CFCSourceConnectionMark` | `{cfa51168-a508-4d4f-a62d-d65bd44a895b}` |
| `CFCSinkConnectionMark` | `{9e94943e-4951-4da7-a4e2-1f1bb71a6228}` |
| `CFCInOutPin` | `{1570565e-4cd5-490e-9211-f9985790d5db}`, stored by XAE after a PLCopen import of a box with a `VAR_IN_OUT` pin |

**Composer and selector texts.** A composer's texts are the member names in input order, then the structure type.
A selector's texts are the structure type, then the member names in output order. Other orders did not build or
built other logic (the type read as a member, `Unknown type: 'b'`). An empty type does not build
(`Unknown type for composer: ''`). The fixtures `cfc-composer`, `cfc-selector` and `cfc-connection-marks` are
the bodies XAE stored.

**Reactions.** The base body is the one of `Cfc_reactions`. "Bare setter" is the plain write; "bound" says
whether the POU stayed in the project tree; "logic" compares the exported logic with the base.

| Mutation | Bare setter | Bound | Build and logic | Server |
|---|---|---|---|---|
| identity, element added, Id above the largest | ok | yes | as the base | accepted |
| connection removed | ok | yes | other logic | removal guard (`allowRemoval`) |
| an element and a text share an Id | ok | yes | as the base | warning |
| non-zero bounds of pins and texts | ok | yes | as the base | warning |
| one box text too few | ok | **no**: the POU is unbound and drops out of the build and the export | - | refused |
| one box text too many | ok | yes | as the base | warning |
| elements reordered | ok | yes | the execution order follows the list | accepted (the order is the list) |
| instance not declared | ok | yes | build error | warning |
| box type unknown | ok | yes | build error | not checked (the build reports it) |
| archive type not in the catalog | ok | **no** | - | refused |
| overlapping elements | ok | yes | as the base | warning |
| jump, label and return; composer; selector; marks added | ok | yes | builds | accepted |

**What the server does.** `CfcValidator` refuses what leaves the POU unbound or turns into other logic: too few
box texts, an unknown archive type, two pins with one Id, a connection to a pin that does not exist, a composer
or selector whose texts do not name the structure. What XAE stores and builds unchanged is a warning. The CFC
tests in `GraphicalValidatorTests` pin each row.

**Operations.** `Cfc_operations_write_build_and_export` (`GraphicalProbeE2eTests.ChartOperations.cs`) runs every
`edit_cfc_elements` operation, and `cfc_add_box` with a new instance through `edit_plc_object`, on both builds:
each wrote, built with no new error, and exported with exactly the expected change. One exception: 3.1.4024.78
stores an output element's pin as `CFCInputPin`, and a set written there was stored and built, but exported as a
plain assignment. `cfc_set_pin` therefore refuses set and reset on that pin shape.

## 12. SFC: reactions to a written chart

Probe `Sfc_reactions` in `GraphicalProbeE2eTests.CfcSfc.cs`, on 3.1.4026.27 and 3.1.4024.78, with the same
columns as section 11. The base chain is `Init*`, `T(bA)`, `Run`, `T(bB)`, jump to `Init`; it builds. A second
base adds the action association `N ActRun` to `Init`. Both builds gave the same results.

| Mutation | Bare setter | Build | Server |
|---|---|---|---|
| step and transition added after a step | ok | ok, as written | accepted |
| alternative branch added | ok | ok, as written | accepted |
| parallel branch added | ok | ok, as written | accepted |
| step and transition deleted | ok | ok, as written | accepted with the removal count |
| step renamed with the jump to it | ok | ok | accepted |
| step renamed, jump left behind | ok | `No step, macro, or label 'Init' defined` | refused |
| initial step moved | ok | ok | accepted |
| two initial steps | ok | `must not contain more than one initial step` | refused |
| no initial step | ok | `does not contain an initial step` | refused |
| empty transition condition | ok | syntax error | refused |
| jump to a step that does not exist | ok | `No step, macro, or label` | refused |
| two steps in a row | ok | `Steps, jumps, and parallel branches have to be preceeded by transitions` | refused |
| action association N added | ok | ok | accepted |
| qualifier `L T#2S` (space) | ok | ok | accepted |
| qualifier `L, T#2S` (comma) | ok | build error | refused |
| qualifier L without a time | ok | `Time parameter expected` | refused |
| unknown qualifier `Q` | ok | ok, but built as N: other logic | refused |
| action that does not exist | ok | `Identifier 'ActMissing' not defined` | accepted (the build reports it) |

A PLCopen import with qualifier L and duration T#2S stores `L T#2S`, the same text.

**What the server does.** `SfcValidator` refuses every row that does not build or builds other logic. On top of the
chart rules, `SfcValidator.UnprovenChanges` takes only the structural changes this table shows XAE stores and
builds as written: new steps, transitions, jumps, branches and action associations; removed steps, transitions
and action associations; the one element after the anchor moved into the first branch of a new branch at the same
place (what `sfc_add_branch` does). A removed branch or jump, an element that changes its kind, elements that change
their order under the same owner, an element moved anywhere else, and an embedded action or transition body that
changes or goes are refused with the reason, because no probe showed them. Removals are counted by Id (a step
removed in one place and added in another counts), and embedded bodies count too. `GraphicalProbeE2eTests.ChartOperations.cs` runs each `edit_sfc_chart` and `edit_cfc_elements` operation
through the server on both builds: write, build, and an export before and after.

## 13. FBD and LD element operations

Test `Element_operations_write_build_and_export` in `GraphicalProbeE2eTests.ElementOperations.cs` runs each
`edit_plc_network_elements` operation through the server on an FBD and an LD body: write, build, and an export
before and after. On 3.1.4024.78 every FBD and LD case wrote, built and exported as expected, with one exception:
in LD, a negation of a box input fed by another box is stored in the feeding box's Flags, and the 4024 LD export
does not show it. Section 14 shows that 4024 compiles it. The test checks that case on 4024 LD through the stored
body and the other networks of the export. An edge there is refused.

The base body leaves the TON's ET output unconnected with an empty name, the shape XAE's editor stores. A null name
keeps the POU out of the 4024 compile (section 14).

## 14. FBD/LD shapes that depend on the build

Probes `Negated_box_fed_input_by_build` and `Unnamed_fb_output_by_build` in
`GraphicalProbeE2eTests.NwlBuilds.cs`, on 3.1.4026.27 (64-bit shell) and 3.1.4024.78 (32-bit shell, pinned). Each body
was written with the bare setter, read back, built and exported. Nothing went online. The session read the build as
3.1.4026.27 and 3.1.4024.78 (the remote manager's version).

### 14.1 A negated box input that another box feeds

The network is `bOut1 := AND(OR(bA, bB), bC)` with the first input of AND negated. "feeder" stores the negation in
the OR box's `Flags`. This is what the server writes, and what the PLCopen FBD import stores on both builds. "slot"
stores it in the AND box's `InputFlags` entry. This is what XAE's editor stores: the local corpus (4024 projects) has
about 100 FBD boxes with it.

Whether the compiled code holds the negation cannot be read without going online. The probe uses the compiler as the
witness: the same network with REAL values, `GT(ADD(rA, rB), rC)`. NOT on a REAL does not compile, so a build error
means the negation is in the compiled code, and a clean build means it is not. The control negates the operand `rA`.

| Case | Stored | Build 4026 | Build 4024 | Export 4026 | Export 4024 |
|---|---|---|---|---|---|
| FBD, BOOL, feeder | as sent | ok | ok | OR output negated | OR output negated |
| FBD, BOOL, slot | as sent | ok | ok | AND In1 negated | AND In1 negated |
| FBD, REAL, operand negated (control) | as sent | C0032 `Cannot convert type 'REAL' to type 'ANY_BIT'` | the same | `rA` negated | `rA` negated |
| FBD, REAL, no negation | as sent | ok | ok | no negation | no negation |
| FBD, REAL, feeder | as sent | C0032 | C0032 | ADD output negated | ADD output negated |
| FBD, REAL, slot | as sent | C0032 | C0032 | GT In1 negated | GT In1 negated |
| LD, BOOL, feeder | as sent | ok | ok | OR output negated | **no negation** |
| LD, BOOL, slot | as sent | ok | ok | AND In1 negated | **no negation** |
| LD, REAL, operand negated (control) | as sent | C0032 | C0032 | `rA` negated | `rA` and GT In1 negated |
| LD, REAL, no negation | as sent | ok | ok | no negation | no negation |
| LD, REAL, feeder | as sent | C0032 | **C0032** | ADD output negated | GT In1 negated (moved) |
| LD, REAL, slot | as sent | C0032 | **C0032** | GT In1 negated | **no negation** |
| LD, written through the server, feeder and slot | as sent, no warning | as above | as above | as above | as above |
| LD, after save, close and reopen | both encodings kept | ok | ok | - | - |

- **Both builds compile the negation in both encodings, in FBD and in LD.** The 4024 LD PLCopen export is wrong
  here: it drops the negation or moves it to another pin. The stored body and the compiled code keep it.
- So no encoding is lost on 4024, and the server needs no other encoding there.

PLCopen import of the same construct:

| Import | 4026 | 4024 |
|---|---|---|
| FBD | stored with the feeder encoding; builds; the export shows it | stored with the feeder encoding, but the network breaks: `Assignment target not specified` |
| LD | stored as the new `LADDER` format (JSON model), not NWL | stored as NWL **without the negation**; builds; the export has no negation |
| LD with a contact and a coil only | `LADDER` | NWL; builds |

XAE's own LD import on 4024 loses the negation. In section 1 the LD import failed on 4024 ("Creation of object
failed"); these smaller LD bodies imported. Which element made the difference was not probed.

### 14.2 A function block output operand with no name

`bOut1 := TON fbT (IN bA, PT T#1S).Q`, with ET in the shape below. "Direct" is the same box as the network item (no
assignment), which `add_fb_call` writes when Q has no target. FBD and LD gave the same results, direct or not.

| ET shape | Build 4026 | Build 4024 | Export 4026 | Export 4024 | Server |
|---|---|---|---|---|---|
| named `tEt` | ok | ok | ok | ok | accepted |
| null name (`<n n="Operand" />`), `LValue` true | ok | **the POU drops out**: MAIN `Identifier 'PRG_OutFbd' not defined` | ok | **fails**: the POU is not found | refused on 4024 and unknown builds; a note on 4026 |
| null name, `LValue` false | ok | **the POU drops out** | ok | **fails** | as above |
| empty name `""`, `Type` null, `LValue` true (what the editor writes) | ok | ok | ok | ok | accepted |
| empty name `""`, `Type` `""`, `LValue` false (what the PLCopen import writes) | ok | ok | ok | ok | accepted |
| empty name `""`, `Type` `""`, `LValue` true | ok | ok | ok | ok | accepted |
| null entry `<n />` (a second continuing output) | ok | ok | ok; the LD export drops ET | ok | refused (an earlier rule) |

- Only the null name fails on 4024. The empty name builds on both builds. The corpus has more than 5,000 empty names
  on box outputs (written by the editor) and no null name.
- XAE stores every shape as sent on both builds; only the compile differs.

### 14.3 What the server does with this

- `NwlValidator` refuses a new box output with a null name when the build is 3.1.4024 or not known. On 3.1.4026 it is
  a note. A stored body that already has one stays editable, with the warning "Already in the stored body". The
  message names the fix: an empty name, `<v n="Operand">""</v>`. A copied network with such an output is new, so it is
  refused.
- The IDE tools read the build from XAE (`TcRemoteManager.Version`, else the `TcVersion` the open project pins). The file tools
  read the build that the TwinCAT project pins (`TcVersionFixed="true"` in a `.tsproj` at or above the file); without a
  pin the build is not known.
- `set_pin_modifier` keeps the feeder encoding in LD on every build, because both builds compile it. On 3.1.4024, and
  when the build is not known, the result has a note that the 4024 LD export does not show the negation. An edge on such
  a pin stays refused (not measured).
- `GraphicalProbeE2eTests.Element_operations_write_build_and_export` checks the LD negation case on 4024 by the stored
  body and the other networks of the export.
- `NwlBuildRuleTests` pins these rules on the fixtures of both builds.
- `import_plc_object` refuses, on 3.1.4024 and unknown builds, a POU whose LD body negates a block input fed by
  another block (the measured loss), a block input fed by a parallel branch, or a block output. The last two are the
  shapes the 4026 LD export gives this network (the OR box becomes parallel contacts, the AND box a series contact);
  what the 4024 import does with them was not measured. A negated input fed by one contact or variable is accepted.
- `export_plc_object` reads the stored bodies of the selection on 3.1.4024 and unknown builds and names each LD
  box-fed negation in a warning: the file does not hold it as stored.
- `LdBoxFedNegationTests` and `PlcExportLossTests` pin both on the fixtures and on built bodies.
- `Negated_box_fed_input_by_build` checks both live. On 3.1.4024.78 (pinned, 32-bit shell) the import of
  `PRG_ImpNegLd` is refused before XAE is called, and the export of PRG_NegLd and PRG_NegLd2 warns with
  "network 1: AND input 1". On 3.1.4026.27 the import runs (its post-check then fails because XAE stores LD as
  `LADDER`, an older rule) and the export has no warning.

| Run after the change | 4026 | 4024 |
|---|---|---|
| `Element_operations_write_build_and_export` | pass | pass |
| `Negated_box_fed_input_by_build` | pass | pass |
| `Unnamed_fb_output_by_build` | pass | pass |

The full gated suites (`PlcEditTransactionE2eTests`, `PlcWriteProtocolE2eTests`, `PlcImportExportE2eTests` and all
20 `GraphicalProbeE2eTests`) then passed on both builds. Two failures on the way were setup: `Reactions_to_body_faults`
built its TON with two null outputs, which the server refuses (it now writes ET with an empty name), and on 4024 the
first call after XAE started was rejected while the shell was busy (`add_twincat_project` now retries its reads).

## 15. Compiler messages of a check and a build

`PlcEditTransactionE2eTests` logs every message snapshot `edit_plc_object` reads (the moment, the Error List
items, the panes and their error lines). The scratch project has PRG_Other with an old error (`bMissing`) and an
edit of PRG_Edit that adds one. Seen on both builds, 64-bit shell for 4026 and 32-bit shell for 4024:

| What | 4026 | 4024 |
|---|---|---|
| Error List of an automation-launched XAE | empty | empty |
| Where the messages are | Build pane | Build pane |
| Error line | `<file>(6) : error: C0046: Identifier 'bMissing' not defined` | `<file>(6) : error: Identifier 'bMissing' not defined` |
| Object name or column in the line | no | no |
| CheckAllObjects | appends to the Build pane, ends with `Compile complete -- 2 errors, 0 warnings` | same |
| Build | clears the Build pane; `Build complete -- N errors, 0 warnings : No download possible` | same text, `no download possible!` |
| Extra build line | `Error: <localized unspecified error> (Exception from HRESULT: 0x80004005 (E_FAIL))` | `Error: The operation could not be completed. <localized unspecified error>` |
| Output of CheckAllObjects after the call returns | there at the first read | arrives 1 to 4 seconds later |
| Same lines from a check and a build | yes | yes |

The 4024 delay was the defect behind the failed check test: the baseline check read an empty pane and stopped
after one second, so the old errors of PRG_Other showed up in the pane delta of the check after the write and
were called new.

**What the server does.** Both `verify=check` and `verify=build` compare with a CheckAllObjects run before the
write. After each run the messages are read until a pane gained the summary line and at least as many error lines
as it counts, and two reads agree (at most 30 seconds). A run the compiler failed is not complete without an
error message. If the check before the write never completes, errors of the object go to
`PossiblyPreExistingErrors` and do not start a rollback; `Passed` is then null and the edit is kept.

Every pane line starts with the full path of the file. The server takes that path: a line belongs to the object when
its file is the object's file (not a file whose name ends with it), or when the text after the path names the object.
A line whose file lies in another PLC project never belongs to the object. This matters for `verify=build`: the check
before the write covers only the object's PLC project, but the build compiles the whole solution.
`PlcEditTransactionE2eTests.A_build_does_not_call_an_old_error_of_a_same_named_object_in_another_plc_project_new`
adds Plc2 whose MAIN has an old error and edits Plc1's MAIN with a build. On both builds the Plc2 lines
(`...\Plc2\POUs\MAIN.TcPOU(5) : error: ...`) go to `OtherNewErrors` with a note, and the edit is kept.

The extra build line has no file and only says that the build failed. While a compiler line (old or new) explains
the failure, the server leaves it out of `NewErrors` and `OtherNewErrors`. Before, a clean edit with an old error
elsewhere got it in `OtherNewErrors`.

The live acceptance through the MCP server (server-launched shells, both builds) also showed that `build_project`
read only the Error List: with the old error of PRG_Other it returned `Succeeded=false`, `ErrorCount=0` and no
errors. A failed build with an empty Error List now takes the error lines the Build pane gained during the build,
with file and line; `get_build_errors` reads the Build pane's last run the same way.
