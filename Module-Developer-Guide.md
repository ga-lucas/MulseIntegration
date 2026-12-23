# Module and extension developer guide

## Scope and compatibility

Mulse's extension contract is `Mulse.Modules`, built for `net8.0` and `net11.0`. The current Service targets
.NET 11 and supports hot-loadable packages authored for .NET 8, 9, 10 and 11. A module package is compiled trusted
.NET code, not a sandbox or a BizTalk assembly loader. Check libraries' licensing, dependencies, OS support,
bitness and thread safety. .NET Framework packages are not supported. Do not copy deployment secrets into source.

| Plugin target | SDK asset selected by a project reference | Current .NET 11 Service |
|---|---|---|
| `net8.0` | `net8.0` | Supported |
| `net9.0` / `net10.0` | `net8.0` | Supported |
| `net11.0` | `net11.0` | Supported |
| Newer than `net11.0` | Requires an updated SDK/host | Rejected |

Use the SDK from the **same Mulse release as the deployed host**. Target-framework compatibility is not a promise
of compatibility across arbitrary SDK releases; there is no published package/version negotiation protocol.
Public assembly/type identities remain shared with the host's SDK, not a private SDK copy per plugin. All plugins
execute on the host's .NET 11 runtime; .NET 8/9/10 runtimes need not be installed separately, and an assembly load
context does not start a separate CLR. OS-specific and native dependencies must still match the server. Dependencies
requiring a newer runtime or incompatible shared API versions are not made compatible by targeting an older TFM.
Use dependency versions supported by the plugin's target framework and the host's shared services. The repository's
central package versions select .NET 8-compatible dependencies for the `net8.0` SDK asset and .NET 11 versions for
the host asset; the NuGet Consolidate tab may therefore show intentional version differences.

`Mulse.SamplePlugin` is the compilable reference project, targeting all four supported frameworks. Building this
repository requires the .NET 11 SDK, including when building the SDK's `net8.0` asset. Authors referencing that
prebuilt asset can use a compiler/SDK appropriate to their own plugin target. Plugins do not need a `Service` reference.

Build just the .NET 8 sample with:

```powershell
dotnet build .\Mulse.SamplePlugin\Mulse.SamplePlugin.csproj -c Release -f net8.0
```

