# BizTalk Import Compatibility Plan

## Goal

Build a reusable BizTalk importer that automatically preserves as much behavior and workflow as possible in native Mulse flows, without hosting BizTalk code or runtime. Billing is a worked example, not the product scope. Client-specific modules live in the separate `ClientIntegration` repository; reusable legacy-compat modules live in the built-in Compatibility Pack (or `Mulse.Hl7` for HL7). Make all flow and module settings explicitly editable in the UI, including configuration for unsupported or unknown behavior. Imported and scratch-built flows should share the same tools.

```text
BizTalk project -> analyzed artifacts -> canonical Mulse model
				-> Flow Designer + Mapping Designer -> native Mulse workflow
```

### ODX boundary and existing compatibility

ODX is a BizTalk source artifact used by the importer to understand orchestration behavior. The intended imported result is editable native Mulse control flow and mappings; running that result must not require the ODX program model or ODX-specific interpreter. Unsupported or unproven constructs remain visible blockers until translated and verified, not silently omitted or routed through ODX execution to claim a complete import.

The repository currently also contains the separate `odx-program-augment` interpreter and its editors, including persisted checkpoints. They are existing supported compatibility paths and can also be configured directly; their presence does not define the migration destination. Do not remove or rewrite existing definitions or pending checkpoints until an explicit, verified migration or reconciliation path exists. Existing import and readiness gates remain in force; this architectural direction does not make current translation complete or approve imported execution.

Latest verification: 2,473 service tests (the 29 empty leftover files were removed; no tests lost)

### Guiding principles (general BizTalk compatibility)

The importer is meant for this organization first and for publication as a reusable open-source tool second, so the goal is the broadest BizTalk compatibility that can be proven, not just the shape of the Billing samples. Billing and its policy, binding and host-config exports are the only available corpus; they say which constructs to prioritize, not what the product supports.

- Fix each gap for the BizTalk construct in general (as the public BizTalk documentation defines it), not for the specific shape seen in the samples.
- Importer code names no organization-specific type, schema or map. Org-specific behavior goes in the separate `ClientIntegration` plugin repository.
- Tests use small synthetic artifacts and cover variants the samples do not use. Real sample content is never copied into the repo.
- What cannot be proven stays a visible `Blocked` node or a documented stub with an editable UI setting. The importer never guesses.
- Track coverage by BizTalk construct (shapes, functoids, adapters, pipeline components, rule constructs), independent of the samples.

Report-bearing imports remain disabled and fail closed until verified translation support exists. Configuration review and report statuses are not approvals. Older imports without migration metadata require reanalysis/re-import to receive the gate.

## Construct coverage matrix

This table is by BizTalk construct, not by sample. It was written from the importer code (2026-11), so re-check it when a translator changes; it is maintained by hand.

Status key:
- **Supported:** imported as native, editable nodes or settings (often with a review warning).
- **Evidence only:** kept as a named, visible node. It does not change behavior and is not enforced.
- **Stub:** imported as a documented placeholder with editable UI settings; the original logic is not run.
- **Blocked:** imported as a visible `Blocked` node (or the map or policy is left unconverted). The flow cannot be enabled until you configure it.
- **Not recognized:** the construct is not looked at specifically; the default is Blocked, never skipped.

### Orchestration shapes

| Construct | Status | Notes |
|---|---|---|
| Service, ServiceBody, Construct | Supported | Plain native sequences. |
| Scope | Supported | Becomes a sequence. Timeout, retry, batch, isolation, synchronization and rollback are not enforced (warned). |
| Scope with one untyped `System.Exception` catch | Supported | Native `Try` (body faults only; see the Try increment). |
| Typed, multiple or fault-message catches | Blocked | Handler order and exception-type matching are not guessed. |
| Atomic / long-running transaction attributes | Evidence only | Kept by name with their settings. |
| Decision (if / else if / else) | Supported | Final branch may be an else. Conditions use the supported expression subset. |
| While / Loop | Supported | Native safety bound of 100 iterations (editable). |
| Receive (channel + message) | Supported | Filters become native conditions. A filter mixing AND and OR groups is Blocked. |
| Receive that follows a correlation set | Supported | Native correlation keys. Unproven sets are Blocked. |
| Listen (2 to 16 branches, at most one Delay) | Supported | First match in source order; timeout fixed on entry. |
| Send to a uniquely bound FILE, FTP, SFTP, SMTP or HTTP port | Supported | Becomes a Deliver node with editable settings. |
| Send with `Response` operation | Supported | Becomes a Reply. |
| Send to a dynamic port (FILE, FTP, HTTP, SMTP) | Supported | Explicit transport dispatch on the assigned TransportType. |
| Send to an unbound, ambiguous, direct-bound or other-transport port (WCF, SQL, MSMQ, ...) | Blocked | Needs a binding export or an explicit native adapter. |
| Send port with retry | Supported (warned) | Maps to the Deliver node's retry (attempts, interval). Only failures a module proves sent nothing are retried automatically (HTTP, FTP/SFTP, SMTP); ambiguous failures are held unless the node opts in. Backup transport not imported. Stock `PassThruTransmit` and `XMLTransmit` with no per-port configuration are Supported (warned). |
| Send port with a custom transmit pipeline | Supported for a proven subset | Components translate to an ordered chain of named Augment/Render nodes in front of the Deliver: `HL7TypeCaster`, `.SetProperty`, promotion tables, the HL7 assembler and a MIME/S-MIME encoder (as an SMTP attachment). Any other component (for example a signing or encrypting encoder) keeps the send Blocked and names the component. The flat-file assembler is translated when the flow's choice table has a flat-file schema (see the flat-file renderer increment). |
| Delay (constant `TimeSpan` to the millisecond, or `dateTime.Subtract(dateTime)`) | Supported | Native Wait; a fixed sub-second wait pauses in place. Non-millisecond, zero and nested forms are Blocked. |
| Terminate (literal message) | Supported | Dynamic messages are Blocked. |
| Expression / variable / message assignment | Supported | Statement subset, see "Source expressions" below. |
| Transform shape | Blocked | Maps run through supported assignments or the dynamic-transform pattern instead. |
| Call Rules | Blocked by default | The policy proposal is attached. With an explicit version choice it can become native Apply XML Rules (single XML fact, conflict-free). |
| Call / Start Orchestration, Parallel Actions, Throw, Suspend, Compensate, Task and other shapes | Not recognized | Default is Blocked, with the shape type named. |
| Port, port type, operation, message and multipart declarations | Supported | Named declarations. Message declarations with an initial value are Blocked. |
| Message part reference (`MessagePartRef`) | Blocked | |
| Scalar variables (String, Int32, Boolean, DateTime) | Supported | DateTime is UTC (assumption stated at import). Other variable types are Blocked. |

### Source expressions

| Construct | Status | Notes |
|---|---|---|
| Literals, comparison, arithmetic, logical operators | Supported | |
| String members (`Length`, `IndexOf`, `LastIndexOf`, `Substring`) and `Regex.IsMatch` | Supported | Only when operand types are proven. Search is ordinal, not culture-sensitive (warned). |
| `Convert.ToString`, `Convert.ToInt32` | Supported | Only for proven operand types. |
| `DateTime.Subtract`, `DateTime` values | Supported | UTC. |
| XPath and distinguished-field reads, XML construction | Supported | |
| Context properties declared in a property schema | Supported | Needs one exact declared schema identity. |
| `BTS.MessageID` | Supported (read only) | See the `BTS.MessageID` increment. |
| Adapter and HL7 assembler properties (FTP.*, FILE.*, SMTP.*, MIME.FileName, BTAHL7Schemas.*, nsoftware.*) | Evidence only | Stored as importer metadata keys; no native module reads them. Configure the Deliver settings. Writes of literal credentials are Blocked. |
| Other platform properties (for example `WCF.*`) | Blocked | |
| Part-level context | Blocked | Native messages carry message-level metadata only. |
| Host configuration getters and similar pure helpers | Supported | Pinned as editable literals from a supplied snapshot. |
| Arbitrary .NET helper calls | Blocked | Known helpers can be added as pure transforms (for example the filename template). |
| `System.Type.GetType` / compiled-map transform calls | Supported | Dynamic transforms from the shared renderer table. |

### Maps and functoids

| Construct | Status | Notes |
|---|---|---|
| Schema-tree XML maps, direct links, nested and repeating records | Supported | Converted to native maps; compare with real output before use. |
| Multi-input maps | Supported | Inline aggregate source schema. |
| Custom XSLT map | Supported | Becomes an XSLT render choice. |
| String: Left, Right, Size, Concatenate, Uppercase, Lowercase, Trim Left/Right (FIDs 102-105, 107-110) | Supported | Some are verified against compiled helper code; the rest follow documented behavior and are reported as unverified. |
| Math: Int, Abs, Add, Subtract, Multiply, Divide (FIDs 111, 112, 118-121) | Supported | |
| Date: Current Date, Current Date and Time (FIDs 123, 125) | Supported | UTC. |
| Logical: comparisons, And, Or, Not, Existence (FIDs 311-316, 320, 321, 701, 705) | Supported | Records created only when a logical functoid is true are supported. |
| Iteration, Record Count, Index (FIDs 474, 322, 323) | Supported | |
| Cumulative: Sum, Average, Min, Max, Concatenate (FIDs 324-328) | Supported | |
| Looping (424, single input) and Mass Copy (802) | Supported | |
| Value Mapping (375) and Value Mapping (Flattening) (374) | Supported | Conditional target. 374 is equivalent only for single-value inputs. A Value Mapping feeding another functoid is not converted. |
| Scripting functoid (260): inline C# and XSLT | Stub | Documented stub with editable settings; the script is not run. Other script languages are not imported. |
| Any other functoid ID | Blocked | The map is left unconverted and the error names the FID. |
| Maps in assemblies that were not supplied | Blocked | Reported as "map class not found". |

### Adapters and ports

| Construct | Status | Notes |
|---|---|---|
| Send: FILE, FTP, SFTP (including nsoftware variants), SMTP, HTTP | Supported | |
| Send: WCF-*, SQL, MSMQ, POP3, SOAP, Service Bus and other adapters | Blocked | |
| Receive locations: FILE, SFTP, HTTP | Supported | Draft trigger step chosen from the address and transport. |
| Other receive transports | Stub | Falls back to a document-repository placeholder step to configure; confirm the source. |
| Receive-location service window, start and end dates | Supported | Imported as operational settings or warnings. |
| MessageBox direct binding | Supported (receive); Stub (send) | The host must supply the channel and filter metadata for receives. Outbound direct-bound Sends import as a flow-link deliver with an unset channel you choose. |
| Dynamic send ports | Supported | See the Send rows above. |

### Pipelines

| Construct | Status | Notes |
|---|---|---|
| Pipeline stages (Decode, Disassemble, Validate, ResolveParty, PreAssemble, Assemble, Encode) | Evidence only | Inventoried per stage and component. |
| `SetProperty` / property-promotion components | Supported | Become set-context-property steps. |
| HL7 type caster | Supported | Becomes the HL7 message-type step. |
| BTAHL7 assembler | Supported | Becomes the `hl7-schema-render` step (schema-driven ER7) when a converted map writes an HL7 schema, using the schemas stored as config value `biztalk-hl7.schemas`; otherwise the generic `hl7-xml-render` step. Delimiters and escaping need verification with synthetic messages (see the HL7 schema increment). |
| HL7 add-delimiter component | Evidence only | Source passes the message through unchanged; MLLP framing is a Deliver setting. |
| Flat-file assembler (send pipeline) | Supported for a proven schema subset | Becomes a render node that picks the flat-file schema from the message type (`namespace#root`), or from `DocumentSpecName` when set, in the flow's shared choice table. The importer adds one `flat-file-schema-render` choice for each flat-file schema a converted map writes. Header/trailer specs, non-UTF-8 charsets or code pages, BOM preservation and unsupported schema features stay Blocked and named. Output follows stated assumptions that are editable; it is not verified against real BizTalk output. |
| Flat-file disassembler | Not recognized | Only the migration report points to the flat-file modules; no step is generated and the layout is not translated. |
| MIME / S-MIME encoder | Blocked | Warned. No native module. Use the SMTP attachment settings and decide separately about signing and encryption. |
| XML disassembler / assembler, JSON, custom pipeline components | Not recognized | Warned as unsupported; custom pipelines produce no native flow. |

### Business rules (BRE)

| Construct | Status | Notes |
|---|---|---|
| Policy export read (versions, facts) | Supported | The latest exported version is not proof of the deployed version. |
| Typed equality conditions with literal XML assignments, single pass | Supported | Proposal can be run natively on an explicit selection. |
| Potentially conflicting matches | Blocked | Agenda and priority order are not guessed. |
| Priorities, forward chaining (update/halt), .NET object facts, database facts, functions | Not recognized | No proposal is produced; the rule needs manual translation. |

### How to read the Billing blockers against this table

The remaining Billing blockers (`orch39`) fall in these rows: outbound ports without an exported binding (47), `MessagePartRef` (3), `RulesParameterRef` and Call Rules review (3 each), a receive filter mixing AND and OR (1), a sub-second Delay (1), part-level context (1), a message copy without a declared source (1), a Transform shape (1). Converter gaps (26 maps) are in the maps and functoids section.

## Current continuation: isolated testing and Billing migration

- **Partial:** the native control-flow editor now offers a one-shot isolated test with synthetic text input, editable input and mock-output metadata, explicit mock outputs and captured deliveries/replies. Native decisions and message operations use the existing executor; no real source, destination, module catalog or workspace checkpoint is accessed. Unresolved nodes still block, and missing mocks fail explicitly. Each kind/module has one response, with additional dynamic-module mocks available.
- **Timer waits:** an opt-in "advance waits" setting resumes durable timer Waits on a virtual clock (max 32 resumes, no real delay) with the same checkpoint semantics and single-delivery guarantee; Receive nodes still end the test as Suspended because they need a real arrival.
- **String/conversion functions (native, UI-editable):** `Length`, ordinal `IndexOf`/`LastIndexOf`, `Substring`, `Substring(start,length)`, `Regex.IsMatch` (unanchored, no options, 2 s limit), `ToInt32` and `ToText` are expression kinds in the runtime and in the expression editor (labeled operands and hints). The importer translates `variable`/distinguished-field `.Length/.IndexOf("literal")/.LastIndexOf("literal")/.Substring(...)`, static `Regex.IsMatch`, and `Convert.ToInt32/ToString` only when operand types are statically proven; `Convert.ToInt32(xpath(string))`, non-ASCII/empty/non-literal search text, overloads and chained calls stay Blocked. Known deviation, warned at import: the legacy default string search is culture-sensitive, native is ordinal.
- **`if`/`else` blocks (native, UI-editable):** `if (cond) { ... } else if (...) { ... } else { ... }` inside expression shapes becomes a native `If` with an `Otherwise` branch (max depth 8, 64 statements per block). It cannot interrupt an incomplete XML document construction.
- **Native `Try` node (durable flows only, UI-editable):** body plus catch handler, with explicit message/details exception variables (String, truncated to 2,000 characters). It catches body faults only. It does not catch `Terminate`, failed Deliver/Augment/Render effects (ambiguous, need reconciliation), persistence faults, cancellation, or faults that cross a ForEach/Receive/Wait. The details variable holds `TypeName: message`, not a CLR stack trace.
Typed or multiple catches, fault-message catches and assignments to `ex.*` remain Blocked. A `CorrelationDeclaration` that is only initialized by Sends and never followed becomes named "(not enforced)" evidence (see the correlation increment); followed or unproven sets stay visible blockers.
- **Editor fix:** the native flow editor validated expressions against a stale hard-coded kind list and would have refused flows using the string functions; it now shares the expression editor's kind/arity list. A truncated `AppendChild` consumption in the XML-root reader was also restored.
- **Measured Billing effect (re-measured with a stand-in config helper; indicative only):** unresolved nodes LegacyBillingProcess 136 -> 126, BatchDoubleBody 54 -> 46, BatchWithTrailer 60 -> 48. The original `GlobalInterfaceAppSettings` source was not found on disk, so helper-derived values differ from a real run. Flows stay disabled; no BizTalk equivalence is claimed.
- **Next measured gaps (Billing):** native map choices are now derived from the rule exports (see "Completed increment: map choices derived from policy exports"); the remaining work there is the maps that cannot convert (functoids, unresolved schemas, maps in projects not supplied), 9 Sends without a unique physical binding,
- **Verification:** 1,550 service tests passed and the solution built.

### Increment: Compiled-map evidence and first-occurrence direct links

- **Evidence source:** compiled map XSLT was read (locally, never committed) from map assemblies copied from a BizTalk server's GAC; 169 map XSLTs were extracted. 31 of the 59 maps that failed with "sits below repeating ... no record link" had a compiled counterpart.
- **Proven rule:** in three independent partner projects, a direct field link with no enclosing record link, whose source sits below a repeating record, compiles to a plain conditional copy of the first matching occurrence (no loop). The importer now maps such links with the new per-field `FirstOccurrence` setting and reports every affected link as a warning.
- **Engine and UI:** `FirstOccurrence` (version 2, source path only) takes the first match in document order; missing source still follows the Error/Omit/Default policy and complex or nil first values still fail. It is editable in the XML mapping editor ("Use the first occurrence when the source repeats").
- **Still refused (unproven):** functoid inputs below a repeating record (one compiled map wraps the functoid chain in a loop over the record), and direct links inside a record link that do not cover a repeating level. One compiled map showed a record-link pattern that its repository `.btm` does not contain, so deployed maps can differ from repository sources.
- **Measured effect (292 real maps):** the implicit-loop blocker fell from 59 to 10 maps; those maps now stop at the next blocker (optional record without a record link), so conversions are unchanged until that is handled.
- **Verification:** 2,036 service tests passed and the solution built.

### Increment: Optional records guaranteed by a constant or functoid

- **Evidence:** compiled output of two unrelated partner maps (a message-header map and several patient-registration maps) emits an optional target record unconditionally when a no-input or ungated functoid below it always writes a value, even while sibling fields are wrapped in per-field conditions.
- **Rule:** the importer no longer refuses an optional, non-repeating target record with no record link when a constant or an ungated functoid expression below it (not crossing a repeating level) always writes a value. The record is always created, as the native engine does, and a warning lists each such record.
- **Still refused:** an optional record fed only by direct field links or conditionally gated functoids. BizTalk's rule for those (create only when a source exists) is unproven and the engine has no record-level condition.
- **Measured effect (292 real maps):** converting maps rose from 23 to 91; the "optional record without a record link" blocker fell from 74 to 3 maps. Next blockers: repeating model groups in the target (22), custom map-level XSLT (21), default/fixed target values (17), oversized schemas (14).
- **Verification:** 2,038 service tests passed and the solution built.

### Increment: Repeating sequence groups, fixed target values and unused schema constructs

- **Repeating sequence groups:** a repeating `xs:sequence` is no longer unsupported. Each member element is treated as its own repeating record (`SelfRepeating`), and a warning names every produced member. How BizTalk orders members of a repeating group relative to each other is NOT verified; the warning says so. Repeating `xs:choice` groups stay refused. BizTalk addresses unnamed sequence groups as `<Sequence>` steps in link paths; the importer skips them, and the remaining path must still match exactly one schema field.
- **Optional groups with required members:** no longer block the map. Members are mapped individually and a warning states that group presence is not enforced.
- **Fixed target values:** compiled output of partner maps writes a required target element's fixed schema value even with nothing linked to it. The importer now writes such values as constants (only when the parent record is emitted) and warns. Still refused: a fixed or default value that is also linked, optional fixed values and default-only values in an emitted record. No compiled evidence exists for those.
- **Unused unsupported constructs:** the refusal for unsupported or fixed target fields now applies only to fields the map actually writes (or that are part of a scripting stub), instead of any such field anywhere in the schema.
- **Inspection limit:** expanding repeating groups made large HL7 schemas exceed the old 2,048-node limit, so it is now `XmlSchemaInspector.MaximumNodes` (16,384); the largest schema in the 292 sample maps fit with room to spare.
- **Measured effect (292 real maps):** converting maps rose from 91 to 97. The "repeating model groups" and "default/fixed" blockers are gone; 31 DFT maps moved past the `<Sequence>` path error and now stop at other, specific blockers (record-linked functoids, optional records fed by direct links, missing record links). Next blockers: custom map-level XSLT (21), schema paths missing or ambiguous (18), functoid inputs below repeating (13), required targets not produced (13), optional records without a record link (13).
- **Verification:** 2,047 service tests passed and the solution built.

### Increment: Empty XsltEngine setting and bare `<Sequence>` link steps

- **Finding:** the 21 maps refused as "custom map-level XSLT" did not use custom XSLT. Each carried only an empty `XsltEngine=""` attribute (25 of the 292 maps have it) that the importer did not recognize. The importer now accepts it when empty; a named engine, `CustomXSLTPath` and any other unknown map attribute are still refused.
- **`<Sequence>` steps:** link paths may also contain a bare `<Sequence>` step without `position()`; it is skipped like the positional form, and the remaining path must still match exactly one schema field.
- **Measured effect (292 real maps):** converting maps rose from 97 to 107. Most of the freed maps stop at later blockers. Next: functoid/field inputs below a repeating record (18), required targets not produced (17), optional records without a record link (16), functoids linked to records (15), schema paths still missing (10).
- **Verification:** 2,051 service tests passed and the solution built.

### Increment: Optional records without a record link are always created

