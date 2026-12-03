# Engineering automation tools

These tools extend the existing XAE connection/session and run COM work on its STA
thread. They work with either a server-created IDE or an attached interactive IDE.
They use late binding plus minimal raw COM interface declarations, so building does
not require TwinCAT interop assemblies. The APIs were cross-checked against
[TcAutomation](https://github.com/Beckhoff-USA-Community/TcAutomation) and Beckhoff's
[Automation Interface documentation](https://infosys.beckhoff.com/content/1033/tc3_automationinterface/index.html).
TcAutomation is not added as a dependency or vendored into this repository.

When the server launches the IDE itself it starts the newest XAE Shell registered on the
machine. `Automation:DteProgId` (environment `Automation__DteProgId`) picks another one,
for example `TcXaeShell.DTE.15.0` for the 32-bit shell or `TcXaeShell.DTE.17.0` for the
64-bit shell.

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
| TwinCAT HMI (TE2000) | 28 tools: read and catalog, previews, pages, user controls and scripts, lifecycle, scratch copies; see [TwinCAT HMI (TE2000)](#twincat-hmi-te2000) |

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
  `OR`, short-circuit branches as `OR_ELSE`, EN boxes and EXECUTE boxes as `IF ... THEN`),
  CFC becomes one statement per element in execution order (`// #3` is the order number),
  SFC an outline of steps (with action associations, step times and entry, main and exit
  actions), transitions, branches and jumps, with chart rule violations marked. CFC pins that use the block's default
  names are not stored in the project and are shown as `in1`/`out1`. `search_plc_source`
  also searches these views.
- **Members in the file tools**: `list_plc_objects` lists each POU's `Members` (actions,
  methods, properties with `Get` and `Set`, transitions) with kind, GUID and language.
  `read_pou_source`, `write_pou_declaration` and `write_pou_implementation` address a member
  as `Object.Member`: `FB_Sample.ActStart`, `FB_Sample.M_Calc`, `FB_Sample.P_Value.Get`,
  `PRG_Seq.T_Done`, or by the member's GUID. Names are not case-sensitive. A graphical member
  body is rendered like an object body. `search_plc_source` searches every member's
  declaration and body (graphical ones in their view); a hit in a member has `Name`
  `Object.Member` and `MemberKind`.
- **Edit**: read with `includeGraphicalXml=true`, edit the XML, and write it back with
  `write_plc_object_implementation`, or change one FBD/LD network with
  `edit_plc_object_network`, or edit by meaning with `edit_plc_network_elements` (FBD/LD),
`edit_cfc_elements` (CFC) or `edit_sfc_chart` (SFC) (see below). Only the same storage format is accepted (FBD and LD
  are both `NWL`; `DefaultViewMode` picks the editor view); ST text never replaces a
  diagram, and malformed XML is refused. An SFC body must stay a valid chart (see below).
- **New objects and transfers**: PLCopen XML through `import_plc_object` is the route for
  new objects and for moving objects between projects. It is not the route for editing an
  existing diagram: the import converts graphical bodies and may change Ids and layout.

The view is for reading only; the XML stays authoritative. The renderer was run on about
400 real FBD, LD and CFC bodies from project repositories and rendered them without error.
That shows it does not fail on them; it does not show that every view is right.

What the view shows:

- Flags, as measured on TwinCAT 3.1.4024.78 and 3.1.4026.27 (see
  [GRAPHICAL_PROBES.md](GRAPHICAL_PROBES.md)). The low two bits are one field: 1 negated,
  2 set, 3 reset. A negated operand is `NOT x`; an input negated on the box (the box's
  `InputFlags` list, one entry per input) is `NOT (...)` on that input; a negated box output
  or assignment node is `NOT (...)` around it. A stored value (the last coil of a network, a
  coil in the middle of it, a box output written to a variable) is `:=`, `:= NOT (...)`,
  `S=` or `R=`. Set or reset on a value that is read is marked `(* S *)` or `(* R *)`. Bit 16
  is `R_EDGE(...)` and bit 32 is `F_EDGE(...)`. On a coil, bit 4 is a jump to the label the
  operand names, `IF x THEN JMP lbl; END_IF;`, and bit 8 is a return,
  `IF x THEN RETURN; END_IF;`. TwinCAT ignores bits 4 and 8 in every other place and bit 64
  everywhere; the view says so with `(* FLAGS n ignored by TwinCAT here *)`. Any other bit
  is shown as `(* UNKNOWN FLAGS n *)`.
- Open inputs keep their place: `SEL(bG, <open>, nB)`, `(<open> - nB)`. Open named inputs
  of a function block call are left out. A coil without a value is `x := (* open *);`.
- A method result is `_rN := fbAxis.Start(...)`; extra function and method outputs are bound
  in the call (`bErr => bFault`). A shared rung condition is evaluated once as
  `_rungN := ...;`. Operand text that is an expression is put in parentheses.
- A commented-out network has every line prefixed with `// `. IL lines are shown.
- CFC: negated output pins, `S=`/`R=` output elements, function boxes with no or several
  consumers as `_bN := F(...)`, feedback as `_bN (* feedback, previous cycle *)`, a jump as
  `JMP lbl;` (or `IF x THEN JMP lbl; END_IF`), a label as `lbl:`, and `(* WARNING ... *)`
  lines for duplicate pin Ids and double connections.
- A box whose `InputFlags` list (also an empty one) differs in length from its inputs gets a
  `(* WARNING ... *)` line in its network. Element kinds without a rendering are shown as
  `(* unrendered <type> *)`. Views longer than 400,000 characters are cut with a notice.

Coverage: every stored value the view reads is recorded. A value with a meaning that is not
shown is listed in a closing line such as
`(* NOT RENDERED: 2 x BoxTreeTerminator.Flags=16 in network 3 *)`, and the read result has
`NotRenderedCount`. Layout (bounds, positions), Ids, validity flags and cached copies of the
declaration (operand type, comment, address) are not listed. A test flips every other value
of the test bodies one by one and checks that the view or the footer changes.

### Large diagrams: minified XML, files and single networks

A large FBD/LD body is hundreds of kilobytes of XML, about half of it indentation.

Every graphical read (`read_plc_object_code`, `read_pou_source`) returns `Body`:

| Field | Meaning |
|---|---|
| `BodyHash` | SHA-256 of the canonical form: layout, field order, list typing and line ends do not change it |
| `BodyChars` | Characters of the body as stored |
| `MinifiedChars` | Characters with `minifyGraphicalXml=true` |
| `NetworkCount` | FBD/LD: number of networks (null for CFC and SFC) |
| `Networks` | FBD/LD: per network `Index`, `Id`, `Hash` (first 16 hex digits of the SHA-256 of its canonical form), `Chars`, `Title` |

`Body` is the whole body also when one network was selected. Whole-body XML longer than
50,000 characters (in the form it would be returned, minified or not) is not inlined:
`Implementation` is null and `Notice` names the ways to get it: one network with
`network=`, `minifyGraphicalXml=true` when that is short enough, or `toFile=true`.
`inlineLargeBody=true` returns it anyway.

JSON escaping: the PLC code tools write their results with relaxed escaping. `<`, `>`, `&`
and `'` appear as they are; only quotes, backslashes and control characters are escaped, as
JSON requires. Graphical XML in a result is about 1.1 times its own length (with the
default escaping it was 1.5 to 2 times). The result is still valid JSON, and the MCP
transport escapes it again inside its own message. When writing, pass the XML exactly as it
was read: in the JSON arguments only quotes, backslashes and control characters are
escaped; values inside the XML keep their XML escapes (`&lt;`, `&amp;`, ...).

| Need | Parameter (`read_plc_object_code`, `read_pou_source`) |
|---|---|
| Smaller XML | `minifyGraphicalXml=true`: no whitespace between elements; values are untouched. It can be written back as it is, also as one network inside a body that is not minified (before a write every element without line breaks gets them, because XAE re-indents such parts and would alter empty values) |
| Keep the text out of the conversation | `toFile=true` (`outputDirectory` optional): the result has `ImplementationFile`/`DeclarationFile` with `Path`, `Bytes`, `Sha256` |
| Find a network | `listNetworks=true`: number, title, label, comment and size of each network |
| One network | `network="3"` (number, title or label): its XML and view only. `#3` always means position 3; a number that is also the title or label of another network is refused as ambiguous |
| View not needed | `includeView=false` |

Writing: `write_plc_object_declaration` / `write_plc_object_implementation` (and the
file-based `write_pou_*`) take the text inline or as `new...TextFile`, an absolute path.
`edit_plc_object_network` changes one network of an FBD/LD body without sending the rest:
`operation` `replace`, `insert` (`network` is the new position, `0` appends) or `delete`,
with the network XML (one `<o>` element, as a single-network read returns it) inline or as
`networkXmlFile`. `dryRun=true` runs the checks without writing. When the new text came
from a file (and for every network edit) the text from before is returned as
`PreviousTextFile` instead of inline: after a write, after a write that could not be
verified, and for a dry run.

File rules: input files are only read. They must be absolute paths on a local drive
(`\\server\share`, `\\?\` and `\\.\` paths are refused, links and junctions are resolved
first), `.xml`, `.st` or `.txt`, at most 16 MB, not inside a TwinCAT or Windows system
folder, and strict UTF-8 (or UTF-16 with a byte order mark): a file in ANSI/Windows-1252
is refused, because its non-ASCII characters would otherwise be written into the PLC code
as replacement characters and then verify against themselves. Output files are always new
files (`.xml`, `.st`, `.txt`, name plus timestamp) in `outputDirectory` (same path rules)
or `%TEMP%\TwinCatMcp\plc-code`; an existing file is never overwritten, so a project file
cannot be replaced this way.

Every graphical write (`write_plc_object_implementation` with an FBD, LD or CFC body, and
`edit_plc_object_network`) is checked against the rules TwinCAT's own bodies follow, before
anything is written. An SFC body is checked by the SFC rules: one initial step, unique
step names, steps and transitions alternating, jumps to existing steps after a transition,
branch shapes as XAE writes them, no empty transition condition, IEC qualifiers, and the
fields, Ids and `TypeList` of the archive. As for the other languages, only a violation the
edit introduces is refused, and a removed step, transition, jump, branch or action
association counts for the removal guard (by Id), as does an embedded body that goes. A
change of attribute values only is listed in
`Warnings`. The environment variable `TWINCATMCP_SFC_WRITE_RULE=attribute-values` switches
back to the earlier rule, which refuses any structural change.

- FBD/LD: the archive structure and the object types, the fields each type stores, value
  formats, list typing (`cet` on a list of one type, `t` on every item of a mixed list), the
  `TypeList`, unique item Ids, demux `VarId`s and `BranchCounter`, box flags, `EN`, call
  type and box type, function block instances, and the `InputFlags` list: it is null or has
  at least one entry per input. XAE stores a shorter list, but the POU then drops out of the
  compile and out of the PLCopen export. A label that is an identifier must be unique
  (TwinCAT does not build a duplicate, C0116), and a jump coil must name a label that a
  network has (C0117). `LValue=false` on an output is only a note: the editor writes
  `true`, the PLCopen import writes `false`, and both compile. The count of `InputParam`
  names is not checked.
- FBD/LD rules that depend on the TwinCAT build (docs/GRAPHICAL_PROBES.md, section 14). A box
  output whose name is null (`<n n="Operand" />`) keeps the POU out of the compile and the
  export on 3.1.4024; 3.1.4026 builds it. A write that introduces one is refused on 3.1.4024
  and when the build is not known, and is only a note on 3.1.4026. The fix is an empty name,
  `<v n="Operand">""</v>`, which is what XAE's editor writes and what builds on both. A
  stored body that already has one stays editable, with a warning. The IDE tools take the
  build XAE uses (the remote manager's version, else the `TcVersion` the open project pins). The
  file tools take the build the TwinCAT project pins (`TcVersionFixed="true"` in a
  `.tsproj` in the file's folder or a folder above it); without a pin the build is not known.
- CFC: the element list, Bounds, unique Ids, connections that point at existing pins, one
  connection per input, box pin texts and the `TypeList`. Feedback loops and (with the
  declaration) unknown instances are warnings; overlapping elements are a warning when the
  edit makes them overlap. A body with no stored version (a new object, a native import)
  may hold connections to an Id that no object has, as TwinCAT stores them: that is a
  warning there.

The check is differential. The rules run on the stored body and on the new one, and only a
violation the edit introduces refuses the write. A violation the stored body already had
comes back in `Warnings` ("Already in the stored body"), so a legacy fault never blocks an
unrelated edit. A violation is identified by its network and its place in the network, and
by content when the element moved. The element must also keep its kind and name: different
logic written at the same place does not inherit the old faults. A second violation on an
element that already has one is new and is refused. `allowInputFlagMismatch` no longer
has an effect: a short `InputFlags` list is always refused.

Some faults are repaired instead, and only in the networks the edit inserts or changes:
list typing, the `TypeList` (types added and unused types removed, from the archive type
catalog), Ids and demux `VarId`s already used elsewhere in the body, and `BranchCounter`.
Each repair is listed in `Repairs`.

Removal guard: a write that drops a network, a box or an operand from a network, an input
of a box, a negation, set, reset, edge, jump or return flag, or a CFC element or connection
is refused. So is a write that clears a network's title, comment or label, or cuts a
comment to less than half of its length. A network that only moved to another place is
not a removal. A flag that is still on the same element (same Id) with another meaning is
a change, not a removal: a renamed operand, a jump to a renamed label, a set coil made a
reset coil. A flag that is cleared is a removal. `Removals` names what would go, by
network and operand name, and `RemovalCount` is the number to pass as `allowRemoval` when
the removal is intended; a dry run reports both. A network deleted with
`edit_plc_object_network` `operation=delete` is the requested removal and needs no
`allowRemoval`.

The file-based `write_pou_implementation` takes graphical bodies too, of objects and of
members, with the same checks: the format rules (differential), the repairs, the removal
guard with `allowRemoval`, and the SFC rule. The new body takes the place of the old one in
the file text; every byte outside it stays as it was. When a minified body or network is
written, elements without line breaks get them (as for the IDE write). Whether XAE treats a
minified body loaded from a file the same way it treats one set through the Automation
Interface was not probed.

Edit XML that XAE produced rather than composing boxes from nothing; use PLCopen import for
new objects, not to replace an existing diagram.

Status by language:

| Language | Write |
|---|---|
| FBD, LD | Rules, repairs and removal guard as above; single networks with `edit_plc_object_network` |
| CFC | Ids, connections, box texts, `TypeList` and removal guard. Execution order is the position in the element list (measured). The composer, selector and connection mark were not captured; build after a write |
| SFC | Chart rules, `TypeList` repair and removal guard. Structure written by the server is not yet confirmed against XAE; build after a structural write |

A write changes the IDE's project. Run `save_project` to put it on disk.

### Semantic network edits: `edit_plc_network_elements`

`edit_plc_network_elements` changes an FBD/LD body by meaning, not by XML. It takes a list
of operations (at most 50), applies them in order to the body as read, and writes the
result through the same pipeline as `write_plc_object_implementation`: `expectedBodyHash`
and per-network `expectedNetworkHash` preconditions, the format rules, the repairs, the
removal guard, a backup, the read-back and the file check. `dryRun=true` returns `Notes`,
`Diff`, `Counts`, `Repairs` and `Removals` and writes nothing. `Notes` names every change
and the Ids of new elements.

Elements are named by Id. `read_plc_object_code` with `listElements=true` returns
`Elements`: each assignment, coil, jump, return, box, instance, input operand and stored
output with its network, `NetworkId`, `Id`, kind, name and place (for example "input 2
(IN) of box 9L"). Networks are named by `networkId` from `Body.Networks` (or by
`network`, the 1-based index, as a hint).

| Operation | Arguments | What it does |
|---|---|---|
| `rename_operand` | `elementId` + `newName`, or `oldName` + `newName` (optional `networkId`) | Renames one operand, or every operand in the body or network that names the variable. Paths follow (`old.x`, `old[i]`). Jump labels are not touched. |
| `set_operand_text` | `elementId` + `text` | Sets an operand to a variable, path or literal. |
| `set_pin_modifier` | `elementId` (box) + `pin` or `pinName` + `modifier` | `none`, `negated`, `rising` or `falling`, stored as XAE stores it (see below). |
| `set_coil_kind` | `elementId` (coil or stored output) + `kind` | `assign`, `negated`, `set` or `reset`. Jump and return coils are refused. |
| `set_network_title`, `set_network_comment` | `networkId` + `text` | A title has one line. |
| `set_network_label` | `networkId` + `text` (+ `updateJumps`) | See labels below. |
| `set_network_commented_out` | `networkId` + `commentedOut` | |
| `move_network` | `networkId` + `position` | Not a removal. Refused when it turns a forward jump into a backward jump. |
| `duplicate_network` | `networkId` (+ `position`) | New Ids, new rung-condition `VarId`s, `BranchCounter` raised, the copy's label gets a suffix (`_2`). Refused when the copy would jump back. |
| `delete_network` | `networkId` | Refused while a jump in another network goes to its label. |
| `add_operator_input` | `elementId` (AND, OR, XOR, ADD, MUL, MAX, MIN, MUX) + `text` (+ `pin`) | Adds an input; an `InputFlags` list gets a 0 entry, so it stays as long as the inputs. Pin 1 of MUX is the selector and is refused. |
| `append_coil` | `networkId` or `elementId` (assignment) + `text` (+ `kind`) | Adds a parallel coil to the assignment. |
| `add_fb_call` | `boxType` + `instance` + `inputs` + `outputs` (+ `position`, `title`) | A new network with the call. See below. |
| `change_fb_type` | `elementId` (function block box) + `boxType` (+ `inputs`, `outputs`) | Rebuilds the box with the new type. See below. |

The rules behind the operations:

- **Pin modifiers.** XAE stores a negation or edge of a box input on the item that feeds
  the pin: the operand's `Flags` for a variable, the feeding box's node `Flags` for a box.
  The `InputFlags` entries stay 0. `set_pin_modifier` writes that encoding and clears the
  modifier in the pin's `InputFlags` entry, so a pin never has both. Only an input fed by
  a rung condition or a parallel branch uses the `InputFlags` entry. In LD, 3.1.4024.78 and
  3.1.4026.27 both compile a negation in the feeding box's `Flags` (measured, section 14 of
  docs/GRAPHICAL_PROBES.md), so it is written on every build. The 3.1.4024 LD PLCopen export
  does not show it; on that build, and when the build is not known, the result has a note
  that says so. An edge on a box-fed pin in LD has no measured encoding and is refused.
- **Operand types.** `Operand.Type` is a cache that XAE never refills. When it is empty it
  stays empty. When it is filled, the new type comes from the declarations: the object,
  the POU that owns it, the global variable lists, and the DUTs and function blocks of the
  project (with `EXTENDS`), or from the `type` argument. If the type is not known, the
  operation is refused instead of leaving the cache wrong.
- **Labels.** A label must be an identifier and unique. A label that a jump uses is
  renamed only with `updateJumps=true`, which renames the jumps too. It cannot be cleared
  while a jump uses it. `delete_network` is refused for the same reason.
- **Function block calls.** `add_fb_call` builds the network as XAE stores an FB call: the
  box with `Instance.Type`, `InputParam` and `OutputParam` from the block's declaration,
  one input operand per pin, and empty operands for unused outputs. The instance must be
  declared with that type. Pins come from the block's declaration in the project
  (inherited pins included) or from a built-in table of the standard blocks (TON, TOF, TP,
  R_TRIG, F_TRIG, RS, SR, CTU, CTD, CTUD). A library block needs `inputPins` and
  `outputPins` from the caller (`name:TYPE`); such a call is listed in `Unchecked`. A block
  with `VAR_IN_OUT` pins is refused.
- **Box type.** A changed `BoxType` on a function or function block call is accepted only
  from `change_fb_type`. It rebuilds `Instance.Type` and the pin lists, keeps connected
  inputs by pin name with their modifiers (an `InputFlags` entry, the `Flags` of a stored
  output), reports the pins that are lost, and gives the box a new Id. A
  whole-body or network write that changes the type of an existing call box is refused
  (rule `box-type`). Operators (AND to OR) are not affected.

For an instance that is not declared yet, use `edit_plc_object` with the new declaration
and `elementOperations`: the declaration is written first, and the operations see it.

### PLCopen import and export, native import

`export_plc_object` checks before XAE is called:

- The tree path resolves, and no segment below the PLC project node contains `.` or `;`.
  The PLCopen selection separates levels with `.` and selections with `;`, so such a
  segment would select another object.
- The target is an absolute local path, not in a system folder, without a TwinCAT file
  extension (`.TcPOU`, `.TcGVL`, `.plcproj`, `.tsproj`, `.sln`, ...), and not inside a PLC
  project folder of the open solution.
- An existing file is refused unless `overwrite=true`.
- Several tree paths may be joined with `;`. They must belong to one PLC project.
- The PLC project node itself (the whole project) needs `exportWholeProject=true`.

The export always includes children (actions, methods, properties, transitions). XAE writes
to a temporary file next to the target. The server reads that file and compares it with the
tree: every selected object and every child must be in it. A missing object or child fails
the export, and the target is not touched. Then the temporary file is moved to the target.
The result holds the manifest (objects, children, languages, folders, hash).
Objects without a plain-text declaration are a warning by name; `requirePlainText=true`
makes them an error. TwinCAT 4024 writes no plain-text declarations.
On TwinCAT 3.1.4024, and when the build is not known, the server also reads the stored
FBD/LD bodies of the selection. Each LD negation on a box input that another box feeds is
named in a warning: the 3.1.4024 LD export drops it or moves it to another pin (measured,
section 14.1 of GRAPHICAL_PROBES.md), so importing the file gives different logic. Move
such objects with their native files instead.
`dryRun=true` runs the checks and returns `Succeeded=true` with what it would write in
`Detail`.

`import_plc_object` reads the file first: strict UTF-8 (or UTF-16 with a byte order mark),
well-formed, root `<project>` in the PLCopen TC6 namespace. A file that fails is refused and
XAE is not called. The PLC project is `plcProjectTreePath` (`parentTreePath` is an old
alias). The plan lists each object with its landing path, language and children, the
folders that would be created and the conflicts with the whole tree (also GVLs, DUTs and
library references). `dryRun=true` returns the plan and changes nothing.

`onConflict` says what to do when an object exists:

- `fail` (default): any conflict refuses the import. XAE is not called.
- `skip`: XAE keeps the existing object. The post-check makes sure it did not change.
- `rename`: XAE imports a copy as `Name_1` with new GUIDs. The original must stay unchanged.
- `replace`: only a function block over a function block in the same folder, with the same
  language, and only on TwinCAT 4026 or later. On 4026 XAE replaces in place, keeps the
  GUIDs and deletes children that are not in the file. Those children are listed, and the
  import is refused unless `allowChildRemoval=true`. On 4024 XAE gives the object a new GUID
  and keeps old bodies, so replace is refused there.

A name that exists in another folder is always refused. On TwinCAT 3.1.4024, and when the
build is not known, a POU whose LD body negates a box input fed by another box or by a
parallel branch, or negates a box output, is refused: that import stores a box-fed negation
as NWL without it, and the POU builds as different logic (measured). `targetFolder` puts the objects in
a folder of the PLC project: the server rewrites the file's project structure in a copy.
Variables with `%I` or `%Q` addresses in a replaced object are listed as a warning. XAE
keeps their links by symbol name.

A replace first saves the project, then backs up every replaced object (native file and
PLCopen export) and snapshots the tree. After the import the server snapshots again and
checks: the objects exist with the expected kind, language and children; ST bodies equal
the file; no unexpected `Name_N` objects; nothing outside the plan was removed; GUIDs did not
change. Fingerprints before and after are listed. The import succeeds only when all hold.
When the check fails and `restoreOnFailure=true` (default), every changed replaced object is
deleted and its backup is imported natively (the restore route proven in
GRAPHICAL_PROBES.md). Nothing is built or saved between the delete and the re-import. The
result lists the state of each object and the backup path.

The name-conflict dialog of a native import has no owner window. The dialog watch of both
import tools also looks for such windows.

`import_plc_source_files` checks every file, also in a dry run, before anything is imported:

- strict UTF-8 (an ANSI file would get damaged characters);
- well-formed XML with a `TcPlcObject` root;
- the object element fits the extension (`.TcPOU` holds `POU`, `.TcGVL` `GVL`, `.TcDUT`
  `DUT`, `.TcIO` `Itf`, `.TcVIS` `Visu`, ...);
- `Name` equals the file name (a difference in letter case is a warning), and `Id` is a GUID;
- no name and no Id (of the object or of a method, action, property or transition) twice in
  the batch;
- no object of that name in the target folder (read from XAE), and no Id already used by an
  object of the file index. A name found elsewhere in the file index is a warning;
- FBD/LD and CFC bodies pass the format rules the write tools enforce.
  `allowGraphicalRuleViolations=true` turns those findings into warnings.

If one file fails, nothing is imported. `Value.Files` lists the problems and warnings per
file, and `Value.Notes` says which sources were compared.

After the import the server compares the parent folder before and after. `Value.Import`
lists per file: the created tree path, kind, GUID, children, and whether declarations and
bodies equal the file. XAE can throw in a batch and still have imported some files; the
result then says which files produced objects. `rollbackOnFailure=true` deletes the objects
this call created when the check fails.

### Verified writes

On TwinCAT 3.1.4024 an ST text set through the Automation Interface stays in an unsaved,
invisible document of the object's file. A later graphical write to any object in the
same file (a POU file holds the POU and all its actions, methods, properties and
transitions) reloads the file from disk, and the unsaved text is gone without an error;
closing the solution drops it as well. 3.1.4026 has the same effect while the POU is open
with unsaved edits. The tools therefore work like this:

- `create_plc_object` saves the file that holds the new object and returns its `Guid`
  (read from the file, as the tree item does not expose it) and `File`. The object can be
  written at once.
- `write_plc_object_declaration` / `write_plc_object_implementation` /
  `edit_plc_object_network` save the object's file before and after the change (only the
  documents of that file, through `Document.Save`), read the text back through a new tree
  lookup and compare it with what was written: line ends and trailing line breaks are
  ignored for text. Graphical XML is compared in a canonical form that ignores layout
  whitespace, the spelling of an empty element (`<v />` or `<v></v>`), the order of an
  object's named fields, whether list items are typed by `t` or by the list's `cet`, the
  order of the `TypeList` and line ends inside values; list order, values and Ids count.
  When the stored text differs from the written text in any of the ignored points (other
  than layout whitespace), the result has a warning that lists where. The new body must
  parse as XML with the same root as the stored one, spelled the same (`NWL`, not `nwl`);
  "not well-formed" and "wrong root element" are separate refusals. After a graphical
  write the other members of the file are compared with their state before it and written
  back if the reload reverted them. Members kept in a folder inside the POU are included:
  the folder is a level in the tree but not in the file.
- The result has `Verified`, `StoredState` (`match`, `empty`, `unchanged`, `different`,
  `unknown`), `StoredLength`, `OnDisk`, `File` and `Attempts`. `Succeeded` is true only
  when the read-back matches; a write that did not land is retried once and then reported
  as a failure that says what the object holds instead. `Applied=true` with `StoredState`
  `unknown` means the text was set (or the setter failed after XAE had touched the file)
  and could not be read back: the other members were still compared and put back, and
  `PreviousText`/`PreviousTextFile` holds the text from before. A graphical write is
  refused while documents of the file cannot be saved (for example a read-only file) and
  when the object's file cannot be determined; an ST write in that case goes through with
  a warning and `OnDisk` null, since nothing could be saved or checked on disk.
- `save_project` and `build_project` compare every object written in the session with
  the IDE and, after a save, with its file. A write that failed its read-back (or whose
  state is `unknown`) is compared too, with the text that was asked for. The list of
  written objects ends with `close_project` and with the server process. `save_project` fails with the list in `Error`
  when a body is empty where text was written, is the text from before the write again,
  belongs to an object that no longer exists, or when the file does not hold the IDE's
  text. Other differences (somebody edited the object) and objects whose file is unknown
  are `Warnings`. `build_project` only looks: it reports the same list as
  `WrittenObjectWarnings` and sets `WrittenCodeLost` for the failing cases, and the
  `save_project` after it still fails. A loss in the IDE is reported by one save; the
  state found then is what later saves compare with, so an object emptied on purpose does
  not fail every save.
- `close_project` refuses while documents are unsaved, a written object is not in its
  file, or PLC objects were created, deleted or imported through the server since the
  last `save_project`, and lists them in `Unsaved`; `discardUnsaved=true` closes anyway.
  Other unsaved project changes (libraries, tasks, I/O, links, changes made by hand in
  the tree) are not detected.
- The file-based `write_pou_declaration` / `write_pou_implementation` close every XAE
  document of the file first (the editor tab and the hidden member documents), read the
  file back after writing and return `Verified`, or `Error` saying what the file holds.
  They are not part of the session's later checks. Only the content of the one element
  changes in the file: the byte order mark, line ends, character references and the other
  members keep their exact bytes, and the new text gets the file's most used line end. A
  declaration or body is read as all its CDATA and text parts together; text that contains
  `]]>` is written as two CDATA sections. The file is written to a temporary file in the
  same folder, which then replaces it, and is read back.
- Stale-file check of the file tools: `read_pou_source` returns `FileSha256`, the SHA-256
  of the file as read. Pass it to `write_pou_declaration` / `write_pou_implementation` as
  `expectedFileSha256`. If the file changed since, nothing is written, XAE is not touched,
  and the result has `Conflict=true`, `CurrentFileSha256` and `Error`. Without it, the hash
  taken when the call loads the file is the reference: the file is hashed again after the
  XAE documents were closed and once more just before the replace, and a change at either
  point is a `Conflict`. Every write result has `FileSha256Before` and `FileSha256After`
  (a dry run gives the hash the file would have).
- A modal dialog that XAE shows during a create or write is returned as an error with its
  title; the server never answers dialogs.

Because writes now save the object's file, a write is on disk immediately; it no longer
waits for `save_project` (which is still needed for the project and solution files).

### Write protocol: hashes, dry runs, backups and restore

The IDE tools that change PLC code (`write_plc_object_declaration`,
`write_plc_object_implementation`, `edit_plc_object_network`, `edit_plc_network_elements`,
`edit_plc_object`, `delete_plc_object`) follow one protocol.

- **Hashes.** `read_plc_object_code` returns `DeclarationHash` and `ImplementationHash`.
  For a graphical body the hash is `BodyHash` (SHA-256 of the canonical form). For text it
  is the SHA-256 of the text with LF line ends and no trailing line breaks.
- **Preconditions.** Pass the hash you read as `expectedTextHash` (declaration, ST body)
  or `expectedBodyHash` (graphical body). A network edit takes `networkId` and
  `expectedNetworkHash`; the network index is only a hint. When the object or network
  changed, the result has `Conflict=true`, `CurrentHash` and `CurrentView`, and nothing
  is written. Deletes take `expectedDeclarationHash` and `expectedImplementationHash`.
- **One writer.** Writes, deletes and restores take a named mutex per solution path, so two
  server processes cannot interleave on one solution. When the mutex exists but this process
  may not open it (another server runs with other rights, for example as administrator), the
  write is refused. The lock is never taken under another name.
- **Dry run.** A dry run returns `Changed`, `Sha256Before`, `Sha256After`, `Diff` (per
  network for FBD/LD, a whole-view diff for CFC/SFC, a text diff for ST), `Counts`
  (added, removed, changed), the validator report and `XmlChangedOutsideView`. It never
  returns the raw XML.
- **Backup.** Before every write and delete the server writes a backup folder under
  `%LOCALAPPDATA%\TwinCatMcp\plc-backup\<time>_<project>_<object>\`. It holds the
  declaration and implementation of the object and of every child, read from the IDE, and
  `manifest.json` (tree path, kind, language, GUID, children, hashes, operation, unsaved
  changes). A delete also stores the native file and a PLCopen export. A folder delete
  stores the native files of the objects in it (`native-children`); items without text
  (visualizations, text lists) are listed in the notes and in `Warnings`. A folder too
  large for a complete backup is not deleted. Results return `BackupPath`;
  `PreviousText` is inline only up to 4000 characters. Old backups are pruned by age
  (`PlcBackupMaxAgeDays`, default 30) and count (`PlcBackupMaxCount`, default 300). The
  count applies to write backups and to delete and import-replace backups apart, so many
  writes never push out the only copy of a deleted object. A backup whose file the project
  uses after a restore is marked `KeepReason` and never pruned.
  `PlcBackupRoot` or `TWINCAT_MCP_PLC_BACKUP` moves the folder.
- **Write.** A write is refused while the PLC is logged in. A modal dialog returns
  `Blocked` with the dialog title; the write is not retried. After a setter exception
  the server reads back and sets `Applied` or `MayHaveApplied` from the hash. Open editors
  of the object and its children are listed in `Warnings`.
- **Mismatch.** When the read-back differs, the result has both diffs and the backup
  path. The server restores the old text only with `restoreOnMismatch=true`.
- **Audit.** Each outcome is an audit entry with the tree path as subject and the hashes,
  the backup path, dry run or real, and the verification outcome.
- **Restore.** `restore_plc_object_backup` takes a backup folder. Run it with
  `dryRun=true` first: it lists each part as `Write`, `Unchanged`, `Missing` or `Refused`
  with a diff. The restore writes through the same pipeline and reports each part as
  `Restored`, `NotRestored` or `Unknown`. It takes a backup of the current state first. A
  deleted object that owns its file (a POU, GVL or DUT) comes back by importing the
  native file; this was tested for a function block on 4026 (GUID and every hash kept).
  A deleted member (action, method, property, transition) or folder is not recreated;
  `delete_plc_object` says so in `Restorable` and in its text before and after the delete.

### CFC edits: `edit_cfc_elements`

`edit_cfc_elements` changes a CFC body by meaning. It takes a list of operations, applies
them in order to the body as read, and writes the result through the same pipeline as
`write_plc_object_implementation`: `expectedBodyHash`, the CFC rules, the repairs, the
removal guard, a backup (`BackupPath`), the read-back and the file check. Each outcome is an
audit entry. `dryRun=true` returns `Notes`, `Diff` (the view before and after), `Counts`,
`Repairs` and `Removals` and writes nothing. `NewElementIds` gives the Ids of added
elements.

Elements are named by Id. `read_plc_object_code` with `listElements=true` returns
`CfcElements`: each element with its Id, kind, execution order, text, instance, position and
pins. Inside one call, `@n` names the element that operation n added (1-based).

| Operation | Arguments | What it does |
|---|---|---|
| `cfc_add_box` | `boxType` (+ `instance`, `inputCount`, `enEno`, `inputPins`, `outputPins`) | An operator, a function or function block of the project, a standard block (TON, TOF, TP, R_TRIG, F_TRIG, RS, SR, CTU, CTD, CTUD), or a library type with its pin names (reported in `Unchecked`). A function block needs a declared instance. |
| `cfc_add_input` | `text` (+ `destElementId`, `destPin`) | A variable or literal, connected when a pin is given. |
| `cfc_add_output` | `text` (+ `sourceElementId`, `sourcePin`, `negated`, `setReset`) | A variable, connected when a source is given. |
| `cfc_connect`, `cfc_disconnect` | source and destination pins, or `connectionId` | An input takes one connection. |
| `cfc_delete_element` | `elementId` | Its connections go too. A label that a jump uses is refused. |
| `cfc_set_pin` | `elementId` + `pin` (+ `output`) + `negated` and/or `setReset` | Set and reset only on output elements. |
| `cfc_set_text` | `elementId` + `text` | The variable of an input or output, the instance of a box, a label or a comment. |
| `cfc_move` | `elementId` + `x` + `y` | Layout only. |
| `cfc_set_execution_order` | `elementId` + `order`, or `byDataFlow=true` | The order is the position in the element list. |
| `cfc_clean` | `confirm=true`, alone in its call | Removes connections whose pins do not exist. |

The server gives new elements Ids above the largest one and places them: inputs left of the
box at the pin's row, outputs to its right, new boxes below the lowest row. A box whose
instance is not declared yet goes through `edit_plc_object` with the new declaration and
`cfcOperations` in one transaction.

What the view shows: one statement per element in execution order (`// #3` is the order
number), negated pins, `S=`/`R=` outputs, function results used several times as
`_bN := F(...)`, feedback as `_bN (* feedback, previous cycle *)`, jumps, labels and returns.
A composer is shown as the structure it builds, `ST_Pair(a := bA, b := nB)`, where it is
read; a selector output as the member it reads, `stIn.a`. A connection mark is shown as
`(* connection mark m1 = bA *)`, and what reads the sink mark reads `bA`.