This produces `Service\plugins\Mulse.SamplePlugin\net8.0\`. Deploy the plugin DLL, dependency manifest and required
private dependencies together. For your own package use `plugins\MyPackage\net8.0\MyPackage.dll` (or `net9.0`,
`net10.0`, `net11.0`). Discovery selects the highest supported framework folder first, then falls back to
`plugins\MyPackage\MyPackage.dll`; `plugins\MyPackage.dll` and explicitly registered custom paths still work.
Framework folder names do not override the assembly's actual target: discovery and loading validate its metadata
before reflecting over installers or executing package code. Unsupported discovered packages are logged and omitted;
explicit loading returns an actionable error without persisting an enabled registration. Existing packages still
appear unloaded until explicitly activated.

## Choose the extension seam

| Contract / registration | Developer receives | Developer returns / owns |
|---|---|---|
| `IFetchModule` / `AddFetch<T>()` | Context, upstream input batch, step, cancellation | Acquired `IntegrationBatch`; upstream input permits lookup fetches. |
| `IFetchOutcomeModule` (register as fetch) | The same fetch inputs, then a saved receipt and terminal outcome | Deferred, idempotent source acknowledgement/archive. |
| `IPushTriggeredFetchModule` (register as fetch) | Trigger registration context, including signal callback | Registration lifetime; signal schedules execution, it does not carry the fetched data. |
| `IParseModule` / `AddParse<T>()` | Raw batch, context/settings/cancellation | Parsed or debatched payloads; zero/one/many outputs. |
| `IOrchestrationAugmentModule` / `AddOrchestrationAugment<T>()` | Working batch, execution context/settings/cancellation | Replacement working batch; enrichment, routing, mapping, collection. |
| `IRenderModule` / `AddRender<T>()` | The delivery route's working batch | Output documents/files; zero/one/many outputs. |
| `IDeliverModule` / `AddDeliver<T>()` | Rendered batch, context/settings/cancellation | External side effects; no batch replacement. |
| `IRequestResponseDeliverModule` (register as deliver) | Rendered batch and execution context | Response batch, captured by the runtime. |
| `IConfirmedDeliveryModule` (register as deliver) | Stable delivery ID, pinned input and settings | Destination-backed confirmation and atomically deduplicated delivery, with recoverable response data. |
| `ITransformModule` / `AddTransform<T>()` | Ordered `JsonNode?` values and context/settings/cancellation | One `JsonNode?` value; null means absent output, not an error fallback. |

See the exact signatures in `Mulse.Modules\Abstractions`. Fetch/parse graph edges, augment order, delivery
routes and retry/compensation boundaries belong to the saved `PipelineDefinition`, not to registration order.
Do not use a deliver extension to hide parsing errors or an augment to perform untracked delivery effects.

Operational notification channels are a planned extension, distinct from flow delivery modules. See the
[notifications and reporting plan](docs/notifications-and-reporting-plan.md) for the proposed SDK and rollout.

## Confirmed delivery

A delivery action may opt into `RequireConfirmation` (default `false`). It requires database storage and an
available `IConfirmedDeliveryModule`; the host rejects unsupported configurations before fetching input. The host
persists the resolved action, immutable input, continuation and stable GUID before the first call. The destination
must atomically deduplicate that GUID with its own effect, including across restarts, concurrency and acknowledgement
loss. Merely sending an idempotency header is not sufficient. `IsConfirmationAvailable` must reflect whether the
required durable destination is configured. Generic HTTP delivery makes no such claim.

`DeliverOnceAsync` reports `Confirmed` only after the destination has committed. `ConfirmAsync` returns `Confirmed`
when the effect exists, `NotDelivered` only when it is safe to invoke `DeliverOnceAsync` with that same ID, and
`Unknown` whenever that fact cannot be established. Exceptions and unknown outcomes remain held and are checked
periodically; they are never blindly replayed. A request-response destination must return the original captured
responses on both successful delivery and later confirmation, including an explicit empty batch when appropriate.
A previously completed delivery restores its persisted responses without invoking the destination. The built-in
flow-link module supports this contract only with the local durable inbox. Confirmed enqueue transactionally sets
`MessageRecord.RetainForConfirmation`; only these receipts are retained permanently, even after recipient history
expires, so a delayed sender cannot recreate the same hand-off. Ordinary unchecked flow-link and HTTP messages do
not set this flag and retain normal terminal-history expiry behavior. The confirmed receipt retains the full message
body and metadata, channel, state, timestamps, and claimed ownership IDs, not just a compact deduplication token.
Plan for permanent storage growth and privacy/data-retention obligations; ordinary history purging does not remove
these confirmed bodies. Existing encryption settings apply to the retained payloads.
There is no cross-workspace flow-link routing. Any future remote destination must enforce the same durable
stable-ID contract; a temporary idempotency cache is insufficient.
This covers Mulse's delivery to that destination, not arbitrary downstream side effects or a distributed transaction.
Unconfirmed deliveries retain the existing conservative unknown-outcome hold.

## Pure-stage recovery boundaries

`IReplaySafeModule` is an explicit trusted-code contract for pure parse, render, or augment modules. Repeating an
invocation with pinned settings and input must be safe: no external effects, context mutations, responses, source
receipts, checkpoint writes, or hidden nested unsafe module calls. Initially only `json-parse` and `json-render`
opt in. Fetches and deliveries never acquire replay permission from this marker, and native/ODX protocols remain
separate. Ordinary unmarked modules are not assumed pure.

With database storage, the runtime saves a pre-invocation continuation for an opted-in stage, including resolved
pipeline, input batches, prior responses, source receipts and checkpoint completion identity. The execution journal
also durably records the current stage attempt before invoking any stage. Recovery rechecks the module contract;
an interrupted unmarked stage, changed stage cursor, or missing capability blocks replay. Explicitly reported
ordinary failures retain configured retry behavior. A safe continuation cannot authorize replay of a later started
unsafe stage. Success removes that continuation before moving onward. These are bounded stage recovery points,
not universal replay: a crash in an uncheckpointed transition may still require operator inspection.

## Source-independent native control flow

`Mulse.Modules.ControlFlow.NativeFlowDefinition` is a version-1 native contract, independent of BizTalk source.
The installed `native-control-flow-augment` executes sequences, If/Else, ForEach payloads, bounded While,
and leased augment/render module nodes. The Designer has matching nested editors and reuses graphical XML
rules/maps and renderer pipeline/dispatch controls. `IAugmentModuleInvoker` joins `IRenderModuleInvoker` as
an SDK lease boundary; plugins receive the same execution context, batch and configured settings as top-level modules.

`Read` validates the entire definition before any module call; explicit Blocked nodes fail even in unused branches.
Use `allowBlocked: true` only to inspect well-formed drafts, never to execute them. IDs are native stable strings,
not source statement IDs. Limits are 2000 nodes, 32 levels, 1-10000 loop iterations and 100000 executed nodes.
Conditions reuse native decision semantics and require one payload; ForEach collects zero/one/many outputs in
original input order. Synchronous mode retains whole-step flow retries. Optional `Durable` definitions persist
native cursors, named batches, waits/receives and effect intents using `FlowOrchestrationCheckpoint.Native`.
Stable instance/message IDs and receive channels/correlation metadata must be supplied explicitly. Leased
`IDeliverModuleInvoker` handles native delivery; ambiguous invocations freeze rather than re-execute. Source
receipts/checkpoints complete only after downstream success and acknowledgements. Definitions are hash-pinned;
editing/deleting held work is rejected. `NativeDurableRecovery` inspects sanitized effect identity and records
independently verified committed outcomes with evidence and explicit output. The host's per-flow lock serializes
reconciliation/continuation; stale identities, missing output and mismatched definitions reject. No reset or
ambiguous-effect retry is provided. No ODX executor is involved in native continuation.

A durable `Render` can optionally specify `InputMessages` (1-32 exact names in argument order) and `MessageName`
(the named output). Each named input must already contain exactly one payload. Repeated input names and replacing
an input name with the output are supported: detached input snapshots are resolved before invocation. The renderer
receives that ordered batch and must return exactly one payload. Only the named output changes; the working batch
and other named messages stay intact. No aggregate XML wrapper, metadata merge or source map equivalence is inferred.
Use an explicit renderer/plugin or ordered renderer pipeline to implement the required input-part contract.
The built-in `xml-parts-render` takes `rootName`, optional `rootNamespace`, comma-separated ordered `partNames`,
and `outputName`. It builds one root containing unqualified part wrappers and deep copies of the input XML roots.
Inputs may have declarations/outer whitespace but document-level comments/PIs are rejected rather than discarded;
internal text, comments, CDATA and PIs are preserved. No metadata is merged. Combined input/output XML limits,
secure parsing, depth/node limits and cancellation apply. It can precede a visual XML mapper in `render-pipeline`.
Without InputMessages, Render retains its existing working-batch semantics. The optional field is omitted when unused,
preserving existing definition hashes. Native node properties expose mode, ordered arguments, reordering and output.

Named renders use the existing journaled Render effect boundary and module dependency discovery. Invalid/missing
inputs fail before renderer intent or invocation. Failure or invalid output after invocation leaves the intent held;
verified-commit reconciliation requires one explicit output and writes it to the same named destination, not the
working batch. Successful output survives disk restart without rerunning the renderer. This is native execution
infrastructure, not automatic translation of unresolved imported dynamic transform statements or an execution-gate
bypass. BizTalk tools and golden outputs remain optional reference evidence, not authoring prerequisites.

`NativeExpression` is a bounded typed tree, not an ODX/source interpreter. `DeclareVariable` requires an explicit
String/Int32/Boolean type and initializer; `SetVariable` preserves that type (String also accepts null). If/While
accept either the existing payload `Conditions` or an `Expression`, never both. Expression equality uses exact
scalar types and ordinal strings; And/Or short-circuit, arithmetic is checked Int32, and invalid values/overflow
fail explicitly. Limits are 128 instance-scoped variables, 4096 characters per string, and 256 expression nodes
at 32 levels. Durable checkpoints persist values/types. Local initialization does not consume an arrival before
its first Receive. Newly optional definition fields are omitted when unused, preserving existing pinned hashes.
The Designer exposes recursive typed operation/literal/variable controls plus the named output selector.

`NativeExpressionKind.MessageValue` uses an explicit `NativeMessageFact`: Metadata/XmlText/XmlString (String),
MetadataInt32/XmlCount/XmlInt32 (Int32), or MetadataBoolean/XmlExists/XmlBoolean (Boolean). Blank MessageName reads
the current working batch; other names resolve only from durable named snapshots. Each requires one payload;
missing named messages and exact metadata keys
fail, never fall back. XML paths have 1-32 exact expanded-name steps, with an optional final attribute. The first step may be `Descendant` (any depth) and element steps may set `FilterAttribute`/`FilterValue` (exact, unqualified, case-sensitive attribute equality); neither is allowed on typed scalar kinds. XmlText
uses XPath string-value/first-node semantics (including whitespace, empty on absence); count/existence return
zero/false on absence. XML is bounded to 1,000,000 characters, 64 levels and 50,000 nodes, with DTDs/external
resolution prohibited. Scalar results retain the 4096-character limit. No XPath evaluator is used at runtime.
The recursive UI supports fact kinds, message selection, manual path steps and clickable paths from a bounded,
unsaved XML sample. Optional Fact is omitted when unused, preserving previous definition hashes.
XmlString/XmlInt32/XmlBoolean require element-only paths with exactly one match at every step and one simple,
non-nil leaf without type/context attributes. String preserves text; Int32/Boolean parse XML lexical forms.
Missing, repeated or invalid values fail; these are not the first/empty semantics of XmlText.

Durable `CreateXmlMessage` requires MessageName and a String Expression containing bounded, securely parsed XML.
It creates one application/xml payload with empty metadata. `SetMessageValue` requires Expression and Target,
with an explicit named message and Metadata/MetadataInt32/MetadataBoolean/XmlString/XmlInt32/XmlBoolean fact.
The value must match the target scalar type; Metadata requires String, while the typed metadata kinds require
Int32/Boolean. Metadata reads use exact keys and XML lexical parsing for typed values (no missing-value default);
writes use canonical XML lexical text. Plain Metadata retains its existing String semantics. XML targets must
already exist and be single/simple/non-nil. Operations
replace only the named snapshot, preserving other copies and the working batch. XML output retains payload
name/content type/metadata and is limited to 1,000,000 characters. These local operations and SaveMessage/UseMessage
do not accept an arrival before the initial Receive matches. Checkpoints retain their results over disk restart.
Native snapshots explicitly preserve case-distinct metadata keys, including independently verified effect output;
legacy snapshot capture/restore remains case-insensitive. The snapshot's optional PreserveMetadataCase flag is
persisted only when true. Optional Target is omitted when unused, so existing pinned definition hashes are
unchanged. The UI provides node kinds, named-target selection, recursive value expressions and clickable
element-only sample paths.

Durable `CreateXmlRoot` uses MessageName, Expression (String local name, 1-256 characters) and NamespaceExpression
(String namespace, 0-2048 characters). Prefixes/markup and reserved XML/XMLNS namespaces are rejected. The result
is a named empty root with no inherited metadata. `AppendXmlMessage` requires MessageName and SourceMessage,
each resolving to exactly one existing payload. It deep-copies the source's first/root element beneath the target
root, preserving order and namespaces, without changing source/working/other named snapshots. XML declarations,
leading comments/PIs/whitespace are not silently replaced by root selection: these inputs fail explicitly.
Combined output must meet the existing 1,000,000-character, maximum reader depth 64 and 50,000-reader-node bounds
before the named target changes. Self-append copies the original tree once. The UI provides named-message
selection and both recursive root expressions; both operations survive disk restart and do not accept arrivals
before a matching Receive. Optional NamespaceExpression/SourceMessage are omitted when unused, preserving old
hashes. Native XML construction retains leading nodes/declaration identity; serialization preserves declarations
but writes UTF-8 encoding to match the actual bytes, including after typed writes and append.

The import-time scalar reader consumes complete statements and conditions (no arbitrary CLR calls, XML member
assumptions or source execution). Ordered source Decision branches become nested native If/Else nodes, preserving
first-match behavior and source IDs. Unsupported predicates retain all branch bodies as Blocked review structure.
Constant xpath(message, ...) calls support only count/string/boolean over absolute child/terminal-attribute
paths (plain unqualified names or local-name()/namespace-uri() equality steps), an optional leading `//` and one `[@a='v']` filter per element step. Explicit ToInt32 of a count is
safe because the bounded native count is already Int32. Comments are parsed lexically; complete source suffixes
and overrides are preserved. Other XPath functions/axes/predicates and arbitrary CLR conversions remain blockers.
Unique service-level scalar declarations without an initializer use language defaults (null String/zero Int32/false
Boolean). Exact distinguished members resolve only through unique source schema ownership, compiled explicit
declared relative XSD imports, one global root and nonrepeating sequence/all paths with explicit built-in types.
An unsupported distinguished field remains blocked without invalidating unrelated proven fields; duplicate member
identities remain ambiguous. Complete LoadXml, message copy and typed member-write blocks compile to the native
operations above; an empty XmlDocument constructor is recognized only when immediately replaced by LoadXml/copy
or a complete empty-prefix CreateElement plus AppendChild root initialization. That pattern requires an exact,
unique, nonconstructed temporary XmlElement declaration with proven lexical service/scope ownership. Its alias
is eliminated inside the complete statement block; arbitrary DOM aliasing is unsupported. Deep
DocumentElement.AppendChild(owner.ImportNode(namedMessage.FirstChild, true)) compiles to AppendXmlMessage only
with matching declared owner/source identities. Other node selectors, shallow imports and unsupported suffixes
reject the whole block, never emit a partial successful prefix. Construct-owned exact message
references are structural declarations, not executable activities. Native draft JSON is compact to stay within the
existing 1,000,000-character limit; limits are not raised to accommodate source expansion.
Exact message(property) reads and writes compile through declared property schemas only: literal generated CLR
namespace ownership, one explicit property schema, unique source and expanded-name identity, a data/context base
with an explicit property GUID, and built-in xs:string/xs:int/xs:boolean types. Property schemas are securely
compiled without include/import/redefine resolution. Unsupported fields block only their own identities; missing
or ambiguous schema ownership blocks its CLR namespace. The catalog accepts at most 4096 declarations and fails
unshadowed service messages are eligible; undeclared properties are
not guessed. Only an exact allowlist of adapter/assembler platform symbols is accepted, write-only, as typed
`{urn:mulse:biztalk-platform-property:<namespace>}<name>` metadata that no module reads.
fallback. Whole unsupported statement suffixes remain blockers. Input promotion/context adapters, subscriptions
and correlation wiring are separate contracts and are not implemented by these scalar reads/writes.
`ApplyXmlRules` is a durable leaf with an explicit named message and active `policyJson`, edited through the
existing graphical XML rule editor. It requires one bounded XML payload, changes only that snapshot, preserves
exact metadata, and does not journal an external effect. No matches preserve the original bytes; invalid facts,
conflicts and XML bounds fail before replacing the snapshot. The existing public `XmlRuleRuntime.Evaluate`
signature and its default no-match failure remain unchanged for standalone callers.
Import requests may explicitly select at most 64 exact policy-name/canonical `major.minor` test targets with
`nativePolicyVersions`. Native generation is required; absent targets do not select the latest version. Source
CallRules compilation requires a unique complete export, compatible source version, exactly one leaf parameter,
exact unshadowed service-message/fact-type/alias ownership, declared schema proof for every String/Boolean field,
and zero potentially conflicting rule pairs. Ordered repeated literal setters in one source rule retain the final
same-typed value; raw action count remains bounded to 64 and mixed types fail. Source call/parameter IDs remain
structural nodes, followed by a generated ApplyXmlRules leaf with pinned policy JSON. Unsupported calls retain
all source children and explicit blockers. The UI target picker and all import/download requests retain selections;
clearing selections returns to blocked review proposals. Selection asserts a test target, not a deployed version.
Scope-local scalar/stateful declarations, unproven schema/context properties and broader policy fact adapters remain
unresolved; eliminating a temporary root alias does not implement scope or transaction behavior. Import is not
execution approval.

