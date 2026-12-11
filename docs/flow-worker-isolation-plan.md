# Flow worker isolation: release roadmap

**Decision (2026-12-10): No-go for making isolation the default.** Isolation remains experimental and opt-in; compatibility execution remains the default. This roadmap defines the work and evidence required for a Windows/Linux release of “isolated for resilience.” A workflow definition or local smoke test is not a passed release gate.

## Goal and boundaries

Run each active flow in its own supervised process so a faulty or stuck module is less likely to take down the Service or another flow. The Service remains the authority for admission, configuration, package policy, durable state, delivery decisions and recovery. Worker failure must be explicit; isolated execution must never silently fall back in-process.

A process boundary is crash containment, **not** a security sandbox. Same-user code, shared external systems, host/kernel failure, disk exhaustion and machine resource exhaustion remain shared risks. Do not claim exactly-once delivery. Windows and Linux are the initial target platforms; do not advertise macOS until its process, IPC, packaging and recovery gates pass.

## Current implementation snapshot

- **Implemented, limited production slice:** supervised per-flow worker processes; bounded IPC and streamed payload framing; restart/backoff, timeouts, held state, diagnostics and operator reconciliation; selected built-in parse/render stages; fail-closed routing for unsupported parser/render modules and worker-routed built-in parser inspection.
- **Local Windows release evidence:** framework-dependent Service publish and the `WorkerProcessTests`, `WorkerSupervisorTests`, `FlowRuntimeTests`, `OperationalControlTests` and `ModulePackageLifecycleTests` release slices passed; self-contained `win-x64` publish and worker launch tests passed. The ten journal/fencing/recovery test classes passed on the Windows test host against SQLite and temporary PostgreSQL 16/SQL Server 2022 containers. These local runs do not substitute for hosted Linux CI.
- **Container evidence:** the Linux container was locally built and became healthy after its startup probe launched and stopped the packaged worker. The workflow defines Windows/Linux framework-dependent and self-contained worker tests, a Linux container startup probe and Linux provider gates.
- **Hosted CI:** [run 48795640931](https://github.com/ga-lucas/MulseIntegration/actions/runs/48795640931) passed Windows but failed the Linux package lifecycle and journal worker-loss tests before reaching the Linux self-contained and container checks. The Linux broken-pipe recovery and cross-platform package test fixes passed targeted local Linux and Windows tests; a new hosted run is required. Manual dispatch requires the workflow on the default branch; branch pushes run it without a pull request.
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
| Flow links | Service process-local channel | Service process-local channel; module invocation remains in Service | No cross-process broker or durable parity; JSON flow-link behavior is process-local and must not be silently changed |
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

**Platform/provider evidence rule:** local Windows-host gates passed for framework-dependent and self-contained worker launch, five focused runtime/operations/package test classes, and ten journal/fencing/recovery classes against SQLite and temporary PostgreSQL 16/SQL Server 2022 containers. A local Linux-container startup probe also passed. GitHub-hosted Windows/Linux workflow results remain pending; local checks do not qualify the hosted matrix. Windows-native database-server deployments, Compose/AppHost deployment, JSON recovery parity, and a real isolated flow inside the deployed container remain unverified.

## Release phases

Phases are ordered by dependency. Work may proceed in parallel only where it does not weaken the gates. Compatibility execution stays available throughout rollout.

### 1. Close the current slice and establish the release contract

**Work**
- Run the new Windows/Linux CI workflow and correct failures. Verify framework-dependent and self-contained worker apphosts, Linux container startup probe, provider services, and test discovery/filtering.
- Document the exact supported module surfaces, provider/platform combinations, resource limits, configuration, diagnostics and known failure behavior. Keep the default off.
- Complete an inventory of every external-code entry point and every `IFlowRuntime` operation. Record unsupported combinations (especially JSON flow links) and define whether they will be supported or explicitly blocked before enabling isolation for them.

**Exit gate**
- Required CI jobs pass on both Windows and Linux; published worker artifacts launch on their target OS. The container probe proves worker handshake and shutdown. Test logs and operator guidance identify any job that remains unavailable; no claim is based on workflow YAML alone.

### 2. Integrate worker execution with production runtime and durable state

**Work**
- Define the host/worker contract for full execution context, nested invokers, configuration, source receipts, retries, checkpoints, inboxes, journal and cancellation. Keep admission and authoritative writes in the Service.
- Wire production `FlowRuntime` operations to fenced host RPC. Cover manual execution, retry and source-outcome resume, batch release, native/ODX continuation and native-effect reconciliation; do not ship isolated mode for only the parse/render slice as if it were per-flow isolation.
- Persist intent before external effects. On lost acknowledgements or worker loss, inspect durable state; hold uncertain effects and inputs. Never replay or compensate solely because a replacement worker started. Do not recover unrelated executions.
- Preserve JSON-mode flow-link semantics or reject that combination with a clear error and documented migration path. Do not silently substitute database behavior.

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
| Packaging | Partial: local Windows self-contained and Linux container probe; CI pending | Passing CI, actual RID/container/Compose/AppHost execution and in-container flow test |
| Operations/resources | Partial: worker diagnostics and held-worker reconciliation exist; OS resource controls unimplemented | Recovery runbooks, actionable state, verified limits or explicit unavailable reporting |

## Rollout and compatibility rules

- Compatibility mode remains the default until the default-on exit gate passes. It remains available as a controlled rollback and is clearly labeled as in-process execution without crash isolation.
- Isolated mode fails closed when worker startup, protocol negotiation, authorization or execution fails. Never route unsupported code back into the Service silently.
- The current parse/render opt-in can be rolled back by disabling both isolation settings. Before any future schema/persisted-format change, provide a documented migration, backup, compatibility window and rollback sequence; never downgrade while assignments or isolated executions are active.
- Publish any unsupported platform, provider, mode or module surface. Do not advertise macOS or exactly-once behavior without separate evidence.