What is refused, and why. The rules follow how XAE reacted when a changed body was written
with the bare setter on 3.1.4026.27 and 3.1.4024.78 (both builds the same; see
[GRAPHICAL_PROBES.md](GRAPHICAL_PROBES.md), section 11). Only what an edit introduces is
refused; what the stored body already has is a warning.

- Refused, because XAE leaves the POU unbound (it drops out of the build and the export): a
  box with fewer texts than its pins plus type and instance, and an archive type the catalog
  does not know.
- Refused, because the logic would be wrong: two pins with one Id (connections name pins by
  Id), a connection from or to a pin that does not exist, two connections into one input, a
  composer whose texts are not the members and then the structure type, a selector whose
  texts are not the structure type and then the members (other orders or an empty type do
  not build or build other logic).
- Refused, because 3.1.4024.78 builds it as a plain assignment: set or reset on an output
  element whose pin is stored as `CFCInputPin` (the 4024 shape).
- Refused unless confirmed: removing elements or connections (`allowRemoval` with the count
  from a dry run).
- A warning, because XAE stores, builds and exports it unchanged: non-zero bounds of pins and
  texts, one text more than a box needs, an Id shared by an element and a text, overlapping
  elements, an undeclared instance (the build reports it).

### SFC edits: `edit_sfc_chart`