Explicit `nativeHostConfigurationPath` plus 1-16 `nativeConfigurationHelperPaths` select a configuration test
snapshot, not host/runtime access. The import UI and every analyze/import/download request preserve these fields.
The generic source reader accepts only complete simple public static classes: literal private String keys and
parameterless String getters with the exact appSettings null-check/read/empty fallback pattern. No assembly,
MSBuild or source interpreter runs. Extra methods, constructors, preprocessor directives, duplicate method
identities, external config and location/AppDomain overrides are rejected. Sources are limited to 65536 characters,
64 keys/getters per class, and configuration to existing bounded XML limits, 4096 unique entries and 4096-character
values. Setting lookup is case-insensitive; method identities are exact. Only referenced results are emitted as
native scalar literals. Use nonsensitive configuration: these literals are persisted and editable. Missing keys
use the selected source's explicit empty-string fallback; no unselected getter or ambient configuration is inferred.
This is source/test-target evidence, not proof of deployed assembly identity or machine-level inheritance.
`InstanceId` is a zero-operand String expression requiring durable execution. Every durable evaluation site uses
the checkpoint's native instance GUID, formatted with hyphens, including conditions, variable initializers/writes,
XML construction/root expressions and typed message writes. It is not the execution run ID. Exact source
`System.Convert.ToString(Microsoft.XLANGs.Core.Service.RootService.InstanceId)` maps to this new identity with a
migration warning; arbitrary ToString calls remain blocked. The UI offers the same expression for scratch flows.
New enum values are appended and no new serialized field is added to old expressions, preserving pinned hashes.

