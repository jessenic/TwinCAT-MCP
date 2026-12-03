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
condition (`BoxTreeDemux`) used twice in network 3, a TON call, a jump, a label and a return. XAE stored it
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

Not captured: the CFC composer, selector and connection mark (no PLCopen form that XAE imports), and the 4024
LD import. `GraphicalFixtureTests` checks that every fixture parses, renders, survives a minify, lists every
type it uses, and that the FBD jump and return are coil flags 4 and 8.

## 7. Not answered here

- Q12 (delete and re-create) is answered for one route only; see "Restore of a deleted object" below.
- Q8, Q13 (import options, name conflicts) and the online part of Q9: not probed.
- Q15 (several CDATA nodes): not probed.
- 3.1.4024.22: the pinned build hung in the first build.
- Runtime behaviour: nothing was downloaded, so the flag meanings come from the export and the compiler, not
  from a running PLC.

### Restore of a deleted object (Q12, one route)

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

## 8. What the server does with these results

- The view reads flags by the table in section 1: `R_EDGE` for 16, `F_EDGE` for 32, set and reset as one field
  with negation, a jump coil as `IF x THEN JMP lbl; END_IF;` and a return coil as `IF x THEN RETURN; END_IF;`.
  Bits that TwinCAT ignores are marked as ignored; only other bits are unknown.
- The validator refuses a duplicate label (C0116) and a jump to a label that no network has (C0117). Label texts
  that are not identifiers are only a warning: real projects that build hold such texts twice.
- `LValue=false` on an output operand is a note, not a refusal: the PLCopen import writes it and the body builds.
- A short `InputFlags` list is always refused, also with `allowInputFlagMismatch`: the POU drops out of the
  compile and the export.
- The type catalog has the CFC jump and label and the SFC types with the GUIDs XAE stored.
- A CFC body without a stored version may hold dangling connections (a warning), as XAE stores them.
- An SFC write may change attribute values of the stored chart only.
- `GraphicalProbeResultTests` checks all of this on the fixtures of section 6.
- `restore_plc_object_backup` imports the native file of a deleted object that owns its file (the route above;
  proven for a function block) and refuses
  to recreate a deleted member.
- A restore writes through the bare setter, so an item that a broken TypeList unbound can be repaired.