`edit_sfc_chart` changes an SFC chart by meaning, through the same pipeline as
`edit_cfc_elements`. `read_plc_object_code` with `listElements=true` returns `SfcElements`:
each step, transition, branch, jump and action association with its Id and place. Steps
are named by name, other elements by Id.

| Operation | Arguments | What it does |
|---|---|---|
| `sfc_rename_step` | `step` + `newName` | Jumps to the step follow. |
| `sfc_delete_step` | `step` + `confirmRemovals=true` | The step goes with the transition next to it and its action associations. Refused for the initial step, a step a jump goes to, and the last pair of a branch. |
| `sfc_add_step_transition` | `step` or `elementId` + `newName` + `condition` | After a step: a transition, then the step. After a transition: the step, then a transition. |
| `sfc_set_transition` | `step` or `elementId` + `condition` | The condition is ST text. |
| `sfc_add_branch` | `step` + `kind` + `branches` | Alternative (after a step; `branches` are the new conditions) or parallel (after a transition; `branches` are the new step names). The existing element becomes the first branch. |
| `sfc_add_jump` | `step` or `elementId` + `target` | Ends a sequence after its last transition. |
| `sfc_set_action_association` | `step` + `action` (+ `qualifier`, `time`, `remove`) | Qualifiers N, R, S, L, D, P, SD, DS, SL, P0, P1. A timed qualifier is stored as `L T#2S`. |
| `sfc_set_initial_step` | `step` | |