Stateful collectors/interpreters cannot be nested. Do not hide transport effects or claim transaction guarantees
in a nested augment/renderer. Conservative import wiring preserves unsupported semantics as Blocked nodes;
imported Billing execution and DTC/business parity are not claimed.

### Separate Billing feature pack

The external `ClientIntegration` plugin demonstrates source-specific behavior outside the host: its
`IModuleInstaller` registers the LegacyBilling field adapter and other ClientIntegration-specific modules. Reusable
legacy-compat modules (filename templates, set-context-property, XML namespace removal) live in the built-in
`Mulse.CompatibilityPack`, and the HL7 message-type augment lives in `Mulse.Hl7`. Build and deploy the external
plugin separately under `Service\plugins\ClientIntegration`, then load it in **Module Packages**. Do not add a
production host reference or load original BizTalk/.NET Framework helper assemblies. Standard descriptors
provide the editor and mapper UI without source-specific UI branches.

Native flows call a pure transform (a "UDF") with the durable-only `InvokeTransform` node: pick a Transform module,
a declared String result variable and 1-8 argument expressions (String/Int32/Boolean/null; result String of at most
65,536 characters). The call is not journaled and re-runs after a crash before the next checkpoint, so keep
transforms deterministic. A missing module fails closed. Transform code versions are not pinned yet; see the
version-pinning plan in `BizTalk-Import-Compatibility-Plan.md`.

A native `Deliver` node can also carry **Dynamic settings** (`SettingExpressions`, 1-32 keys that must not repeat a static
setting, compared case-insensitively). Each expression is evaluated when the node runs and overlaid on the static settings
(String as is, Int32 as invariant text, Boolean as `true`/`false`, other types fail). The built-in `address-part-transform`
UDF (`format` Url/Path/Mail, `part` Host/Port/Directory/FileName/MailAddress, optional `defaultPort`) parses addresses for them.
The isolated test runner records the effective settings and redacts secret-like keys.

The field adapter explicitly models the supplied schema's names and returns text metadata; it is not full XSD
validation, a source property bag, implicit credential promotion or a policy fact adapter. The namespace renderer
uses bounded secure XML parsing and fails on attribute local-name collisions. Filename generation uses explicit
time zone/culture, execution-start time, a 4096-character bound, and source-evidenced macro semantics (including
the 2001 local-wall-clock SECONDS epoch). It does no file I/O or routing. GUID output is nondeterministic at
invocation time; only a successfully checkpointed durable augment result is reused after continuation. Ambiguous
outcomes remain subject to normal native recovery holds. No transaction or exactly-once guarantee is added.
The README lists the macro contract and UI composition; import helper call sites remain blockers rather than
being auto-bound by a similar module/assembly name.

## Objects available to conversion code

- `IntegrationPayload`: name, `BinaryData Content`, content type, and string metadata. Read bytes with
  `Content.ToMemory()`/`ToArray()`, or use the shared text extensions where the content is text. Parse XML with
  DTDs prohibited and external resolution disabled. Decode strict encodings when malformed input must fail.
- `IntegrationBatch`: ordered `Payloads`, `Count`, and optional opaque `SourceReceipt`. A receipt can cover the
  whole fetched batch; do not guess which client owns pieces of it. Raw contracts support XML/binary and
  multiple schemas. They do not expose live BizTalk `XLANGMessage`, pipeline context, promoted property bags,
  message parts, orchestration variables or transaction objects. Explicitly model required parts/context.
- `ModuleStepDefinition`: module ID, node name, string settings and optional retry override. Config/secret tokens
  in normal flow settings are resolved by the host before execution. Never log resolved secrets or whole steps.
- `FlowExecutionContext`: flow/execution IDs, start time, response capture, orchestration identity/state,
  checkpoint completion, source receipts/pending receipts, delivery failures and suspension. Context is per
  execution, not a process-wide or automatically durable variable dictionary. Mutating a context is not a commit.
- `IFlowOrchestrationStateStore`: get/upsert/delete flow/correlation checkpoints, inspect flow checkpoints and
  pending source receipts. `FlowOrchestrationPayloadSnapshot.Capture/Restore` preserves payloads for persistence.
  The default store is single-host runtime-state persistence, not a distributed database or transactional outbox.
- `DecisionRuleDefinition`, mapping definitions and `PipelineDefinition` are public SDK models. They describe
  native operations; they are not an evaluator for arbitrary C#, XPath or BizTalk expression syntax.

Copy metadata before changing it: `new Dictionary<string,string>(payload.Metadata, StringComparer.OrdinalIgnoreCase)`.
Return `payload with { Metadata = metadata }` or a new payload instead of mutating another module's dictionary.
The `sourceId` metadata key identifies source-graph origin. Preserve it when downstream maps rely on it.
Do not retain context, payloads, model types or plugin delegates in host-global/static caches.

## A minimal raw module package

Create a class library targeting `net8.0` (or another supported target), reference the matching `Mulse.Modules`
SDK asset, enable nullable/implicit usings and copy private dependencies beside the plugin DLL. The sample project
uses `CopyLocalLockFileAssemblies=true` and outputs to `Service\plugins\Mulse.SamplePlugin\<TargetFramework>\`;
use a separate folder for your package. A minimal module is:

```csharp
using Mulse.Modules.Abstractions;
using Mulse.Modules.Execution;
using Mulse.Modules.Payloads;
using Mulse.Modules.Pipeline;
using Mulse.Modules.Sdk;

