# Mapping runtime todo

This backlog covers runtime execution and safe synthetic evaluation behind the Mapping UI. The product goal is an editable, format-agnostic mapping tool for every mapping entry point, primed from applicable source/target structures and XSDs, example XML/JSON, upstream flow structure, or existing mapping/XSLT source with representative input/output. Work proceeds in two passes: first shared artifact intake with explicit provenance and no implicit edits; then native-backed editing and runtime verification through each mapping owner's adapter. Each owner must retain its native source and runtime semantics; XSDs apply to their corresponding XML end, while examples alone remain hints. The [mapping round-trip roadmap](mapping-round-trip-todo.md) is the centralized, ordered list for cross-owner editing and structural XSLT work; update it alongside relevant runtime items. This backlog retains runtime detail separately from [Mapping UI tasks](ui-todo.md): adding a UI control does not establish runtime semantics, and a successful fixture does not establish production equivalence.

## Current runtime baseline

The items below are existing behavior, not proposed work:

- [x] Parsed-data mappings execute with JSON/XML/text normalization, nested object/array templates, conditions, missing-value policies and ordered transform chains. Limits and validation live in `Mulse.Modules/Mapping/ParsedDataMapping.cs`.
- [x] Native XML mappings execute through the XML mapping engine, with optional explicitly attached validation schemas. XSD inspection/inference does not attach runtime validation implicitly.
- [x] The multi-source join runtime executes `Inner`, `Left`, `Right` and `Full` joins with `FanOut` or `Nested` output. Row sets come from `sourceId`-tagged payloads; arrays contribute their elements as rows. Empty join keys mean cross join; absent/null keys do not match. See `Mulse.Modules/Workflow/MultiSourceJoinMapAugmentModule.cs`.
- [x] Renderer dispatch executes exact, case-sensitive choices and supports `PerPayload` and current-batch `PerSelection` grouping. It does not collect messages across runs. See `Mulse.Modules/BuiltIn/Render/RenderDispatchModule.cs`.
- [x] Ordered render pipelines pass the entire output batch through stages in order. Runtime pipeline composition is broader than isolated preview allowlists. See `Mulse.Modules/BuiltIn/Render/RenderPipelineModule.cs`.
- [x] XML mapping, inline XSLT 1.0 and limited ordered XML/XSLT pipeline previews exist. The isolated XSLT preview has cooperative step/depth/time/output bounds, not process isolation; plugin renderers are not executed. See `Service/Mapping/XmlMapWorkspacePreview.cs` and `Service/Endpoints/DesignerEndpoints.cs`.

## Prioritized runtime work

### P0 — Isolated, backend-faithful preview scenarios

- [x] Define a versioned synthetic-preview scenario contract for one named, transient input batch, selected backend identity, inline settings, optional expected output and explicit execution mode. Keep scenario data transient; do not create or save a flow.
- [x] Add join-preview execution using the real join module and supplied left/right payloads tagged with the configured `sourceId`. Return actual output records and bounded diagnostics for input counts, matched pairs, unmatched rows and output cardinality; never approximate the join in UI code.
- [x] Cover join semantics in preview tests: all join kinds, both cardinalities, array payload row expansion, blank/`*` working-document chaining, composite keys, null/absent keys, duplicate matches, empty inputs and transform mappings with ordered inputs. Include invalid source IDs, invalid paths/settings, cancellation and output limits. An unknown source ID produces an empty row set, matching the runtime; a missing required right source fails.
- [x] Add renderer-dispatch scenario execution against an explicit synthetic current batch. Exercise missing/unknown selection failures, exact-case selection, `PerPayload` ordering and `PerSelection` first-seen group ordering. Report the selected renderer and grouping mode for each result; do not substitute a single selected choice for testing dispatch semantics.
- [x] Support multi-input XML map preview only through the actual ordered `xml-parts-render` plus map execution path. Preserve configured part order, root name/namespace, payload metadata behavior and downstream renderer inputs; do not infer named-message order or merge metadata.
- [x] Defer native named-message multi-input transform preview until an input contract specifies names, order, cardinality, output name and metadata. Unsupported backend identities fail closed; this does not implement native named-message preview.
- [ ] **Assigned to isolation work (`flow-isolation-clean`):** ensure preview never runs fetches, deliveries, external destinations, flow schedules, or unrelated augment steps, and returns no partial output after a failed stage or invocation. The preview orchestrator invokes only the selected join, allowed renderer dispatch, or allowed XML parts-to-map pipeline, and failure tests reject partial results. However, explicitly acknowledged trusted join transform plugins run in process and can perform arbitrary I/O. Keep this item open until those plugins are disabled or an enforced containment boundary prevents such effects and is verified by tests.