`References` lists places in the POU's code that name a renamed or deleted step (`Step.x`,
`Step.t`); the server does not change them. `edit_plc_object` takes the same operations as
`sfcOperations`, so a declaration change goes in the same transaction.

What the view shows: an outline of the chart. The initial step is marked, each step lists
its action associations (qualifier, time, action), step times and entry, main and exit
actions, then the transition conditions, the branches (alternative or parallel, with each
branch in turn) and the jumps. Chart rule violations are marked.

What is refused, and why (see [GRAPHICAL_PROBES.md](GRAPHICAL_PROBES.md), section 12):

- Refused, because XAE does not build it: a second initial step or none, a jump to a step
  that does not exist (also a rename that leaves a jump behind), an empty condition, two
  steps or two transitions in a row, a timed qualifier without a time, a time written as
  `L, T#2S`.
- Refused, because the logic would change: an unknown qualifier (XAE builds it as N).
- Refused, because no test showed that XAE stores and builds it as written: a removed branch
  or jump, an element that changes its kind, elements that change their order, an element
  moved into another sequence, an embedded action or transition body that changes or goes.
  Make these changes in XAE. The server writes new steps, transitions, jumps, branches and
  action associations, removes steps, transitions and action associations, and moves only
  the element after the anchor into a new branch there (`sfc_add_branch`).
- Refused unless confirmed: removals. Confirm them per operation (`confirmRemovals=true`) or
  for the whole call with `allowRemoval` set to `RemovalCount` from a dry run, as in the
  other edit tools. Removals are counted by Id; embedded bodies of a deleted step count.
- Accepted, and reported by the build: an action association that names an action the POU
  does not have. XAE stores it unchanged; the name can also be a variable.

The same rules apply when a CFC or SFC body is written whole with
`write_plc_object_implementation` or with the file tool `write_pou_implementation`.
`TWINCATMCP_SFC_WRITE_RULE=attribute-values` switches SFC writes back to attribute values only.

### One edit of declaration and body: `edit_plc_object`

`edit_plc_object` changes the declaration and the implementation of one object as one
transaction. It takes a new declaration, a new implementation (a whole body) or
`networkOperations` (FBD/LD; the operations of `edit_plc_object_network`, applied in
order), `elementOperations` (FBD/LD; the operations of `edit_plc_network_elements`),
`cfcOperations` (CFC; the operations of `edit_cfc_elements`) or `sfcOperations` (SFC; the
operations of `edit_sfc_chart`), and `expectedDeclarationHash` / `expectedImplementationHash`
from the read. A new function block instance for `cfc_add_box` or `add_fb_call` goes into the
declaration of the same call; the operations are checked against that declaration.

1. Both parts are checked before either is written: hashes, format, rules and removals.
   A refusal writes nothing. `dryRun=true` stops here and returns both previews.
2. One backup holds the object and all its parts (`BackupPath`).
3. The declaration is written first, then the implementation. Each write is the verified
   write of the single-part tools. If the declaration fails, the body is not written.