public sealed class PartnerContextModule : IOrchestrationAugmentModule
{
	public ModuleDescriptor Descriptor { get; } = new(
		"partner-context", "Partner context", ModuleKind.OrchestrationAugment,
		"Adds an explicitly configured partner key without changing the body.",
		[new("partner", "Partner key", "Required routing identifier, not a secret.", true)]);

	public Task<IntegrationBatch> AugmentAsync(FlowExecutionContext context, IntegrationBatch batch,
		ModuleStepDefinition step, CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();
		var partner = ModuleSettingReader.GetRequired(step.Settings, "partner", Descriptor.Id);
		var output = new List<IntegrationPayload>(batch.Count);
		foreach (var payload in batch.Payloads)
		{
			cancellationToken.ThrowIfCancellationRequested();
			var metadata = new Dictionary<string, string>(payload.Metadata, StringComparer.OrdinalIgnoreCase)
			{
				["partner"] = partner
			};
			output.Add(payload with { Metadata = metadata });
		}
		return Task.FromResult(new IntegrationBatch(output));
	}
}

public sealed class PartnerInstaller : IModuleInstaller
{
	public void Install(IModuleRegistryBuilder builder)
		=> builder.AddOrchestrationAugment<PartnerContextModule>();
}
```

Give every module a stable globally unique ID. Changing an ID breaks saved flow references. Settings keys are
contracts too; preserve defaults or migrate explicitly. A module descriptor supplies generic UI forms, defaults,
choices, formats, protocols and recommendation capabilities. It does not create a custom graphical editor.
`Number`, `Select` and `TextArea` are supported setting kinds; validate every setting again at runtime. Descriptor
recommendations do not enforce schema compatibility. Unknown selectors/inputs must fail, not produce success-shaped
empty batches. Return an empty batch only when dropping/filtering/debatching zero records is intentional.

## Typed models and JSON

Optional bases: `TypedFetchModule<TOut>`, `TypedParseModule<TOut>`, `TypedAugmentModule<TIn,TOut>`,
`TypedRenderModule<TIn>` and `TypedDeliverModule<TIn>`. They deserialize the native JSON payload convention and
surface shape errors with payload/module identity. Typed augment is per-payload one-to-zero/one; use raw interfaces
for envelopes, multi-part documents, batches, streams or one-to-many operations. Native graph edges remain
schema-agnostic even when the code inside a module is strongly typed.

`TypedTransformModule<TIn,TOut>` is the optional typed value-transform base. Register it using the ordinary
`AddTransform<T>()` installer API and implement its protected `TransformAsync` method. It accepts exactly one
non-null JSON value, deserializes an isolated typed input and serializes the result back into a JSON value.
A null return omits the target, unlike `StructuredAugmentModule`'s JSON-null payload. Mapping a whole record,
a nested object or an explicitly selected repeated item uses the same transform and normal module leases.
Cancellation is checked before and after the method; serialized input/output retain the existing
1,000,000/4,000,000-character bounds, checked after materialization where necessary.

For collectible typed plugins, use a **package-local source-generated** `JsonSerializerContext`, include every
input/output/nested contract and override `SerializerOptions` with its options. Match the SDK's camel-case Web
convention. See `SamplePluginJsonContext` and the typed sample modules. Reflection-based JSON serialization can
retain plugin types in process-wide emission caches and prevent unload. Avoid passing plugin model types to
shared host serialization/caches. Custom CLR objects are not persisted by reference: define a versioned wire
contract and serialize them into bytes/metadata or explicit checkpoint state.

### Mapping starters and declared JSON contracts

Parsed-data Protocol has a collapsed **Build a custom mapping plugin (developer)** panel. Choose one
non-sensitive object example, a nested object or an example repeated item to download a C# project ZIP.
It contains editable `InputData`/`OutputData`, nested classes, a typed transform method, package-local JSON
context and normal installer. The initial method copies fields; implement your mapping and review output
shape, requiredness, nullability and cardinality. Explicit JSON-name attributes preserve case-distinct and
awkward names; generated sample properties are optional/nullable. Null-only values and empty arrays use
`JsonNode?`; duplicate names and heterogeneous item shapes require correction. No sample values are emitted,
and nothing is compiled, installed or executed by generation. Adjust the SDK project reference, build outside
the service and install/load through the normal operator-controlled package workflow.

For a mapping-specific transform, open a parsed-data transform editor and expand **Create a custom transform**. The
C# starter exposes the ordinary `ITransformModule` implementation path; implement and test the module, register it
with `AddTransform<T>()`, build/package it, then load it under **Modules > Module Packages** and use **Refresh
modules** in the designer. The transform remains a trusted plugin. Synthetic mapping preview asks for explicit
trust before invoking it, but does not sandbox its code.

The six typed bases also implement optional `IModuleDataContractProvider`. `ModuleDataContracts.Describe`
uses actual serializer metadata without reading data-property values; custom converters, polymorphism,
recursion, unavailable metadata, extension data and limits produce explicit unknown shapes. For collectible
CLR types, supply a package-local `JsonSerializerContext` directly through `SerializerOptions`, as the starter
does. SDK inspection reports reflection/wrapped resolvers as unknown rather than populating reflection-emission
caches that could prevent unload; this does not change existing unbound processing. Raw modules can
opt in to this versioned JSON-only contract deliberately. Do not return CLR types, converters or delegates,
or hide executable work in discovery. Providers and constructors remain trusted in-process code.

The module catalog exposes `supportsDataContract`; `GET /api/modules/{moduleId}/data-contract` inspects the
current module under a normal lease and returns detached shapes, package identity and a SHA-256 fingerprint,
not sample data. Protocol can use an explicitly chosen output/item shape as transient relative input-tree hints;
it does not infer repeats or attach validation. Design's collapsed custom mapping panel and advanced transform
settings require explicit review before storing `__dataContract` in normal step settings. This reserved key
binds the declared JSON structure; invalid/changed bindings fail before typed processing. Existing unbound
modules retain their behavior, and matching contracts remain usable after normal reload. Fingerprints do not
pin binaries, prove behavior or replace value validation. Use package-local generated contexts and avoid
host caches of collectible metadata/types; discovery does not introduce a second loading mechanism.

## Calling other extensions

Inject `IModuleInvoker` to call value transforms with ordered JSON values and settings. Inject
`IRenderModuleInvoker` to invoke a renderer over a batch. Both acquire/release host-managed package leases;
never find assemblies or instantiate another package's implementation yourself. Neither currently exposes
arbitrary fetch/parse/augment/deliver invocation or child-workflow orchestration.

Normal module IDs and known mapping/dispatch references participate in saved-flow dependency checks. Arbitrary
module IDs hidden in custom settings or chosen by custom code are **not automatically discovered**. Prefer the
native map/renderer dispatch for configured choices. If you add another dynamic reference format, extend/test
host dependency discovery before claiming saved-flow unload protection; invocation leases protect active calls
only. Nested dispatch is deliberately unsupported. Do not call delivery modules behind renderer invocation.

## Lifecycle and hot loading

1. Build/package a trusted plugin and dependencies into its own plugin directory.
2. Open **Modules > Module Packages** and register/load the compatible package. Newly discovered packages
   are initially unloaded. The catalog scan runs about every five seconds.
3. In an open designer, use **Refresh modules**; existing canvas/settings are preserved. Descriptors populate
   node and mapping-transform controls. Save ordinary module IDs/settings in the flow.
4. Disable affected flows and wait for active work before planned replacement. Reload/unload uses collectible
   assembly contexts and active/saved dependency guards. Keep packages with pending work available; code-version
   snapshots are not automatically pinned for the lifetime of a persisted batch.

Host DI can supply shared host services, `ILogger<YourModule>`, `TimeProvider` and registered invokers/state store.
Build plugin-local helpers inside your package: the host rejects resolution of plugin-owned service types/keys
through its root container to avoid collectible-type cache roots. Dispose resources and detach subscriptions
when module/registration lifetimes end. Do not start detached tasks/timers that outlive a lease. Loading a package
is permission to execute trusted server code with the Service process's permissions.

## Sources, waits, retries and external effects

An `IFetchOutcomeModule` returns a serializable receipt describing the acquired input. Honor
`context.PendingSourceReceipts` so held messages are not fetched again. The runtime captures receipts before
parse and calls `OnProcessingCompletedAsync` after a terminal outcome, potentially in a new module instance
following restart. Make callbacks idempotent. A failed outcome does not prove that no destination received data.
Keep credentials in settings/config, not opaque receipt values if avoidable; runtime-state storage may be
plaintext unless encryption is configured.

Use native checkpoint/collector modules for their documented bounded waits. Merely awaiting `Task.Delay` inside
a plugin is not a durable wait. There is one orchestration instance/completion slot per context; combining
Timed batch release requires an explicit timezone. Ordinary retries
resume saved stage inputs, not an arbitrary call stack; side effects before an exception can repeat. Do not
swallow cancellation or simulate rollback with a success return. Compensation is not a distributed transaction.
For ambiguous/partial delivery, require receiver idempotency or operator reconciliation before replay.

`DurableBatchSchedule` exposes explicit first-message policy interval/BatchTime deadline calculation and
persisted-state validation. The collector's metadata mode pins the original timing facts and reuses them on
replay; do not rebuild deadlines from a newly created plugin instance's current clock. See the README for its
strict input/DST contract and deliberate differences from legacy invalid-input fallbacks. The native
`xml-batch-envelope-augment` exposes payload count and ordered original XML roots to header/body/trailer
renderers; it does not infer a business-record count or translate legacy maps. The same descriptors are
available to scratch-built and disabled imported flows.

## BizTalk developer migration and generated stubs

The importer analyzes project ownership, maps, policy exports, bindings, ODX shape inventory and pipeline
component names/property names. Existing conservative native proposals include supported XML links/constants,
simple decision expressions and XML field-rule policies. These are reviewable proposals, not automatic executable
orchestration equivalence. Generated C# scaffolds are available from the import UI and scaffold download endpoints.

- Orchestration scaffolds identify untranslated complex decisions/control-flow categories.
- Pipeline scaffolds contain stage/component inventory and property **names**, not deployment property values.
- Untranslated stubs compile against SDK public contracts and deliberately throw `NotSupportedException`.
  Automatically bound ODX source additionally executes the bounded subset below, but unresolved bindings still
  block it before effects. Neither artifact is silently wired/approved by registration.
- Downloading a source stub is not a complete plugin project. Add it to a package, supply an installer, implement
  the appropriate native interface(s), build and test. A receive/send pipeline often needs different parse,
  augment and render modules rather than one augment preserving an opaque component call.

For a legacy helper, explicitly identify body type, metadata/context reads/writes, ordering, external calls,
encoding/culture/timezone, assembly identity, error results and cancellation. Wrap compatible existing code where
appropriate; do not invent its behavior from its name. For every dynamic map, define a finite reviewed mapping
from source identity to registered renderer/settings. For ODX branches/loops/listen/scope, preserve hierarchy,
branch priority, message variables, correlation, durable continuation and exception/transaction semantics; a
flat list of modules does not capture those semantics.

Complete automatic translation remains a stretch goal beyond the bounded compiler below: accept only
constructs whose semantics are represented and tested, retain source locations/unsupported diagnostics,
and generate failing developer stubs otherwise. No source expression is executed simply because import
recognized it. The imported-flow execution gate remains closed until complete translation/verification exists;
editing the report or providing secrets cannot approve it.

## Structured ODX SDK and explicit bindings

`Mulse.Modules.Orchestration` exposes a version-1 source model and a bounded structural executor:

- `OdxProgramReader.Read(sourceText)` / `ReadFile(path)` / `ReadFileAsync(path, cancellationToken)` retain
  ordered children, parent IDs, source lines, OIDs, parent-link names and all direct designer properties,
  including expressions. XML external entities/DTDs are prohibited. Input is limited to 8,000,000 characters,
  10,000 elements and 64 nesting levels. `OdxProgram` / `OdxNode` can round-trip through JSON.
- The import UI's **Download developer control-flow model (.json)** exports the selected orchestration via
  `POST /api/biztalk-import/control-flow/download`, using the same request as the scaffold downloads. This
  is an explicit private-source export: unlike the saved names-only report, it contains literal property
  values and expression bodies. Do not publish it or treat it as sanitized configuration.
- `OdxExecutionFrame` carries the original `FlowExecutionContext`, current `IntegrationBatch`, module step,
  named message batches, JSON variables and current caught CLR exception. Developers explicitly bind node
  IDs to `OdxActivity`, `OdxCondition` and `OdxTransactionScope` delegates in `OdxExecutionBindings`.
- `OdxProgramExecutor.ExecuteAsync` requires the complete selected `ServiceDeclaration`, preserving ordered
  first-match branches/final else, sequential construction/body groups, zero-or-more loops and nested local
  catch scopes. Service declaration bindings initialize before its single body, including port declarations
  stored after that body in source XML. All required bindings, including untaken branches, are checked before
  any bound activity. Declarations, receives, sends, listen/delay, assignments, rules, helper calls and metadata children are
  **not silently skipped**: the corresponding activity binding owns their full semantics.
- Conditions can use the automatic typed compiler below or explicit developer bindings; arbitrary source C#
  is never executed. Transaction markers require an explicit enclosing-scope transaction delegate. Its body
  includes local catch handling, so the adapter must establish and verify appropriate rollback/commit behavior;
  no BizTalk/SQL/distributed transaction semantics are inferred. Exceptions from the transaction adapter itself
  escape that scope.
- Catch matching uses CLR exception inheritance/full names without loading a type from source. Fault-message
  catches are unsupported. Cancellation and execution-limit exceptions bypass source catches. Loops stop
  after 10,000 iterations; one execution has at most 100,000 control-flow operations. Activity code must
  still honor cancellation and enforce its own I/O/resource limits.

For example, inside a raw augment implementation, after selecting a service and preparing complete bindings:

```csharp
var frame = new OdxExecutionFrame(program, serviceContext, inputBatch, step);
await new OdxProgramExecutor().ExecuteAsync(
    program, serviceDeclaration, bindings, frame, cancellationToken);
