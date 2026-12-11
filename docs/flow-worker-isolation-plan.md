# Flow worker isolation: release roadmap

**Decision (2026-12-10): No-go for making isolation the default.** Isolation remains experimental and opt-in; compatibility execution remains the default. This roadmap defines the work and evidence required for a Windows/Linux release of “isolated for resilience.” A workflow definition or local smoke test is not a passed release gate.

## Goal and boundaries

Run each active flow in its own supervised process so a faulty or stuck module is less likely to take down the Service or another flow. The Service remains the authority for admission, configuration, package policy, durable state, delivery decisions and recovery. Worker failure must be explicit; isolated execution must never silently fall back in-process.

A process boundary is crash containment, **not** a security sandbox. Same-user code, shared external systems, host/kernel failure, disk exhaustion and machine resource exhaustion remain shared risks. Do not claim exactly-once delivery. Windows and Linux are the initial target platforms; do not advertise macOS until its process, IPC, packaging and recovery gates pass.

## Current implementation snapshot

- **Implemented, limited production slice:** supervised per-flow worker processes; bounded IPC and streamed payload framing; restart/backoff, timeouts, held state, diagnostics and operator reconciliation; selected built-in parse/render stages; fail-closed routing for unsupported parser/render modules and worker-routed built-in parser inspection.
- **Local Windows release evidence:** framework-dependent Service publish and the `WorkerProcessTests`, `WorkerSupervisorTests`, `FlowRuntimeTests`, `OperationalControlTests` and `ModulePackageLifecycleTests` release slices passed; self-contained `win-x64` publish and worker launch tests passed. The ten journal/fencing/recovery test classes passed on the Windows test host against SQLite and temporary PostgreSQL 16/SQL Server 2022 containers. These local runs do not substitute for hosted Linux CI.
- **Container evidence:** the Linux container was locally built and became healthy after its startup probe launched and stopped the packaged worker. The workflow defines Windows/Linux framework-dependent and self-contained worker tests, a Linux container startup probe and Linux provider gates.
- **Hosted CI:** [run 48830453803](https://github.com/ga-lucas/MulseIntegration/actions/runs/48830453803) passed at commit `c4f1354`: framework-dependent and self-contained worker launches on Windows and Linux, the Linux container startup probe, and Linux SQLite/PostgreSQL/SQL Server journal gates. This evidence predates later local changes; the candidate being released must pass again. Manual dispatch requires the workflow on the default branch; branch pushes run it without a pull request.
- **Experimental, not production execution:** fenced journal, assignment, retry and recovery prototypes. Production `FlowRuntime` does not use them for general worker-owned executions.
- **Still in Service:** fetch, augment, delivery, triggers, external package discovery/initialization/reload/disposal, most module invocation, mapping-transform previews and most runtime operations. JSON mode has different process-local/durability behavior and no worker journal/recovery parity. Windows-native database-server deployments, Compose/AppHost paths, effective OS resource controls and a real isolated flow inside the deployed container are unverified.
- The current parse/render opt-in slice has a configuration rollback: disable both `FlowWorkers:IsolatedDataStages` and its `FlowWorkers:IsolatedJsonParsing` alias. Do not apply a database rollback to any future fenced schema while assignments or isolated work remain active; a schema migration requires its own backup, upgrade and rollback plan.

## Phase 1 execution-surface and configuration contract

| Surface | Compatibility mode | Isolated data-stage mode | Current boundary/limitation |
|---|---|---|---|
| `IFlowRuntime.GetConfiguredFlows` | Service reads configured definitions | Service reads configured definitions | No worker delegation |
| `IFlowRuntime.ExecuteAsync` | Service orchestrates all stages | Service still owns the flow; only supported parse/render stage calls cross into the worker | This is not per-flow ownership or general runtime delegation |
| Parse stages | Service module invocation | `json-parse`, `flat-file-parse`, `xml-xsd-parse`, `xml-envelope-debatch-parse` only | Any other configured parser fails before fetch; no in-process fallback |
| Render stages | Service module invocation | `json-render`, `xml-render`, `xml-parts-render`, `flat-file-render`, `xml-remove-namespaces-render`, `flat-file-schema-render`, `xml-child-select`, `xslt-render`, `xml-mapping-render`, `soap-envelope-render` only | Any other configured renderer fails before fetch; no in-process fallback |
| Parser inspection | Service preview | Built-in supported parser inspection uses the worker | Unsupported parser inspection fails closed; mapping-transform previews remain in Service |
| Other `IFlowRuntime` operations | Service | Service: `ReleaseDueBatchAsync`, `ReleaseCollectedBatchAsync`, `ResumeRetryAsync`, `RetrySourceOutcomesAsync`, `ReconcileNativeEffectAsync` | Fenced journal/retry/recovery prototypes are not wired into general production runtime execution |
| Fetch, augment, delivery, nested invocation | Service | Service | Not isolated; arbitrary plugin/module code can still execute in Service |
| Package discovery and lifecycle | Service | Service | Inspection, construction, trigger registration, reload and disposal are not worker-isolated |
| Push/HTTP triggers and inbound routes | Service | Service | Registries/subscriptions remain host-owned; no worker-owned trigger lifecycle |
| Flow links | Service-owned; database durable inbox when registered, otherwise process-local channel | Same Service-owned modules and persistence behavior | No worker-side broker; JSON's process-local flow-link behavior must not be silently changed |
| Persistence/recovery | Configured provider/mode | Same Service-owned state paths; no general fenced worker ownership | JSON mode has no `FlowJournal`; provider and OS qualification is incomplete; unknown effects require manual review |

| Setting | Default | Meaning/constraints |
|---|---:|---|
| `FlowWorkers:IsolatedDataStages` | `false` | Opt-in switch; `FlowWorkers:IsolatedJsonParsing` is a compatibility alias |
| Worker launch | Required when enabled | Either absolute existing `FlowWorkers:WorkerExecutablePath`, or absolute existing `FlowWorkers:DotnetPath` plus `FlowWorkers:AssemblyPath`; do not configure both forms |
| `FlowWorkers:ValidateOnStartup` | `false` | Optional real worker handshake and clean-stop probe; failure prevents Service startup |
| `FlowWorkers:MaxWorkers` / `FlowWorkers:MaxTrackedFlows` | `8` / `256` | Worker process capacity and tracked-flow bound |
| Startup / heartbeat interval / heartbeat timeout / stop timeout | `15s` / `10s` / `5s` / `10s` | `FlowWorkers:StartupTimeoutSeconds`, `HeartbeatIntervalSeconds`, `HeartbeatTimeoutSeconds`, `StopTimeoutSeconds` |
| Initial / maximum backoff / stable period | `1s` / `60s` / `60s` | `FlowWorkers:InitialBackoffSeconds`, `MaxBackoffSeconds`, `StablePeriodSeconds` |
| Idle timeout / stage timeout | `300s` / `300s` | `FlowWorkers:IdleTimeoutSeconds`, `StageTimeoutSeconds` |
| OS CPU/memory limits | None | Process isolation does not enforce resource quotas or provide a security sandbox |

**Platform/provider evidence:** hosted run 48830453803 passed its Windows/Linux published-worker jobs, Linux container startup probe, and Linux SQLite/PostgreSQL/SQL Server journal gates at `c4f1354`. Local Windows-host journal tests also passed against SQLite and temporary Linux PostgreSQL 16/SQL Server 2022 containers. These do not qualify Windows-native database-server deployments, Compose/AppHost deployment, JSON recovery parity, or a real isolated flow inside the deployed container.

### Entry-point inventory and decisions

The inventory below describes the current code, not a claim that these surfaces are isolated. `CoordinatedFlowRuntime` applies admission to the six execution methods of `IFlowRuntime`; `GetConfiguredFlows` delegates directly. The actual work remains in `FlowRuntime`. Re-audit when new module kinds, runtime methods or entry points are added.

| Entry point / source | Current execution and release decision |
|---|---|
| `GetConfiguredFlows`; scheduled and push dispatch (`Service/Triggers`) | Service reads definitions and dispatches `ExecuteAsync`; push registration, callbacks and subscription disposal execute in Service. Future worker-owned execution must broker these operations (phase 4). |
| `ExecuteAsync`; HTTP run endpoint; inbox dispatch | Service orchestrates fetch, source graph, augment, render and delivery. Only allowlisted top-level parse/render calls execute in the worker. Future full-flow mode must isolate or explicitly block each remaining stage (phases 2–4). |
| `ReleaseDueBatchAsync`, `ReleaseCollectedBatchAsync`, `ReconcileNativeEffectAsync` | Service owns deadline, batch, native/ODX and reconciliation paths; they use the configured-flow validation. Production worker ownership and fenced continuation are required in phase 2. |
| `ResumeRetryAsync` | Service owns resumption; processing retries use the saved resolved definition, which must pass the isolated parse/render allowlist before resuming. Unsupported snapshots remain pending; do not edit or discard them blindly. Source-only callbacks remain Service-owned and do not replay processing. |
| `RetrySourceOutcomesAsync`; fetch completion callbacks | `FlowRuntime.SourceOutcomes` leases and invokes fetch modules in Service; callbacks may retry independently of delivery. Move behind the worker contract without replaying delivery (phase 2). |
| Package discovery, activation, lease and unload (`Service/Modules/ModuleCatalog.cs`) | Service loads assemblies for discovery, constructs installers and modules, reads descriptors/capabilities, creates leased instances and disposes them. Even replay-safety and delivery-confirmation capability checks can construct modules in Service. Full-flow mode must isolate this lifecycle or block the package (phase 3). |
| Nested calls and compensation (`Service/Modules/*Invoker.cs`, `FlowRuntime.AtomicScopeCompensation.cs`) | Transform, augment, render, deliver and compensation invokers lease modules in Service. Route them through workers or block unsupported paths before claiming full isolation (phases 2–3). |
| Designer (`Service/Mapping/ParsedDataMappingEndpoints.cs`) | Selected supported parser inspection uses a worker; unsupported parser inspection fails closed. Mapping preview can invoke transforms in Service. Isolate or block the latter before claiming full isolation (phase 3). |
| HTTP/push triggers, durable inbox and flow links (`Service/Triggers`, `Mulse.Modules/BuiltIn/FlowLink`) | Registries and subscriptions are Service-owned. Database inbox work is host-owned; JSON flow links use a process-local queue. The current slice leaves those semantics unchanged and does not isolate those modules. For future full-flow mode, block JSON flow links with an actionable error unless a broker preserving existing semantics has been implemented and qualified (phase 4); the block is not implemented yet. |
| Persistence and packaging | Current slice does not establish worker-owned JSON recovery or qualify every provider/deployment. Future full-flow mode must explicitly block each unqualified provider/mode or platform until its gates pass (phase 5). |

## Release phases

Phases are ordered by dependency. Work may proceed in parallel only where it does not weaken the gates. Compatibility execution stays available throughout rollout.

### 1. Close the current slice and establish the release contract

**Work**
- Run the new Windows/Linux CI workflow and correct failures. Verify framework-dependent and self-contained worker apphosts, Linux container startup probe, provider services, and test discovery/filtering.
- Document the exact supported module surfaces, provider/platform combinations, resource limits, configuration, diagnostics and known failure behavior. Keep the default off.
- Maintain the execution-surface inventory and explicit future support/block decisions above. JSON flow links remain Service-owned in the current slice; a future full-flow mode must block them unless a semantics-preserving broker is qualified.

**Exit gate**
- Required CI jobs pass on both Windows and Linux; published worker artifacts launch on their target OS. The container probe proves worker handshake and shutdown. Test logs and operator guidance identify any job that remains unavailable; no claim is based on workflow YAML alone. The hosted gate passed for `c4f1354`; rerun it for the release candidate after subsequent changes.

### 2. Integrate worker execution with production runtime and durable state

**Execution sequence**
1. **Ownership handoff foundation:** retain a confirmed-stopped worker and its capacity until journal reconciliation succeeds; let the operator retry a rolled-back reconciliation. An unacknowledged commit or unknown assignment remains held for inspection, not automatic replay. Hosted Windows/Linux and provider gates passed at `b4f25ff`; rerun them for later changes and the release candidate.
2. Define a versioned host/worker execution contract for full context, pinned definitions, module generations, nested invokers, configuration, source receipts, cancellation, retries, checkpoints, inboxes and journal RPC. Keep admission and authoritative writes in the Service. Control protocol v2 binds parse, render and retry commands to the authenticated journal execution; mixed protocol versions fail the handshake. Host and worker artifacts must be deployed and rolled back together. This does not yet define the full execution contract.
3. Integrate the narrow fenced saved-JSON-parse continuation into production `FlowRuntime` behind an explicit experimental gate. Verify eligibility and pinned modules, persist and connect assignment before invocation, stop and drain before releasing ownership, reload the saved continuation, and hold ambiguous failures. Ineligible paths must not be represented as full-flow isolation.
4. Extend fenced ownership to manual runs and other stage types, then retry/source-outcome resume, batch release, native/ODX continuation and reconciliation. Persist intent before effects; never replay or compensate solely because a replacement worker started. Preserve or explicitly block JSON flow links without changing persisted semantics.
5. Exercise real-worker exit, hang, cancellation and lost replies at each durable/effect boundary on supported providers. Verify destination call counts, pending input, stale-generation rejection, held uncertainty and independent-flow progress before advertising the new paths.

These are milestones, not completed release gates: the existing worker retry and fenced journal are prototypes, and full worker-owned execution remains unimplemented.

**Exit gate**
- Real-worker tests inject exit, hang, cancellation and lost IPC replies before and after each durable-write and external-effect boundary. They prove exact destination call counts, preservation of pending input, no stale-generation writes, held unknown outcomes and continued progress by an independent flow. Existing runtime and persistence behavior remains compatible.

### 3. Isolate package lifecycle and all remaining execution surfaces

**Work**
- Move third-party package inspection, installer/descriptor execution, construction, invocation, callbacks, trigger registration, reload and disposal out of the Service. Keep a data-only catalog and report package failures without taking down the host.
- Pin immutable package/dependency generations for each execution and trigger. Drain leases before replacement/removal; preserve disable, reload, SDK and operator-confirmation behavior.
- Route parser/transform inspection and previews, nested invokers and authoring surfaces through supervised workers. Audit all call sites so an uncovered surface cannot silently load plugin code in-process.

**Exit gate**
- Throwing, hanging and process-terminating fixture packages cannot crash or stall the Service or an independent flow. Hot reload cannot mix generations within an execution. Existing supported SDK/package fixtures and operational workflows pass; incompatible APIs have explicit migration instructions.

### 4. Reach trigger, inbox, flow-link and concurrency parity

**Work**
- Broker push subscriptions/signals, HTTP inbound routes, durable inbox claims/acks and flow-link publish/fetch across flow workers. Keep route ownership and durable acceptance in the Service; acknowledge only after the existing durable commit.
- Preserve file-watcher behavior and document missed notifications while workers are down. For JSON process-local flow links, implement a broker or explicitly block isolation with an actionable explanation.
- Use bounded, fair cross-flow dispatch with per-flow serialization. Capacity rejection, maintenance and shutdown must retain work and drain admitted tasks; one blocked worker must not serialize unrelated flows.

**Exit gate**
- Existing trigger, HTTP, flow-link, native/ODX, retry, maintenance and batch tests pass in isolated mode. Fault tests show that a blocked/crashed flow does not prevent an independent flow from progressing while capacity remains; accepted work is neither lost nor acknowledged early.

### 5. Qualify recovery, provider behavior, packaging and operations

**Work**
- Integrate fencing and reconciliation into every production state path and startup/shutdown path. Define operator recovery for uncertain ownership/effects; reconciliation must not clear ownership without confirmed process exit and durable-state checks.
- Test each supported persistence mode/provider on Windows and Linux. If JSON or a provider is not supported, block it explicitly and publish the limitation; Linux-only provider evidence is not Windows qualification.
- Validate framework-dependent and self-contained/RID outputs, actual container and Compose deployments, Service AppHost paths, permissions and native dependencies. Test worker execution inside the deployed container, not just startup.
- Report worker generation/state, backoff, held work, capacity and unavailable resource controls. Apply OS CPU/memory/process limits only where enforcement is verified; otherwise say they are unavailable. Keep credentials and payloads out of normal logs.

**Exit gate**
- Crash/restart, upgrade, maintenance, shutdown and rollback tests pass with work at each durable state. Every advertised platform/provider/package path has passing evidence. Operators can distinguish recoverable worker failure from work requiring manual reconciliation. Resource limits are verified or explicitly unavailable.

### 6. Stage rollout; change the default only after approval gates

**Work**
- Keep isolation opt-in through internal/canary deployment. Measure worker capacity, latency, failures, recovery outcomes and Service health against compatibility mode. Publish limitations and provide a tested rollback procedure.
- Run targeted tests, full relevant suites, cross-platform integration tests and deployment smoke tests on the release candidate. Review all gate evidence and unresolved risks.

**Exit gate for default-on**
- Phases 1–5 pass on Windows and Linux for every advertised execution surface and provider. No silent in-process fallback; no unresolved automatic replay of uncertain effects; package lifecycle and diagnostics/reconciliation are operational. Release owners approve the evidence and limitations. Keep compatibility mode available during rollout and document rollback before enabling by default.

## Release gate summary

| Area | Current status | Required before default-on |
|---|---|---|
| Supported execution surfaces | Partial: selected parse/render stages and parser inspection only | Production runtime, retries, delivery, triggers, previews and nested invocation parity, or explicit unsupported-path errors |
| Package lifecycle | Blocked: external package code still runs in Service | Isolated inspection, pinned generations, isolated lifecycle and fixture fault tests |
| Durable state/recovery | Blocked: fencing prototypes are not the production `FlowRuntime` path | Production fencing and boundary fault tests; uncertain work held, never blindly replayed |
| Persistence/platforms | Partial: Windows/Linux process work; provider evidence incomplete across OSes; JSON differs | Tests for every advertised provider/mode on both OSes or explicit blocking and published limits |
| Packaging | Partial: hosted Windows/Linux published-worker and Linux container startup gates passed at `02ad19c` | Revalidate the release candidate; actual container/Compose/AppHost execution and in-container flow test |
| Operations/resources | Partial: worker diagnostics and held-worker reconciliation exist; OS resource controls unimplemented | Recovery runbooks, actionable state, verified limits or explicit unavailable reporting |

## Rollout and compatibility rules

- Compatibility mode remains the default until the default-on exit gate passes. It remains available as a controlled rollback and is clearly labeled as in-process execution without crash isolation.
- Isolated mode fails closed when worker startup, protocol negotiation, authorization or execution fails. Never route unsupported code back into the Service silently.
- The current parse/render opt-in can be rolled back by disabling both isolation settings. Before any future schema/persisted-format change, provide a documented migration, backup, compatibility window and rollback sequence; never downgrade while assignments or isolated executions are active.
- Publish any unsupported platform, provider, mode or module surface. Do not advertise macOS or exactly-once behavior without separate evidence.