4. Both parts are read back (`DeclarationHash`, `ImplementationHash`).
5. `verify=check` runs CheckAllObjects before the writes (the baseline) and after them.
   `verify=build` runs CheckAllObjects before the writes (the baseline) and builds after
   them. A check and a build give the same compiler lines for one PLC project (measured on
   4024 and 4026). `Verification.NewErrors` lists the new errors that belong to the object:
   its file (the full path the line starts with, not a file name inside it), or its name in
   the message text after that path. A message from another PLC project never belongs to
   the object. `OtherNewErrors` lists new errors elsewhere. The check covers only the
   object's PLC project and the build covers the solution, so with `verify=build` old errors
   of other PLC projects show up in `OtherNewErrors`, with a note. A failed build adds a line
   of its own without a file (`Error: ... 0x80004005 (E_FAIL)` on 4026, `Error: The
   operation could not be completed. ...` on 4024). It is not listed while a compiler line,
   old or new, explains the failure. Errors are
   compared without line numbers, because an edit moves them. Both the Error List and the
   output panes are read: the Error List of an XAE started by automation can stay empty.
   CheckAllObjects and the build write their compiler lines to the Build pane (measured on
   4026 and 4024). On 4024 the lines arrive a few seconds after CheckAllObjects returns, so
   the messages are read until the pane has the summary line and all the errors it counts
   (at most 30 seconds). If the check before the write never shows them, errors of the
   object go to `PossiblyPreExistingErrors` instead of `NewErrors`: they may be old, they do
   not start a rollback, `Passed` is null and the edit is kept. If the run after the write
   fails without showing its errors, `Passed` is null too. See section 15 of
   `GRAPHICAL_PROBES.md`.
6. With `rollbackOnError=true` (the default), a failed write or a new error of the object
   writes back every part the edit wrote, the implementation first, but only while the part
   still holds what the edit wrote. A part the edit did not write (`NotWritten`) or one changed
   in XAE after the write is left as it is. Each write also expects the text the checks saw,
   so a change made in XAE during the check is a conflict. `Rollback` gives each part as
   `Restored`, `NotWritten`, `NotRestored` or `Unknown`.
7. When a part is not restored, `ObjectBlocked=true`. Every later write or delete of the
   object in this session is refused until `restore_plc_object_backup` restores the
   backup, or `read_plc_object_code` reads the object again.
8. `save=true` runs `save_project` at the end and reports it in `Save`. It is skipped
   while the object is blocked.

What reaches the disk (`Persistence`): each write saves the object's file. CheckAllObjects
does not save. A build saves the whole project first (measured), so with `verify=build`
the edited text is on disk before a rollback, and other unsaved changes in XAE are saved
too. The rollback writes the old text back and saves the object's file again; it cannot
undo the other files the build saved.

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

### TwinCAT HMI (TE2000)