return frame.Batch;
```

`OdxProgramExecutor` executes an explicitly bound **in-process** subset; its frame/program counter are not
durable. Suspension alone does not create a resumable continuation. For persisted execution use the separate
`OdxDurableExecutor` described below. Neither executor approves imported drafts or infers transactions.
Existing helpers/pipelines have not been rewritten. `OdxControlFlowTests` exercise in-process execution,
including a native flow with parse/render/delivery; `OdxControlFlowApiTests` verify scoped downloads.

## Automatic typed ODX expressions and retained stubs

`OdxAutomaticBindings.Compile(program)` automatically binds supported decision/loop expressions and scalar
assignment shapes to the structural executor. `Diagnostics` records each original node ID/source line as
`Translated`, `Structural` or `RequiresBinding`. These are syntax/structural classifications, not proof that
schema facts, all input types or external behavior have been supplied. Diagnostics retain the original
compilation result even after developers add bindings.

The supported expression subset is string/Boolean/Int32/null literals and typed JSON facts, dotted member
access, checked integer arithmetic, comparisons, same-type equality, short-circuit logic, parentheses,
ordinary C# string escapes, comments, bounded two-argument `Regex.IsMatch` and parameterless `ToString()` on
non-null scalar facts (invariant Int32 formatting, never CLR object invocation). Exact fully qualified promoted
property reads use `frame.Messages[messageName]` and require exactly one payload and an existing metadata key;
metadata values remain strings, not inferred schema types. Statements support scalar `=`, `+=`, `++`, `--`
and semicolon-separated sequences. Unsupported syntax anywhere rejects the whole shape before any statement
in that shape executes. Limits are 65,536 characters, 8,192 tokens, 64 parsing levels, 256 binary operations
and a 100 ms timeout per regex match.

Developers must provide schema/message adapters and explicitly initialize facts not covered by supported
source initializers in `frame.Variables`. Unknown roots, missing promoted properties, invalid object access,
type mismatch and overflow fail explicitly. A missing member of an existing JSON object is null; strings are
never implicitly parsed into numbers/booleans. This is not arbitrary XML distinguished-field support.
Explicit service-level String/Int32/Boolean `InitialValue` expressions are now automatically initialized and
type-checked before the service body, even if metadata lists the body first. These source initializers take
precedence over preloaded facts and persist without reinitialization on resume. Duplicate service variables
are rejected; scoped/shadowed, missing-initializer, constructor-backed and non-scalar declarations remain explicit
bindings, as do DateTime/XML operations and arbitrary CLR/helper calls. No defaults or CLR constructors are inferred.

```csharp
var compilation = OdxAutomaticBindings.Compile(program);
// Supply reviewed activity/schema bindings and transaction adapters here, keyed by source node ID.
compilation.EnsureComplete(serviceDeclaration, cancellationToken);
var frame = new OdxExecutionFrame(program, serviceContext, inputBatch, step);
await new OdxProgramExecutor().ExecuteAsync(
    program, serviceDeclaration, compilation.Bindings, frame, cancellationToken);
