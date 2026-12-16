# Mulse: integration at a glance

Mulse is an in-development integration platform for designing and operating data flows. It brings a visual flow designer, configurable connectors, mapping tools, and operational visibility together in one workspace, with .NET extensibility when a built-in module is not enough.

**Status: not production-ready.** Mulse is intended for evaluation and development. Validate behavior, security, failure recovery, and external effects before connecting real systems. Its inbound HTTP endpoint is anonymous and must not be exposed to untrusted networks.

## Why Mulse?

- **See the flow:** design fetch, parse, transform, render, and delivery steps in a browser.
- **Connect and reshape data:** work with files, HTTP, SQL Server, XML, JSON, Excel, HL7, and other supported formats and endpoints using built-in modules or plugins.
- **Make decisions visible:** configure conditional routes, priorities, and unmatched-message policies; preview routing with synthetic messages before running a flow.
- **Explore migration:** inventory BizTalk artifacts and create disabled drafts with diagnostics highlighting missing evidence and unsupported behavior.
- **Inspect operations:** review flow status and available execution history, with selected retry and quarantine workflows for deliberate recovery.
- **Extend where needed:** build trusted .NET modules for custom connections, transformations, and delivery behavior.

Mulse can support evaluation of BizTalk replacement scenarios, but it does not automatically reproduce a deployed BizTalk environment or establish equivalence.

## Capabilities

### Visual flow design

Build a pipeline from independently configured source, parsing, augmentation, rendering, and delivery steps. Arrange the graph, inspect step properties, and review a flow before enabling it. Shared conditions allow a flow to route messages to all matching destinations or the first matching route. An explicit default handles messages that match no normal route; unmatched messages can instead be skipped, fail the batch, or enter routing quarantine.

Synthetic condition previews show routing decisions without fetching, rendering, delivering, or creating a quarantine. Saved route order determines first-match priority; canvas position does not.

### Mapping and transformation

The mapping workspace brings together native XML mapping, custom XSLT, parsed-data maps, ordered renderer pipelines, and metadata-selected map choices. Synthetic previews do not invoke flow delivery stages; acknowledged trusted plugins run in process and can themselves perform I/O. Preview samples are examples, not schemas or runtime contracts.

Schema authority depends on the map format:

- **Parsed-data maps (JSON/XML/text normalized to JSON):** sample inspection discovers paths and record counts for authoring. Those discoveries do not constrain runtime field types, namespaces, required fields, or record cardinality. The saved map's paths, missing-value policy, and mapping structure define execution; incoming records can vary in values and count.
- **Native XML maps:** schema-inspector paths, scalar/complex shape, namespace URIs, and occurrence details guide map authoring; XSD datatype constraints are enforced only through validation. XSD validation is a runtime constraint only for version 2 maps with explicit `SourceSchemas` and/or `TargetSchemas` attached and the corresponding `ValidateSource`/`ValidateTarget` option enabled. With no attached schema, or validation disabled, those XSD-derived facts are not enforced. XML well-formedness and the map's own paths, namespaces, and repeat/first-occurrence rules still govern transformation. Validation flags default on for authored version 2 maps, while BizTalk-imported maps embed schemas with validation flags off until the author opts in.
- **XSLT maps:** the stylesheet is the runtime authority. XSLT rendering requires well-formed XML, but does not validate inputs or outputs against an attached XSD; a sample does not supply one. Renderer pipelines and metadata-selected choices use the selected renderer/map behavior and do not infer schema validation from preview samples.
- **Join field mappings:** configured left/right/literal/transform mappings define output behavior; there is no attached-schema validation contract inferred from sample rows.
- **Native and ODX orchestration:** native typed XML facts require exact expanded-name paths, exactly one element at every step, a simple non-nil final element, and valid lexical values for their explicit String, Int32, or Boolean type. Imported schema-derived bindings can select those constraints; they do not validate the rest of the message against an XSD. Native render nodes and ODX map/pipeline bindings delegate to the selected renderer and its explicit settings, including any schemas attached to a native XML map; they do not infer validation from message declarations or samples.
- **XML/XSD parsing and flat-file schema rendering:** the XML/XSD parser validates only when explicit `schemaPaths` are configured; its optional expected-root check is separate. The flat-file renderer requires an explicit `schemaText`; that schema drives supported output names, namespaces, order, cardinality, and field formatting, and incompatible structures fail closed. It is not a schema inferred from samples or a general validation claim for every scalar XSD type.
- **HL7 schema adapters:** `hl7-schema-parse` and `hl7-schema-render` require explicit `schemaText`, used as a structural description rather than full XSD validation. The parser chooses declared roots, maps segment/field positions and rejects repeated nonrepeating fields, but does not enforce scalar XSD types, minimum occurrences, or exact finite maxima above one. The renderer matches a root by expanded name or, if unique, local-name fallback; it matches descendants by local name and can emit repeated fields even when the schema does not declare them repeating. Unknown fields/segments and other structural cases follow the adapter's settings and checks, not general XSD validation.