28 tools read, preview, author, build and copy TwinCAT HMI projects. The design is in
[TE2000_HMI_PLAN.md](TE2000_HMI_PLAN.md), the TE2000 behaviour they rely on (DISPIDs, file ownership, dialogs) in
[HMI.md](HMI.md), and the safety rules in [SAFETY.md](SAFETY.md#twincat-hmi-te2000). Every tool takes `project`: a
`.sln`, `.hmiproj` or folder path, the HMI project name, or `scratch:<id>` for a scratch copy. Without it the solution
attached in XAE is used, else the server's project folder. Paths inside a project are project-relative
(`Pages/Motors.content`); `\` and `/` both work.

#### Modes

The mode is resolved on every call and reported as `Mode` in every result.

| Mode | When | Reads and previews | Writes |
|---|---|---|---|
| `Ide` | The attached XAE has the solution open | Yes; previews use that XAE's own engineering server | Registries through TE2000 calls, page and script files through the disk write protocol |
| `IdeShared` (reported as `Ide`) | As `Ide`, but another XAE's engineering server also serves the folder | Yes | Refused: a disk write would raise the other XAE's reload prompt, which nobody watches. The refusal names that XAE's process |
| `IdeElsewhere` | Another XAE has the project (its engineering server serves the folder) | Yes | Refused: `attach_xae_shell` to that XAE (the refusal names its process), then retry |
| `Files` | No XAE and no engineering server has the project | Yes; previews need a server, so only on a scratch copy | Only with `ideMode:'files'`: the MCP writes pages, scripts and the registries itself, byte for byte as TE2000 writes them |
| scratch | `project='scratch:<id>'` | Yes | Files mode against the copy, without `ideMode`; Ide mode when the copy's `.scratch.sln` is open in the attached XAE |

- **No silent IDE launch.** When nothing has the project open, the write tools refuse and offer `attach_xae_shell`,
  `open_xae_project` (starts an engineering server that connects to the PLC: ask the user first) or
  `ideMode:'files'` (ask the user first on a real project; a scratch copy needs no question).
- **Files mode is never chosen on its own.** It is refused while the attached XAE has the project (use Ide mode),
  while another XAE has it, while any live engineering server serves its folder (the result names the server and its
  owner process) and while an XAE window title names the solution (an IDE can hold a project without a server). The
  scratch server this MCP started for a copy is the only exception. A title only names the solution file, so another
  open solution with the same file name blocks Files mode too.
- **Need TE2000** (refused in Files mode with that reason): `build_hmi_project`, `manage_hmi_packages`
  `add`/`update`/`remove`, `map_hmi_symbol`, and `set_hmi_project_config` `locale` (TE2000 keeps it outside
  `tchmiconfig.json`).

#### Tools

"Dry run" is the default of `dryRun`; every write tool takes it. "No XAE" says whether the tool works when no XAE has
the project: read tools as they are, write tools with `ideMode:'files'` or on a `scratch:<id>` project, previews only
against a scratch copy's server.

| Tool | Group | Dry run | No XAE | What it does |
|---|---|---|---|---|
| `get_hmi_project` | Read | read-only | yes | Orientation: where the project is, `Mode`, the engineering server and a preview URL, settings, packages, script style (tsconfig `module`: namespace scripts for `none`, ES modules otherwise), registry counts, ADS runtimes, and the house conventions (folders, common control types and sizes, fonts) |
| `list_hmi_items` | Read | read-only | yes | Project items with their `.hmiproj` and `tchmiconfig.json` registration; filter by `kind`, `folder` |
| `read_hmi_page` | Read | read-only | yes | A page as an `outline` (one line per control: id, type, position and size, attributes that differ from the catalog default, bindings, events and their actions), the full `model`, or the `source`, with the file's `Sha256`; `source` also reads scripts, stylesheets, themes, localizations and `.usercontrol.json`/`.function.json` (the `expectedHash` of `write_hmi_file` and `set_hmi_usercontrol_parameters`) |
| `find_hmi_references` | Read | read-only | yes | Where a page, user control, control id, symbol, parameter or function is used |
| `validate_hmi_project` | Read | read-only | yes | Static checks (codes below); usable as a CI gate |
| `list_hmi_control_types` | Catalog | read-only | yes | Control types of the project's own package versions, plus its user controls |
| `describe_hmi_control_type` | Catalog | read-only | yes | One type's attributes (markup name `data-tchmi-…`, type, default, whether it must be a JSON script block), events and base chain; or a `tchmi:` type ref |
| `list_hmi_functions` | Catalog | read-only | yes | Trigger and `%f%` functions (framework, packages, project) with their signatures |
| `list_hmi_symbols` | Catalog | read-only | yes | Symbols mapped in the HMI server and PLC variables from the project's TMC files not mapped yet; `source=live` asks the running engineering server (loopback, read-only commands) |
| `screenshot_hmi_page` | Preview | read-only | scratch | Renders a view, content or user control in a guarded headless Edge and returns the PNG, numbered like `render_visualization`, with layout findings, console errors, failed requests and `BlockedWrites` |
| `inspect_hmi_preview` | Preview | read-only | scratch | Fixed read-only queries on a rendered page: control properties through their getters (names checked against the type), computed styles, rendered controls, console, network and guard records. No free JavaScript |
| `get_hmi_preview_url` | Preview | read-only | scratch | The `engineering.html?TargetPartial=<page>` URL for a normal browser, which is **unguarded**; lists triggers that may write when the page loads |
| `create_hmi_item` | Pages | no | yes | Creates a view, content or user control from TE2000's own item template, registered; then `width`/`height`, `copyFrom` (another page's controls with fresh ids) and `ops`. Refuses an existing file, dependent or project item. Verifies file, `.hmiproj`, `tchmiconfig.json` and HTTP 200; returns `PreviewUrl` |
| `edit_hmi_page` | Pages | no | yes | The design tool: a batch of `add`, `add_usercontrol`, `set`, `move`, `resize`, `remove`, `rename`, `duplicate`, `set_trigger`, `replace_markup`, all or nothing, as span edits. `preview=true` renders the page afterwards |
| `write_hmi_file` | Pages | no | yes | Replaces the whole text of an existing page, script, stylesheet, theme, localization, `.usercontrol.json` or `.function.json`; `expectedHash` required. Never a registry, in any mode |
| `set_hmi_project_config` | Pages | no | yes (no `locale`) | Startup view, theme, locale, login page: Ide through `ChangeStartupView`/`ChangeTheme`/`ChangeLocale`/`ChangeLoginPage`, Files as an in-place edit of `tchmiconfig.json`. Each target must exist |
| `set_hmi_usercontrol_parameters` | User controls | no | yes | Adds, changes or removes parameters in a `.usercontrol.json` as TE2000's editor writes them; reports and optionally fixes hosts (`updateHosts`) |
| `create_hmi_function` | Scripts | no | yes | A function (script plus `.function.json`) or code-behind in TypeScript, in the style the project compiles; registered, compiled and served |
| `compile_hmi_scripts` | Scripts | no (`noEmit` type-checks only) | without an XAE | Runs the project's own tsc and returns diagnostics, emitted files and lints |
| `delete_hmi_item` | Lifecycle | **yes** (+ `confirm`) | yes | Deletes a view, content, user control, function, other file or folder after a reference scan and an hmi-trash backup |
| `rename_hmi_item` | Lifecycle | **yes** (+ `confirm`) | yes | Renames or moves an item and rewrites the references it can |
| `build_hmi_project` | Lifecycle | no | no | TE2000 build; returns what it added to the Error List and the "TwinCAT HMI" output. Never publishes |
| `manage_hmi_packages` | Lifecycle | **yes** | `list` only | `list` (any mode), `add`, `update`, `remove` through TE2000; `restore` explains and points to `restore_hmi_packages` |
| `map_hmi_symbol` | Lifecycle | **yes** | no | Maps a PLC symbol into the HMI server; nothing is written to the PLC |
| `start_hmi_scratch_server` | Scratch | n/a | n/a | Makes a scratch copy (ADS read-only, PLC off by default) and starts a private server on it |
| `stop_hmi_scratch_server` | Scratch | n/a | n/a | Stops that server and deletes the copy (keeps it while it has unapplied changes) |
| `apply_hmi_scratch_changes` | Scratch | **yes** | yes | Brings the copy's changes back to the original through the original's own mode |
| `restore_hmi_packages` | Scratch | **yes** | yes | Restores the pinned packages with an existing `nuget.exe` from local folders, no IDE |

#### Result shape

The write tools return one shape (fields that do not apply are left out):

- `Applied` (the change is on disk / in the IDE), `DryRun`, `Mode`, `Project`, `Reason` (why nothing or only part was
  done).
- `Files`: each file touched, or that would be touched: `Path`, `Action` (a short phrase: `create`/`modify` in a dry
  run, `created`/`modified`/`unchanged` when applied, `delete`, `renamed to …`, `compiled`, `ide-updated` or
  `files-updated` for a registry the IDE or Files mode wrote), `Sha256Before`, `Sha256After` and a unified `Diff`.
  `Sha256` is the page's new hash, the `expectedHash` of the next edit.
- `Registry`: what the `.hmiproj` and `tchmiconfig.json` say about the item afterwards (read back from disk).
- `IdeErrors`: new Error List entries and "TwinCAT HMI" output lines since the call started (Ide mode).
- `Warnings`, `Notes`, `Changes` (one line per operation).
- `Conflict` with `CurrentHash`: the file is not the version the caller read; nothing was written.
- `Blocked`: XAE shows a modal dialog (title, text, buttons). The tool never answers it; the user does, then the call
  is retried.
- `MayHaveApplied`: the IDE call started and failed or was blocked part way; read the project before retrying.
- Tool specific: `PreviewUrl` and `Preview` (with `preview=true`), `Compile` and `Hosts` (scripts and user controls),
  `HostsNotUpdated`, `References`, `Backup`, `NewErrors`/`NewWarnings` (build), `PendingChanges`/`Skipped` (scratch).

Read tools return their data with `Mode`; preview tools return a JSON text block and the PNG as an image block.

#### Write protocols

**Page and file write** (`HmiWriteCoordinator`, every mode, every tool that writes a page, script, stylesheet, theme,
localization or dependent JSON):

1. One writer per project at a time (one lock per folder, whatever its spelling: junction, subst drive, UNC share,
   short name).
2. The file's SHA-256 must equal `expectedHash`, else `Conflict` (nothing written).
3. The operations are planned and validated on that text first: an edit its own operations or validation refuse never
   touches the designer tab. A file that is not valid UTF-8 (and has no BOM) is never written.
4. Ide mode: the file's designer tab is saved (when it has unsaved changes) and closed, and the file is **read and
   hashed again**; for a `.usercontrol.json` the user control's own tab is saved and closed first. When saving changed
   the file, the result is `Conflict` with `CurrentHash`: the designer's text stays and the agent re-reads and redoes
   the edit. A dirty tab is never overwritten, and a file is never written under an open tab. Tabs are matched in any
   spelling of the path.
5. The operations run on that fresh text and the result is validated (`validate='error'`, the default, refuses an
   edit that adds validation errors; `'warn'` reports them).
6. Atomic write (temp file in the same folder, then rename) keeping encoding, byte order mark and line endings (the
   file's more common one; `write_hmi_file` keeps the sent breaks in a file that mixes CRLF and LF), then read back and
   hashed. Once written, the write is reported even if the call is cancelled.
7. The tab is reopened when it was open (`reopen=true`), and the write is audited (`EditSource hmi:<path>`).

`edit_hmi_page` writes only the named controls and attributes, in the designer's format. Attribute names are property
names, kebab or `data-tchmi-…`, checked against the catalog with their value types; objects and arrays become JSON
script blocks. New controls get ids in the project's style. A new trigger on a control's own event uses the designer's
owner form (`%ctx%owner::Id|EventRegistrationMode=Resolve%/ctx%.onPressed`); untouched events keep their exact text.
Controls are never placed inside a user control host. `add_usercontrol` places a `TcHmiUserControlHost` exactly as
the designer does (`data-tchmi-target-user-control` plus one attribute per parameter, sorted with the rest): names
matched by property, markup or display name and type-checked, unknown names refused with the closest ones, required
parameters (`requiredOnCompile`) enforced, defaults written; the size defaults to what other instances of that user
control use, else its own size.

**Create in Ide mode.** Check that neither the file, a dependent nor a project item exists (adding over one raises
TE2000's overwrite prompt), add missing folders (`AddFolder`), call `AddView`/`AddContent`/`AddUserControl` under the
dialog watch, write the requested markup through the page protocol, save the DTE project, then verify disk,
`.hmiproj`, `tchmiconfig.json` and HTTP 200. Functions and code-behind are staged in
`%LOCALAPPDATA%\TwinCatMcp\hmi-stage\<guid>` and added with `AddExistingItem_2`, so the IDE registers them
(`userFunctions`, `dependencyFiles`, tsconfig `files`, `.hmiproj`); in an ES module project the `.ts` item's
`IncludeAs` is set to JavascriptModule first, as TE2000's wizard does. tsconfig is never written in Ide mode.

**Delete and rename in Ide mode.** Plan (files, references, the registry entries the IDE drops), refuse what must not
go, close every affected tab (a dirty tab is saved first), back the files up to
`%LOCALAPPDATA%\TwinCatMcp\hmi-trash\<time>_<project>_<operation>\` with a `manifest.json`, then `DeleteChild`
(permanent), `ITcHmiItem.Name` (rename in place) or staged copies + `AddExistingItem_2` + `DeleteChild` (moves and
function renames). The registry resync is forced with `ChangeStartupView(<current startup view>)`, the project
saved and disk, `.hmiproj` and `tchmiconfig.json` checked; an entry still listed is `STALE_REGISTRY_ENTRY`.

**Files mode.** The same page protocol, with no tab to close. Registries are span edits that reproduce what the IDE
writes (verified byte for byte, see [HMI.md](HMI.md#registries-what-the-ide-writes)): in the `.hmiproj` a
`Content` item with `<SubType>Content</SubType>` (a `.usercontrol.json` or `.function.json` also with
`<DependentUpon>`), an ES module `.ts` with `<IncludeAs>JavascriptModule</IncludeAs>`, and a `<Folder Include="X\" />`
per new folder, inserted where MSBuild's `AddItem` puts them; in `tchmiconfig.json` the `views`, `content`,
`userControls` or `userFunctions` entry in url order and a `dependencyFiles` entry appended; a `.ts` appended to `files`
in `tsconfig.json` and `tsconfig.tpl.json`. `tchmi.project.Schema.json` is not written. One call is one transaction: a
failed write puts every file back. Deleted and moved-away files go to the Windows Recycle Bin (SHFileOperation, no UI)
after the hmi-trash backup; the registries are written first, and when the files cannot be recycled they are put back.

**Never written, in any mode:** `Server/**`, `engineering.html`, `liveview_*.html`, `bin`, `obj`, `Packages`,
`node_modules`, `.engineering_servers`, `.vs`, `.git`, `backup_*`, `packages.config` (only `nuget.exe` and the IDE change
it), `tchmipublish.config.json`, `tchmi.framework.Schema.json`. In Ide mode also `tchmiconfig.json`,
`tsconfig*.json`, the `.hmiproj` and `tchmi.project.Schema.json`: they change only through IDE calls. Paths must stay
inside the project folder (no `..`, drives, streams, 8.3 short names of existing entries or links leading out). The
server configuration is read only through an allow-list (ADS runtimes, extensions, virtual directories, mapped symbol
names); keys, certificates, passwords and salts are never returned.

#### Reading and checking

- `validate_hmi_project` reports unknown types and attributes, complex values written inline, duplicate ids, missing
  or unregistered user controls (`UNREGISTERED_USERCONTROL`), `UNKNOWN_PARAMETER` (a host attribute that is not a
  parameter, with the closest names; `%pp%` names a user control does not declare), `REQUIRED_PARAMETER_MISSING`,
  unmapped symbols, unknown functions, and project consistency: unregistered or missing files, stale `tchmiconfig`
  entries (`STALE_REGISTRY_ENTRY`), `TS_NOT_COMPILED`, orphan scripts, `ESM_IN_MODULE_NONE`, `INVALID_FUNCTION_JSON`
  (the framework drops the function), `FUNCTION_DEPENDENCY_TYPE` (also when `tchmiconfig.json` registers the script
  with another type than its `.function.json`), `FUNCTION_NAMESPACE_MISMATCH` and `UNREGISTERED_FUNCTION`.
- The catalog reads the control descriptions of the project's own package versions (restored under `Packages`),
  merged along the `base` chain, plus the project's user controls with their parameters.

#### Previews

- **Designer look** (default in Ide mode): `engineering.html?TargetPartial=<page>` from the project's engineering
  server, as in the XAE designer: layout and styles, no live values, no triggers. It needs the project open in an XAE
  and an `engineering.html` (written the first time a page is opened in the designer). An unchanged page is reused
  (about 0.25 s); a reload takes 2–3 s (`reload=true` forces one).
- **Runtime look** (`look='runtime'`, default and only on a scratch copy): a page generated into the copy
  (`mcp-preview-*.html`) from `Properties\Default.tpl` and the framework includes of `engineering.html`; a fixed
  script loads the page with `TcHmi.View.load` (a content in a region and a user control in a host of a generated
  view). Triggers and bindings run, under the same write guard. On a standalone scratch server the designer look also
  goes through a generated page; on a scratch copy opened in an XAE it uses `engineering.html` as in Ide mode.
- **Findings**: `TEXT_OVERFLOW`, `OVERLAP`, `OUTSIDE_PARENT`, `OUTSIDE_VIEWPORT`, `ZERO_SIZE`, `SMALL_TOUCH_TARGET`,
  `HIDDEN_BY_CLIP`, console errors, failed requests and `BlockedWrites`.
- **Guard**: no input events, loopback hosts only, and a write guard that passes only reads (see
  [SAFETY.md](SAFETY.md#twincat-hmi-te2000)). Edge (or Chrome) runs with its own profile under
  `%LOCALAPPDATA%\TwinCatMcp\hmi-edge` and closes after 10 idle minutes; `Hmi:PreviewBrowser` names another executable.
- **New scripts**: the designer look loads project scripts through static `<script src>` tags that the designer writes
  into `engineering.html` when it opens a page, so a script added later is not called by previews until then (a `%f%`
  binding stays empty, the console says the function "is not registered"). `create_hmi_function` and
  `compile_hmi_scripts` say so in `Notes`; with `refreshDesigner=true` they open the smallest `.content` page that is not
  open and was not written in the last 10 minutes (never a user control or a page just created or edited), audited as
  `HmiOpenDocument`, and leave it open (closing it while the designer still loads raises a modal message).

#### User controls and scripts

- **`set_hmi_usercontrol_parameters`**: `upsert` entries are `{name, type, defaultValue?, description?, displayName?,
  category?, bindable?, visible?, required?, readOnly?, themeable?, heritable?, attributeName?}`; `name` is the
  property name (`%pp%name%/pp%`), `type` a short name (`String`, `Number`, `Boolean`, `INT`, `REAL` …) or a tchmi ref.
  A new parameter is written as the user control editor writes one (markup name `data-tchmi-<lower-case name>`, setter
  and getter names, designer member order); fields not given keep their value; `defaultValue: null` removes the
  default. The result is checked against the Framework package's `UserControlConfig.Schema.json` (only new problems,
  compared per parameter name). It reports `%pp%` names no parameter declares and every host that passes a removed or
  unknown parameter or misses a required one. `updateHosts=true` removes the attributes of removed and unknown
  parameters from those hosts (planned, and dirty host tabs refused, before the JSON is written; a host write that still
  fails gives `HostsNotUpdated` and a `Reason` starting "Partly applied"). Ask the user before applying a removal.
- **`create_hmi_function`**: tsconfig `module: none` gives a namespace script (`module TcHmi { export module Functions
  { export module <ns> … } }` plus `registerFunctionEx`, dependency type `JavaScript`); an ES module setting gives
  TE2000's ES module template (`import { Functions } from 'Beckhoff.TwinCAT.HMI.Framework/index.esm.js'`, `EsModule`).
  The namespace defaults to the project name. `kind="codebehind"` runs once at `onInitialized`. TypeScript only
  (`language="js"` only in a dry run: TE2000 does not register a staged JavaScript file). The `.function.json` is
  checked against `FunctionDescription.Schema.json` before anything is written. Then it compiles (as
  `compile_hmi_scripts`), reads the registration back and fetches the `.js` from the engineering server. Refuses an
  existing target. Ask the user before applying.
- **`compile_hmi_scripts`**: `node Packages\Microsoft.TypeScript.MSBuild.<v>\tools\tsc\tsc.js -p <HMI>
  --listEmittedFiles`, as the build does (node from Visual Studio's `MSBuild\Microsoft\VisualStudio\NodeJs`, else
  PATH); diagnostics (file, line, column, code, message), files written and lints (module syntax in a `module: none`
  project, function descriptions that are invalid or do not fit their script). `files` compiles only those `.ts` with
  the project's options (through a temporary tsconfig outside the project); `noEmit=true` only type-checks, in any
  mode. Before an emit tsc lists the program (`--listFilesOnly`, `--showConfig`) and the run is refused when an output
  would land outside the project or in a never-written folder, when the options redirect outputs (`outDir`,
  `declarationDir`, `outFile`), or when an output is open with unsaved changes in XAE. Without an XAE it emits only when
  Files mode would be allowed. Ask the user before compiling the whole project.

#### Lifecycle, build, packages and symbols

- **`delete_hmi_item`** finds what still uses the item: region and container `TargetContent`, user control hosts, URLs
  in trigger and script-block JSON, `%f%` literals, function calls and Function actions, any attribute text naming the
  URL or the qualified function name (JavaScript actions), and scripts, stylesheets, themes and HTML files that name
  the URL (also folder-relative, `url("../../Images/Logo.png")`) or call the function. It refuses the startup view, the
  login page and never-written paths, and a referenced item unless `force=true`. A user control goes with its
  `.usercontrol.json`, a function with its `.function.json` and compiled `.js`. Ide mode deletes permanently
  (`DeleteChild`); Files mode sends the files to the Recycle Bin (a drive without one deletes permanently and the result
  says so). The hmi-trash backup exists either way.
- **`rename_hmi_item`** renames or moves views, contents, user controls, functions, HTML pages and images (not
  stylesheets, themes, localizations or other files `tchmiconfig` registers). A function takes the new file name as its
  name: `.function.json`, code (`registerFunctionEx`, declaration, qualified calls), the compiled `.js` and pages' `%f%`
  calls, Function actions and JavaScript actions follow. The startup view and login page follow the item. Before
  anything moves, the tabs of the item and of every page to rewrite are closed and those pages re-hashed; a page that
  changed since the plan stops the rename with `Conflict`. References are rewritten through the page protocol as span
  edits on whole URLs or names; a page that still fails after the move makes the result partial (`Applied=false`,
  `MayHaveApplied=true`, a rollback call named). References in scripts and stylesheets, and other spellings, are listed
  for a manual fix. Moves into the project root are refused (TE2000 does not register them).
- **`build_hmi_project`**: `ITcHmiProject.Build(configuration, updateUi: false)` under the dialog watch, DTE
  `BuildProject` when that call fails. Returns `NewErrors`/`NewWarnings`, every current error and warning of the
  project and the output lines it added.
- **`manage_hmi_packages`**: `list` shows `packages.config` with the restore state, the versions each package has
  offline (`C:\ProgramData\Beckhoff\NuGetPackages`, the solution's `Packages`, the NuGet cache) with `NewerLocal`,
  version skew within a release line, and the package sources (names and locations only; credentials are never read; a
  feed URL is shown without user info, query string or an `/auth/<key>/` segment). `add`/`update`/`remove` go through
  `AddNuGetPackage`/`RemoveNuGetPackage` from a configured source only (a local source with the version is picked when
  none is named). Core packages (Framework, Server, TypeScript, standard Controls and Functions) are never removed;
  `remove` refuses while another package depends on it, and while pages use its controls or functions unless
  `force=true`. Afterwards it checks `packages.config`, waits for the engineering server to listen again and drops the
  catalog cache.
- **`map_hmi_symbol`**: `ITcHmiServer.MapSymbol(mapName, internalName, domain)`, then `GetMappedSymbols` and the
  server configuration (through the secrets filter) are read back. For ADS the address comes from the dotted name
  (`PLC1.MAIN.bStart` → `PLC1::MAIN::bStart`). Refused for a symbol already mapped and when an enabled ADS runtime is
  on `Safety:BlockedNetIds`. A failed call can still leave an access entry in the server configuration; the tool warns.
- After a TE2000 call returns, the waits that follow (registry, `packages.config`, server restart, Error List) keep
  watching for a modal dialog and report one as `Blocked` with `MayHaveApplied=true`; once an item has moved or been
  deleted, any later IDE failure becomes a warning so the report with the backup still arrives.

#### Scratch copies and CI

- **`start_hmi_scratch_server`** copies the HMI project to `%LOCALAPPDATA%\TwinCatMcp\hmi-scratch\<id>` (without
  `tchmipublish.config.json`, any `TcHmiUserManagement.*.json`, build output and server working folders; only the
  package versions `packages.config` pins, read-only), sets every ADS runtime of the copy `READ_ONLY` and, with
  `noPlc=true` (default), disabled, disables every extension's `TARGET_SYSTEMS` (the event logger connects to the PLC
  on its own), records the SHA-256 of every file as the baseline, writes `<Project>.scratch.sln`, and starts the
  package's `TcHmiSrv.exe` with the IDE's argument template on free loopback ports (never 3000, 3003, 3004 or their
  auth ports) in a job object that ends it with the MCP. `server=false` makes the copy only.
- **`stop_hmi_scratch_server`** stops the server this MCP started for the id (recorded PID and job), confirms that
  nothing serves the copy any more and deletes it. With `deleteCopy` omitted a copy with unapplied changes is kept and
  they are listed (`PendingChanges`): ask the user before `deleteCopy=true`. A copy an IDE has open is never deleted.
- **`apply_hmi_scratch_changes`** diffs the copy against its baseline and applies the work through the original's own
  mode: new views, contents and user controls with `create_hmi_item` then `write_hmi_file`, changed pages, scripts,
  styles and dependent JSON with `write_hmi_file` against the baseline hash, `startupView`/`activeTheme`/`loginPage`
  with `set_hmi_project_config`. Refuses everything when an original file changed since the copy was made. Deletions,
  new functions and other new files are listed as `Skipped`. `ideMode:'files'` for an original no IDE has open.
- **`restore_hmi_packages`** runs an existing `nuget.exe` (parameter, `TWINCAT_MCP_NUGET`, the TE2000 install's
  `bin\nuget\nuget.exe`, or PATH; never downloaded): `restore <packages.config> -PackagesDirectory <solution>\Packages
  -NonInteractive -Source <folder>` from local or UNC folders only (default `%ProgramData%\Beckhoff\NuGetPackages`).
  Refused while an IDE or server holds the project.
- **Licensing.** A `TcHmiSrv.exe` that no XAE started runs as a runtime server: without a TF2000 license (or trial)
  it answers HTTP 460 "License Expired". `start_hmi_scratch_server` then reports `LicenseRequired`, stops the server
  and keeps the copy: Files-mode work goes on, and the copy's `.scratch.sln` can be opened with `open_xae_project` (ask
  the user; the copy's ADS runtimes are read-only or disabled) to render through the IDE's own engineering server.
- **CI.** `scripts/hmi-ci.ps1` drives the server over stdio: `restore_hmi_packages`, `validate_hmi_project` (fails on
  errors), `tsc --noEmit`, then `start_hmi_scratch_server`, `screenshot_hmi_page` (runtime look) per `-Page`, and
  `stop_hmi_scratch_server`. `docs/ci/hmi-ci.sample.yml` runs it on a Windows agent with TE2000. On an unlicensed agent
  the render step reports `render SKIPPED (LicenseRequired)`; `-RequireRender` makes that a failure.

#### Typical workflows

**A page: orient, catalog, create and edit with preview, validate, build.**

1. `get_hmi_project`: `Mode`, server, conventions, script style. `IdeElsewhere` → `attach_xae_shell` to the named
   XAE; nothing open → ask the user (`open_xae_project`, `ideMode:'files'`, or a scratch copy).
2. `read_hmi_page` of the view that hosts contents (outline), `list_hmi_control_types`, `describe_hmi_control_type`
   for the types to place, `list_hmi_symbols` for the bindings.
3. `create_hmi_item` with `dryRun=true`, show the plan, then without it.
4. `edit_hmi_page` with `expectedHash` and `preview=true`; read the findings and `BlockedWrites` (expected empty),
   `inspect_hmi_preview` when the image does not explain something; repeat until the findings are clean.
5. `validate_hmi_project` (zero errors), `build_hmi_project` when build output is wanted, `save_project`, then show the
   diff and the last screenshot to the user. Never publish.

**A user control.** `create_hmi_item kind=usercontrol`, `set_hmi_usercontrol_parameters` (dry run first),
`edit_hmi_page` on the user control with controls bound to `%pp%<name>%/pp%`, `screenshot_hmi_page` of the user
control, then `add_usercontrol` on a page with `preview=true`.

**A function.** `create_hmi_function` (dry run first), bind `%f%TcHmi.Functions.<ns>.<name>(…)%/f%` as the result
names it (with `refreshDesigner=true`, or after opening a page in XAE, so previews load the script),
`screenshot_hmi_page`. After changing a script with `write_hmi_file`, run `compile_hmi_scripts`.

**Without touching the real project.** `start_hmi_scratch_server`, then the steps above with
`project='scratch:<id>'` (Files mode; `look='runtime'` previews when the server is licensed, else open the copy's
`.scratch.sln` with `open_xae_project`), `apply_hmi_scratch_changes` (dry run, ask, apply), `stop_hmi_scratch_server`.

When a result has `Blocked`, give the user the dialog's title and text and retry after they have answered it in XAE.

#### Limits

- The designer look shows no live values and runs no triggers; the runtime look needs a scratch copy, and on a
  standalone scratch server a TF2000 license (unverified for lack of one).
- The preview guard is client-side: server extensions and scheduled server events run regardless.
- `get_hmi_preview_url` is unguarded by nature.
- JavaScript functions cannot be created (TE2000 does not register a staged `.js`); `updateHosts` does not set missing
  required parameters; code-behind has no lint for duplicate top-level names in ES module projects; `compile_hmi_scripts`
  with `files` compiles those files' whole import graph.
- `rename_hmi_item` does not rewrite references in scripts and stylesheets (it lists them). `manage_hmi_packages
  restore` only explains (TE2000 has no restore call).
- `map_hmi_symbol` was verified only with an unreachable runtime (the call returns false and the tool reports it).
- Files mode does not write `tchmi.project.Schema.json` (the designer regenerates it), does not set `locale`, does not
  reproduce the session-dependent order of `dependencyFiles` entries, and its ES module `IncludeAs` metadata was not
  compared with IDE output.
- `apply_hmi_scratch_changes` does not apply deletions or new functions and code-behind (listed as `Skipped`).
- A view created in a subfolder in Ide mode times out: TE2000's `AddView("Folder\Name")` writes `Name.view.view`.
- The runtime-look preview of a user control on its own renders it in a generated host without parameters, so its
  `%pp%` bindings show empty, not the parameter defaults; place it on a page with `add_usercontrol` to see values.
- On a scratch copy the generated preview files (`mcp-preview-*.html`, `mcp-preview-host-*.view`) are reported by
  `validate_hmi_project` as `UNREGISTERED_FILE` warnings; they are never applied back to the original.
- Publishing is not offered.

### Disk writes and open editor tabs

While a session has the solution open in XAE, use the IDE tools (`read_plc_object_code`,
`write_plc_object_declaration`, `write_plc_object_implementation`,
`edit_plc_object_network`). XAE keeps the project in memory: a file read can lag its
unsaved state, and a file write is not part of what the session checks on save and build.
The file tools (`read_pou_source`, `write_pou_*`, `search_plc_source`) are for headless
work, when no IDE has the solution open.

What the file tools do about open tabs today: XAE offers to reload a file changed on disk
only while it is open in a tab, and an open tab would write its old text back on the next
save. Before `write_pou_declaration`, `write_pou_implementation` or a file-mode
`set_visualization_properties` writes a file, the server closes every document of that
file in the attached XAE: the editor tab and the hidden per-member documents that an
Automation Interface write leaves open. A clean document is closed without saving; one
with unsaved edits is saved first. The result says what was closed. Without an attached
XAE nothing happens.

For `write_pou_*` the change is planned and checked before any document is closed, so a
refused write never touches XAE. When closing a document saved edits to the file, the file
no longer matches what the call read: the write is refused with `Conflict=true` and the
edits stay on disk. Read the object again and redo the change on top of them. A dry run
closes nothing; it cannot tell whether a tab is open. Not handled: XAE with the project
loaded and no document of the file open. XAE may then keep its in-memory copy and write it
over the file on its next save (not probed). Close the solution, or use the IDE tools.

### Mixed solutions and source scope

Solutions may hold non-PLC projects (TwinCAT OPC UA Server, HMI, Measurement, TwinSAFE);
project listing skips anything it can't read instead of failing. When a solution is opened
or attached, the file-based source tools index only the folders of the PLC projects the
solution references (`.sln` → `.tsproj` → `PrjFilePath` in its `.xti`), not every `.TcPOU`
under the repository, so copies of other PLCs in the same repository no longer make names
ambiguous.

Tool errors now carry their cause (for example `Invalid argument: ...` or the COM error),
not just "An error occurred invoking".

### Stuck XAE

`open_xae_project` watches the open instead of blocking without limit. A modal dialog in XAE is returned as
an error with its text (answer it in XAE; the server never answers dialogs). If the solution has not opened
after `Automation:OpenTimeoutSeconds` (default 300 s), the tool returns a timeout error naming the XAE process
while the open keeps running; `get_project_status` then answers "(still opening)" at once. If it never
finishes, `disconnect_xae_shell terminate=true` kills the XAE this server launched (unsaved changes in it are
lost) and frees the session. An attached XAE is never terminated.

## Behaviour changes after 0.6.0

These change what existing callers get:

- `export_plc_object` refuses an existing target file unless `overwrite=true`. The C#
  overload without the option still replaces the file, as before.
- `read_plc_object_code` and `read_pou_source` do not return a whole graphical body above
  50,000 characters inline. `Implementation` is then null and `Notice` says how to read it
  (by network, minified or as a file); `inlineLargeBody=true` returns it inline.
- An SFC write may change only attribute values of the stored chart (before: any body).
  Later: an SFC write is checked by the SFC rules and may change the structure.
- `allowInputFlagMismatch` has no effect: a short `InputFlags` list is always refused.
- The view of FBD/LD shows jumps and returns as `JMP` and `RETURN` and drops the
  `(* meaning unverified *)` marker on edges.
- A duplicate label and a jump without its label are refused; `LValue=false` on an output
  is no longer refused.
- The file tools address members (`FB_Sample.M_Calc`). `list_plc_objects` returns `Members` per POU
  (`includeMembers=false` leaves them out). `search_plc_source` also returns hits in
  members, with `Name` `Object.Member`.
- `write_pou_declaration` / `write_pou_implementation` plan the change before they close
  XAE documents. When closing a document saved unsaved edits, the write is now refused as
  a `Conflict` (before: the edits were saved and the write applied on top of them).
- `write_pou_implementation` writes FBD, LD, CFC and SFC bodies (before: ST only).
- A new box output with a null name is refused on TwinCAT 3.1.4024 and when the build is not
  known (before: accepted, and on 3.1.4024 the POU dropped out of the compile). The IDE
  tools and the file tools take the same rule; the file tools use the build the project pins.
- `set_pin_modifier` on a box-fed pin in LD: the note now says that 3.1.4024 compiles the
  negation and only its LD export hides it (before: "measured in FBD only").
- A failed `build_project` with an empty Error List lists the Build pane's compiler lines in
  `Errors` and counts them in `ErrorCount` (before: `Succeeded=false` with no errors).
  `get_build_errors` reads the Build pane's last run in that case (before: an empty list).
- `edit_plc_object` with `verify=build` no longer lists the build's own failure line in
  `OtherNewErrors` while a compiler line explains the failure.
- `EditResult.RelativePath` is the file's path relative to the project root (before: the
  object name).

## Results, dry runs and persistence

Every mutation is audited with its operation and target. The TwinCAT HMI tools have their own result shape
([Result shape](#result-shape)). The other new mutations return:

- `Applied`, `Succeeded`: true after successful execution.
- `DryRun`: true for policy-only previews, which never invoke COM or touch files.
- `SafetyReason`: the audit/policy decision.
- `Value`: the resulting path, project/item information, or method result.
- `Error`: the error on failure.
- `MayHaveApplied`: true if execution failed after entering the operation; COM
  operations are not transactional, so inspect the IDE before retrying.

An allowed dry run returns `Succeeded=true`, `Applied=false`. It checks policy only;
it does not validate arguments, paths, installed components or IDE availability.
`import_plc_source_files` is the exception: its dry run also checks the files (see
[PLCopen import and export, native import](#plcopen-import-and-export-native-import)) and
returns `Succeeded=false` with the problems when one fails.
A blocked call returns `Succeeded=false`, `Applied=false` without invoking COM.
Cancellation propagates as cancellation; a COM call already executing cannot be
interrupted safely and may have changed the project.

`check_plc_objects` returns the compiler's boolean verdict in `Value`;
`Succeeded` reports whether the call completed. `check_xae_variable_links` reports
command completion, not a validation verdict. Use `get_build_errors` for diagnostics.

The Error List of an XAE that automation started stays empty (measured on 4024 and 4026);
the compiler lines are in the Build pane. So a failed `build_project` with an empty Error
List takes its errors from the lines the Build pane gained during the build, with the file
and line each line starts with. The build's own failure line (no file) is left out when a
compiler line explains the failure. `get_build_errors` with an empty Error List reads the
error lines of the last build or check in the Build pane (after the summary line before it).
The check changes nothing, so its failures never set `MayHaveApplied`; the same holds for
`generate_xae_mappings` when it fails before the command runs (the item could not be
selected in Solution Explorer, or XAE does not offer the command).

XAE enables both commands by the item selected in Solution Explorer. `generate_xae_mappings`
selects the project's `I/O > Mappings` node, where XAE offers Generate Mappings (checked on
3.1.4024.22, 4024.78 and 4026.27, 32-bit and 64-bit shell, visible and hidden); the `I/O`
node is expanded in Solution Explorer for that. `check_xae_variable_links` tries the
`Mappings` node, the `I/O` node and the project node; on those builds XAE left Check
Variable Links disabled for every tree item of a project with linked variables, and the
tool then says so and names the items it tried. Use `get_mapping_info` to read the links
and `build_project` to check them.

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

`PlcCodeWriteSequenceE2eTests` (`TWINCAT_E2E=1`) launches its own hidden XAE, creates a
scratch solution under `%LOCALAPPDATA%\TwinCatMcp\plc-scratch`, and replays create ST
action, immediate write, graphical write to a sibling action, build, save, close and
reopen, checking the IDE and the POU file after each step. It deletes the solution and
performs no activation, download or login.

After building Debug, verify actual stdio tool discovery and dry-run/policy paths:

```powershell
python tests/configuration_mcp_smoke.py
```

Add `--live` for read-only checks against the first accessible running shell.
Add `--template 'C:/path/to/TwinCAT Project.tsproj'` to create a separate scratch
solution and test configuration mutations. Scratch outputs/logs remain under
`obj/mcp-smoke/`. The script performs no activation, boot-project generation,
runtime state change or ADS write. Run with the same Windows user/elevation as XAE.