The [flow worker isolation roadmap](https://github.com/ga-lucas/MulseIntegration/blob/flow-isolation-clean/docs/flow-worker-isolation-plan.md) tracks mapping-transform preview as an unisolated execution surface. Its worker process boundary is for resilience, not a security sandbox: moving preview into that worker alone does not satisfy this P0 guarantee. Coordinate preview-specific restrictions, no ambient network/filesystem or credentials, fail-closed behavior, cancellation/termination and no-partial-result tests with that work; verify them after integration before checking this item off. This assignment does not change current execution or the separate P1 containment gates.

Runtime-preview output limits are checked after the selected backend returns, not before the backend materializes its results. Runtime XML/XSLT execution and trusted transforms are not process-isolated or subject to a hard timeout; the separate, restricted XML workspace preview has different cooperative bounds. Whole-scenario budgets and containment remain P1 work.

**Acceptance:** API/component integration tests exercise the production module implementation with synthetic payloads and assert the complete response shape, output order, metadata and failure behavior. A preview result is visibly identified as synthetic and is not an execution approval.

### P1 — Runtime preview allowlists, limits and diagnostics

- [ ] Make preview capability explicit per backend/module: previewable built-in, previewable trusted plugin, source-only/not previewable, and reason. Validate allowlists before invoking any transform or renderer.
  - [x] Publish `/api/flow-designer/maps/runtime-preview/capabilities` with backend/module classes, reasons and current preview limitations; retain fail-closed allowlist validation before invocation.
- [ ] Apply request, input count, per-payload bytes/chars, aggregate bytes/chars, output count/size, trace size, elapsed-time and cancellation budgets across the whole scenario and all stages. Reject excess before retaining unbounded data; return a clear limit diagnostic and no partial result.
  - [x] Enforce runtime-preview input/metadata bounds, 128 backend calls and 16,384 diagnostic-trace characters, a cooperative 15-second deadline, per-stage renderer output bounds, and join-only 10,000 rows/source, 100,000 comparisons, 64 outputs, 1,000,000 bytes/chars per output and 4,000,000 aggregate bytes/chars.
  - [ ] Apply an explicit endpoint request-body limit and ensure safe, bounded error details across backend failures; plugin allocations before returning are not contained by these in-process checks.
- [ ] Propagate cancellation through parsing, transforms, joins, renderer stages and comparison. Verify every supported module honors the token; identify non-cooperative calls rather than claiming the UI token is a hard timeout.
  - [x] Link external cancellation and the shared cooperative deadline through runtime preview; check cancellation while reading and comparing join rows and pass the token into renderer/transform invocations and expected-output comparison. Per-backend cooperation still requires verification.
- [ ] Return structured, bounded diagnostics with stage/module identity, source/target context when available, and safe error text. Do not serialize secrets, full settings, arbitrary exception internals, or unbounded input/output into logs.
  - [x] Bound the optional backend-call trace and avoid including payload bodies or settings in new preview diagnostics; sanitizing all exception details and adding broader stage/source context remain open.
- [x] Keep expected-output comparison backend-aware: JSON structural comparison, XML semantic comparison with documented namespace/order behavior, and no XML comparison for text/HTML. Include actual and expected format validation as explicit diagnostics.
- [x] Add parity tests proving preview output equals invoking the selected runtime backend on the same synthetic inputs for parsed-data, XML/XSLT, pipelines, dispatch and joins. Document preview-only differences rather than silently normalizing them.

### P1 — Strong containment for untrusted or expensive work

- [x] Decide whether preview may execute third-party parser/transform plugins. Until a contained worker exists, keep plugin execution disabled in preview or require explicit trusted-plugin acknowledgement and display the limitation.
- [x] Design an out-of-process preview worker with a narrow serialized request/response contract, process-level CPU/memory/time limits, cancellation/termination, bounded stdout/stderr and no inherited application credentials. The design below is not an implemented worker or sandbox.
- [ ] Deny network access and ambient filesystem access by default. If a format requires an asset such as an XSD, accept a bounded in-memory asset bundle with explicit resolution rules; reject traversal, external entities, includes/imports and undeclared assets.
- [ ] Test worker crash, timeout, cancellation, output flooding, malformed protocol messages, attempted network/file access and concurrent requests. Worker failures must not hang the host or return success-shaped partial results.
- [ ] Keep preview isolation independent from production runtime compatibility. A contained preview may intentionally reject a map that production can execute; show the exact rejection reason and leave saved source unchanged.

#### Proposed preview worker design (not implemented)

- **Admission and boundary:** Service supervises an opt-in, one-shot worker. Initially qualify only explicitly allowlisted built-in backends; validate backend identities, nested stages, inline settings and plugin policy both before launch and in the worker. Reject paths, config/secret references and unsupported operations. Worker mode fails closed if controls or launch are unavailable; never fall back to in-process execution. Apply qualification separately to each preview and inspection endpoint.
- **Protocol:** use dedicated anonymous pipes and versioned, length-prefixed UTF-8 JSON. The host chooses the executable and policy. A bounded request contains an operation, allowlisted backend, inline settings, synthetic inputs and optional expected fixtures. One terminal response contains either complete ordered outputs with bounded diagnostics or a categorized error with no output. Reject unknown versions or fields, duplicate properties, malformed encoding, excessive nesting, oversized frames and correlation-ID mismatches; bound encoded and decoded sizes before allocation. Publish success only after validating the complete response, EOF, clean exit and absence of cancellation or limit failure.
- **Supervision:** apply finite operator-owned wall-time, process-tree CPU and memory, process-count, concurrency, queue-depth, IPC, stdout and stderr budgets. Drain both standard streams concurrently with fixed caps; overflow terminates the worker tree and fails the request. Cancellation or deadline requests cooperative stop, then after a short bounded grace period forcibly terminates and reaps the tree. Discard partial and late results; do not retry automatically. Keep payloads, settings and secrets out of normal logs.
- **Windows:** create the process suspended, assign it to a new Job Object before resuming, and verify kill-on-job-close, no breakaway, job-wide memory and process limits and CPU-rate controls. Monitor aggregate job user and kernel CPU against a finite budget; rate throttling alone is not a CPU-time budget. Fail closed if assignment, accounting or effective-limit verification fails.
- **Linux:** require a delegated cgroup v2 with verified CPU, memory and process controllers. Set and verify `cpu.max`, `memory.max`, swap policy and `pids.max`; place the worker in the cgroup before it can execute or spawn children. Monitor aggregate `cpu.stat` for the CPU-time budget, allowing documented polling overshoot; use `cgroup.kill`, wait for the subtree to empty and remove it. Arrange and test independent host-death cleanup; cgroups alone do not provide it. Missing delegation or monitoring makes worker mode unavailable.
- **Credentials and security:** construct a minimal allowlisted environment and inherit only required pipes and standard-stream handles. Do not pass Service credentials, config values or secret references or initialize its credential providers. This prevents intentional inheritance, not access to same-user profiles, mounted files, networks or identity endpoints. A Job Object or cgroup is not a sandbox. Keep untrusted plugins disabled until a separately designed and verified security boundary exists; process isolation alone does not close the P0 guarantee.
- **Release gates:** test parity and intentional rejections, failed launch and missing controls, CPU/memory/process exhaustion, host death, cancellation and timeout races, malformed/extra/truncated frames, floods, crashes after partial output and concurrency. Verify bounded cleanup, no host hang, no partial success and no inherited credential sentinels. Qualify actual Windows and Linux deployment configurations before advertising support.

### P2 — Schema and XSLT runtime round-tripping

- [x] Specify and test whether schema-derived field types, namespaces, cardinality and validation are runtime constraints or authoring hints for each map format. Keep inferred sample shapes non-authoritative; only explicit attached schemas activate validation. The feature reference documents owner-specific behavior, including the narrower structural checks of schema-based format adapters.
- [ ] Define source-preserving XSLT edit operations and a supported transformation subset. Before enabling schema-assisted connections or structure add/remove/reorder, prove parse-edit-serialize-runtime round trips for namespaces, template context, branches, repeats, predicates, ordering, whitespace and extension functions. Existing empty or whitespace-only literal leaves and empty `xsl:text` nodes now support reviewed text edits and reopen after clearing; XSLT whitespace rules still apply and structural edits remain unavailable.
- [ ] Differential-test proposed XSLT edits by running original and proposed source on representative and adversarial synthetic fixtures through the production XSLT backend. Require source review and explicit application; fixture agreement alone is not proof of equivalence.
- [x] Keep unsupported XSLT read-only and preserve the original bytes/text exactly when no supported edit is applied. Reject partial projection or serialization if unsupported nodes cannot be retained losslessly.
- [x] Decide and document XSLT runtime/version compatibility. The isolated preview currently targets XSLT 1.0 and does not support imports/includes, `apply-imports`, scripts or `document()`; do not imply this is the full production engine contract.

**Acceptance:** Only operations with demonstrated source and runtime round-tripping become editable. Tests compare persisted source, reopened model and production runtime output; unsupported source stays byte-for-byte unchanged on browse, test and cancelled edits.

### P2 — Runtime-scale and regression assurance

- [ ] Benchmark maps near documented path, mapping, payload, output and pipeline limits. Measure allocations and worst-case join comparison cost, including many-to-many and cross joins; define an explicit maximum join work/output budget before accepting untrusted sizes.
- [x] Add property-based or generated tests for joins, nested mapping paths, XML namespaces and dispatch grouping invariants. Include duplicate keys, overlapping writes, null/missing values, empty batches and order preservation.
- [x] Add concurrency tests for independent preview requests, cancellation, stale settings and shared plugin/module lifetimes. One preview must not share mutable scenario state or results with another.
- [x] Re-run runtime parity and safety tests whenever mapping serialization, module contracts, XSLT engine/runtime versions or limits change. The mapping regression workflow runs on every push and pull request.

## Dependency order

1. Specify the scenario contract, backend capability model, budgets and safe diagnostics.
2. Implement direct production-backend join and dispatch preview; establish output/failure parity.
3. Add ordered multi-part XML preview and only then consider native named-message preview.
4. Decide plugin preview policy and implement stronger containment before enabling untrusted plugins.
5. Prove schema/XSLT source round-tripping before expanding visual XSLT edits.
6. Add scale, concurrency and differential tests to keep the runtime contract from drifting.

## Explicit non-goals

- A matching sample does not prove equivalence, production correctness, migration approval or safe execution.
- Synthetic preview does not run a flow, fetch, delivery, schedule, or external destination.
- UI projection does not add runtime schema validation, translate arbitrary XSLT, or invent multi-input ordering.
- This backlog does not approve the SpaceTrax Billing live-destination walkthrough; that remains a separate human/local-only verification task.