For a conservative subset of inline XSLT 1.0, a graphical canvas connects paths, constants, outputs, repeats, and conditions. Edit node properties with source review, sample comparison, explicit apply, and undo; structural changes remain source-only. Unsupported stylesheets remain read-only in that visual workflow; arbitrary XSLT-to-visual conversion is not supported. Native mapping definitions and handwritten XSLT retain their respective authoritative sources. A matching sample is not proof of equivalence.

### Integrations and extensibility

| Area | Examples |
|---|---|
| Sources | File system, SFTP fetch, HTTP inbound, SQL Server lookup, document repository, and flow links |
| Formats | JSON, XML/XSD, flat files, Excel worksheets, and HL7 v2 |
| Delivery | File system, HTTP, SQL Server execution, email, document repository, and flow links |
| Customization | Loadable .NET packages for fetch, parse, augment, render, deliver, and field-transform modules |

Availability depends on the loaded module packages and their settings. For example, SFTP fetch is provided, but there is no shipped SFTP deliver module. Plugins run as trusted code with Service permissions, not in a sandbox. See the [module developer guide](../Module-Developer-Guide.md).

### BizTalk migration assistance

Analyze supplied BizTalk source and supporting artifacts to inventory orchestrations, maps, schemas, pipelines, and dependencies. Mulse can propose supported translations and produce diagnostics or scaffolds where it cannot safely translate behavior.

Imported flows with migration metadata remain disabled and blocked from execution; there is no manual approval override. A draft, generated scaffold, or successful sample comparison is not proof of production parity. Deployed bindings, business rules, side effects, and operational behavior still require independent evidence. See the [compatibility plan](../BizTalk-Import-Compatibility-Plan.md).

### Operations and optional AI assistance

The workspace provides flow management, module administration, configuration references, and—when supported by the configured storage—execution and message history. Routing quarantine can hold an unmatched post-augment batch for inspection and deliberate recovery. Retries and recovery cover specific supported situations; they do not roll back external effects or guarantee exactly-once delivery.

An optional AI assistant can explain or propose flow changes. It is disabled by default, is separate from runtime execution, and requires explicit review before a proposal is applied to an unsaved draft. Provider requests can contain prompts and a redacted draft snapshot; review the disclosure and do not send secrets or sensitive data.

## Technical overview

| Topic | Summary |
|---|---|
| Architecture | ASP.NET Core Service and API, Blazor Server UI, .NET 11 host; trusted module packages provide integration behavior. |
| Flow model | Fetch → parse → ordered augment steps → route-specific render and deliver actions. Sources may form an acyclic dependency graph. |
| Execution | On-demand, interval, and supported push triggers; routing decisions use post-augment messages before outer-route rendering. |
| Storage | SQLite by default, with SQL Server and PostgreSQL providers available. Legacy JSON storage has more limited operational history and durability. |
| Security | OIDC protects management UI/API access. Inbound HTTP is intentionally anonymous. Optional at-rest payload encryption does not replace network, host, backup, or key protection. |
| Recovery | Saved retries, source notifications, quarantine, and confirmed delivery apply only to supported contracts and scenarios. Inspect outcome and detail; external effects may already have occurred. |
| API | The Service exposes authenticated management endpoints; the Development environment provides `/openapi/v1.json`. Running a flow through the API performs real work. |
| Deployment | Local evaluation via .NET Aspire or Docker Compose. The platform is not an active-active coordinator or a general distributed transaction system. |

## Explore further

- [Quick start and project overview](../README.md)
- [Screenshots](screenshots.md)
- [Detailed technical reference](technical-reference.md): setup, authentication, execution, storage, mapping, recovery, APIs, and limitations
- [Docker Compose guide](docker-compose.md)
- [Module developer guide](../Module-Developer-Guide.md)
- [BizTalk import compatibility plan](../BizTalk-Import-Compatibility-Plan.md)
- The synthetic SpaceTrax presenter walkthrough is in `demo\TECHNICAL-DEMO.md` of the sibling `Mulse.SpaceTrax` repository; it does not verify installed flows.