- **Evidence:** compiled output of three unrelated partner maps (Kaiser, Houston, UHS) writes an optional record that has no record link unconditionally and guards only the fields below it. This corrects the earlier assumption that BizTalk emits such a record only when a source exists. The native engine already works the same way (records are emitted unconditionally, scalar fields are guarded), so no engine change was needed.
- **Importer:** an optional record with at least one directly written field below it (no repeating level in between, fixed schema values excluded) now converts, with a warning that it is always created and that the target schema may reject an empty record. Records reached only through record links or across a repeating level are still refused, with a clearer message.
- **Measured effect (292 real maps):** converting maps rose from 107 to 114. Next: required targets not produced (23), functoid/field inputs below a repeating record (18), functoids linked to records (15), schema paths still missing (10), functoids without a verified equivalent (9).
- **Verification:** 2,051 service tests passed and the solution built.

### Increment: Property-setter pipeline components become editable steps (send and receive)

- **Evidence (from the component C#):** `ConsumptionPropertySetter`, `SetAndPromoteItemSyncProperties`, `MapNamePromotions` and `HL7Promotions` each just promote a fixed list of context properties in a namespace held by one of their own properties. Two names differ from the component property (`ReadyForSync` is promoted as `ReadyForSynch`, `IsEDI` as `IsEDIData`).
- **Change:** the importer drafts one `set-context-property-augment` step per promoted property (namespace, name and value all editable). Receive-location pipelines are now read too (binding `ReceivePipelineData`, falling back to the design-time `.btp`), where these components live; before only send ports were read. Receive steps run for the whole flow. If receive locations differ only the first is generated and the others are reported by name. Standard Microsoft receive components are left to the parse step; unrecognized custom components warn. `AddBlockCharacters` (`Hl7AddDelimit`, an unchanged pass-through in the source) is reported as having no effect instead of as unsupported.
- **Unverified:** BizTalk's behavior when promoting an empty value. Steps with no configured value stay in the draft as no-ops (the module writes nothing for an empty value) and are listed in a warning.
- **Verification:** 8 new tests (`BizTalkReceivePipelineTests`); 2,454 service tests passed.

### Increment: Orchestration blocker report (`ImportOrchestrationReportTests`)

- **What:** an opt-in test (no-op unless `ORCH_ROOT` is set) that imports every solution or project under a path with `GenerateNativeFlow = true` and writes a TSV of CLEAN/BLOCKED flows plus a `.summary.txt` grouping blocked shapes by reason. Optional semicolon-separated inputs: `ORCH_EXTRA` (extra source paths such as schema projects), `ORCH_BINDINGS`, `ORCH_RULES`, and `ORCH_DERIVE=1`.
- **Billing result, analyzed alone:** 342 blocked shapes. **With the Core schema projects supplied:** 132 blocked. The 113 `DecisionBranch` and 79 schema-ownership blocks were artifacts of missing inputs, so always supply the schema projects.
- **What is left in Billing (132):** 46 outbound ports with no binding export, 35 dynamic transforms that need the policy exports for map identity, 11 members with no distinguished-field declaration, 9 non-scalar variables (DateTime/Type), 6 distinguished-field datatype conversions, and a few StatementRef/Listen/delay/correlation shapes. The first two need user-supplied binding and policy exports, not importer changes.

### Increment: Billing moved into the ClientIntegration solution, target-location node, importer diagnostics

- **Moved:** `ExternalBillingPlugin` was folded into `ClientIntegration\ClientIntegration` (module id `legacy-billing-field-augment` unchanged, so saved flows keep working). Added `ClientIntegration-billing-target-location-augment` (per-transport parsing of `TargetLocation`; every pattern and key is a UI setting; 20 tests).
- **Importer:** `intVariable.ToString()` imports as an explicit text conversion; DateTime/TimeSpan/Type variable blocks now name the Mulse replacement; the "no distinguished field" message names the member; unique scratch `XmlDocument` variables stay known in statements that also contain a dynamic transform (the block now names the real cause instead of `msgXml`); `xs:integer` distinguished fields accept Int32 writes and stay blocked for reads (BizTalk exposes them as Decimal).
- **Report tool:** new `ORCH_HELPERS` and `ORCH_HOSTCONFIG` (must be supplied together). The real host `.config` is not in the samples.
- **Billing result:** 132 blocked -> 123. Remaining: 46 ports need binding exports, 37 dynamic transforms need policy exports, DateTime batch loops (`System.DateTime.Compare`, `dtTimeOfBatch`), StatementRef/ListenBranch/Listen/correlation shapes.

### Increment: UTC DateTime values (backend UTC, server-local UI with a toggle)

- **Rule:** the backend stores and computes every date-time as UTC with the invariant culture. The UI shows and accepts date-times in server-local time by default, with one global "Times: server local / UTC" display switch in the side menu (saved in the browser, keyed per workspace so a future multi-workspace setup can differ). The importer states this as a warning.
- **Native model:** new `DateTime` scalar (ISO 8601 text ending in `Z`; non-UTC text is rejected) and expression kinds `Now`, `ParseDateTime`, `DateTimeFromParts`, `Year`..`Second`, `AddDays/Hours/Minutes/Seconds`, `CompareDateTime`, `SecondsBetween`, plus `IsInt32` and `ParseInt32OrZero`. A Wait can take a computed `DurationExpression` instead of fixed seconds (evaluated once; negative becomes 0; over 366 days fails). Time-only text such as `06:15` takes its date from the flow clock, not the machine.
- **Importer:** `System.DateTime` variables (default `DateTime.MinValue` as UTC), `Now`/`UtcNow`, `Parse`, the six-argument constructor, parts, `AddX`, `Compare`, comparisons, and a Delay of `later.Subtract(earlier)`. `if ([!]Int32.TryParse(s, out v))` is split into a parse step plus an `If`. Arithmetic on DateTimes, `ToString`, culture overloads and compound `TryParse` conditions stay blocked.
- **UI:** expression editor has the new kinds, a DateTime literal that follows the global display switch, and a Wait "Fixed seconds / Computed from an expression" mode.
- **Billing result:** 123 blocked -> 109 (all DateTime variable, date/time statement and `Subtract` delay blocks are gone). Listen/ListenBranch still block the batch loop itself.

### Increment: policy map choices stored as config values

- **Evidence:** the "Billing Processing Policy" export (40 rules) names 83 map classes, which live in the sibling `Example.Legacy.Interfaces.Partners.*` projects. With those projects analyzed, 49 of 83 convert (11 clean, 38 with script stubs), 26 fail conversion (FID 106, empty linked records, a Value Mapping feeding another functoid, no source root) and 8 classes were not found.
- **Problem:** each dispatch case embedded its whole map, so 83 maps could not fit one render-dispatch table (262,144 characters) or one native flow (1,000,000 characters).
- **Stored maps:** when derivation is on, a custom stylesheet is saved as `biztalk-map.<TypeName>-<10 hex of the full policy value>`. Shared XML grid maps use distinct `-shared` and `-shared-shape` suffixes for the map and output shape, so an older value under the base name is never misread as a shared map. Cases retain references to both. The Config Values page provides separate graphical editors for the shared map (including custom-function stubs) and shape. Each uses an explicit, revision-checked shared-value save; editing does not save a flow. The flow's graphical editor does not edit or preview referenced values inline. Creating the flow writes values that do not exist yet and never overwrites existing ones, so edits survive a re-import. The reference check at enable time still fails closed on a missing value.
- **Runtime:** only the selected case is loaded, when it renders (`RenderModuleInvoker`). A missing value fails closed. Whole-value `{{config:...}}` references in `mappingJson`, `shapeJson`, `xsltText` and `schemaText` are deferred; everything else is resolved as before.
- **Explicit choices** and the existing inline behavior are unchanged when no sink is supplied.
- **Tests:** `StoredMapChoiceTests` (resolver deferral, lazy invoker, naming, candidate filtering) plus two deriver tests. Suite: 2,510 passed.
- **Billing result (`orch37`):** BatchDoubleBody and BatchWithTrailer now import (14 blocked nodes each, down from whole-flow failure). BillingService still fails: it has 58 dynamic transforms and every one embeds the same 49-case table (about 20 KB each), which exceeds the 1,000,000-character flow limit. Next: one shared per-flow choice table instead of a copy per transform (a native flow schema, executor and editor change).

### Increment: one shared renderer-choice table per flow

- **Problem:** 58 dynamic transforms x one ~20 KB case table exceeded the 1,000,000-character native flow limit, so LegacyBillingProcess could not be imported at all.
- **Choice:** a native flow now has an optional flow-level `renderChoicesJson` (the same JSON array as a dispatch node's `casesJson`). A dynamic-transform node that carries no `casesJson` of its own selects from that table. The importer emits every dynamic transform without settings and writes the table once. The table is validated when the flow is read (at most 128 cases and 262,144 characters, as for any dispatch). The UI shows it as "Shared renderer choices" under "Execution and message settings"; each node shows a hint instead of its own editor.
- **Implications (please review):**
  - Editing the table changes every transform in the flow at once.
  - The table is not scoped per policy field. It holds every map name found for the solution, so a transform can select any map in it, including a map BizTalk would only choose for a different policy field. A name that is not listed still fails closed. Narrowing a transform to fewer choices means giving that node its own `casesJson`.
  - Per-node tables still work. A node's own `casesJson` overrides the shared table (all-or-nothing per node), so older flows and hand-built nodes behave as before.
  - This extends the native flow JSON schema. Flows imported earlier keep working. A runtime older than this change cannot read a flow that uses the shared table.
  - The maps still live in config values. Each case holds only a `{{config:biztalk-map.*}}` reference, loaded when it is selected, so editing a map affects every flow that references the same value. The shared table keeps the stored-reference checks (the value must exist to enable the flow, and edits are blocked while a durable checkpoint depends on it).
  - Explicit (non-derived) map choices are shared the same way.
- **Tests:** executor (shared table, node override, unlisted identity fails closed, validation), dependency scan, importer (nodes have no settings, table written once), editor render, model round trip, config deferral. Suite: 2,518 passed.
- **Billing result (`orch38`):** LegacyBillingProcess now imports with its 58 dynamic transforms resolved (28 blocked nodes, all genuine: outbound bindings, part-level context, a sub-second delay, context properties, Retrieve Map, RulesParameterRef). Batch-level counts: 64 blocked rows, 2 clean, 33 none. The row count rose from 36 because the one whole-flow size failure became 28 specific blocked nodes.

### Increment: `BTS.MessageID` is readable

- **Construct:** the BizTalk system context property `BTS.MessageID` (the message's GUID) can now be read in a source expression, for example `Convert.ToString(msg(BTS.MessageID))`. It becomes a String metadata fact on the flow's message-id key (`messageId`, the default of "Message id metadata key" under Execution and message settings), which every received message of a durable native flow must already carry.
- **Implications (please review):**
  - BizTalk assigns a new GUID to each message. A native flow uses the id the host supplied when the message arrived, so the value's format can differ from a GUID. The importer adds a draft warning whenever a flow reads it.
  - A message built inside the flow has no id, so reading its `BTS.MessageID` fails closed. Nothing is invented.
  - If you change the flow's message-id key in the UI, update the nodes that read the id as well; they name the key explicitly.
  - It is read-only, as in BizTalk: assigning `BTS.MessageID` stays Blocked. Every other platform property stays write-only (adapter-property writes) and unlisted ones stay Blocked.
  - The mapping is a small table in the context catalog (`ReadOnlySystemProperties`). Other system properties are added only when their behavior can be proven.
- **Tests:** 2 synthetic tests (read maps to the key, evaluates, and fails closed without an id; assignment stays Blocked with no read warning). Suite: 2,520 passed.
- **Billing result (`orch39`):** the 3 "context property requires one exact declared property-schema identity" blocks are gone (all were `BTS.MessageID` reads). 61 blocked rows, 2 clean, 33 none.

### Increment: stock transmit pipelines and MessageBox direct sends

- **Binding file in use.** Report `orch40` was the first run with the real binding export (`ORCH_BINDINGS`). It resolved 35 of the 47 "no unique physical binding" Sends to a send port; those became "uses a transmit pipeline" blocks.
- **Stock transmit pipelines import without a pipeline step** when the port carries no component configuration of its own:
  - `Microsoft.BizTalk.DefaultPipelines.PassThruTransmit` does no processing.
  - `Microsoft.BizTalk.DefaultPipelines.XMLTransmit` is the XML assembler with default settings.
  - Applies to both static and dynamic Sends. A draft warning is added for each.
- **Implications (please review):**
  - For `XMLTransmit` the native output is the native XML text. The assembler can add an XML declaration or convert the character set, and that is **not** reproduced or checked. Compare one delivered file with real BizTalk output (declaration, encoding, byte-order mark) before use. Envelopes and document-spec properties are not evaluated.
  - A stock pipeline whose port carries its own pipeline component configuration stays Blocked, because it is no longer known to be unmodified.
  - Custom pipelines (and `EdiSend`) stay Blocked and the pipeline is named.
  - Retry above 0 stays Blocked with its own reason, separate from the pipeline reason. No automatic resend is inferred.
- **MessageBox direct-bound Sends** (the ODX port has `DirectBindingType=MessageBox` and no bound send port) now import as a `flow-link-deliver` node, not Blocked:
  - Its `channel` is a `Config` placeholder, listed in the configuration requirements. The flow stays disabled and the unresolved placeholder fails closed until you choose a channel.
  - You can change the node to another deliver module in the editor.
  - A warning explains the difference: BizTalk publishes to the MessageBox and every subscription whose filter matches receives the message. A flow-link channel reaches only flows whose flow-link-fetch source names it, with no filter. Review the real BizTalk subscribers and create one flow-link-fetch source per subscriber flow.
  - An explicit send-port binding still wins over the direct binding.
  - A Send on an unbound port that is not MessageBox-bound stays Blocked.
- **Tests:** 7 synthetic tests (stock pipelines pass with warnings, custom and EdiSend blocked with the name, per-port configuration blocked, retry blocked separately, direct send becomes a flow-link deliver with an unset channel, unbound send still blocked). Suite: 2,527 passed.
- **Billing result (`orch42`):** 61 → 40 blocked rows, 2 clean, 33 none. The "no unique physical binding" blocks dropped from 47 to 0 (the 12 genuinely direct-bound ones now import as flow-link deliveries). Remaining send blockers are custom pipelines (23 sends, 1 of them also with retry) and retry alone (3).

### Increment: custom transmit pipelines as native node chains

- **Change:** a send port's pipeline components now translate to an ordered chain of named native nodes ahead of the Deliver, for static and dynamic sends. The first node reads the Send's message; each writes `{message}~{nodeId}~{n}`; the Deliver (id suffixed `-delivery`) reads the last. The result is a Sequence with the original source id.
- **Components translated:** `HL7TypeCaster` (`hl7-message-type-augment`), `.SetProperty` and promotion tables (`set-context-property-augment`; empty values are a no-op and warned), the BTAHL7 assembler (`hl7-xml-render`), `Hl7AddDelimit` (no node, warned: it passes the message through). Any other component keeps the send Blocked, naming the component; translated components are shown as children.
- **Binding vs design-time values:** a binding stores only the properties that were overridden. Unset properties are now filled from the same component (matched by class name, in order) in the `.btp` pipeline file; binding values win. A warning says the deployed values may differ. A binding exports a true Boolean as the COM value `-1`, which is accepted.
- **MIME/S-MIME encoder, choice and implication:** with `SendBodyPartAsAttachment` true, no signing and no encryption, the SMTP deliver sends the payload as an attachment (`attachPayload=true`, body not used). The MIME headers are produced by the SMTP library, not by an encoder, so they may differ from BizTalk's. Signing, encryption, body-part-off or a non-SMTP deliver stay Blocked.
- **Dynamic ports with a MIME encoder:** only the SMTP branch is translated; any other assigned transport ends the flow explicitly (a Terminate node) instead of sending an unwrapped message. The warning asks you to review which transports BizTalk could really select. A port with no SMTP handler stays Blocked.
- **Still Blocked:** flat-file assembler (no native schema-driven renderer; the Billing pipeline leaves the document spec empty, so BizTalk chooses the schema from the runtime message type), signing/encryption, retry above 0 (separate reason), unknown components.
- **Billing result:** `orch42` 40 blocked → `orch46` 33 blocked. Remaining send blockers: flat-file assembler (15), retry only (4).
### Increment: static orchestration Transform shapes

- **Change:** an orchestration **Transform** shape (a map class with ordered input messages and one output message) now imports as a native `render-dispatch` Render step. Its selector is the map class name; it uses the flow's shared choice table, the same table that dynamic (`System.Type.GetType`) transforms use. The inputs are read in source order and the output is the construct message. Before, every static Transform was a blocked "semantics not translated" node.
- **Map derivation now also reads Transform shapes.** The orchestration files are scanned for Transform map classes; each is matched to a `.btm` in the analyzed projects and converted like a policy map name (stored as a `biztalk-map.*` config value, editable on the Config Values page). Multi-input maps and hand-written (custom) XSLT maps use the existing conversion.
- **No policy export needed.** "Derive native map choices" now only requires native generation (before it also required a rule export). The Designer checkbox is sent whenever native generation is on.
- **Fail-closed rules:** the Transform stays Blocked, with the class name and the fix, when: no derived/explicit choice has exactly that class name (for example the map's project is not in the source paths, or the map could not be converted; see the derived map choices report), a part-level reference (`PartRef`) is used, there are 0 or more than 32 inputs or not exactly one output, an input is repeated, or the output is also an input.
- **Not claimed:** the converted map is not a verified equivalent of the deployed map. Preview it with synthetic inputs against trusted expected output.
- **Billing result:** `orch46` 33 blocked → `orch47` 30 blocked. The three `MessagePartRef` blocks (children of the UHS charge-audit Transform) are gone. The Transform itself now says the UHS map has no native choice because the map converter reports "link connects a root to a non-root" for it (a converter gap for a whole-record link from a multi-input part root to the target root).
### Increment: BizTalk-verified policy results

- **Why:** a rule policy can only be trusted as a native test target if it behaves like the deployed one. The native engine is a single-pass XML field-rule evaluator, not the BizTalk rule engine.
- **How the real behavior is captured:** a small PowerShell script (written per policy and not shipped, because it embeds the partner case list) runs the deployed policy on a BizTalk server through the rule engine API once per (input values) case and writes a tab-separated results file. For a policy keyed on a few fields (Billing: `GroupID` and `IsBatch`, 40 rules, 13 assigned fields, no database or .NET facts) every rule has one case, plus cases that match no rule. Only configuration values are recorded; no message data.
- **How it is compared:** an opt-in test (`PolicyResultsComparisonReportTests`, variables `POLICY_RULES`, `POLICY_NAME`, `POLICY_VERSION`, `POLICY_RESULTS`, `POLICY_OUT`) evaluates the converted policy for each row and reports MATCH, MISMATCH (with the fields) or NO-MATCH. Columns ending `_in` are inputs; all other columns are expected outputs. It is generic and names no policy. The report and results file name real partners, so they stay out of the repository.
- **Result for `Billing Processing Policy` 1.52 (highest on the test server; production version not confirmed):** 40 of 40 cases MATCH. The two no-match cases leave the fact unchanged in BizTalk; the native step stops with "No XML rule matched" instead (fail-closed). Review that difference if an unknown group can legitimately reach the call.
- **Selecting the version:** the three `Retrieve Map` calls already compile to a native rules step once the policy version is selected (UI: policy test version; report harness: `ORCH_POLICY="Billing Processing Policy=1.52"`). Billing result: `orch47` 30 blocked → `orch48` 24 blocked (the three `CallRules` and three `RulesParameterRef` blocks cleared). The selection is a test target, not proof of the deployed version; the import warning says so.
- **Not claimed:** equivalence for other inputs than the recorded cases, vocabulary-linked display names (rule bodies carry the real field names), or production behavior if production runs a different version.
### Increment: receive filters with mixed AND/OR groupings

- **Rule (confirmed by the BizTalk owner):** BizTalk filters are disjunctive normal form. AND binds within a group; OR separates groups; there is no other precedence.
- **Reading of the orchestration file:** each predicate's `Grouping` joins it to the **next** predicate (OR ends a group); the last predicate's `Grouping` has no next predicate and is ignored. The sample supports this: every filter's last predicate says AND, including all single-predicate filters, while the 13-target UHS filter is twelve OR rows followed by an AND row. This direction is inferred from the sample; the import warns whenever the groupings are mixed so it can be checked against the filter dialog in the designer.
- **What imports:** one AND group (a conjunction, as before), or several groups that are each a single Equals on the same property (one native `In` condition, as before). The UHS filter is now the second kind.
- **Still Blocked:** a group of several predicates beside other groups (for example `(A AND B) OR C`) and OR groups on different properties. The native Receive has one AND-list of conditions, so independent disjunctive groups are not representable; the block message says so.
- **Billing result:** `orch48` 24 blocked → `orch49` 23 blocked (the UHS receive filter).
- **Tests:** a trailing AND after OR alternatives still means alternatives; an AND group whose last Grouping is OR stays one conjunction; `A AND B OR C` stays Blocked. Suite: 2,550 passed.
### Increment: sub-second waits

- **Model:** a Wait gains an optional `DurationMilliseconds` (0-999), added to `DurationSeconds`. It is only valid on a fixed Wait (not on Receive, other nodes, or beside a duration expression), and the total stays within 366 days. Older flow JSON is unchanged: the field is not written when zero.
- **Runtime:** a fixed wait shorter than one second pauses the running instance in place (a throttle between sends in a loop). A wait of one second or more still parks the instance with an exact persisted deadline and resumes on the flow's next run, so it is a minimum, not an exact delay. Computed (expression) waits stay whole seconds.
- **UI:** the Wait node has a milliseconds field with a note explaining the difference; an empty fixed wait (0 s, 0 ms) is still flagged incomplete.
- **Importer:** constant `TimeSpan` delays now import with millisecond precision (constructor, `FromMilliseconds`, whole-millisecond tick values). Delays that are not a whole number of milliseconds, are zero, or exceed 366 days stay Blocked. A sub-second delay adds a warning.
- **Billing result:** `orch49` 23 blocked → `orch50` 22 blocked (the 200 ms throttle delay).
- **Tests:** `NativeSubSecondWaitTests` (validation bounds, back-compat JSON, in-place pause, one-second-plus still parks, editor field) and the import cases in `BizTalkTransportMappingTests`. Suite: 2,556 passed.

### Increment: deliver retry

- **Model:** a native Deliver node gets an optional `Retry` (additional attempts 1-100, interval 0-604800 s, `RetryAmbiguous`). It is only valid on a Deliver; older flow JSON is unchanged (not written when absent).
- **Safety rule:** a send repeats automatically only when the module proves nothing was sent (`DeliveryNotSentException`). HTTP (connection refused, name not found, TLS handshake failure on the first request), FTP/FTPS and SFTP (connect phase) and SMTP (connect phase, first message) classify this way. Timeouts, dropped connections and anything after sending began are ambiguous and stay held for reconciliation. FILE and other modules never prove it.
- **Opt-in:** `RetryAmbiguous` (off by default) also retries ambiguous failures and can duplicate data. The editor shows a warning when it is on. The AI assistant never triggers retries.
- **Runtime:** after a failed attempt the instance parks with an exact deadline and resumes on the flow's next run, so the interval is a minimum. Each attempt is a suspension with its reason in the run history. When attempts are exhausted the existing ambiguous-effect hold applies, so nothing is dropped silently.
- **UI:** a Retry section on Deliver nodes (enable, attempts, interval seconds, ambiguous opt-in with warning); validity is checked.
- **Importer:** BizTalk `RetryCount` and `RetryInterval` (minutes) map onto the node, with warnings that BizTalk also retried after timeouts, that a backup transport is not imported, and (for FILE and other modules) that retry only runs with the ambiguous opt-in. Counts or intervals above the native limits stay Blocked. Stock and translated pipelines keep their chain with the retrying Deliver.
- **Billing result:** `orch50` 22 blocked → `orch51` 18 blocked (the four retry-only sends). Of the 21 retrying send ports in the sample binding, 20 use FTP/SFTP/SMTP and 1 uses FILE.
- **Tests:** `NativeDeliverRetryTests` (bounds, back-compat JSON, park then resume, exhaustion, ambiguous held by default and retried on opt-in, no retry without the setting, classifier cases, a real refused-versus-dropped HTTP connection, editor) and updated importer tests. Suite: 2,571 passed.

### Increment: policy no-match choice

- **Finding:** an imported policy call is an `ApplyXmlRules` node, which already left the fact unchanged when no rule matched (BizTalk's behavior); the later renderer choice then failed on the empty value. Only the `xml-rules-augment` module stopped immediately. The two behaviors were inconsistent and not editable.
- **Decision (user):** stop by default, editable.
- **Model/UI:** `ApplyXmlRules.StopWhenNoRuleMatches` (off when absent, so older flows are unchanged) with a checkbox and explanation on the node. `xml-rules-augment` gets an `onNoMatch` setting (Stop by default, or Continue unchanged).
- **Importer:** sets Stop on the imported call and warns that BizTalk continued.
- **Tests:** `NativeRuleNoMatchTests` (default continue, stop, back-compat JSON, validity, module setting, editor).

### Increment: schema-driven flat-file renderer

- **Module:** `flat-file-schema-render` (Compatibility Pack) writes an XML message as delimited/positional text from a BizTalk flat-file XSD (`b:schemaInfo`/`recordInfo`/`fieldInfo`/`groupInfo`). The schema is compiled strictly: anything it cannot reproduce rejects the schema, with the feature named. Compiled schemas are cached by hash.
- **Supported:** delimited and positional records, infix/prefix/postfix child order, tag names (also with prefix order), repeat delimiters, `suppress_trailing_delimiters`, wrapping, justification and padding, `datetime_format`, nillable (a nil value fails), attributes before child elements (one `sequence_number` order), nested `xs:sequence` groups that repeat as a whole, `ref` and imported schemas.
- **Blocked and named:** `escape_char`, choice/all, global groups, simple types, non-zero `pos_offset`, `include`/`redefine`, `substitutionGroup`/`abstract`, header/trailer specs, non-UTF-8 code pages. A `ref` use whose recordInfo lacks the delimiters of its definition stays blocked.
- **Editable settings:** `schemaText` (a stored config value), `wrapValues`, `tooLongValues`, `delimiterInValue`, `hourClock`, `absentOptional`. Each default is an assumption: infix default order; non-empty values wrapped when a wrap character is set; a delimiter inside an unwrapped value or a too-long positional value fails; `hh` is 24-hour; an absent optional field keeps its delimiter place; an absent optional group writes nothing; UTF-8 without BOM.
- **Flow model:** new fact kind `XmlMessageType` (root `namespace#local`, or the local name) selects the renderer choice; it has an editor entry.
- **Importer:** the map-choice deriver adds a flat-file choice for each converted map whose target is a supported flat-file schema, stored as `biztalk-flatfile.*` config values when a store is supplied; a schema it cannot compile is reported on the map. The FFAsm component builds the render node; with no table or an unsupported setting the send stays Blocked with the reason.
- **Billing result:** `orch52` 18 blocked → `orch53` 3 blocked. The 15 flat-file sends now translate. 58 of the 61 flat-file schemas the Billing catalog declares compile; the other three (a shared definitions schema and two with a missing child delimiter) stay Blocked.
- **Evidence still needed:** a real BizTalk output, to confirm the assumptions above (see the AI plan's compare-with-real-output tool).
- **Tests:** `FlatFileSchemaRenderTests` (29), deriver and pipeline-chain importer tests, `XmlMessageType` fact, executor and editor tests.
- **Map converter:** a required, non-repeating source record (for example the single part of an aggregate wrapper) linked to the target root is accepted like a root-to-root link; optional or repeating records are still rejected. This cleared one map's first reason ("connects a root to a non-root"); it now stops on a different one (fields under a repeating target with no record link read from unrelated repeating sources). The compiled XSLT of that map (read from the deployed assembly's string data, kept out of the repo) shows BizTalk writes such a target record once, with first-occurrence paths and no loop; the converter now does the same and warns. The map still has three scripting functoids that stay documented stubs, so it fails closed until each has a formula.
- **Body-part MIME file name:** `msg.BodySegments(MIME.FileName) = value` on an HL7 multipart becomes message-level metadata `{urn:mulse:biztalk-platform-property:MIME}FileName` (a disclosed assumption: not confirmed against a real BizTalk email). The dynamic SMTP deliver now carries `attachmentNameMetadataKey` for that key. Other part-level context stays blocked.
- **Part copy:** `message = multipart.MSHSegment` / `.BodySegments` becomes a named Render step with the new `xml-child-select` module (Compatibility Pack), which takes child 1 (MSH) or child 2 (body) of the `HL7Multipart` wrapper. Settings: `partNumber`, `expectedRootName` (optional guard), `metadata` (Clear, assumed, or Keep). This is proven for multipart messages built by imported flows (the Billing producer builds the wrapper with exactly this order) and is disclosed as unproven for a message another system publishes. `ZSegments` copies stay blocked (the empty Z part is dropped). The UHS flow receives the multipart by a direct-bound (MessageBox) receive from the Billing service flow, so the wrapper is the one this importer defines.
- **Billing result:** `orch54` 3 blocked → `orch57` **0 blocked** (CLEAN 6, NONE 34). The UHS map still has three scripting-functoid stubs, so that send fails closed until each has a formula.
- **Tests:** `XmlChildSelectModuleTests` (module), part-copy importer tests in `NativePlatformMultipartImportTests`.

### Increment: schema-driven HL7 render and parse

- **Why:** the generic `hl7-xml-render` needs `SEG.n` element names. BTAHL7 schemas name fields `PID_3_...` and put components in schema order, so the imported assembler could not render real HL7 schema XML.
- **Modules (`Mulse.Hl7`, plugin):** `hl7-schema-render` (schema XML to ER7) and `hl7-schema-parse` (ER7 to schema XML), sharing an internal XSD reader (`Hl7SchemaSet`). Field number comes from the element name; component and sub-component position come from schema sequence order. Group sequences are flattened, so segments sit flat under the root. The reader limits documents to 64 of at most 4 MB, rejects DTDs, rejects conflicting redefinitions, and stops on `complexContent` and `group`.
- **Render:** accepts an `HL7Multipart` wrapper or one message and picks each part's schema by root name. Settings: `schemaText`, `trimTrailingDelimiters`, `trimTrailingComponents`, `segmentTerminator`, `escapeSequences` (None, assumed, or Encode), `fieldSeparator`, `encodingCharacters`. An undeclared element or a missing schema root stops the flow.
- **Parse:** output is a multipart of header plus body, or one document. The body schema is chosen from MSH.9 and narrowed by MSH.12 when `bodyRoot` is empty. Settings: `schemaText`, `bodyRoot`, `headerRoot`, `unknownSegments` (Fail or Skip), `unknownFields` (Fail or Ignore), `escapeSequences` (None or Decode). The importer does not generate a parse node yet.
- **Importer:** the map-choice deriver adds one `HL7Multipart` choice (`hl7-schema-render`) holding the union of the HL7 schemas that converted maps write, stored as config value `biztalk-hl7.schemas`. Conflicting definitions are reported as `AmbiguousMap` and an explicit choice is kept. The BTAHL7 assembler uses it and warns about the assumptions; with no HL7 schema evidence it keeps `hl7-xml-render`. The importer has its own evidence helper (`BizTalkHl7SchemaEvidence`) because `Service` must not reference the plugin.
- **Stored-value fix:** `AttachStoredConfigValues` only matched `biztalk-map.*`, so `biztalk-flatfile.*` values were never attached to the candidate. It now matches `biztalk-(map|flatfile|hl7).*`.
- **Billing result:** `orch58` still 0 blocked (CLEAN 6, NONE 34); the deriver finds 21 HL7 schema documents.
- **Unverified assumptions (all editable):** escape sequences are written as is, trailing component delimiters are kept, repeating-field edge cases, ZSegments and the segment terminator (CR). A real BizTalk-assembled message is needed to confirm them. A real-schema check (synthetic ER7 through parse then render) was byte-identical.
- **Tests:** `Hl7SchemaRenderTests`, `Hl7SchemaParseTests` (synthetic mini-schemas), deriver, pipeline-chain and stored-value importer tests.



### Increment: import wizard backend

- **API:** `POST /api/biztalk-import/analyze` (and the import and download endpoints, which re-analyze) accept `evidence` (up to 32 items: `id`, `kind`, `origin` Path, Text or Upload, `name`, `path`, `text`, `contentBase64`) and `previousSummary`. The response adds `evidenceRequests`, `summary` and `delta`. The server stays stateless; the client keeps the summary and sends it back.
- **Evidence kinds read today:** Source, Bindings, RulePolicy, HostConfig, HelperSource. `RealOutput` is only recorded. Evidence is added to the matching path fields (a path field may also say `evidence:<id>`); the request's own paths are kept. A host configuration and helper source are used only together; with only one, neither is used and a warning says so.
- **Uploads:** a single file is written under its own safe name; a `.zip` is extracted. Limits: 32 items, 64 MB per upload, 16M characters of text, 5,000 zip entries, 128 MB per entry, 512 MB extracted (counted on bytes written, not header sizes). Rejected by name: parent-relative, absolute or drive paths, device names, link entries, nested archives, bad base64, unreadable zips, bad or duplicate ids. XML keeps DTDs prohibited. The temporary folder is deleted when the analysis ends, including after an error. Source paths inside an uploaded tree in the response therefore point at a folder that no longer exists.
- **Rules (one structured signal each, aggregated per rule so ids stay stable):** `bindings`, `rule-policies`, `policy-versions` (no evidence; chosen in the Environment step), `unresolved-projects`, `map-owners`, `map-stubs` (no evidence; edit the map), `unknown-components`, `real-output` (Possible), `host-config` (Possible). A request disappears only when a later analysis no longer reports its gap.
- **Weak signals (documented):** the importer reports no structured signal for "a setting came from the host configuration", so `host-config` is raised as Possible whenever native generation has blocked steps and no host configuration was supplied. `rule-policies` reads the policy name from the importer's own diagnostic message, and `unknown-components` reads component names from blocked-node reasons; both formats are covered by tests. Ambiguous map choices are not yet a request.
- **Delta:** requests cleared, new and still open; open blockers per flow before and after; derived choice status changes. Blockers are blocked native nodes (Blocking diagnostics when there is no native flow).
- **Not built:** the wizard UI and session storage. (Origin tracking, the update plan, the UI and the AI assist are built; see the later increments.)
- **Billing result:** `orch59` unchanged (CLEAN 6, NONE 34, 0 blocked).
- **Tests:** `BizTalkEvidenceWizardTests` (requests, clearing and delta, policy-version choice, zip tree by evidence id, unsafe entries, limits, cleanup, host/helper pairing) and two cases in `NativeSendPipelineChainTests` (unknown component, HL7 real output).

### Increment: import wizard origin tracking

- **Origin:** every analyzed candidate carries `Migration.Origin` (`MigrationOrigin`: `Pieces` name → 16-character SHA-256 prefix, and `ImportedUtc`). Analysis stays deterministic, so `ImportedUtc` is null there; the import endpoint stamps it when the flow is saved. The UI view model mirrors `Origin`, so a UI round trip keeps it and the provenance guard still passes.
- **Pieces tracked:** `structure` (node ids, kinds and nesting), `flow` (flow-level settings), `node:<id>` (a node's own fields), `choice:<nodeId>:<value>` and `shared-choice:<value>` (one dispatch choice each), and `config:<name>` (stored config values). Hashes use canonical JSON with sorted keys, so property order does not matter.
- **Not tracked (never changed by an update):** trigger, fetch, parse and deliver steps and other non-native augments.
- **Classification** (O = recorded origin, C = saved, N = fresh): Unchanged (O=N=C), KeptEdit (O=N, C edited), AlreadyCurrent (C=N), Add (not in O or C), UpdateInPlace (C=O, N differs), Conflict (C edited and N differs), Removed (N gone; never deleted). Selected by default: Add, UpdateInPlace, AlreadyCurrent. Conflict and KeptEdit need an explicit opt-in.
- **Modes:** `NoOrigin` (flow not imported with origin), `NewDraft` (structure differs), `InPlace`, `NothingToDo`. NoOrigin and NewDraft save the new import as a separate disabled flow and require `Import.NewFlowId`; otherwise the request returns 400.
- **API:** `POST /api/biztalk-import/flows/{flowId}/update-plan` changes nothing and returns an opaque `reviewToken`. Submit that token with `import` and `replacePieces` to `/update`; a missing, invalid or changed review is rejected. The token binds the saved flow and fresh candidate contents and relevant configuration contents and existing-value revisions. Shared config change-and-revert is rejected, but flow change-and-revert and create-then-delete of a previously absent value are not tracked. The import endpoint also accepts `newFlowId`.
- **Guard:** New imports validate and pin the disabled flow against the current configuration plus candidate values that are absent, then atomically create the flow and those missing values only if the configuration snapshot and flow ID remain current. Existing shared values are never overwritten; a validation error, concurrent change, held-batch guard or persistence failure leaves both flow and new values unapplied. In-place updates validate and pin the disabled replacement against the prospective configuration, compare the planned flow, configuration revisions and complete validation snapshot again under the workspace mutation gate, and commit the replacement and selected config writes together. A conflict, durable-batch guard or persistence failure leaves the update unapplied. `UpdateAsync` still rejects client-supplied `Migration` changes. Shared config replacement affects all referencing flows, not only the imported flow.
- **Billing result:** `orch60` unchanged (CLEAN 6, NONE 34, 0 blocked).
- **Tests:** `BizTalkImportUpdateTests` (hashing, each classification, per-choice and shared choices, structure change, no origin, config pieces, selection validation, `ReplaceImportedAsync`, UI round trip) and an origin check in `NativeSendPipelineChainTests`.

### Increment: import wizard UI

- **Entry point:** the Designer's "Import from BizTalk" button opens the wizard. The former form stays as "BizTalk quick import" for one-shot imports.
- **Stages:** Source, Environment, Rules and maps, Evidence of behavior, Review and import. Each shows its open request count and a running "request(s) still open" summary. Request ids map to stages in `BizTalkWizardStages`; an id this build does not know appears in Review.
- **Request card:** why it matters, numbered steps to get it, impact and risk, the evidence already added, and add by path, paste or upload ("zip when several"). A request can be skipped or marked not available with a note, and reopened. Answers never satisfy a request; only the importer's analysis does.
- **Re-entry:** adding, removing or changing evidence marks the analysis stale; re-analysis sends the evidence and the previous summary and shows what was resolved, which blockers changed per flow, and which map choices appeared.
- **Sessions:** saved automatically in this browser only (localStorage index, IndexedDB content read back in 16 KB slices to stay under the circuit's receive limit). Resume, delete, export and import a session file, with or without pasted and uploaded content. Names are limited to 80 letters, digits, spaces, dots, dashes and underscores because they become storage keys. Storage failures are shown and never stop the wizard.
- **Candidates:** load onto the canvas, save as a new disabled flow, or update an existing imported flow through the update plan, where each piece can be kept or replaced and edited pieces are never selected by default. Downloads: control-flow model and scaffolded modules.
- **Not built here:** the real-output comparison (M6) was added afterwards; see "Increment: compare with real output". Real-output samples can now be saved from the wizard as comparison scenarios.
- **Result:** `orch61` unchanged (CLEAN 6, NONE 34, 0 blocked). Full suite 2,727 tests; one `ModulePackageLifecycleTests` cleanup flake passed on rerun.
- **Tests:** `BizTalkWizardUiTests` (24): stage mapping, initial render, request cards with rationale and counts, answers and reopen, stale analysis and delta, unknown request ids, missing source, resume, storage failure, invalid name, update-plan view, the browser store round trip with slicing and failure wrapping, and the import actions: save as new (typed and suggested id, same inputs sent, flow remembered, refusal), update (plan, typed or suggested flow id, escaped, apply only chosen pieces, refused plan, no plan, close) and the actions being disabled while the analysis is out of date. The static renderer does not run after-render hooks, so the test host invokes them.

### Increment: compare with real output (M6, deterministic part)

The user can paste pairs of input and real output and see how Mulse's result differs. Everything is in the native test panel ("Compare with real output"); nothing is stored and no AI is involved.
- **Runner:** `POST /api/flow-designer/native/compare`. A sample is the real output plus either Mulse's output as text, or an input to run through the existing isolated native test (same mocks, no real module). The text compared is the input of the chosen delivery (default: the last delivery, or the flow output when nothing is delivered). Up to 20 samples, 1,000,000 characters each. A sample that cannot run (missing mock, wrong delivery module, bad payload index) is reported as not compared with the reason; the rest still compare.
- **XML-aware diff:** declaration (presence, encoding, version), byte-order mark, indentation and spacing, namespace prefix (reported once per prefix pair), attribute order, empty-element form, element order, missing and extra elements and attributes (repeats paired by occurrence), and values classified as date/time format, date/time value (may be clock-dependent), number format, letter case, surrounding spaces or other value. Each difference has a path, both values (clipped to 200 characters), an explanation and whether it is formatting only. DTDs are refused. At most 200 differences are returned and the list is marked truncated beyond that.
- **Text:** for non-XML output (flat files, HL7): line separator style, trailing newline, trailing spaces, and per-line value, missing and extra lines. Line separators are not treated as formatting because flat-file and HL7 consumers depend on them.
- **Verdict and wording:** per sample `Identical`, `FormattingOnly` (every difference is cosmetic: declaration, byte-order mark, whitespace, prefix, attribute order, empty-element form), `Different` or `NotCompared`. The summary reads "Matches N of M compared samples (a exactly, b apart from formatting); c differ" and always says it is evidence from the supplied samples, not proof of equivalence.
- **Saved comparison scenarios (built):** the user can save the samples under a name and re-run them after a change (`/api/flow-designer/native/compare/scenarios`: list, get, save, delete, run). A scenario holds real data, so it is stored as a single DataProtection-encrypted file under `ComparisonScenarios:Directory` (default `Data\comparison-scenarios`, DPAPI on Windows, its own key ring), written atomically. Names are letters, digits, spaces, dot, dash and underscore (up to 80), unique ignoring case; saving a name again replaces it. Retention is chosen per scenario (until deleted, or 1 to 365 days) and expired scenarios are deleted, not archived, when the store is next read. At most 50 scenarios and 20 MB. Each scenario shows who saved it (the signed-in name when there is one, otherwise a typed value), when, and a "contains real data" flag that defaults on. Running one uses the flow definition currently in the editor; the flow is never stored with it. Only the verdict, difference class and path of the last run are kept, never values. Responses are `Cache-Control: no-store`. **Scenarios are deliberately left out of backups and exports** (the backup format has no place for them and a backup is copied more widely than the encrypted store); this is a decision, not a gap, and the UI says so.
- **AI explanation of difference classes (built):** after a comparison, "Explain the differences" asks the AI provider the user already configured (consent each time, with a "don't ask again this session" choice). What is sent is only per-sample verdicts and a list of difference class, path and cosmetic flag, plus class counts and an optional question of up to 500 characters. **Never sent:** real or Mulse output values, sample names, error text, explanations, scenario content. Paths that do not look like plain element, attribute or line paths are replaced with "(path withheld)". The preview (`/api/authoring/compare-explain/preview`) contacts no provider; the send (`/api/authoring/compare-explain`) is bound to the SHA-256 of the previewed payload, provider and model and returns 409 otherwise. Up to 20 samples and 50 differences per sample. The reply is labeled "AI-generated explanation" and is never applied.
- **Wizard samples to scenario (built):** in the wizard's evidence-of-behavior stage, "Check the pairs" reads the recorded real-output evidence in the browser and pairs files by name: `name.in.xml` with `name.out.xml` (also `.input`/`.output`), or the same relative path under a folder called `in`/`input` and one called `out`/`output`. Evidence can be a zip, separate uploads or pasted text; a path on the service machine is not read. Files that are unpaired, unmarked, duplicated, binary, over 5 MB or in an unsafe zip path are listed with the reason and left out; limits are 20 pairs, 200 zip entries and 50 MB. The user then names the scenario, picks retention and the real-data flag, and saves it into the store above; the flow's native test panel lists it under "Show saved scenarios". The importer still ignores these samples, and they are never sent to AI.
- **Tests:** `OutputComparerTests` (comparer classes, bounds, DTD refusal), `NativeFlowCompareRunnerTests` (summary wording, run samples, not-compared reasons, validation, HTTP endpoint), `NativeFlowCompareUiTests` (section, request shape, local validation, server refusal, result cleared on edit, explain panel shown), `ComparisonScenarioTests` (18: encryption on disk, corrupt store, upsert, expiry, limits, delete, no values kept, HTTP), `ComparisonScenarioUiTests` (9), `BizTalkAssistEndpointTests` (6 compare-explain wire tests), `CompareExplainPanelUiTests` (7) and `BizTalkRealSamplePairingTests` (pairing rules and limits, and the wizard hand-off UI).

### Increment: import wizard AI assist

Optional, per request card ("Get help (optional)"). It uses whatever AI provider the user already configured for AI authoring (OpenAI, OpenAI-compatible, or the user's own GitHub Copilot connection). No new provider settings.
- **Operations:** *Explain with AI* sends only the request text (why, steps, impact, risk) and the optional question; no evidence. *Check what I supplied* is a local, deterministic inspection (which kind of export, which applications, counts and names) and needs no AI or consent. *Ask AI about what I supplied* sends those findings (names and counts, never values); excerpts only if the user ticks "include excerpts".
- **Consent:** every send is previewed first (`POST /api/authoring/biztalk-assist/preview`, which contacts no provider). The panel shows provider, model and the exact payload. The user chooses Send, "Send and don't ask again this session", or Cancel. The default is to ask each time. "Don't ask again" is held in the wizard's memory only, covers metadata-only sends, is never saved or exported, and resets on a new, resumed or imported session. Sends with excerpts always ask.
- **Hash-bound send:** `POST /api/authoring/biztalk-assist` rebuilds the payload and returns 409 unless the request carries the SHA-256 of the previewed payload (with provider and model), so only what was shown can be sent. AI turned off or invalid settings also refuse the send; the local check still works.
- **Anonymization:** payloads are scrubbed before building (secret-bearing attributes and elements, connection-string secrets, tokens, addresses, long unbroken text). Scrubbing is fail-closed: a regex timeout replaces the text with `[REMOVED]`. Excerpts are at most 6,000 characters per item and 24,000 in total, scrub-then-cut, and never include real-output samples, server paths, zips or binary content. Uploads over 1 MB are not inspected. File names only, never full paths.
- **Limits:** question 1,000 characters, 8 evidence items, 8 MB body; reply is plain text, at most 1,024 tokens, no tools. Untrusted data stays in the user message.
- **Output:** replies are labeled "AI-generated", are never applied to a flow, and never mark a request satisfied; the importer's analysis still decides.
- **Copilot:** preview needs no token; sending needs the user's connected Copilot credential and otherwise shows the AI authoring "not connected" message.
- **Not built:** any UI action that applies AI output. (The real-output comparison is a separate, deterministic increment.)
- **Result:** `orch62` unchanged (CLEAN 6, NONE 34, 0 blocked). Full suite 2,782 tests, all passing.
- **Tests:** `BizTalkAssistTests` (26: inspector, scrubber including a stall regression, payload plan, hash binding, limits), `BizTalkAssistEndpointTests` (5 wire tests against a fake provider: preview calls nothing, exact payload sent, missing or stale approval is 409, AI off, malformed requests), `BizTalkAssistPanelUiTests` (13) and 3 wizard UI tests (help on every card, only the request's evidence and no large uploads, don't-ask-again reset).

### Increment: native Listen and correlation following

- **Runtime:** new durable `Listen` node. Each branch is a `Sequence` whose first step is a `Receive` or the single timeout `Wait`. The first matching Receive in source order wins; otherwise the timeout branch runs once its saved deadline passes. The deadline is fixed on entry and survives restarts. Duplicate, unmatched and late messages are rejected, not queued. Checkpoints are validated.
- **UI:** the editor and graph offer `Listen` and flag malformed branch shapes (fewer than 2 branches, a head that is not Receive/Wait, two timeouts, no Receive).
- **Importer:** `Listen`/`ListenBranch` become native Listens. A correlation set initialized by the activating Receive and followed by later Receives becomes `CorrelationKeys` on those Receives, resolved from the correlation type's property references through the property schemas (string/int/boolean only). The correlation type may live in another orchestration of the same `.btproj` (exact module-qualified name). Anything else (Send-initialized plus followed, shared followers, unknown or unsupported properties) stays blocked with a specific reason.
- **Warnings stated in the draft:** keys are pinned from the initial message's metadata, property promotion is not verified, and simultaneous-arrival tie-breaking is not reproduced.
- **Tests:** 12 runtime/UI tests (`NativeListenTests`) and 16 importer tests (`NativeListenImportTests`). Suite: 2,503 passed.
- **Billing result:** 109 blocked -> 97 (Listen, ListenBranch, StatementRef and the correlation sets are gone). The batch loops still need the 37 map choices from policy exports.

### Increment: ClientIntegration-specific module solution (`ClientIntegration\ClientIntegration.slnx`)

- **Scope rule:** only ClientIntegration-specific code goes in the new plugin solution; general-purpose helpers belong in the Compatibility Pack, `Mulse.Hl7` or the importer.
- **Added:** `ClientIntegration-process-throttle-augment` (replaces `ProcessThrottler.GetNextProcessId`; maximum and output key are explicit UI settings; random, so not replay-safe) with 15 tests in its own test project. It builds into `Service\plugins\ClientIntegration\net11.0\` like the other plugins.
- **Checked every other helper in the source solution** (table in `ClientIntegration\README.md`). Already covered: app-setting getters, FilenameMaker, HL7TypeCaster, SetProp, ExecuteXSLTransform.
- **General-purpose TODO (not in the plugin):** binary-document store/retrieve module; full dynamic-map (preprocess/header/body/trailer) pattern; map `GetNextProcessId` assignments to the new module. (Property-setter drafting and the `AddBlockCharacters` report are done in the next increment.)

### Increment: A record switched on from a repeating list (per-partner on/off settings)

- **Evidence:** in the `LegacyBilling_PreProcessingMap` family a repeating `Setting` (`@Name`, `@Value`) feeds C# scripting functoids and `LogicalEq true`, and the result is linked to the `Procedures` / `PostProcedures` records, which the schema allows once. Compiled output loops over `Setting`, tests the result, writes the record and only then loops over the linked source record inside it. The business meaning (confirmed by the user): per-partner switches that turn the procedure sections on or off.
- **Change:** a logical functoid fed from one repeating source record that no record link carries into the gated record, on a target record that cannot repeat, becomes a record condition with `AnySourcePath` (new, editable in the conditional-record editor). The condition is tried against each source record; the record is written once when one passes, and the run stops when two or more pass (BizTalk would write a duplicate of a record the schema allows once). A record link from a single, non-repeating source record onto the gated record no longer gates it, which matches the compiled order (an absent source record leaves an empty switched-on record).
- **Still true:** the C# scripts stay documented stubs (the map fails closed until the function body is supplied in the UI); the test shows the stub being filled in with a formula and the switch working. A gated record whose only content comes from a script-built record stays refused.
- **Measured effect (225 declared maps):** converting maps rose from 136 to 140. Three more PreProcessing maps now stop at a script-built record below the gated record; two stop at a script-built `Setting` list.
- **Not yet proven against a real message:** no exported input/output pair exists for these maps. Exported pairs would let `ImportMapVerificationTests` prove them.
- **Verification:** 2,097 service tests passed and the solution built.

### Increment: Converted maps can be verified against real BizTalk messages

- **Tooling:** `Service.Tests\ImportMapVerificationTests` is a reusable, opt-in check. It converts one `.btm` natively, runs it on a real exported input message and compares the result with the output BizTalk really produced. Set `VERIFY_ROOT` (projects folder), `VERIFY_MAP` (the `.btm`), `VERIFY_INPUT`, `VERIFY_EXPECTED`, `VERIFY_OUT` (a report path outside the repository) and optionally `VERIFY_SHOW_VALUES=1`, then run `dotnet test Service.Tests --filter "FullyQualifiedName~ImportMapVerification"`. The comparison is structural (element name and occurrence, attributes, text). Without `VERIFY_SHOW_VALUES` the report lists only paths and value lengths, so message data does not reach the report. It does nothing when the variables are unset.
- **Evidence:** the TestOneTwo `SingleOutMap` converted natively and, run on a real exported input, matched BizTalk's real output with 0 differences. Using the input as the expected output reports a difference, so the check can fail.
- **Why it matters:** this is the first proof from a real message rather than from compiled XSLT. More exported input/output pairs let other converted maps be proven the same way.
- **`Setting`/`Procedures` rule (explained from the map):** a C# scripting functoid `Procedures(name, value)` returns true when a `Setting` has `Name="SendProcedures"` and `Value="1"`; a second one does the same for `SendPostProcedures`. A true result emits the `Procedures` (or `PostProcedures`) record, copied from `Details/Procedures`. In effect these are per-partner switches that turn the procedure sections on or off. Because the record is emitted once per matching `Setting`, two matching settings would duplicate it. The import still keeps scripting functoids as documented stubs; a generic "record gated by an equality test on a repeating source" form is the way to make this native.
- **Verification:** 2,088 service tests passed and the solution built.

### Increment: Single-input maps may address their message through BizTalk's part wrapper

- **Evidence:** six `PreProcessingMap` maps have an ordinary single `Reference` for each tree but link paths of the form `/Root/InputMessagePart_0/Billing` and `/Root/OutputMessagePart_0/Billing`. Their compiled XSLT is rooted at `/ns0:Billing` with no wrapper, so the wrapper is only an addressing form.
- **Change:** when a link path does not exist in the schema and has the form `/Root/InputMessagePart_0/X` or `/Root/OutputMessagePart_0/X`, the wrapper is dropped and `/X` is looked up. Other part numbers and paths that already exist are unchanged.
- **Measured effect (292 real maps):** no new conversions. The six maps now reach their real blocker: a repeating `Setting/@Name` that gates a `Procedures` record through a C# scripting functoid. Next largest groups: that `Setting` pattern (now 18 maps with the other repeat-coverage cases), functoids without a verified equivalent (10), Value Mapping feeding a functoid (6).
- **Verification:** 2,087 service tests passed and the solution built.

### Increment: Non-URI schema namespaces are accepted

- **Evidence:** BizTalk schemas commonly use plain-string target namespaces (for example `Example.Legacy.Interfaces.Partners.Carle/HL7/2X`) that are not absolute URIs. The mapping engine refused them with "Invalid or reserved XML namespace prefix", which failed seven real maps.
- **Change:** the engine now accepts any namespace that is non-empty, at most 2,048 characters and free of whitespace and control characters. Reserved namespaces (xsl, xml, xmlns, engine helpers) are still refused.
- **Measured effect (292 real maps):** converting maps rose from 149 to 153.
- **Still open:** UTMC `A01/A04/A08 v23` maps link two conditional functoid chains (value equals M, value equals F) to one target field. The engine rejects two assignments to one target; supporting it needs proof that the conditions are exclusive.
- **Tooling:** `Service.Tests\ImportCoverageReportTests` is a reusable, opt-in coverage report. Set `MEASURE_ROOT` (a folder of BizTalk projects) and `MEASURE_OUT` (a report path outside the repository), then run `dotnet test Service.Tests --filter "FullyQualifiedName~ImportCoverageReport"`. It writes a per-map TSV and a `.summary.txt` of grouped failure reasons, and does nothing when the variables are unset. It measures only maps a project declares (`<Map Include>`); loose stale `.btm` copies in project folders are skipped. On the ClientIntegration sources that is 227 maps (136 convert, 82 fail, 7 unresolved schema, 2 custom XSLT); earlier counts out of 292 included stale copies.
- **Verification:** 2,085 service tests passed and the solution built.

### Increment: Custom XSLT maps are imported as XSLT render choices

- **Evidence:** the seven "Unsupported map construct" maps are all `CustomXSLT` maps: the `.btm` points at a hand-written stylesheet (`XsltPath`, empty `ExtObjXmlPath`) and BizTalk ignores the grid. Six stylesheets carry C# `msxsl:script` blocks (generated-style helper methods called as `userCSharp:Name(...)`); one is plain XSLT 1.0. C# is the only script language.
- **Importer:** a policy map name that resolves to a `CustomXSLT` map becomes an `xslt-render` choice holding the stylesheet in the new editable `xsltText` setting (declaration encoding normalised, 1 MiB cap, DTDs prohibited). The reader requires an `xsl:stylesheet` root, version 1.0 and an empty `ExtObjXmlPath`; otherwise the map is reported `ConversionFailed` with the reason. A plain stylesheet is `Converted` with a warning that the grid and links are ignored. A stylesheet with script blocks is `ConvertedWithStubs`, listing the C# method names.
- **Runtime:** `xslt-render` now accepts exactly one of `xsltPath` or `xsltText`. Any stylesheet containing `msxsl:script` is refused before it runs (fail closed) with a message to rewrite the script calls as XPath or stylesheet logic.
- **Measured effect (7 real maps):** 1 plain stylesheet loads and runs; 6 scripted stylesheets import as editable choices that fail closed until the scripts are ported.
- **Verification:** 2,082 service tests passed and the solution built.

### Increment: Optional records without a record link are created around repeating children

- **Evidence:** compiled output of the Tenet, Froedtert and Norton item-sync maps writes the optional `Packages` container unconditionally. Its repeating child is written directly (no loop) when the source is not repeating, and inside a loop within the container when it is.
- **Importer:** an optional non-repeating record with no record link is now always created when anything is mapped below it, including when the mapped fields sit below a repeating child. Previously only direct children counted and the map was refused. The existing "always created" warning lists these records and notes an empty container is written when nothing loops.
- **Measured effect (292 real maps):** converting maps 138 to 149. Next: "no record link" refusal (12), schema paths missing (10), functoids without a verified equivalent (10), unsupported map constructs (7), invalid namespace prefix (7).
- **Verification:** 2,073 service tests passed and the solution built.

### Increment: Required target elements without a link are omitted, with a warning

- **Evidence:** compiled output of the Morris, Northbay, Banner, Beacon, Steward and Kaiser maps contains no element at all for required target elements that have no link, constant or fixed value (for example the HL7 event-type, patient-class and identifier-list segments). BizTalk does not synthesize empty required elements; the output can then fail schema validation downstream.
- **Importer:** such targets are no longer a refusal. They are simply not written, and a warning lists them and says the output can violate the target schema. Add a link or constant in the mapping editor if the receiver needs them. Required elements with a fixed schema value are still written, as before.
- **Measured effect (292 real maps):** converting maps 118 to 138. Next: "no record link" refusal (12), optional record with no record link and no field written directly below it (11), schema paths missing (10), functoids without a verified equivalent (10).
- **Verification:** 2,073 service tests passed and the solution built.

### Increment: Loops inferred when fields below repeating records are linked without a record link

- **Evidence:** compiled output of the Froedtert, Tenet and Norton item-sync maps has no record link, yet loops over the nearest repeating source record around the nearest repeating target record that the linked fields write to. This holds for direct links and functoid inputs, and nested repeating records get nested loops.
- **Importer:** when scalar fields (or functoid inputs) below a repeating source record are linked into a repeating target record that has no record link, a record link is inferred, outer records first, and shown under "Repeating records" for review. A warning states that this follows partner output and was not compared with the map's own compiled output.
- **Still refused:** inputs outside the enclosing record link, and functoid inputs below a repeating source whose target has no repeating ancestor (BizTalk would loop around a single field; unproven). Inputs from unrelated repeating sources under one target record write that record once with first-occurrence values (observed in one compiled map) and warn.
- **Measured effect (292 real maps):** converting maps 114 to 118; the "no record link" refusal dropped from 26 to 12. Next: required targets not produced (25), "no record link and no field written directly below" optional records (9), schema paths missing (10), functoids without a verified equivalent (10).
- **Verification:** 2,072 service tests passed and the solution built.

### Increment: Records created only when a logical functoid is true

- **Evidence:** compiled output of the Norton item sync, Heartland Cerner Row and `PreProcessing` maps wraps a record in a test on the result of a logical functoid (Greater Than, Not Equal, And, Equal) linked to that record. When the record has a loop, the test sits inside the loop, so it is evaluated once per source record and reads that record's fields.
- **Native engine and UI:** new map-level `recordConditions` (target record path plus a condition formula). The record, with everything below it, is written only when the formula equals `true`; the record's own source checks run inside the gate, so a skipped record never fails on sources it does not read. Editable under "Conditional records" in the XML mapping editor and covered by custom-function references and validation.
- **Importer:** a logical functoid linked to a record becomes a record condition, with the same repeat-scope checks as other functoids. Refused: a non-logical functoid linked to a record, more than one logical functoid on the same record, a record with nothing mapped below it, and conditions that read a repeating field outside the record's own record link. A warning states that the behavior matches compiled partner output but was not compared with the map's own compiled output, and notes when the gated record is required by the target schema.
- **Not handled:** a zero-input scripting functoid (an empty-string helper) linked to records, which compiled output turns into an empty record (6 maps). Those still stop with the "only a logical functoid" message.
- **Measured effect (292 real maps):** converting maps stayed at 114. The maps that were blocked on a record condition now reach their next blocker, mainly functoid/field inputs below a repeating record with no record link (18 to 26). Next: that blocker (26), required targets not produced (23), schema paths still missing (10), functoids without a verified equivalent (9).
- **Verification:** 2,065 service tests passed and the solution built.

### Increment: DLL-verified functoid IDs, cheap functoids and Value Mapping

- **FID catalog verified** by decompiling the owner-supplied `Microsoft.BizTalk.BaseFunctoids.dll` (class -> FID; the DLL holds metadata only, not XSLT). Notable: 374 = Value Mapping Flattening, 375 = Value Mapping, 424 = Looping, 474 = Iteration, 802 = Mass Copy, 322 = Count, 323 = Index, 324-328 = cumulative functoids, 703/704 = Table Looping/Extractor, 706 = IsNil, 707 = Assert.
- **Measured over the 292 supplied `.btm` maps** (FID usage): fully importable maps 152 -> 160 with the cheap functoids -> about 233 with Value Mapping. Looping/Iteration (about 32 more maps) is the next gap; 802 (11 maps), 322 (8), 324 (6) and the rest stay documented unsupported.
- **New native functions (compatibility pack, UI-editable, mirrored in the formula editor):** MathAbs, MathAdd, MathSubtract, MathMultiply (variadic, pairwise fold), LogicalGte/Lt/Lte, StringTrimLeft/Right. Only FIDs whose behavior was compared with compiled BizTalk helpers in the repository (102, 104, 105, 107, 110, 111, 112, 121, 123, 125, 311, 315, 316, 321, 701) are `HelperVerified`; every other imported FID follows documented behavior and the import adds a warning listing those FIDs.
- **Value Mapping (375) and Value Mapping Flattening (374):** a field mapping gains an optional `Condition` formula (version 2, expression fields only). The target element is written only when the condition equals the exact, case-sensitive text `true`, matching BizTalk's `string(cond)='true'` output. The first input is the condition, the second is the value; a missing value reads as empty text. A Value Mapping must feed scalar targets directly (feeding another functoid is rejected, because a formula cannot express "no value"). FID 374 is converted with per-record semantics and a warning. The condition is editable in the Mapping Designer ("Write this target only when") and survives formula edits and kind changes.
322-328, 424 with several inputs, 703/704, 802.
- **Verification:** 1,937 service tests passed and the solution built.

### Increment: Iteration (474) and single-input Looping (424)

- **Evidence:** the BizTalk-compiled XSLT (`*.btm.cs`) supplied for three maps that use these functoids shows Iteration compiling to `position()` evaluated in the enclosing `for-each`, and a multi-input Looping compiling to one `for-each` per input record (each emitting its own target record, nested inputs as separate loops).
- **Iteration -> `RecordPosition(record)`** (new native function, FID 474, `HelperVerified`; mirrored in the formula editor): the 1-based position of the current repeat of a source record, per parent (restarts inside nested loops). The engine declares a `position()` variable per repeat and validates that the argument is a repeat's source path whose target encloses the field. The converter requires a repeating source record input and the Iteration's result to feed a target inside a record link from that same record; otherwise it fails closed (BizTalk would wrap a loop around only that field, which a native map cannot express).
- **Looping with one record input** converts to the plain record link it is equivalent to (a warning says so). Looping with several inputs, constants, functoid-fed inputs, scalar inputs or a non-record output still fails closed with a specific message.
- **Not done - multi-input Looping:** needs several source repeats per target record with per-branch field assignments; how constants and outside values are distributed across the branches is not proven by the evidence supplied, so it stays blocked.
- **Measured (all 292 maps): multi-input Looping is not the real blocker.** 16 maps use it. 9 of them (every Billing DFT P03 map: CVPH, DHitchcock, Houston, IASIS x2, Steward, UTMC, TestOneTwo x2) also embed hand-written XSLT (`Script Language="Xslt"/"XsltCallTemplate"`); the compiled `.btm.cs` of the IASIS and Steward maps shows the FT1 record content comes from such a call-template, not from links. 6 more are blocked by 802 or 322. Only 1 map (`T12InputFlatToCommonItemImport`) would convert once multi-input Looping existed. The next high-value gap for Billing is therefore custom-XSLT scripting functoids (document/stub them like the C# script stubs), then 802/322. Only 21 `.btm.cs` files exist in the repo, and none of the others involves 424/474, so no further compiled XSLT is needed.
- **Verification:** 1,946 service tests passed and the solution built.

### Increment: XSLT scripting functoids as documented stubs

- **Measured (292 `.btm` maps):** 118 maps carry non-C# scripts (105 `XsltCallTemplate`, 211 other `Xslt`). 155 connected `Xslt` scripts are only BizTalk's unedited default sample text. A functoid stores one `<Script>` per language; the map lists `ScriptTypePrecedence` (CSharp, ExternalAssembly, VbNet, JScript, XsltCallTemplate, Xslt).
- **Active script is inferred, not proven:** empty/unedited-sample scripts are dropped when a real one exists, then the map's precedence order picks the primary; the others are kept as alternates in the stub's `OriginalSource`. Only one compiled map (DFT P03 functoid 31) confirms that `XsltCallTemplate` wins over `Xslt`. The stub text says this.
- **Scalar-target XSLT** becomes a custom-function stub (`OriginalSourceLanguage` `Xslt`/`XsltCallTemplate`, named `Template_<name>` or `Xslt_<id>`) called from the field. The description lists the elements written, `Setting` reads, named-element branches and structure hints (for-each, position(), choose, call-template, count, document) plus the original text. The AI/copy-paste prompt asks only for the text value and allows `CANNOT_EXPRESS: record structure must be mapped natively`. XSLT is never run.
- **Record-target XSLT** (for example the P03 FT1 records) becomes a record stub: an unreferenced custom function documenting the whole record (including Looping inputs). That record and everything below it is deliberately not converted, with a warning; the user rebuilds it natively (fields plus a record link) and deletes the stub.
- **Fail closed:** the engine now rejects any declared stub, used or not, unless stubs are explicitly allowed (previews only). Unsupported script languages (VB.NET, JScript, external assembly) are still rejected.
- **Verification:** 1,952 service tests passed and the solution built.

### Increment: Mass Copy (FID 802)

- **Measured:** 15 uses in 11 of the 292 maps. No compiled `.btm.cs` shows the XSLT it emits, so BizTalk's exact copy output is **unproven**.
- **Approach (no guessing):** a Mass Copy is expanded at import into ordinary, editable field and record links, but only when the supplied schemas prove the source and target records have the same structure. Nothing hidden runs at execution time; the expanded rows appear in the mapping UI like hand-drawn links.
- **Exact-match rules:** one source record in, one target record out; both sides repeat or neither does; every source descendant is declared by the target with the same namespace URI, kind (value or record), repeat setting and order. Prefixes are ignored (compared by namespace URI).
- **Refused (import stops with the reason, no partial map):** scalar, none, several, constant or functoid-fed inputs; whole-message roots; wildcards, choice, defaults/fixed values; undeclared nodes; kind, order or repeat mismatches; any other link, constant, functoid or second Mass Copy writing into the same target record. An unconnected 802 keeps the usual "not connected" warning.
- **Warning at import:** states how many copies were expanded into how many links, and that undeclared elements, comments and exact whitespace are not carried over.
- **Generic completeness fix:** the required-target check no longer demands children of an optional record that is not produced.
- **Verification:** 1,968 service tests passed and the solution built.

### Increment: Record Count (FID 322)

- **Measured:** 8 of the 292 maps. No compiled `.btm.cs` shows the XSLT it emits, so BizTalk's exact behavior is **unproven**.
- **Approach:** becomes the editable formula function `RecordCount(source)`, which runs natively as `string(count(path))`. It appears in the mapping UI like any other formula and its result can feed other functions.
- **Scope rules:** a count of a path outside every repeat is global. Inside a repeating record the count is taken within the current record. Counting the repeating record the target itself sits in is refused (use a different path). Counting values below a repeat from outside that repeat's record link is refused at import.
- **Input rules (import stops with the reason otherwise):** exactly one input, read directly from the source message (a record or a value the schema supports); constants, no input, several inputs or functoid-fed inputs are refused.
- **Warning at import:** says whether counting inside a loop is relative to the current record or global in BizTalk is unproven; review those maps.
- **Verification:** 1,976 service tests passed and the solution built.

### Increment: Cumulative functoids (FIDs 324 Sum, 325 Average, 326 Min, 327 Max, 328 Concat)

- **Measured:** 12 uses across the 292 maps (324 x8, 326 x1, 328 x3). No compiled XSLT was available, so exact BizTalk behavior is **unproven**.
- **Approach:** become the editable formula functions `CumulativeSum/Average/Min/Max/Concat`. One argument folds every node of a source path. `Cumulative...(record, [condition,] value)` folds a computed or conditional value once per source record (the engine hoists it into a node-set variable, so the stylesheet declares `msxsl` only when needed).
- **Empty and bad input:** Sum of nothing is 0; Average/Min/Max of nothing, or any non-numeric value, is empty; Concat joins without a separator.
- **Import rules:** the value input may be a direct source value (repeating values allowed) or another functoid, including a Value Mapping (its condition becomes the fold condition, the classic conditional concatenate). The record to loop over is the deepest repeating ancestor shared by the inputs; values from different repeating records are refused. An optional second (scope) input must contain the value, and a repeating scope needs a record link around the target. Constants, record inputs and computed values combined with a scope are refused.
- **Limits:** folding the record the target sits in, or a record-and-value fold inside a condition, is refused.
- **Warning at import:** whether BizTalk folds relative to the current record or across the whole message inside a loop, and what the scope input changes, are unproven; review those maps.
- **Verification:** 1,999 service tests passed and the solution built.

### Increment: multi-input maps (inline aggregate source schema)

- **Measured:** about 25 of the 292 maps take several input messages. Their `.btm` embeds an inline wrapper schema (namespace `http://schemas.microsoft.com/BizTalk/2003/aggschema`, a `Root` with `InputMessagePart_0..N`, each part an `xs:element ref` to an imported schema).
- **Approach:** the converter reads the inline wrapper under the source tree and adds it to the source schema set. Part schemas are resolved by namespace; the importer's deriver resolves each `schemaLocation` class name through the project's schemas. A missing part schema, a wrapper with another namespace, extra children, or an inline schema beside a reference is refused. Inline *target* schemas remain unsupported.
- **Runtime input:** the map expects one aggregate document. Build it with `xml-parts-render` (root name, aggschema namespace, parts named `InputMessagePart_N`, in order). Parts carry no namespace.
- **Not done / unproven:** the importer does not yet wire `xml-parts-render` into generated flows; the part order cannot be recovered from the map. Both are stated in the import warning.
- **Verification:** 8 new tests.

### Increment: Index functoid (FID 323)

- **Measured:** 15 uses in 2 of 292 maps, both multi-input; the index comes from another input part.
- **Approach:** becomes the editable formula function `IndexValue(value, level1, index1, [level2, index2, ...])`: the value at the index-th occurrence of each listed repeating ancestor, outermost first, compiled to a pure XPath with positional predicates. Non-constant indexes are hoisted into XSLT variables. A missing or out-of-range index writes an empty value.
- **Import rules:** the value must be read directly from the source; the number of indexes must equal the number of repeating levels on the value's path (otherwise refused); index inputs may be constants, source values or other functoids, but not repeating values. The converter supplies the level paths, so users edit only the indexes.
- **Limits:** not usable in a condition when the index is computed.
- **Warning at import:** the behavior follows BizTalk's documentation; no compiled output was available to confirm it (especially out-of-range indexes).
- **Verification:** 2,023 service tests passed and the solution built. Functoid 703 now stands in as the example of an unsupported FID.

### Increment: real-project schema resolution (file-path references, class-name imports, per-root limit)

Measured by converting every `.btm` of the 52-project ClientIntegration solution (292 maps) with the real project catalog. No map text was committed.

| Stage | Converted (incl. stubs) | Stopped at schema loading | Stopped at conversion |
| --- | --- | --- | --- |
| Before | 10 | 234 | 48 |
| After | 23 | 45 | 224 |

- **File-path map references:** a map may name its schema by a path relative to the map (`.\Foo.xsd`, `..\Schemas\Foo.xsd`) instead of a class name. It now resolves when a project declares exactly that file; undeclared paths, rooted paths and URLs are still refused.
- **Class-name imports:** a schema's `xs:import schemaLocation` may name a schema class (`Namespace.Type`), as BizTalk's HL7 schemas do. It now resolves to the one declared file; zero or several matches are refused and named. The error now says which import is undeclared (for example a BizTalk product schema assembly) instead of a generic limit message.
- **Per-root inspection limit:** the node limit used to count every global element an imported schema set declares, which rejected every HL7 map. The converter now inspects only the root named in the map (`XmlSchemaInspector.Analyze(documents, rootLocalName)`); the limit was later raised from 2,048 to 16,384 nodes.
- **Still unresolved (45):** schemas the map names that no analyzed project declares (stale references, or projects not in the source paths), plus 14 roots that are genuinely larger than 2,048 nodes.
- **What now blocks the other maps (top causes, of 224):** a source field below a repeating record with no record link around its target (59, BizTalk's implicit loop); an optional target record without a link (28); repeating model groups in the target schema (22, flat-file schemas; both real Index maps stop here); map-level custom XSLT settings (21); default/fixed target values (17).
- **Index rule check:** the 15 real Index uses are all in maps that stop at the target schema, so the one-index-per-repeating-level rule is **still unverified** against real data.
- **Verification:** 3 new tests; 2,026 service tests passed and the solution built.

### Increment: `InvokeTransform` (UDF bridge) and `FilenameMaker`

- **Custom C# transforms are supported.** An `ITransformModule` is a hot-loadable, pure value function (`Task<JsonNode?> InvokeAsync(context, inputs, step, ct)`, registered with `AddTransform<T>()`, kind `Transform`). Before this increment only other modules could call one (`IModuleInvoker.InvokeTransformAsync`); a native flow could not.
- **New native node `InvokeTransform` (durable flows only, UI-editable):** module picker (Transform modules only), declared String result variable, 1-8 argument expressions (String/Int32/Boolean/null), module settings. The result must be a String of at most 65,536 characters. It is pure and **not journaled**, so it re-runs after a crash before the next checkpoint; faults are ordinary exceptions that `Try` can catch. A missing package fails closed (dependency discovery reports the transform; the isolated test runner offers a "Transform" mock kind).
- **Importer:** `x = Ns.FilenameMaker.MakeFilename(arg);` with a declared String target and one proven String argument becomes `InvokeTransform` on `filename-template-transform`. Settings `timeZone=UTC` and `culture=Invariant` are **assumptions** (the deployed host's zone and culture are unknown); they are visible, editable and warned about at import. Wrong target type, argument count or argument type stays Blocked. The mapping table (`KnownUdfs`) is explicit; no other helper is translated implicitly.
- **Verification:** 18 new tests (core 9, importer 8, UI 1); 1,568 service tests passed and the solution built. Dynamic port `Address`/`TransportType` assignments that use `MakeFilename` remain Blocked.

### Increment: generic modules moved out of `ExternalBillingPlugin`

Review rule: a module with no hard-coded customer schema is generic. No aliases were added; saved flows that use an old ID fail closed until re-selected.

| Old ID | New ID | Home |
| --- | --- | --- |
| `billing-filename-transform` | `filename-template-transform` | Compatibility Pack (built-in) |
| `billing-filename-augment` | `filename-template-augment` | Compatibility Pack |
| `billing-set-property-augment` | `set-context-property-augment` | Compatibility Pack |
| `billing-remove-namespaces-render` | `xml-remove-namespaces-render` | Compatibility Pack |
| `billing-hl7-message-type-augment` | `hl7-message-type-augment` | `Mulse.Hl7` (hot-loadable; enable it, as for `hl7-xml-render`) |
| `legacy-billing-field-augment` | unchanged | `ExternalBillingPlugin` (hard-codes the LegacyBilling namespace and field list) |

- Importer IDs, warnings and report hints were updated. `[GUID]` is random per call and `InvokeTransform` is not journaled: checkpoint the result before a Deliver that must be replay-stable (future option: derive the GUID from instance and node IDs).
- **Verification:** 1,570 service tests passed and the solution built.

### Increment: dynamic send ports

- **Core (UI-editable):** a `Deliver` node can carry `SettingExpressions` (1-32 keys, no overlap with static `Settings`, case-insensitive). Each expression is evaluated at run time and overlaid on the static settings (String as is, Int32 as invariant text, Boolean as `true`/`false`; anything else fails and a `Try` can catch it). The node editor has a "Dynamic settings" list; the isolated test runner records the effective settings and redacts secret-like keys (`password`, `secret`, `token`, `key`, `credential`, `passphrase`) as `***`. The native node limit was raised from 1000 to 2000 (runtime, editor, docs) because dynamic dispatch expands each send.
- **New UDF `address-part-transform` (Compatibility Pack):** pure String function. `format` Url (`scheme://host[:port]/dir/file`; user-info rejected; `defaultPort` optional), Path (split on the last `\` or `/`) or Mail (optional `mailto:` removed); `part` Host/Port/Directory/FileName/MailAddress. Invalid input throws (fail closed).
- **Importer:** a `PortDeclaration` whose `PhysicalBindingAttribute` has `IsDynamic=True` (unique name, bound to a send port with `IsStatic="false"`) accepts `port(Microsoft.XLANGs.BaseTypes.Address|TransportType) = <String expression>;`. Values go to hidden String variables `<port>_Address` / `<port>_TransportType` (declared at the top of the flow, visible and editable), so assignment-time semantics are kept; `MakeFilename(...)` uses the `InvokeTransform` bridge. The Send becomes an exact, case-sensitive `If` chain on the transport type for FILE, FTP, HTTP and SMTP (limited to the binding's `DynamicSendHanders` when listed), each branch parsing the address with `address-part-transform` and delivering through the native module with computed settings. Any other, unassigned or differently cased value reaches an explicit `Terminate`; a port that allows only unsupported transports (for example SFTP, AzureBlobStorage) stays Blocked, and unsupported allowed transports are warned about. Two-way dynamic ports and unknown port properties stay Blocked.
- **Reviewed defaults (assumptions, warned at import):** FTP `encryptionMode=Auto`, passive, no overwrite, credentials as Secret requirements; FILE `namingMode=Fixed`, no overwrite; SMTP host/from as configuration requirements, `port=25`, a generated subject; a computed FTP remote file name is still template-expanded by `ftp-deliver`. Adapter-property assignments on the outbound message (`FTP.*`, `SMTP.*`) are **not** translated and remain visible blockers.
- **Static `nsoftware.FTP|SFTP [yyyy]` transports** (exact name match) now import as native `ftp-deliver`/`sftp-deliver` nodes with the existing static mapping and warnings.
- **Measured Billing effect (indicative; stand-in config helper):** unresolved nodes LegacyBillingProcess 124 -> 116 (1,011 nodes now), BatchDoubleBody 46 -> 43, BatchWithTrailer 47 -> 43. The remaining Send blockers are transmit-pipeline wrappers and ports without a unique binding. Flows stay disabled; no BizTalk equivalence is claimed.
- **Verification:** 47 new tests (core 4, runner 1, UI 1, UDF 27, importer and end-to-end execution 14); 1,617 service tests passed and the solution built.

### Increment: initialize-only correlation sets

- **Rule:** a `CorrelationDeclaration` is imported as a named "(not enforced)" no-op, with its `StatementRef` children, only when every statement reference initializes the set from a `Send` of the same orchestration, the set is never followed, `ParamDirection` is In, and exactly one `CorrelationType` in the source matches its type. A set referenced by a Receive, followed, initialized by a non-Send, referencing an unknown shape, or with an unresolved type stays a Blocked node ("needs explicit native channel and correlation-key bindings").
- **Assumption (warned at import):** BizTalk's requirement that the sent message carries the set's promoted properties is not enforced, and no later Receive is subscribed. Review any consumer that relied on these sets.
- **Measured effect (indicative):** LegacyBillingProcess unresolved nodes 116 -> 88 (all 14 sets and 14 references; its sets are all Send-initialized and never followed). The two batch flows are unchanged at 43: their set is initialized by one Receive and followed by another inside a `Listen`, so it stays blocked.
- **Verification:** 6 new importer tests; 1,623 service tests passed.

### Increment: platform context properties and HL7 multipart construction

- **Platform properties:** an exact allowlist of adapter/assembler symbols (`BTAHL7Schemas.*`, `FTP.*`, `FILE.Username|Password`, `MIME.FileName`, `SMTP.*`, `nsoftware.BizTalk.FTP|SFTP.*`) may be **written** with `msg(Symbol) = value`. Each write becomes a typed `SetMessageValue` (String, Int32, Boolean) on the importer-defined key `{urn:mulse:biztalk-platform-property:<clrNamespace>}<name>`. Reads, null values, unknown types, other namespaces (`EDI.*`, `HTTP.*`, `WCF.*`) and non-empty literals written to password properties stay blocked; secrets must come from a message field.
- **Assumption (warned at import):** the properties are recorded as message metadata only. No delivery module reads them, so the delivery settings must still be configured in the UI. Wiring was deliberately not added because a missing metadata key would fail the send.
- **HL7vXGeneric multipart:** the exact internal type (MSHSegment XmlDocument, body BodySegments XmlDocument, ZSegments String) is imported as one native XML message: an `HL7Multipart` root, then the header root, then the body root. A strict five-statement prelude is required. A whole-message copy from another multipart becomes `UseMessage` + `SaveMessage`, which also copies metadata (BizTalk starts a new context). Non-empty `ZSegments`, mixed sources and other part-level context stay blocked; `msg.BodySegments(MIME.FileName)` is mapped to message-level metadata (see the map-converter increment). `hl7-xml-render` flattens this shape; BTAHL7 assembler behavior is not claimed.
- **Tokenizer:** verbatim strings (`@"^~\&"`) are now read.
- **Measured effect (indicative):** all 13 ownership blockers in LegacyBillingProcess are cleared (88 -> 81 unresolved nodes) but 10 now fail on the descendant/predicate XPath reads above, so the `Create HL7 Message` blocks remain Blocked. The batch flows are unchanged. Flows stay disabled; no BizTalk equivalence is claimed.
- **Verification:** 12 new importer tests; 1,635 service tests passed.

### Increment: descendant and attribute-filter XML facts

- **Model/executor/UI:** an XML path step may now be a leading **descendant** step (`//name`, first step only) and an element step may carry one exact **attribute filter** (`[@name='value']`: unqualified attribute, ordinal case-sensitive equality). XmlText returns the first match in document order; count/existence cover all matches. The deterministic child-path semantics are unchanged and typed scalar facts (XmlString/XmlInt32/XmlBoolean) still require exact child paths. Both fields are editable in the fact editor; flows saved before the fields existed load unchanged.
- **Importer:** `xpath(msg, "string(//ConfigurationInfo/AdditionalInfo/Setting[@Name='MSH5_1']/@Value)")` and count/boolean variants translate. Mid-path `//`, `//@attr`, positional/`!=`/`and`/`or` predicates, repeated or namespaced filters and predicates on attribute steps stay unsupported. Distinguished-field XPaths with descendant/filter steps are rejected (they must remain exact absolute paths).
- **Assumption:** unprefixed names mean the no-namespace form, as in XPath 1.0. If the real messages are namespaced, the facts must be edited in the UI.
- **Measured effect (Billing, with `Core.Schemas` supplied as an additional source):** all 10 XPath-limit blockers are cleared; LegacyBillingProcess goes 81 -> 71 unresolved nodes (1,098 -> 1,279 translated nodes) and the batch flows are unchanged. Without the schemas project (`Example.Legacy.Interfaces.Core.Schemas`, referenced as a compiled assembly) most message-typed statements stay blocked as "no unique ownership evidence (Unresolved)"; add it under **Additional source paths**. Flows stay disabled; no BizTalk equivalence is claimed.
- **Verification:** 38 new tests (XPath-engine parity, validation, importer rejection, UI round trip, old-flow compatibility); 1,673 service tests passed.

### Increment: receive filters and MessageBox direct binding

- **Importer:** a Receive's `DNFPredicate` filter becomes native Receive **conditions** (already evaluated for the activating and every resumed message, and editable in the flow editor). Each predicate's property must resolve to an exact declared property schema (or the platform symbol `BTS.ReceivePortName`); the metadata key, type and literal are checked together (string `"x"` without escapes, Boolean `true`/`false`, Int32 decimal). Accepted shapes: all-AND (or one predicate) with `Equals`/`Exists`; and all-OR `Equals` on one property, translated to a single `In` condition (no commas or padding in values). Mixed AND/OR, other operators, independent OR groups and unresolved or unsupported property types keep the Receive as a visible Blocked node with the reason.
- **`DirectBindingAttribute(MessageBox)`** is kept as a named declaration; other direct-binding kinds stay blocked. Nothing publishes or subscribes natively: the host must deliver messages with the port name as `channel` and the filter properties as metadata keys. Outbound direct-bound Sends were blocked at this increment; the later "stock transmit pipelines and MessageBox direct sends" increment imports them as a flow-link deliver with a configurable channel.
- **Known deviations (warned at import):** native comparisons are case-insensitive (BizTalk filters are case-sensitive); `Exists` requires a non-blank value; non-matching messages are rejected, not routed elsewhere. `BTS.ReceivePortName` is the BizTalk *receive port* name and is stored under an importer-defined platform key, so the host/ingress must populate it.
- **Measured effect (whole `ClientIntegration Interface` repo, 53 candidates, 18 flows analysed in the audit):** the 38 `DNFPredicate`, 38 `DirectBindingAttribute` and 16 receive-filter blockers are cleared; 14 of 16 filters translate. Two stay blocked (one mixed AND/OR in UHS, one non-scalar property type). LegacyBillingProcess 71 -> 66, batch flows 38 -> 33 and UHS 22 -> 7 unresolved nodes. Flows stay disabled; no BizTalk equivalence is claimed.
- **Verification:** 21 new tests (typed conditions and runtime matching, OR to `In`, 13 fail-closed shapes, platform key, direct-binding kinds, executor rejects non-matching messages); 1,694 service tests passed.

### Placement and UDF recommendations (record; mostly not yet built)

"UDF" = a pure user-defined function we implement as a hot-loadable `ITransformModule` and call through `InvokeTransform`.

| Item | Where it should live | UDF? |
| --- | --- | --- |
| `FilenameMaker` macros (and other pure legacy helpers) | Compatibility Pack transform modules (`filename-template-transform`) | Yes (done for `MakeFilename`) |
| Protocol adapters for bound Sends/Receives (FTP, SFTP, SMTP, others) | Hot-loadable deliver/fetch packages (e.g. `Mulse.Adapters`) | No: modules with side effects |
| Map renderers / pipeline components | Render/Augment modules; importer wires them from explicit user choices | No (modules) |
| Dynamic port `Address` / `TransportType` overrides | Core native `Deliver` setting expressions + `If` per transport | No |
| Correlation sets, `DNFPredicate`, `Listen`/`ListenBranch`, `DateTime`, transactions | Core durable executor | No |

Rules: anything that affects flow correctness, durability or recovery stays in core; hot-loadable packages hold adapters and pure UDFs; a missing package must fail closed; imported call sites must stay explicit in the UI.

**Version pinning (future, not implemented):** today module code versions are not pinned. Plan: add a `Version` to `ModuleDescriptor`; add an optional pinned version to `InvokeTransform` and to module step definitions; record the code version in checkpoints so replay detects a changed UDF; enforce in `FlowModuleDependencies` (refuse to start on a missing or mismatched version). Until then, a replayed `InvokeTransform` may produce a different value after a package update.
and multi-arrival (Receive) continuation. The temporary checkpoint is discarded after each test.

## 2026-11-04 increment: application bindings and BRL exports

- Generic import requests accept explicit external BRL XML exports and preserve all versions/client rules.
- Application-wide bindings are matched by `ModuleRef` assembly evidence and scoped to each orchestration's
  physical port references, rather than relying only on export filenames or assigning every application port.
- Supported direct-child XML string/boolean equality rules and literal assignments become editable native
  proposals with explicit version selection, graphical node editing and a no-I/O runtime-identical preview.
- Unsupported rules are reported without partial executable policies. Potential client-rule assignment conflicts
  are diagnosed; runtime conflicts fail explicitly. Native evaluation is single-pass, not a BRE agenda emulator.
- Called policy/version evidence survives draft persistence. Additional source/binding/rule paths survive API
  import/download reanalysis. No policy proposal auto-wires or approves a CallRules orchestration.
- Actual beta export validation and remaining Billing gaps are recorded in the Billing migration guide.
  Full orchestration, dynamic-map, pipeline and operational compatibility remains unfinished.

## Transport and operational binding increment

New native deliver modules (descriptor-driven, so every setting is editable in the flow UI):

- `sftp-deliver` (SSH.NET): host, port, username, password, privateKey/passphrase, `hostKeyFingerprint` (SHA256 base64) or an explicit
  `acceptAnyHostKey` (default false), remotePath, remoteFileName (`{{payloadName}}`, `{{flowId}}`, `{{executionId}}`, `{{metadata.key}}`),
  overwrite, append, remoteTempPath (upload then rename), timeoutSeconds.
- `ftp-deliver` (FluentFTP): the same plus `encryptionMode` (Auto/None/Explicit/Implicit), `passive`, `acceptAnyCertificate` (default false).

Importer changes (bindings only; flows stay disabled and fail-closed):

- nsoftware `AdapterConfig` nested XML is flattened; masked (`******`) values are never read. `nsoftware.SFTP`/`nsoftware.FTP` send ports map to
  `sftp-deliver`/`ftp-deliver`. `%Variable%` binding values become Config requirements; user names and passwords become Secret requirements;
  `%SourceFileName%` -> `{{payloadName}}`, `%MessageID%` -> `{{executionId}}` (approximation, warned).
- SMTP now reads `SMTPHost` (`host:port`), To/CC/From/Subject/Username/SMTPAuthenticate (previously ignored). FILE send maps `FileName`/`CopyMode`;
  FILE receive splits the address wildcard from the directory, honors `FileMask`, and uses `PollingInterval` as an Interval trigger.
- Send-port subscription filters are translated to a suggested `conditionJson` (operators ==, !=, exists; single group) in the draft warnings; it is
  not auto-applied because the promoted-property metadata keys must be populated first. Other filters are reported.

Not importable (reported as draft warnings, configure in the UI instead):

| BizTalk setting | Mulse option |
| --- | --- |
| SecondaryTransport (backup) | add a second delivery action |
| OrderedDelivery / Priority | no strict ordering; review concurrency |
| StopSendingOnFailure / RouteFailedMessage | flow retry, `onFailure` and failure handling |
| Send/receive service windows, schedules | Interval trigger schedule |
| Enable=false receive location | draft stays disabled; enable deliberately |
| Pipeline-component properties, port-level maps | render/augment/transform steps |
| DeliveryNotification, Tracking | not imported |
| WCF-WSHttp security, timeouts, message sizes | `http-deliver` has no equivalent; use headersJson/proxy |

Unverified assumptions: nsoftware `SSLStartMode` (mapped to Implicit on port 990, otherwise Auto), `SSHAuthMode` (password assumed; set `privateKey`
if keys were used) and BizTalk FILE `CopyMode` (0 append -> unsupported, 1 create new, 2 overwrite).

## Native visual building blocks

- Descriptor-driven external transforms support hot reload; checkpoint state has visual configuration and repair. Render/map dispatch supports allowlisted renderer settings, leased invocation and per-execution grouping, not nested dispatch or durable cross-run batching.
- Metadata-mode XML policies and visual promotion preserve bodies and can select maps. Count-triggered collectors persist correlated batches and receipts, support timezone-aware deadlines and confirmed early release, and freeze ambiguous failures rather than replay blindly. Tests cover persistence, restart, retries, acknowledgement and DST cases; these are not exactly-once delivery or automatic translation of Billing batching policies.
- These controls are shared by imported and scratch-built flows. They neither translate all Billing control flow nor clear its execution gate; dynamic maps, pipelines, correlation/timing, request/reply, transactions and failure equivalence remain open.

## Developer SDK/control-flow increment

- [Module developer guide](Module-Developer-Guide.md) documents payloads/context, native module interfaces,
  hot-loadable packages, leased renderer/transform invocation, callbacks, retries and migration scaffolds.
- Public structured ODX reading preserves the original ordered tree and expressions. An explicit import-UI
  source-model download is scoped to the selected orchestration and kept separate from saved sanitized reports.
- Explicit developer bindings can execute first-match decisions, bounded loops, sequential bodies and local
  exception catches inside native flows. Missing bindings anywhere in the selected service fail before effects;
  declarations, activities/waits and transaction boundaries require implementation, not automatic pass-through.
- The in-process executor does not persist its program counter; the separate native persisted increment below
  supports a bounded continuation subset, not inferred transactions. Existing runtime helpers/pipelines remain
  deliberately untranslated. No imported-flow execution approval is implied.
- An opt-in UI-configurable metadata deadline now pins first-message N:D/H/M policy intervals or updates
  BatchTime on the existing deadline's local date using the source's first-message comparison. Explicit
  timezone, strict parsing, native DST choices and persisted timing state prevent silent clock guesses.
- A native counted XML envelope supplies ordered roots and MessageCount to subsequent maps. A synthetic
  multi-client composed test verifies metadata rules, independent deadlines across disk restart, idle release,
  leased dynamic XSLT selection, exact header/body/trailer output and source acknowledgements. This does not
  install the original separate header/body/trailer maps or implement their custom pipeline/transaction behavior.

## Automatic typed ODX translation increment

- A bounded interpreter now automatically compiles typed scalar assignments and decision/loop conditions;
  ordered nested execution no longer requires hand-written delegates for that supported subset. It does not
  execute arbitrary C#/CLR calls. Types, schema adapters, declarations, maps, transports and transactions are
  not inferred from syntax. Unsupported source shapes remain explicit, source-addressable blockers.
- Existing candidate downloads include automatically bound C# with embedded private source and per-node JSON
  translation reports. Generated source compiles against the public SDK. Invalid/surplus-service input emits
  an explicit blocked report. The saved migration inventory remains separate and sanitized.
- Complete-binding checks share executor validation, honor explicitly supplied adapters and own activity
  metadata correctly. Compilation diagnostics remain the original syntax classification, not an approval.
- Explicit scalar service initializers are type-checked and run before the service body, without reinitializing
  persisted instances. The actual Billing files now compile 14 such initializers (main eight, batch services three
  each); defaults, constructors and scoped declarations are not guessed. Actual source coverage and remaining
  runtime gaps are recorded in the Billing guide; no imported execution gate is relaxed.

## Persisted native ODX increment

This historical increment describes the existing ODX-specific compatibility interpreter, not the intended output of native BizTalk translation. It remains relevant for flows and checkpoints that already use it; it does not mean a translated native flow requires ODX at runtime.

- A single-host persisted interpreter retains nested program position, facts/messages/replies, source receipts,
  catches and exact correlated receive/listen choices. UTC deadlines are pinned once; idle continuation uses
  the existing hosted driver without refetching or replaying upstream stages.
- The installed UI-configurable `odx-program-augment` node binds automatic scalar statements, message copies,
  allowlisted GetType/transform maps and request-port responses. Maps use leased renderer invocation; explicit
  renderer-stage pipeline/send adapters remain developer contracts, not translation of original components.
- Effects use persisted intent; ambiguous effects/writes freeze blind replay. Safe persisted running positions
  can resume after restart. Downstream retries retain output/replies and do not re-run the ODX map. Pending
  instances block unsafe edits/deletion. Atomic/long-running transactions remain explicitly unsupported.
- Source receives now compile exact operations, AND Equals/Exists filters, fully qualified correlation types
  (including sibling source models) and receive-initialized service correlation sets. Source-derived tuple routing
  keeps clients independent; rejected activation input creates no empty checkpoint and cannot notify source receipts.
- Complete map shapes support output promoted-property writes and bounded counted XML construction before a
  same-message transform. Read-only actual-source checks bind all 37 transform statements (29 main, four per batch
  service), all five receive filters and both batch services' two-receive correlation sets. These counts establish
  syntax/binding coverage only, not executable original maps, pipeline behavior or business-output equivalence.
- Synthetic disk-restart/XSLT/reply/polling/retry tests verify the native subset. Main-service outbound/scoped
  correlations, DateTime/batch expressions, general schema/context/DOM behavior, actual maps/pipelines, transaction
  recovery, canonical importer wiring and imported end-to-end equivalence remain open. Helpers stay untranslated.
  The existing imported-flow execution gate is unchanged.

## 2026-11-05 increment: pipeline components, HL7 XML render, SMTP attachment name

Implemented (tests: `BizTalkTransportMappingTests`, `BillingHelperModuleTests`, `Hl7XmlRenderTests`, `LegacyBillingTests`):

- Pipeline-component equivalents (later renamed; see the module-move increment below): `hl7-message-type-augment` (HL7TypeCaster
  equivalent, `Mulse.Hl7`) and `set-context-property-augment` (SetProperty equivalent, Compatibility Pack). Both are
  descriptor-driven, so all settings are labeled UI fields.
=- The importer parses `SendPipelineData` from bindings into `PipelineComponentConfig` (secret-named properties dropped) and inserts
  pre-filled augment steps for `HL7TypeCaster`/`SetProperty`. MIME/S-MIME and BTAHL7 components produce warnings; hints use
  `BT-PIPELINE-COMPONENT-HINT`.
- `hl7-xml-render` (`Mulse.Hl7`) renders HL7 v2 XML to ER7 (`trimTrailingDelimiters`, `segmentTerminator` CR/LF/CRLF dropdown). It is
  selected when a send port has a BTAHL7 `*Asm` component.
- `smtp-email-deliver` has `attachmentNameMetadataKey`; the importer sets it from a SetProperty FileName component.
- UI render test confirms the new modules expose explicit labeled fields (the "Add setting" button is only for undeclared keys).

### Work tracker (status recorded between steps)

| # | Item | Status |
| --- | --- | --- |
| 1 | Importer tests: `hl7-xml-render` selection/trim setting, SMTP `attachmentNameMetadataKey` | done (2 tests in `BizTalkTransportMappingTests`) |
| 2 | Scope pipeline-component augments per send-port route | done: identical pipelines run flow-wide; differing ones get a `targetRoute` = `route-N` condition (test added); 1487 tests pass |
| 3 | Read default pipeline components from `.btp` when binding lacks `SendPipelineData`; map receive pipelines | send side done: `ApplyPipelineFileDefaults` matches the port's TransmitPipeline to a `.btp` artifact by name, reads `<Property><Value>` defaults (secret-named dropped) and warns that deployed overrides are unknown (test added, 1488 pass). Receive pipelines: only evidence/`BT-PIPELINE-COMPONENT-HINT` guidance, no auto-inserted steps (no native equivalents for disassemblers beyond `hl7-parse`/`flat-file-parse`) |
| 4 | Audit ODX translation for the three Billing orchestrations (translated / stubbed / dropped) | done - see "ODX audit" below |
| 5 | Final docs/verification update | done (full suite 1488 passed, 0 failed) |

### ODX audit (real Billing project, 3 orchestrations; analysis run 2026-11-05, bindings sample included)

Shape inventory is complete (nothing dropped from evidence): 192 / 196 / 574 shapes for BillingBatchDoubleBodyProcess / BillingBatchWithTrailerProcess / LegacyBillingProcess. Each artifact reports `StubGenerated`.

**Default import path** (draft flow: `route-selection-augment`, `decision-augment`, `stateful-orchestration-augment`, pipeline augments):

| Source construct | Result |
| --- | --- |
| Decisions (10 / 10 / 31) | Simple equality branches become `decision-augment` rules that only tag metadata (`biztalk:<decision>`). 9 / 9 / 24 branches were too complex and are quoted in a scaffolded C# module. |
| Decision branch bodies (sends, map construction, assignments) | NOT executed by the draft flow; the tags are not consumed by anything yet. The behavior still has to be wired by hand, or by the native path below. |
| Listen / correlation / convoy / long-running + atomic scopes | Represented only by a scaffolded `stateful-orchestration-augment` and atomic-scope tagging with a compensation requirement per route. |
| CallRules `Billing Processing Policy` (version -1) | Earlier state: policy not in the supplied exports. Now exported (version 1.52) and wired as a native test target when that version is selected; see "BizTalk-verified policy results" below. |
| Dynamic maps (`Create Header & Body`, ...) | Evidence only; require explicit native renderer choices. |
| Delay | Not translated in the draft path (native path supports pinned timers by explicit binding). |

**Opt-in native path** (`GenerateNativeFlow`): replaces the augments with a single `native-control-flow-augment` and produces a fail-closed `BT-NATIVE-UNRESOLVED` blocker for each construct it cannot prove. Blocker counts: 128 / 128 / 338. Dominant causes by shape: decisions/branches (34 / 34 / 91), port declarations and binding attributes (22 / 22 / 33), Sends needing explicit protocol adapters (11 / 11 / 24), message assignments needing exact schema ownership or explicit map choices (10 / 11 / 56), variable assignments without distinguished-field declarations, DateTime/`System.Type` variables, port types/operations/property refs (structural contract translation), correlation declarations, transaction/scope attributes, Listen/Delay.

`GenerateNativeFlow` is exposed in the import panel and enabled by default; browser interaction has not been verified.


### Native-first loop

Billing is only the worked example. Changes below are generic importer rules.

| # | Item | Status |
| --- | --- | --- |
| N1 | Contract/wiring declarations (`Module`, `PortType`, `OperationDeclaration`, `PortDeclaration`, Physical/Logical binding attributes, `PropertyRef`, `CorrelationType`, `PartDeclaration`, `MultipartMessageType`, operation `MessageRef`) no longer produce `BT-NATIVE-UNRESOLVED`; they are kept as named structure nodes. Test: `NativeImport_TreatsContractDeclarationsAsNonBlocking`. | done |
| N2 | Native `Send` accepts FTP / SFTP / SMTP bound ports (settings pre-filled from bindings) in addition to FILE / HTTP | done |
| N3 | Native `Send` with a transmit pipeline: attach imported pipeline components (`hl7-xml-render`, set-property) as ordered native nodes instead of blocking. | partial: durable Augment now supports a single named input and named output with isolated working/source messages, explicit UI configuration and verified effect recovery. Import still blocks transmit pipelines with manual wiring guidance: component identity, complete source order, deployed overrides, unsupported stages and message-copy naming need safe translation before automatic wiring. |
| N4 | `System.DateTime` / `System.Type` scalar variables and `DateTime` expressions in the native expression reader | pending |
Billing's `dtEndTime.Subtract(DateTime.Now)` still needs N4. Native `Try`, Scope-as-Sequence/Try, Catch (single untyped) and "(not enforced)" transaction evidence nodes are done; `Listen`/`ListenBranch` and typed/multiple catches pending |
| N6 | Correlation sets, receive filters (`DNFPredicate`), convoy semantics mapped to metadata-key bindings editable in the UI | partial: receive filters done (see receive filters increment); followed correlation/convoys pending |
| N7 | `CallRules` policy version selection and fact bindings in the UI; dynamic-map renderer choices in the UI | partial: the import panel already exposes explicit policy test-version selection and dynamic renderer choices. Only a proven single XML fact can be wired automatically; broader fact binding and BRE behavior remain open. |
| N8 | UI page to list and resolve each `BT-NATIVE-UNRESOLVED` blocker (and expose `GenerateNativeFlow`) | partial: native generation is exposed and enabled by default; the native editor now lists unresolved nodes, including nested branches, with links to their editable settings. Historical diagnostics remain unchanged and do not approve execution. A dedicated resolution workflow and full browser verification remain open. |
| N9 | Receive-pipeline components, MIME/S-MIME, BTAHL7 escapes/validation/acks | pending |

Full suite after N5/N8 increments: 1494 tests passed. Visual-editor rendering is covered by tests; browser interaction has not been verified.

### Three-pass continuation (2026-11-06)

1. **Partial:** repeated pipeline augments retain order; unknown components and movement across HL7 assemblers are reported. Full renderer ordering remains open.
2. **Done:** candidate use requires matching successful analysis settings; reanalyze after external source-file changes, which are not detected automatically.
3. **Done:** the editor links nested unresolved nodes by path and ID; historical diagnostics do not grant approval.

Verification: 1,496 service tests passed; UI rendering was tested without a browser. No behavioral equivalence was established.

### Ten-pass continuation: named-message pipeline foundation

All ten passes completed: durable named augments validate one input/output payload, isolate the source and working batch, journal effects and recover verified outputs without blind replay. The editor exposes mode, names and module settings. Tests cover validation, round-trip, sequential Billing property augments, waits and disk-backed ambiguous outcomes. Send-pipeline import remains blocked, with port/pipeline-specific manual wiring guidance and its delivery retained; no component equivalence is assumed.

Verification: 76 targeted tests and 1,508 service tests passed; solution build and `git diff --check` succeeded. UI component rendering was tested, not browser interaction. This does not establish BizTalk/Billing equivalence or automatically translate transmit pipelines; candidates remain disabled and unresolved nodes block execution.

### Ten-pass continuation: exact native delay migration

| Pass | Focus | Status |
| --- | --- | --- |
| 1 | Import exact tick-based TimeSpan constructors. | done: whole-second nonnegative integer ticks, optional `L` suffix. |
| 2 | Import exact TimeSpan.FromTicks calls. | done: same exact literal subset, with optional `System` qualification. |
| 3 | Enforce native duration and source literal bounds. | done: overflow and durations beyond 366 days remain blocked. |
| 4 | Block fractional, zero, negative and dynamic durations. | done: no rounding, parsing of arbitrary expressions or replay assumptions. |
| 5 | Preserve source evidence and diagnostics for blocked durations. | done: `BT-NATIVE-UNRESOLVED` and source expression remain visible. |
| 6 | Preserve and block nested delay behavior. | done: source children are retained under the blocked node. |
| 7 | Bound oversized diagnostic evidence. | done: parsing stops above 4,096 characters and delay expression excerpts are truncated at 1,024. |
| 8 | Verify imported wait editor round-trip. | done: editor loads, persists and reopens the edited wait; component test, not a browser test. |
| 9 | Verify imported wait suspends and resumes without replay. | done: synthetic execution waits until due, delivers once and does not refetch. The import gate remains in force. |
| 10 | Run regression verification and record remaining gaps. | done: 68 targeted tests passed, solution build and `git diff --check` succeeded. |

Dynamic DateTime delays, sub-second timing and the other N4/N5 behavior remain untranslated; no BizTalk equivalence or browser interaction was verified. The full suite was not rerun in this continuation.

## Planned: guided import wizard (backend, origin tracking, UI and AI assist built)

Status: all four build-order steps are built, see "Increment: import wizard backend", "Increment: import origin tracking and update plan", "Increment: import wizard UI" and "Increment: import wizard AI assist". Decisions confirmed by the user: the session lives in the browser; re-entry updates imported pieces in place; evidence arrives as paths, pasted text or browser upload; AI is optional, uses the provider the user already set up, and asks before every send.

### Why

Today the import panel is one form of path fields plus Analyze. The API is stateless, and what the importer still needs is scattered across analysis warnings, derived-choice reports, configuration requirements and blocked nodes. A user who does not know BizTalk cannot tell what to fetch, why, or where it lives on the server. Evidence also arrives over time (a binding export this week, a captured output next week), and each re-analysis starts from nothing.

### Concepts

- **Import session.** A named record of: source paths, the evidence items supplied, the options chosen (native draft, derive map choices, policy targets), skipped or unavailable requests with the user's note, and a summary of the last analysis. The server stays stateless: each analyze call receives the whole session and returns the result.
- **Evidence item.** `kind`, `name`, `origin` (server path, pasted text, upload), content or path, `addedUtc`. Kinds are the ones the importer already understands: binding export, BRL policy export, host config, configuration helper source, project or solution source, deployed assembly, and (later) real output sample for compare.
- **Evidence request.** A deterministic finding derived from an analysis result by a rule in code (not by AI):

| Field | Meaning |
| --- | --- |
| `id` | Stable, derived from the rule and its subject, so the same gap keeps its identity across re-analyses. |
| `title` | One line, plain language. |
| `why` | What it unblocks, with counts: "13 sends use ports whose transport settings are placeholders". |
| `howToGet` | General steps to retrieve it from a BizTalk server or host, by tool (Administration Console, `BTSTask`, Rule Composer or Rule Engine Deployment Wizard, the host `.config`, GAC folders, Tracking). Written generally, never for one organization. |
| `accepts` | Which evidence kinds satisfy it, and which input origins are allowed. |
| `impact` | Flows, nodes or choices affected, as links. |
| `status` | Open, Supplied, Skipped, NotAvailable (with a note). A skipped request never blocks the import; the importer keeps failing closed. |
| `risk` | What to avoid sharing (credentials, personal data) and what the importer drops or ignores. |

- **Delta.** After each re-analysis: requests cleared, requests that appeared, blockers cleared or added per flow, and derived choices that changed status. A request is only cleared when the analysis no longer reports the gap, not because the user supplied a file.

### Initial request rules (each maps to behavior the importer already has)

| Rule | Trigger | Typical `howToGet` |
| --- | --- | --- |
| Bindings | No binding file found, or ports still carry placeholders. | Administration Console export of bindings, or `BTSTask ExportBindings` (per application). |
| Rule policies | Rule-call shapes found and no BRL export supplied. | Export from the Business Rule Composer or Rule Engine Deployment Wizard; one file may hold many versions. |
| Deployed policy version | Several versions present and none selected. | Rule Engine Deployment Wizard or the application's deployed-policy list. The importer never infers it. |
| Host configuration | Code or maps read app settings the importer cannot resolve. | The host instance `.config` (for example `BTSNTSvc64.exe.config`). |
| Configuration helper source | A helper type is called for settings. | The source file, or a decompiled copy, of the helper. |
| Owning project for a map | A map class named by a policy or Transform shape has no analyzed project. | The project or solution that builds that assembly. |
| Map with a stub | A scripting functoid or helper call was stubbed. | The inline script, or the compiled XSLT from the deployed map (stays local, never committed). |
| Real output | A send was translated under a stated assumption. | A captured file from the send port's location or tracking (needed for the compare feature, plan item M6). |
| Unknown component | A pipeline component was blocked by name. | The component's documentation, and its configuration from the send port. |

New rules are added the same way as modules: one class per rule with a unit test using synthetic input.

### Wizard stages

1. **Source.** Choose the solution or project and any additional ones. Shows what was found (counts) and a short explanation of the result.
2. **Environment.** Bindings and host configuration. Requests from the first two rules appear here.
3. **Rules and maps.** Policies, deployed version, map projects, helper source. Shows the derived map choices and why each unproven one stays closed.
4. **Evidence of behavior.** Output samples and other assumption checks. Optional, can be skipped.
5. **Review and import.** Delta, remaining requests, the flows to create, and the per-piece update plan (see re-entry). Nothing is saved until the user confirms.

A stage opens only when the earlier results make it relevant; every stage can be revisited. A request can be answered from any stage that shows it. A "what is still open" summary is always visible.

### Re-entry

- **Session storage.** Index and options in browser local storage; evidence content in IndexedDB (local storage is too small for exports). Both are per browser and per user, are not shared or backed up, and have an Export and Import session action (a JSON file without evidence content by default, with an explicit choice to include it). A banner states this.
- **Server stays stateless.** Analyze receives evidence inline or as a path. Uploaded and pasted evidence is written to a request-scoped temporary folder and deleted afterwards. Limits apply: file count, per-file size and total size, with named errors. Evidence content is treated as untrusted data; nothing in it is executed, and XML is read with DTDs prohibited.
- **Update in place.** An imported flow records an import origin: session name, and for each imported piece (map-choice entries, stored config values, specific node settings) a hash of what the importer wrote. Re-entry classifies each changed piece:
  - **Unchanged since import:** can be updated in place.
  - **Edited since import:** never overwritten; shown side by side with a keep or replace choice per piece.
  - **Structural change** (nodes added, removed or reordered, new blockers): not applied in place; the user is offered a new disabled draft and a diff.
  - Stored config values follow the existing rule (an existing value is kept) with a per-value replace option.
  - The flow stays disabled after an update. Saving, enabling and running remain separate actions.

### Optional AI layer

Built on the AI authoring foundations (provider settings, redaction, per-user Copilot credential). Off by default; the wizard is complete without it. Built as two operations in the "Get help (optional)" panel of every request card (see the AI assist increment for behavior):
- **Explain this request** in the user's terms and adapt the `howToGet` steps ("which of these tools do you have?").
- **Ask about this file:** a user-supplied export is summarized by structure (counts, names), not content, unless the user enables more.
- **Check what I supplied:** a deterministic check first (is this a binding export? which application?), then optional wording.
- Never decides that a request is satisfied or that behavior is equivalent; the importer's analysis does. AI output is labeled as generated and is never applied to a flow.

### Build order

1. **Backend (built):** evidence request model and rule catalog; analysis input with inline evidence and temporary materialization; delta computation; tests per rule (synthetic data, no org types).
2. **Origin tracking (built):** import-origin hashes written on flow creation; the classification above; update-plan and update endpoints; tests for unchanged, edited and structural cases.
3. **UI (built):** wizard shell, request cards, browser session storage, upload and paste, export and import session, update-plan view. See "Increment: import wizard UI".
4. **AI layer (built):** see "Increment: import wizard AI assist". Reuses the AI authoring provider settings, redaction and per-user Copilot credential.

### Decisions on the former open questions

- **Upload forms (user decision: whatever is most appropriate; zip when several files or folders are expected).** A single export (bindings, a BRL policy file, a host `.config`, a helper `.cs`) uploads as that one file. Anything that is naturally several files or a folder tree (a project or solution, a folder of binding exports, schema folders) uploads as one `.zip`. The server extracts a zip into the request-scoped temporary folder with limits (entry count, per-entry and total uncompressed size), rejects entries that escape the folder (zip-slip), absolute paths, links and nested archives, and deletes the folder afterwards.
- **Real output stage (recommended, pending the user's reply).** The stage records samples: a pair of the input and the real output for a named send, kept in the session with the strictest disclosure rules. The importer does not read them. The deterministic comparison (see "Increment: compare with real output") is run from the native test panel; the wizard saves the recorded pairs as an encrypted comparison scenario that the panel can run.

### Open questions

- A shared server-side session store, if multiple people migrate one application. Not planned; the browser-local choice can be revisited.

## Product surfaces

### Flow Designer

Represents where messages move:

```text
Receive -> Parse -> Map/Transform -> Enrich/Route -> Render -> Deliver
```

It must support both imported and manually-created workflows with the same toolbox and configuration controls.

### Mapping Designer

Represents how a message changes shape. It will be available from the Flow Designer and as a first-class editing surface for manually-created mappings.

It should support source/target schema trees, field mappings, constants, defaults, repetitions, conditions, functoids/functions, script transforms, metadata/context values, XSLT preview, generated-code preview, sample execution, and unsupported-construct diagnostics.

The canonical model is:

```text
BizTalk .btm -> canonical Mulse mapping model -> XSLT, script-transform, or custom transform modules
```

Raw XSLT is an output/runtime representation, not the primary editing format.

## Compatibility workstreams

1. **Canonical migration model and diagnostics**
   - Preserve source paths, project identity, artifact ownership, translation status, dependencies, warnings, and confidence.
   - Use statuses: Fully translated, Review required (not verified), Stub generated, Unsupported, Configuration required. Inventory or partial translation must never imply complete translation.

2. **Project and dependency discovery**
   - Use path-based project identity and resolve project references and HintPath values.
   - Avoid whole-project artifact contamination.
   - Handle duplicate assembly names and distinguish deployed artifacts from copies/proofs.

3. **Mulse message abstractions**
   - Add equivalents for BizTalk message body/parts, context properties, promoted routing properties, message type, and correlation metadata.
   - Preserve the concepts of `IBaseMessage` and `XLANGMessage` without exposing BizTalk runtime APIs.

4. **Script and custom-code modules**
   - Add `script-transform` for translated map-level C# script functoids.
   - Add `custom-code-augment` for message-context, property-promotion, dynamic-map, external-assembly, pipeline, and orchestration behavior.
   - Never silently pass through behavior that was not translated.

5. **Mapping translation and Mapping Designer**
   - Translate direct links, constants, namespaces, repeating records, and safe common functoids first.
   - Extract and classify C# script functoids; translate portable code and generate editable stubs for BizTalk-specific or unknown code.
   - Make every mapping tool available in the UI for imported and scratch-built workflows.

6. **Pipeline translation**
   - Map XML, flat-file, HL7, MIME, message type, promotion, dynamic map, preprocessing, and storage behavior to Mulse modules.
   - Generate explicit custom-code modules or stubs for unsupported BizTalk components.

7. **Orchestration translation**
   - Preserve receive/send ordering, decisions, loops, delays, listens, scopes, exceptions, correlation, transactions, compensation, and child workflow calls.
   - Convert simple behavior to executable Mulse stages and scaffold complex behavior with blocking diagnostics.

8. **Bindings and routing**
   - Import receive locations, send ports, filters/subscriptions, transports, pipelines, maps, retries, schedules, request/response behavior, and adapter settings.
   - Convert secrets/endpoints to configuration references, but do not treat secrets as the only migration requirement.

9. **Readiness gates**
   - Separate informational warnings from blocking gaps.
   - Prevent execution when required stubs, unsupported semantics, missing mappings, or unresolved configuration remain.
   - Show source evidence and remediation actions in the UI.

10. **Verified ClientIntegration pilot**
	- Start with a small real map and exact schemas using synthetic input and local output.
	- Compare Mulse output with BizTalk golden output, including namespaces, repetition, empty values, and failures.
	- Expand to a pipeline and then an orchestration only after map fidelity is demonstrated.

## Testing strategy

- Golden map fixtures for direct links, namespaces, repetitions, common functoids, C# scripts, and unsupported constructs.
- Pipeline fixtures for context, promotions, dynamic maps, HL7, flat files, and multipart messages.
- Orchestration fixtures for ordering, branch effects, loops, correlation, waits, exceptions, and message construction.
- Binding fixtures for transport, filters, retries, and request/response behavior.
- End-to-end tests for import -> Mapping Designer edit -> synthetic execution -> output comparison.
- UI tests proving every supported module and mapping operation is available to scratch-built workflows as well as imported workflows.

## Implementation status (baseline updated 2026-10-30; later increments above)

**Overall: in progress, not fully implemented.** Completion below refers only to the explicitly listed increment, not to BizTalk-equivalent execution.

| Workstream | Status | Current evidence / remaining work |
|---|---|---|
| Canonical migration model and diagnostics | Report and scalar XML mapping increments verified; workstream partial | Versioned reports preserve source provenance, statuses, diagnostics, remediation and warnings through save/reopen, copies and backups. A versioned editable scalar XML mapping model now persists in render-node settings. Exact imported artifact ownership, confidence evidence and authoritative/live readiness remain pending. |
| Project and dependency discovery | Path, ODX owner-selection, workspace-map and schema-source evidence increments verified; workstream partial | Full-path identity, explicit paths, conservative HintPath inference, cycles and colliding draft IDs are handled. Reports index separate/unreferenced map projects and case-sensitive schema class candidates from explicit Namespace/TypeName metadata or labeled literal naming conventions. Ambiguous/missing/incomplete source evidence stays explicit. Evaluated MSBuild/deployed identities, out-of-scope discovery, custom-project dependency chains, exact reference-path assertions and proven policy/map selection remain pending. |
| Mulse message abstractions | Pending | Body/parts/context/promotions/correlation model still to be designed and implemented. |
| Script and custom-code modules | Bounded script-evidence inventory verified; runtime translation pending | Reports retain script language, owning functoid ID, source line, size, hash and textual BizTalk API hints, not script bodies. This is not a portability/safety classification or script execution. Existing generated stubs are not completed translations. |
| Mapping Designer and map translation | Schema-browser, scalar .btm proposal, missing-value, XSD-validation and ordered string-operation increments verified; workstream partial | Scratch and imported drafts share XSD upload/paste, scalar field selection, explicit proposal application, persisted source-root/schema contracts, Error/Omit/Default policies and five explicit string operations. Preview and actual render share validation/runtime behavior. Source-schema file candidates are visible in migration reports. Repetitions, arbitrary conditions/functions, functoids/scripts, evaluated/deployed schema ownership, automatic orchestration wiring and trusted output parity remain pending. |
| Pipeline translation | Bounded source inventory and fail-explicit scaffold increments verified; behavior translation pending | Reports retain stage/component order, category, class/version, source lines and property names only. Candidate downloads include compileable pipeline stubs that fail explicitly and are not wired automatically. Component configuration, context effects and runtime behavior remain untranslated. |
| Orchestration translation | Source-evidence and fail-explicit scaffold increments verified; translation partial | Persisted hierarchical designer inventory and coded behavior blockers now include real While shapes, BRE calls, assignments, ports, failures and waits. New generated stubs compile against the SDK and fail explicitly until implemented. Loops, waits, correlations, transactions, exceptions, and complete orchestration semantics still require translation. |
| Bindings and routing | Pending beyond existing heuristics | Exact port/subscription/artifact relationships and transport fidelity remain pending. |
| Readiness gates | Fail-closed increment verified; verified approval pending | Flows carrying migration reports cannot be enabled or run through UI/API/runtime, schedules, push registration, or processing retries. Saved provenance cannot be replaced by flow updates. Disabled editing, duplication and terminal source acknowledgements remain available. No manual override or verified approval/revalidation path exists yet; legacy flows without metadata need re-import. |
| Verified ClientIntegration pilot | Source/import assessment verified; executable parity pending | LegacyBillingProcess now analyzes from its ODX through its exact owning project, with three Billing candidates and specific missing behavior identified. No BizTalk golden-output comparison or production execution has been performed. See LegacyBillingProcess-Migration-Guide.md. |

### Completed increments: dependencies and migration reports

- Projects are identified by full path, with explicit project references, conservative HintPath inference, cycle handling, collision-safe draft IDs and diagnostics for ambiguous or unevaluated references. Import UI exposes dependency evidence. Evaluated/deployed identity remains unproven.
- Versioned migration reports preserve source provenance, artifact statuses, blocking diagnostics and remediation across UI/API, saves, copies, reload and backup. Reports are import-time snapshots, not live approval; stubs and unwired mappings are not completed translations.
- Earlier checks passed 53 dependency and 154 report-related tests and solution builds. Read-only ClientIntegration analysis found 52 BizTalk projects, 17 custom assemblies and 53 disabled candidates; 126 references were unresolved and 441 external to the analyzed workspace. These are inventory counts, not readiness or behavioral evidence.

### Completed increment: fail-closed migration readiness

- Report-bearing imports cannot be enabled or run through UI/API, scheduled/push execution or processing retries; provenance is protected. Disabled drafts remain editable and copyable. Configuration changes or report statuses do not grant approval; there is no manual override or verified approval path yet.
- Existing terminal source acknowledgements can complete without replay, but already-running executions are not cancelled. The gate is a workflow safeguard, not an authorization boundary; legacy imports without metadata need reanalysis/re-import.
- Earlier verification: 215 targeted tests and solution build passed, including disabled editing, retry retention, source acknowledgements and scratch-flow compatibility. No real BizTalk workflow was executed.

### Completed increment: persisted scalar XML Mapping Designer

- Node-owned `mappingJson` models scalar paths, namespaces and constants; `xml-mapping-render` generates XSLT and fails explicitly for unsupported cardinality or invalid mappings. The designer edits and saves the model for scratch and imported drafts; preview uses the same runtime without source fetch or delivery. Preview samples are not saved. Limits, unsafe XML/XSLT restrictions and validation apply to both preview and execution.
- Editing or previewing does not wire an imported map or approve execution. Repeating records, general functoids and business-map parity remain open. Earlier verification: 287 related tests and solution build passed using synthetic fixtures; UI tests covered component callbacks, not browser gestures.

### Completed increments: orchestration source evidence, ODX entry point and fail-explicit scaffolds

- Accept an `.odx` source path when exactly one sibling `.btproj` explicitly includes that full path as an XLang item. Analyze its complete owning project, preserving shared artifacts and sibling candidates. Reject missing/ambiguous/unreadable ownership explicitly; linked/nested files still require selecting their owning project/solution. Import UI explains the contract.
- Persist an optional orchestration inventory on each migration artifact: all designer shape types/counts (including unknown types), stable document-order IDs, parent IDs, original source lines, names and selected type/port/message/policy references. This is designer hierarchy, not a reconstructed executable graph. The original XML expressions are not executed or copied into this inventory.
- Add blocking diagnostic categories for expressions/message assignments and dynamic transforms, BRE policies, loops, ports/child calls/request-reply, failure/transaction scopes, waits and correlation. Counts are evidence of constructs requiring review, not proof they are active at runtime. Unreadable/invalid/empty/oversized designer sections produce `BT-ODX-NOT-ANALYZED`; DTDs and external XML resolution are prohibited, with an 8,000,000-character source limit.
- Recognize BizTalk's `While` shape in control-flow summaries and scaffold generation as well as `Loop`. This fixes a concrete coverage gap exposed by LegacyBillingProcess's six While loops.
- Show this inventory under **Migration report > Orchestration > Orchestration source inventory**, both on import candidates and saved/reopened drafts. Reports remain import-time snapshots; reanalysis does not overwrite immutable saved provenance. Scratch-built flows retain the same existing native modules and mapping tools; no new runtime language or imported-only execution tool is introduced.
- Newly downloaded orchestration stubs use the actual SDK namespaces and `AugmentAsync` member, label themselves unimplemented, check cancellation and throw `NotSupportedException` instead of silently returning unchanged input. Existing downloaded files are not changed. Compiling/registering/implementing a stub does not lift the import gate. Import candidate, download API and canvas guidance reflect this restriction.

### Verification results: orchestration increments and Billing assessment

It records owning project/path, schema references, direct links, constants, unsupported links, functoid FIDs, and a conservative limitation/status. UI labels this as an inventory only; it does not assert policy selection or install a map. **15 migration-report tests passed**, covering separate referenced and unreferenced project provenance, report persistence, UI rendering, and the fail-closed gate.
- The portable regression suite covers source lines/hierarchy, namespace-prefix variations, unknown shapes, six blocker categories, malformed/DTD/empty/oversized XML, split-candidate isolation and exact/missing/ambiguous/unreadable ODX ownership. Existing report tests now include orchestration inventory through disk reload, API/client mappings, legacy updates, duplication, designer create/update/reopen and HTML-safe component rendering.
- A dedicated test builds the actual generated C# against Mulse.Modules with implicit/global usings disabled, then loads and invokes it to verify explicit failure and cancellation. The isolated test project has no package references and is cleaned up.
- **27 new portable cases; 314 related tests passed, zero failures/skips. Full solution build succeeded.** CS8785 was treated as an error during test compilation, not suppressed. `git diff --check` found no whitespace errors (only the existing Designer.razor line-ending advisory). Visual Studio file-error inspection was unavailable; actual compilation/tests provided validation. UI coverage is component rendering/callbacks, not a browser gesture test.
- Local-only import verification used the actual `LegacyBillingProcess.odx` plus the `Example.Legacy.Interfaces` source root: **19 BizTalk projects, 17 custom projects, 20 candidates**, including **three distinct Billing candidates**. LegacyBillingProcess's **574 designer elements** include **6 While loops, 1 CallRules, 25 sends, 63 message assignments and 48 variable assignments**. The report retains the original source hierarchy and all six behavior blocker categories.
- This check analyzed files only: no BizTalk code, business map, script or production endpoint was executed. Its temporary repository test driver was removed; sanitized results remain in session artifacts. The broader ClientIntegration root analyzed in earlier increments contains more projects than this narrower source root.
- **Completion is still blocked by product implementation and external evidence, not just secrets.** Native message/context/multipart semantics, faithful maps/scripts/pipelines/control flow, exact routing and verified revalidation remain unfinished. Deployed BRE policy/version/vocabularies, actual Billing bindings/subscriptions/environment contracts, expected outputs and BizTalk-team acceptance must be supplied before executable parity can be demonstrated. Do not mark the plan complete or remove migration metadata to make the draft runnable.
- The workspace map index is only an inventory. It does not determine which maps `Billing Processing Policy` chooses; the deployed policy/vocabulary export and BizTalk-owner confirmation are still required.
- See LegacyBillingProcess-Migration-Guide.md (not included) for the source-backed dependency/behavior assessment, currently available UI steps, required implementation sequence, acceptance fixtures and cutover/rollback prerequisites.

### Completed increments: schema trees, native map proposals and version-2 validation

Historical note: the native proposal UI and API described in this increment have since been retired. Use the shared structured XML map editor for BizTalk proposals; the internal legacy converter remains a fallback. Schema inspection remains available in the legacy editor.

- **UI parity (historical):** every native map editor exposed **XSD schema trees and BizTalk map import**. Paste schemas or upload multiple `.xsd` files; inspect source/target namespaces, roots, named scalar paths, cardinality and unsupported shapes. Select scalar fields to add editable links. This works in scratch workflows and disabled imported drafts, not only the import panel.
Direct scalar links, constants and **repeating record links** (see the repeats increment below) are supported; optional sources feeding required targets are allowed with an explicit Omit mapping and a review warning. Unsupported constructs/settings, unresolved/ambiguous paths, functoids/scripts, record-to-scalar links, repeating-to-non-repeating links, target choices/optional records without a record link/defaults/nil semantics and other unsupported shapes reject the entire proposal with an error. No ignored script or partial result is labeled complete.
- Show editable JSON, generated XSLT and review warnings before the separate **Replace this node's mapping with proposal** action. Analysis/conversion alone never changes the node. Save/reopen retains the source-root assertion and exact XSD texts. Invalid proposals preserve existing mappings/provenance; stale asynchronous results are discarded after input edits.
- **Version 2:** Error retains the old exactly-one scalar requirement; Omit suppresses an absent field; Default supplies an explicit literal only when absent. Present empty values remain empty. Repeated/complex values still fail. These are presence-based conditions, not arbitrary business expressions or record loops. Version-1 definitions keep their original strict semantics.
- **Persisted XSD validation:** proposals embed the supplied schemas and selected source root, including for constant-only maps. The same engine validates source XML before mapping and target XML before returning output in preview and real renders. Manual maps can explicitly attach compiled XSD sets using **Use supplied XSDs for runtime validation**, or explicitly remove that validation. Merely inspecting/uploading schemas does not attach them. Source-root assertions are visible/editable in the node UI.
- XSD processing never fetches external files/URLs. Imports must resolve from supplied documents; includes/redefine are rejected. DTDs and external XML/XSLT resolution remain prohibited. Schema sets allow 1-16 documents and at most 1,000,000 total characters; inspection is bounded to 16,384 nodes, 32 levels and 32 namespace URIs. The existing 262,144-character mapping JSON cap also applies to embedded schemas, so an oversized proposal fails explicitly.
- **Script evidence:** persist up to 128 script details per map, with total/omitted counts, source lines, raw language, owning FID where present, character count, SHA-256 and textual BizTalk API-reference hints. Reports show these as untranslated evidence, never script bodies or executable/safety-approved code. Script-only maps remain blocking even if they have no FID or starter XSLT.

### Completed increment: repeating records in native maps

- **Engine/model:** `XmlMappingDefinition.Repeats` (version 2) are `xsl:for-each` scopes: each repeat has a source record path and a target record path. Fields below a repeat's source must target below its target; nested repeats must nest on both sides; outer-record fields stay readable inside inner repeats. A repeat target with no mapped fields, duplicate repeats, attribute repeats and unknown targets are rejected. Records marked `xsi:nil` and nil scalars fail explicitly. Limits: 512 fields, 256 repeats, 1 MiB mapping JSON (real BizTalk base schemas are large).
- **Validation flags:** `ValidateSource`/`ValidateTarget` (default true) switch run-time XSD validation of input/output independently while keeping the schemas stored and compile-checked. The `.btm` converter sets both to false because BizTalk maps do not XSD-validate and real messages can violate their schemas; turn them on in **Map settings** to fail closed on schema-invalid data.
- **Converter:** resolves links first, then classifies them: record links become repeats; a scalar link between two self-repeating elements becomes a repeat plus a field; every repeating ancestor of a linked source needs an enclosing record link; required targets must be produced; optional records need a record link; output follows target schema order. Only `UseXSLTransform` Undefined/No and `PreserveSequenceOrder=No` are accepted.
- **Run-time rule inferred from a real case:** a link from a schema-required source whose element is absent produced an empty target element in BizTalk's real output, so the converter emits `MissingValueBehavior=Default` with an empty default for such fields; optional sources emit only when present. This is observed from one case, so the import warning tells reviewers to confirm it per field (it is editable in the UI).
- **UI:** the XML mapping editor has a **Repeating records** section (list, add, remove, edit source/target paths), two validation checkboxes and the 512-field cap. Dragging record-to-record connections in the visual designer is not yet available; use the list.
- **Verification:** the real TestOneTwoSingleOutMap (129 links, 96 mapped fields, no functoids) converts and, run against a real BizTalk input exported by the owner, reproduces BizTalk's real output semantically (only prefixes/indentation/BOM differ). The sample messages contain patient-like data and are not stored in the repository; the repository tests use synthetic schemas. 1,717 service tests pass and the solution builds.

### Completed increment: map choices derived from policy exports

- **Source of the values:** the `MapName`/`HeaderMapName`/`PreprocessingMapName`/`TrailerMapName` string constants set by rules in the exported `rules.xml` (raw BRL scan, independent of whether a policy converts to a native proposal; honors the selected native policy versions). Each value is an assembly-qualified type name and stays the exact `Value` of a `render-dispatch` case.
- **Matching:** the type name (ordinal) and assembly simple name (case-insensitive) are matched against `Map` items in the analyzed `.btproj` files (namespace/type from item metadata, assembly from `AssemblyName`). Version and public key cannot be verified from source and are ignored. Two projects declaring the same class are `AmbiguousMap`.
- **Conversion:** the map's source/target schema references must resolve. Supported grid maps are converted to `structured-xml-map-render` mapping and shape settings using the existing native conversion as an intermediate; unsupported shared conversions are reported as `ConversionFailed` with no fallback choice. XSLT scripting functoids that build whole target records are not converted: filling a scalar stub cannot recreate the omitted record, so they require a manually rebuilt shared map and explicit choice. Scalar scripting functoids remain editable stubs. Custom stylesheets remain XSLT choices. Grid-map choices do not embed schemas and leave validation off, retaining the source-root assertion. Up to 128 cases / 256 KiB are allowed; stored map and shape references permit more cases than inline definitions.
- **Statuses (per value, shown in the UI):** `Converted`, `ConvertedWithStubs`, `ExplicitChoice` (manual choice always wins and is kept byte for byte), `NoMatchingMap`, `AmbiguousMap`, `SchemaUnresolved`, `ConversionFailed`, `CapExceeded`. Unconverted values get no case and fail closed at run time (unknown value). Derived choices are not verified equivalents of the BizTalk maps.
- **UI:** import-panel checkbox (on by default when native generation and rule exports are selected), a result table, and a button that copies the converted choices into the editable choices.
- **Real Billing measurement (rules.xml + the whole Interfaces repo as source):** 93 distinct values: 2 converted, 12 no matching map (including one value that is a typo in the export, "Set Map Name Shs.…ODataTestingMap"), 39 functoid maps, 40 schemas unresolved or importing outside the allowed relative imports. The 52 map blockers in 9 flows disappear, but only 2 of 93 map values have a native choice: the others fail closed at run time. Next steps for this gap: functoid translation in the map converter, and resolving the BTAHL7Schemas / other-solution schemas.

### Completed increment: native map functoids (expression engine)

- **Engine:** a mapping field may carry an `Expression` (version 2; mutually exclusive with `SourcePath`/`Constant`/`DefaultValue`): a tree of source paths, constants and catalog functions (max depth 16, 128 nodes, 4,096-character constants). The functions run in an XSLT extension object whose bodies are ports of the helper C# that BizTalk compiled into the repo's `*.btm.cs` files. The target is always emitted, like a BizTalk functoid output; a missing source reads as empty text. The generated XSLT needs the extension object at run time and is not standalone.
- **Verified catalog (FID -> function):** 102 StringLeft, 104 StringRight, 105 StringSize, 107 StringConcat, 110 StringUpperCase, 112 MathInt (floor), 121 MathDivide, 123 DateCurrentDate, 125 DateCurrentDateTime, 311 LogicalGt, 315 LogicalEq, 316 LogicalNe, 321 LogicalAnd, 701 LogicalExistence. Comparisons are numeric when both sides parse, otherwise ordinal; date functions use the host's local time; logical results are the text true/false. Each was verified against compiled XSLT/helper bodies, not documentation.
Connected scripting functoids (FID 260) were **not auto-translated** at this point (superseded: they now import as stubs, see the next increment). Unconnected functoids are ignored with a warning, and inline-XSLT scripts are always rejected.
- **UI:** the Mapping Designer field editor has a third value kind, "Formula (functions)", with a text formula such as `StringConcat(/a/b, '-', StringUpperCase(/a/c))`, parse errors with positions, a function list tooltip, and formula-aware lines and titles in the visual designer. A test keeps the UI function table identical to the engine catalog.
- **Measured over all 292 repo `.btm` files:** 236 have functoids; 1,882 functoids are connected and 54 are not (52 are default FID 260 stubs). Only 2 maps use supported FIDs alone. Maps blocked per unsupported FID: 260 scripts 220, 374 74, 424 28, 474 26, 375 26, 802 11, 322 8, 111/120 7 each. The next big gaps are therefore scripting functoids (needs a per-script native replacement or configured helper) and identifying FIDs 374/375/424/474 (needs `Microsoft.BizTalk.BaseFunctoids.dll` or sample input/output pairs). Value Mapping, looping and cumulative functoids are out of scope.
- **Verification:** 67 engine tests, 21 converter tests, 27 UI tests; 1,837 service tests passed and the solution built. Billing map-choice conversion was not re-run against the owner's rule export.

### Completed increment: Compatibility Pack mapping contract and scripting-functoid stubs (custom functions)

- **Compatibility Pack:** the mapping contract, function catalog (`XmlMappingFunctionCatalog`: arity, FID, summary, limits) and the built-in functoid functions now live in `Mulse.CompatibilityPack` (`Mulse.CompatibilityPack.Mapping`). New built-ins: NewGuid, DateNow, DateReformat, DateValid, Conditional, LogicalOr, LogicalNot, StringLowerCase, StringTrim, StringReplace, StringSubstring, StringContains (these cover the most common script bodies: birth-date formatting/validation, GUID, empty string, status switches).
- **Custom functions:** a version-2 mapping may declare named functions with parameters, a description, the original source (reference only, never run), usages and an optional `Body` formula that reads its parameters as `$name`. Bodies cannot read the message; cycles, duplicate/built-in names and size growth (512 nodes, depth 64 after expansion) are rejected. A function without a Body is a **stub**: a map that calls a stub fails closed when the engine is built (`allowStubs` exists only for conversion/analysis). An unused stub is harmless.
- **Converter:** every connected scripting functoid (FID 260, C#) becomes a stub custom function plus a `Custom` call node. The stub description carries the signature, return type, per-input description of the first use, detected behavior hints (date formats, case labels, native-function equivalents) and usages ("feeds <target>"). Identical scripts share one stub; same-named different scripts are suffixed; unreadable or built-in-colliding names become `Script_<id>`; oversized code is truncated with a marker. Inline-XSLT scripts are still rejected; unconnected scripts are still ignored with a warning. Derived map choices whose map has stubs are reported as `ConvertedWithStubs` and fail closed at run time.
- **UI:** the Mapping Designer has a Custom functions section (stub/implemented badge, description, parameters, original source, usages, formula body, add/remove/clear) and an AI workflow that needs no integration: **copy the generated prompt** (documentation only, no message data) into Copilot/ChatGPT, **paste the reply** and apply it; the reply is parsed (fences/prefixes tolerated, `CANNOT_EXPRESS` honored) and validated before it is accepted. The import proposal and the derived-choices table list pending stubs. **Direct AI-agent connection is not implemented** (no AI client exists in the repo); it is a follow-up that can reuse `XmlCustomFunctions.BuildPrompt`/`ExtractFormula`.
- **Known semantic deviations:** `DateReformat` returns empty text on a parse failure (the original `FormatBirthDate` returned `0001-01-01T00:00:00`); custom-function inlining evaluates an argument at each parameter read, so a `NewGuid` argument differs per read; `DateNow` uses host local time. AI-produced formulas are unverified: compare against trusted BizTalk output before enabling a flow.
- **Verification:** 1,900 service tests passed (engine custom-function tests, converter stub tests, UI model/editor tests, deriver status test) and the solution built. Synthetic scripts only; no exported data is stored.

### Verification results: schema/map/script increments

- **542 Service.Tests cases passed, zero failures/skips.** Coverage includes real HTTP/client errors, schema cardinality/namespaces/import restrictions, all-or-nothing proposals, omission/default semantics, runtime input/output datatype/structure validation, constant-only source-root assertions, unsupported nil handling, real render failures, UI proposal application, save/reopen, retained schemas and preserved migration provenance. UI tests use component rendering/callbacks, not browser file-picker/drag gestures.
- Read-only local verification inspected **all seven PartnerMaps `.btm` files** and found **four script bodies**. The trailer constant map produced a native proposal with explicitly identified source/target XSDs. Five other maps were rejected for functoid constructs; the filename-only check could not locate the header target (the subsequent metadata increment below does). Filename matching used by the temporary check is not a production schema resolver or proof of policy association. The temporary test driver was removed; sanitized results are in session artifacts.
- No BizTalk assembly, extracted script, business map or production endpoint was executed. A generated proposal is not a golden-output comparison or an execution approval. Billing remains blocked.

### Completed increment: schema class/source evidence

- Match original map schema class references case-sensitively against explicit project `Schema` Namespace/TypeName metadata, or labeled literal RootNamespace/relative-path conventions. Persist candidate project/file paths, class name, method, project line and file-presence evidence beside each source/target reference. No filename-only fallback, assembly loading, XSD-body loading or automatic map wiring is introduced.
- **Migration report > Maps found in analyzed source** exposes both endpoint candidates and catalog warnings. Outcomes distinguish SourceCandidate, Ambiguous, MissingSource, Unresolved and IncompleteCatalog. Conditional/dynamic/target-generated items, unevaluated item defaults, unsupported names, read failures and truncation cannot silently establish uniqueness. Inspection is capped at 4,096 declarations, 32 saved candidates per reference and 32 shared warning details; counts/omissions remain visible. Project/map file reads are bounded before parsing, including files that grow after opening.
- Fresh local analysis found **nine workspace maps**, including the seven PartnerMaps candidates. The header target `BTAHL7Schemas.MSH_25_GLO_DEF` has an explicit Namespace/TypeName match in `Example.Legacy.Interfaces.Common.HL7Schemas\2.X\MSH_25_GLO_DEF.xsd`. This resolves the earlier filename-only lookup failure at the source-metadata level, not deployed identity or script translation.
- The trailer's `TestSchema.xsd` and `TstTrailerSchema.xsd` exist on disk, but the checked-in Custom `Schemas.btproj` declares only two PropertySchemas entries and no PartnerSchemas entries. Their class ownership therefore remains Unresolved. Explicitly supplied XSDs can still generate a review proposal; file presence does not prove a built/deployed type. No external source project was edited.
- **563 Service.Tests cases passed, zero failures/skips.** Added coverage includes metadata overrides, conventions, exact-case matching, ambiguity/caps, missing and orphan files, conditional/dynamic/default/target branches, truncation, report/UI round trips, explicit schema attachment/removal, bounded reads and the exact 32-level tree threshold. A separate local-only ownership check passed; its temporary driver was removed. Source reports are import-time snapshots: reanalyze to inspect fresh evidence; saving an old draft does not recompute it.
- Full solution build succeeded. An explicit test-project rebuild with **CS8785 treated as an error** succeeded with **zero warnings/errors** (only the installed preview SDK notice). `git diff --check` found no whitespace errors; the existing Designer.razor LF/CRLF advisory remains. Visual Studio file-error inspection was unavailable, so actual builds/tests supplied validation. No dependency installs or external source edits were needed.

### Completed increments: pipeline evidence, pipeline scaffolds and native string operations

- **Pipeline evidence:** parse bounded `.btp` XML instead of searching raw text for direction GUIDs. Reports retain declared stage/component order, category IDs, class/version, original source lines and property names, never property values, descriptions or cached display metadata. Known categories label receive/send stages; unknown/mixed categories, malformed/unreadable XML, misplaced constructs and ambiguous/complex identity metadata remain explicit blockers. Caps are 64 saved stages, 256 components, 64 property names per component and 512 characters per identity/name, with total/omitted counts and blocking truncation diagnostics. DTDs/external resolution are prohibited.
- **UI/manual workflow:** fresh import candidates and saved drafts expose **Migration report > Pipeline source inventory**. Inspect original configuration securely; inventory does not configure or execute components. Parsed categories also drive receive/send project counts, so property/description GUIDs cannot spoof direction. Pipelines retain Unsupported status and `BT-PIPELINE-UNTRANSLATED`.
- **Pipeline starter modules:** the existing single-file and ZIP download controls now include one deterministic, uniquely named C# placeholder per local/referenced pipeline. It contains bounded names-only stage/component evidence, compiles against the actual Mulse SDK without implicit usings, honors cancellation and throws `NotSupportedException`. It is not automatically installed or wired. Developers must choose the correct native parse/augment/render stages and implement every component/configuration/context effect; an augment-shaped placeholder is not pipeline equivalence. Malformed sources still produce a fail-explicit placeholder plus blocking report evidence. Typed UI requests now omit absent optional scopes instead of overwriting server collection defaults with JSON null.
- **Native string operations:** each scalar field or constant exposes ordered Add/Edit/Move up/Move down/Remove controls in Mapping Designer. Adding an operation upgrades the saved definition to version 2. Supported operations are NormalizeWhitespace (only XML whitespace), UppercaseAscii, LowercaseAscii, Prefix and Suffix. ASCII case conversion deliberately leaves non-ASCII letters unchanged; prefix/suffix arguments are literal text, never executable XPath. Operations run after source/constant/default selection; missing Omit assignments stay absent. Maximum 16 operations per field and 4,096 characters per prefix/suffix argument. Null/unknown/oversized definitions fail explicitly. Version-1 definitions without operations retain their previous behavior. This is explicit native authoring, not automatic functoid translation.
- **Read-only ClientIntegration verification:** all **32 local `.btp` files** were readable: **16 Receive / 16 Send**, containing **63 components**, with no inventory diagnostics. `SendBTAHL7` retained PreAssemble / Assemble / Encode order, with HL7TypeCaster then the BTAHL7 assembler and an empty Encode stage. UTF-16 BOM/source lines were handled. These are workspace-wide source findings, not proof that Billing selects every pipeline or that deployed versions/configuration agree. Sanitized names-only results are retained in a session artifact; the temporary local verification driver was removed. No BizTalk component, script, production endpoint or business map was executed.
- **Verification:** 604 portable Service.Tests cases pass with zero failures/skips. New checks cover saved report/disk/UI round trips, exact caps and omissions, malformed inputs, metadata escaping/value exclusion, string semantics/order/absence/cardinality, UI editing/save/reopen/provenance, real HTTP preview and single/ZIP downloads, deterministic same-name pipeline identities, generated SDK compilation, cancellation and fail-explicit execution. Schema attach/remove retains operations. The rendered import panel exposes download buttons and non-approval warnings.
- **Final build checks:** full solution build succeeded. An explicit test-project rebuild with CS8785 treated as an error produced zero warnings/errors; only the installed preview SDK notice appeared. The complete 604-test suite passed after that rebuild. `git diff --check` found no whitespace errors; the existing Designer.razor LF/CRLF advisory remains. Visual Studio file-error inspection was unavailable/stale, so actual compiler/test results supplied verification. No dependencies were installed and no external source files were changed.

### Completed increments: visual mapping and builder

- Scratch flows and imported drafts share the tabbed Flow/Mapping builder and persisted scalar mapping editor. Schema trees, click/keyboard connections, constants and ordered operations edit the same `mappingJson`; schemas can be inspected separately from runtime validation. Root, namespace, cardinality and overlap guards remain explicit. Repeated records and functoid inference remain unsupported.
- Tabs preserve transient editor state; contextual help and collapsible settings keep errors and migration blockers visible. Component tests cover editing, persistence and navigation; browser layout, file-picker, hover and keyboard-focus acceptance remain open. Prior verification: 612 service tests passed and UI build succeeded.

### Known limits / next increments

1. Build verified translation evidence and explicit revalidation tied to the saved definition before introducing any approval path. There is deliberately no manual acceptance override in this increment. Exact artifact ownership and confidence evidence remain pending.
2. The gate applies to flows carrying migration metadata. Historical imports without it, manually copied definitions submitted as new scratch flows, or direct workspace/backup edits removing provenance cannot be identified automatically; reanalyze/re-import historical drafts. This is a workflow safety policy, not an authorization boundary against workspace editors.
3. Extend literal schema-source evidence to evaluated build/deployed identities and resolve missing project declarations, then wire only proven map/orchestration relationships. Explicit Namespace/TypeName evidence, supplied-schema trees, visual scalar connections and conservative scalar proposals now exist; automatic authoritative ownership/wiring does not. Add explicit record repetition/cardinality and broader conditions/functions beyond presence/defaults and the five supported string operations; compare all selected imported outputs against trusted golden samples.
4. Extend discovery/resolution to projects outside the supplied scopes, C# project dependency chains, MSBuild property/configuration evaluation, shared/deployment output directories and persisted exact reference-path assertions. HintPath ownership remains a labeled inference, not proof of assembly equivalence.
5. Resolve map/schema/pipeline ownership per orchestration and exact binding/port relationships. Path-aware dependency inventory does not eliminate existing project-wide artifact heuristics.
6. Add message/context abstractions and approved script translation/runtime; metadata hashes and textual hints do not establish portability. Whole-pipeline fail-explicit starters now exist; extend scaffolding to remaining custom/script behavior, then implement actual pipeline/binding/orchestration translation in the planned order.
7. Complete a small local synthetic-input/golden-output ClientIntegration pilot before claiming functional migration fidelity. Product work in items 1 and 3-6 can still progress without team input; deployed policy/binding/reference evidence and owner-approved golden outputs cannot be invented.

Record each subsequent increment here with its scope, UI/manual-workflow entry points, verification results, and remaining gaps. Do not mark an entire workstream complete based only on scaffolding or a successful build.