```

`EnsureComplete` uses the executor's side-effect-free `Validate` against the current bindings; explicitly
binding an activity owns its child metadata, and a transaction marker requires a delegate on its containing
scope. It checks all branches before effects, including untaken branches. No-argument `EnsureComplete()` is
available for models containing exactly one service. Explicit bindings can deliberately retain failing helper
stubs; installing such a binding does not prove its implementation or permit imported execution.

Each supported single-service source now exports `TranslatedOdx_*.cs` and `.translation.json` alongside the
existing starter artifacts. Generated C# embeds the private source model, runs the automatic compiler and
requires complete bindings before creating/executing a frame. It compiles against the public SDK without
host global usings. Translation reports omit literal expressions; malformed or multi-service sources produce
an explicit blocked report instead of an empty successful result. Neither artifact is persisted into the
sanitized migration inventory. Keep source-bearing downloads private. Generated code still needs a package,
installer, schema/transport/component implementations and tests; it is not automatically installed in drafts.

`OdxAutomaticTranslationTests` verifies actual automatic nested branch/loop execution, typed syntax, rejection,
limits and binding preflight. `OdxGeneratedTranslationTests` exercises real import/export, compiles generated
C# and verifies retained helpers still fail explicitly. These compiler tests do not establish full imported
Billing equivalence.

## Persisted ODX execution and message adapters

`OdxDurableExecutor` uses `IFlowOrchestrationStateStore` to persist an explicit nested execution stack, typed
facts, named messages, replies, accepted message IDs, source receipts and listen choices. Use it under the
host's per-flow execution lock; the store is single-host, not a distributed lock/CAS service. Store keys are
case-insensitive: SDK callers must encode case-sensitive instance values into distinct keys; the installed native
node uses SHA-256 digests and limits source instance values to 2,048 characters. Supply a stable binding version:
changing the source model, bindings or interpreter semantics blocks pending-instance execution before effects.
The scoped-correlation runtime pins a new interpreter revision; finish existing instances under their previous pinned
runtime/definition rather than rewriting cursor hashes or discarding held work.
`OdxDurableBindings` combines automatic scalar bindings with explicit receive-subscription and UTC-deadline
factories. Receives require one payload and exact ordinal port/correlation matches, plus operation and
Request/Response identities when specified. Listen races persist all deadlines on entry; an already-due timer
wins over a later message, which remains unconsumed. A resumed scope catch exposes the original message/stack
and exception type metadata, not the original CLR object.

`OdxReceiveBindings.Bind` compiles receive/send-initialized correlation declarations local to services and scopes,
using exact source OID `StatementRef` targets and fully qualified correlation types. Supply sibling source models
for external type definitions; their services are never executed. Each set requires exactly one initializer and
lexically contained receive/send uses; correlation parameters are rejected. Scoped declarations initialize before
scope statements on each entry; their snapshots persist across waits and are removed on exit or exception unwind.
Following receives/sends use pinned promoted-property snapshots, not the latest input. Every correlated send requires
one named payload. Missing, mismatched, case-changed, uninitialized or reinitialized properties fail before transport
or its effect intent. Multiple sets are validated before any snapshot changes publish. Filters support up to 128
AND Equals/Exists predicates; Equals accepts string/Boolean/Int32 literals, and promoted keys/string values are ordinal.
Unsupported predicates, ambiguous types and activation topology fail explicitly. Supported activation is one first-body
activating receive followed by explicitly non-activating receives. Deterministic `AcceptedReceives` and `PreparingSends`
callbacks may update only the frame; they must never perform external effects. These hooks belong to the durable
executor; the in-process executor's activity collection alone does not run them.

A rejected new activation creates no checkpoint and accepts no receipt. An unmatched arrival at an existing wait
neither acknowledges nor fails current/retained source receipts and is excluded from generic stage retries.
It must be routed/reconciled explicitly; this is not a general MessageBox subscription router.

Every external activity persists intent before invocation. An unresolved intent freezes automatic replay;
reconcile the destination before attempting recovery. Checkpoint failures bypass source catches and host
stage retries. Only reviewed deterministic frame-local activities belong in `FrameLocalActivities`; arbitrary
plugins, renderers and helpers are not assumed pure. Safely persisted running positions without a wait are
scheduled for idle continuation; completed/faulted/ambiguous positions remain held for downstream completion
or reconciliation. There is no operator reconciliation API yet. Atomic/long-running transactions are rejected:
a local checkpoint is not a BizTalk/DTC transaction.

`OdxMessageBindings` supplies reviewed adapters for complete GetType/transform statements, named-message
copies, explicit ordered renderer-stage pipeline equivalents, logical sends and request-port Response sends.
Dynamic map identities are allowlisted; `Type.GetType` is never executed. Renderers use `IRenderModuleInvoker`
leases, and multi-input argument order is retained. Complete map shapes may append promoted-property writes to
the transform output; all values are evaluated before rendering and stale output-fact reads are rejected.
Billing's XML trailer prefix (`new XmlDocument`, `LoadXml`, message assignment, then a single-input transform of
that same message) is compiled with bounded XML parsing, DTD/external resolution disabled, and no CLR constructors.
The XML temporary and transformed output publish only after rendering succeeds. This is not arbitrary DOM support.
Message replacements invalidate stale typed facts. These adapters do not compile original `.btp` components,
infer XML distinguished fields or translate helpers.

The installed **Durable ODX program** (`odx-program-augment`) exposes the supported subset in the Designer.
Configure private `programJson`, initial typed facts, stable source ID/instance metadata, exact incoming port,
operation/message identity, additional pinned correlation keys, explicit `{nodeId, seconds}` native timers,
visual dynamic-map choices, output message and optional reply port. `referencedProgramsJson` supplies an array of
up to 32 private source models for external correlation types. Set `correlationMetadataKey` blank to derive
instance keys from the exact property tuple of correlation sets initialized by the first receive; otherwise
its default `group` selects the explicit metadata key. Source-derived tuples preserve case and field boundaries
in the case-insensitive host store. This mode does not infer send-initialized/scoped correlation routing.
The node binds scalar expressions, copies, complete maps/trailers, replies, supported source correlations/receives and
explicit scalar service initializers. `sendsJson` supplies up to 128 adapters for exact non-Response source Send IDs:

```json
[{"nodeId":42,"module":"document-repository-store","settings":{"path":"{{config:billing-output}}"},"pipeline":[{"module":"xslt-render","settings":{"xsltPath":"{{config:billing-xslt}}"}}]}]
```

Use the source-model's actual node IDs, verified module IDs/settings and reviewed pipeline equivalents; this example is
not a Billing configuration. Pipeline entries run in order (at most 32) on the outbound batch without replacing the
source named message used by later sends/replies. `IDeliverModuleInvoker` leases delivery modules; setting
`expectsResponse=true` requires `IRequestResponseDeliverModule`, returning responses for native capture rather than
silently dropping them. This is not a named ODX response-receive router. Both renderer and delivery dependencies are
tracked for availability and package unloading, including config-backed plans. Stages/sends run under the existing
external-effect journal; an ambiguous failure freezes replay, not an automatic resend. Setting-level retry/compensation
inside this adapter is not provided. Other declarations, helpers and transactions still require translation.
The Designer now provides named-send selection, delivery/settings/response controls and ordered stage editing for
`sendsJson`; developers need not hand-write adapter JSON. The generic `render-pipeline` renderer exposes the same
stage editor for scratch routes and dynamic renderer choices without ODX. It accepts 1-32 stages in `stagesJson`,
uses host renderer leases, and rejects nested pipelines/dispatch stages. Dependencies include each stage; helper
implementations are never substituted automatically. Native timer seconds do not interpret source DateTime
expressions. Private ODX source/program authoring is still a typed editor, not a graphical control-flow builder.
Keep all source-bearing JSON private.

The host polls persisted deadlines without fetching or replaying upstream steps. Source acknowledgements wait
for downstream completion; delivery/source-notification retries retain their own stages. Pending checkpoints
prevent unsafe definition/configuration edits and destructive maintenance. Stable message IDs must be unique
per source event within an instance; reusing an ID for different content violates the receive contract. One
ODX node is allowed per flow, without other stateful collector nodes or conditional execution. Limits include
64 stack levels, 10,000 loop iterations/accepted messages/payload snapshots, 100,000 persisted operations,
12,000,000 payload bytes and 24,000,000 serialized checkpoint characters.

`OdxDurableContinuationTests`, `OdxSourceReceiveTests`, `OdxMessageBindingTests`, `OdxOutboundRuntimeTests`,
`OdxNativeRuntimeTests` and `OdxNativeUiTests` verify restart, exact source filters/correlations/operations, independent clients, XML trailers,
retained replies, ambiguous writes/effects, real XSLT leases, idle polling, downstream retry and visual map settings.
These are native/synthetic tests, not end-to-end equivalence of the imported Billing project.
Imported drafts remain disabled and original helper stubs remain deliberately untranslated.

## Verification checklist

- Compile against the current SDK without relying on the host's internal/global usings.
- Unit-test real transformations, metadata preservation, schema/encoding mismatch, zero/multiple records,
  invalid settings, cancellation and measurable limits; never use production messages/secrets for tests.
- Run a composed flow through real source/parse/map/policy/render/delivery code with synthetic golden fixtures.
- Test idempotent source callbacks, retry after partial effects, disk restart, disabled flows, and concurrent runs.
- For plugins, test real load/invoke/reload/unload and weak-reference context collection, not just catalog presence.
- Test the UI saves/reopens the same definition and previews match runtime behavior. Test unsupported definitions
  remain repairable and never become a partially executed successful flow.

Run the existing solution build and relevant `Service.Tests` cases; `ModulePackageLifecycleTests`,
`BizTalkOrchestrationScaffoldTests`, `SourceOutcomeTests`, `DurableBatchTests`, `TimedDurableBatchTests` and
`ManualBatchReleaseApiUiTests` provide executable examples of these boundaries.
