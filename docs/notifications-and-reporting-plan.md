# Notifications and reporting plan

**Status (2026-11-20): Planned; implementation not started.** Start with Phase 1. Update this status and the phase checklist as work lands. This is a roadmap, not a description of current features.

## Product decisions

- Mulse owns report scheduling, alert rules, message composition, delivery tracking, and retry policy. A notification channel plugin only sends an already-composed message. Reuse **Modules > Module Packages** for trusted package discovery, activation, and load diagnostics; do not make notifications into flows that can fail recursively.
- Email via an optional, provider-neutral SMTP channel is the first reference implementation. Operators supply their own mail relay and credentials if required. SMS, chat, webhooks, and incident-management integrations can be community plugins. No preferred vendor, mandatory account, default destination, or outbound traffic on install.
- In **Configuration > Notifications**, administrators manage channels, report schedules, the default failure rule, and delivery history. A flow can **inherit**, **override**, or **opt out** of the default rule. An override replaces the default rather than also sending it. A channel can target one or more recipients; rules select configured destinations instead of embedding credentials in flow definitions.
- Start with terminal failures: include failures with no retries and failures after retries are exhausted. Do not alert on an intermediate retry, suspension, or administrative disablement. A missing plugin that disables a flow belongs in the report's current-health section, not in the execution-failure count. Leave immediate workspace/system health alerts for later.
- Reports run daily or weekly at a chosen local time and time zone, for all flows or a selection. Include completed/failed counts for the report interval and separate as-of counts for executions still retrying and flows blocked by missing modules. Show zero activity explicitly. When history cannot cover the full window, label it incomplete rather than reporting false zeroes. Link to the authorized Mulse UI when an administrator has configured a public UI base URL.

## Implementation phases

### Phase 1 - Durable notification core and plugin contract

- [ ] Trace the authoritative terminal execution transitions in [FlowJournal](../Service/Execution/FlowJournal.cs) and the [FlowRuntime outcome handling](../Service/Execution/FlowRuntime.SourceOutcomes.cs), including retry exhaustion and resumed executions. Use committed outcomes, not trigger-worker exceptions, to avoid duplicate or premature alerts. [BatchDeadlineFlowService](../Service/Triggers/BatchDeadlineFlowService.cs) is a trigger, not a global event source.
- [ ] Add a notification-specific SDK contract in [Mulse.Modules](../Mulse.Modules/Abstractions/IModuleRegistryBuilder.cs) and integrate it with [ModuleCatalog](../Service/Modules/ModuleCatalog.cs) and the existing lease/unload lifecycle. Keep existing plugins loadable: review the impact of extending public interfaces and enums before choosing the registration API. Notification channels must not appear as flow delivery modules. Define safe outcomes for accepted, retryable, permanent, and uncertain sends. Pass a stable delivery ID, typed message, destination configuration, and cancellation; plugins do not query execution history or implement Mulse's retry policy.
- [ ] Model channel instances, rules, schedules, and operational delivery records using the workspace persistence conventions. Audit provider schemas/migrations, retention, workspace ownership, backup/restore, and storage migration for SQLite, PostgreSQL, and SQL Server. Persist a unique job identity per logical notice and destination (terminal execution ID or schedule/window ID plus destination ID). Prefer an independently retriable consumer of durable terminal outcomes so notification outages cannot fail an execution commit. Before implementing, prove that the cursor/claim strategy cannot miss outcomes across a crash or history-prune boundary; otherwise design a minimal durable event handoff with the journal.
- [ ] Implement a separate dispatcher with bounded concurrency, timeouts, retry/backoff, and visible exhausted or blocked jobs. Missing channel plugins must not crash startup, disable business flows, or drop pending jobs. Protect operator actions and avoid replay on restore: imported settings should default to paused and restored operational jobs must not send automatically. Respect workspace ownership and migration/shutdown rules.
- [ ] Define restart and duplicate semantics. Deduplicate queue creation, not provider side effects: never promise exactly-once sending through SMTP or a plugin without destination-backed idempotency. An uncertain send without such support should be held for operator review, not silently replayed. Keep retries pinned to their original channel/destination scope so a configuration edit cannot silently reroute them.

### Phase 2 - Ship terminal-failure alerts with SMTP

- [ ] Add a provider-neutral SMTP channel. Inspect the existing [SMTP flow delivery module](../Mulse.CompatibilityPack/SmtpEmailDeliverModule.cs) for reusable transport code, but do not route operational notices through the flow runtime or change the existing module's behavior.
- [ ] Add admin UI/API for configuration, global and per-flow rules, delivery history, and explicit test sends. Use existing authorization and protected secret references. Show whether a channel is missing, blocked, failed, or accepted by the provider; provider acceptance is not proof of receipt. Ensure a test send or failed notification never produces another flow-failure notice.
- [ ] Start with fixed, minimal message templates: flow name/ID, execution ID, time, status, and a link if configured. Do not include raw errors, payloads, stage settings, credentials, or stack traces in outbound messages or routine notification logs. Bound message sizes, queue size, and alert rates; surface throttling and failures in the UI.

### Phase 3 - Ship scheduled reports and document the plugin SDK

- [ ] Add daily/weekly schedules with durable report windows and checkpoints. Reuse `TimeProvider` and journal queries, not the in-memory interval calculation in [ScheduledFlowService](../Service/Triggers/ScheduledFlowService.cs). Use half-open UTC aggregation windows; derive delivery times from the stored local schedule and time zone. Proposed DST policy: move a nonexistent local time to the first valid time and use only the first occurrence of an ambiguous time. Coalesce missed periods into one bounded catch-up report per schedule after restart; disclose the exact covered interval and any gap. Never resend a completed window because of a restart or clock change.
- [ ] Add schedule and recipient management, report preview without sending, and delivery status in the UI. Document how to install an optional channel, configure SMTP, and recover blocked deliveries. Add a minimal vendor-free sample channel and document SDK compatibility, settings/secret handling, and delivery semantics in the [module developer guide](../Module-Developer-Guide.md).

## Release acceptance checks

- With no channel configured, fresh installs and upgrades send nothing. Existing flow outcomes and plugin loading are unchanged.
- Global policy, flow overrides, and opt-outs route to the expected destinations. Processing retries do not spam recipients. A terminal failure occurring before a restart is not lost or queued again on recovery.
- A missing plugin or unavailable SMTP server leaves the Service, UI, and business flows usable. Delivery history reports the problem and shows what can be retried safely. Verify successful SMTP delivery against a local test relay, not a production account.
- Daily and weekly schedules produce deterministic windows across DST, downtime, and restarts. Scoped reports separate current health from interval totals, with partial-history warnings when needed.
- Backup/restore, storage migration, and upgrade preserve intended configuration without unexpected sends. Message bodies, destination diagnostics, and logs do not disclose secrets or payloads.
- A third-party channel works through an installed module package without changes to the Service, UI, scheduler, or rules engine.

## Out of scope for the first release

Bundled vendor-specific SMS or chat providers, arbitrary cron expressions, custom report templates/attachments, and alert escalation/acknowledgement workflows. Revisit these only after the provider-neutral core is proven.
