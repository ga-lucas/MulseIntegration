# Service container publishing

The Service image runs on a Linux container engine: natively on Linux, or through Docker Desktop in Linux container mode on Windows or macOS. This does not change how you run the .NET project directly on Windows. The Keycloak and PostgreSQL images used by Aspire and `compose.auth.yml` already run on the same Linux engine, including on x64 and ARM64.

## Build and run with Docker

From the repository root:

```powershell
docker build -f Service\Dockerfile -t mulse-service .
docker run --rm -p 127.0.0.1:5210:8080 --mount type=volume,source=mulse-service-data,target=/app/Data -e ASPNETCORE_ENVIRONMENT=Development mulse-service
```

This loopback-only example lets you check `http://localhost:5210/health` and persists the default SQLite database in `mulse-service-data`. It does not configure sign-in. For authenticated calls, set `Authentication__Authority` to the issuer that issued the tokens, and ensure the Service container can reach that issuer's discovery and signing-key endpoints. `localhost` inside Service refers to that container, not Keycloak or the Docker host. Use HTTPS for the issuer outside Development.

The image runs as a non-root user (`1654`). Make bind-mounted data and output directories writable by that user. Flow paths must refer to files the container can see; mount those files and replace any host-only paths in existing flows. To use a plugin, mount its package directory under `/app/plugins` and ensure it and any native dependencies support the container platform.

## Opt in to isolated data stages

Service publishing places the worker in `flow-worker/` beside `Service.dll`. Enable the experimental worker only after publishing the Service and its worker together. For a framework-dependent container, set the following environment variables (the .NET host is `/usr/share/dotnet/dotnet` in the standard .NET ASP.NET image):

```text
FlowWorkers__IsolatedDataStages=true
FlowWorkers__DotnetPath=/usr/share/dotnet/dotnet
FlowWorkers__AssemblyPath=/app/flow-worker/Mulse.FlowWorker.dll
```

For a self-contained RID publish, configure the worker apphost directly instead; use `Mulse.FlowWorker.exe` on Windows or `Mulse.FlowWorker` on Linux. Do not combine this setting with the host-plus-assembly pair:

```text
FlowWorkers__IsolatedDataStages=true
FlowWorkers__WorkerExecutablePath=/app/flow-worker/Mulse.FlowWorker
```

Optionally set `FlowWorkers__ValidateOnStartup=true` to require a real worker handshake and clean shutdown before the Service becomes ready. A failed probe prevents startup; it adds one short worker launch to cold start.

For a local framework-dependent publish, use the absolute path to the `dotnet` executable and the absolute path to `<publish-directory>\flow-worker\Mulse.FlowWorker.dll`. The setting is off by default. Configure a worker path for the exact published Service version; do not point at a different checkout's worker. Control protocol v2 rejects older worker versions, so deploy and roll back the Service and worker artifacts together. A mismatched worker fails its handshake; it does not fall back to compatibility execution. The authenticated `GET /api/workspace/processing/workers` operations endpoint reports pool capacity, tracked flows, process IDs, and worker states (including backoff/held failures); it returns an empty disabled snapshot when isolation is off. `FlowWorkers__StageTimeoutSeconds` defaults to 300. Isolated stages include the built-in JSON, flat-file, XSD-aware XML and XML-envelope debatch parsers, plus JSON/XML/flat-file and CompatibilityPack XML mapping, XSLT, SOAP-envelope, XML child-select, namespace-removal and flat-file-schema renderers. Fetch, augment, delivery and plugins remain in the Service process; the worker boundary provides crash containment, not sandboxing or full-flow recovery.

Compatibility execution remains the default. The release-gate workflow defines framework-dependent and self-contained worker launches on Windows and Linux, starts the Linux container with isolation and the worker startup probe enabled, and runs database-backed fencing/recovery tests on Linux. Local Windows-host provider/recovery tests also passed against SQLite and temporary PostgreSQL 16/SQL Server 2022 containers; Windows-native database-server deployments and hosted Windows-provider results are not qualified, and JSON-mode worker recovery remains unverified. Workflow execution must pass before these publish lanes are considered release-qualified. Built-in parser inspection is worker-routed when isolation is enabled; plugin discovery, initialization, reload, disposal and transform previews still execute in the Service. The Storage page exposes a held-worker reconciliation action that requires confirmed exit; uncertain assignments or external effects still require manual inspection. To roll back this opt-in slice, unset or set both `FlowWorkers__IsolatedDataStages` and `FlowWorkers__IsolatedJsonParsing` to `false`; no persisted formats or database schema change.

## Publish an archive with the .NET SDK

Create a Linux x64 archive without a local Docker daemon (`linux-arm64` targets ARM64):

```powershell
dotnet publish Service\Service.csproj -c Release -r linux-x64 --self-contained false -t:PublishContainer -p:ContainerArchiveOutputPath=mulse-service.tar.gz
docker load --input mulse-service.tar.gz
```

The SDK image does not pre-create writable runtime directories. For a disposable smoke test, mount temporary filesystems for these paths:

```powershell
docker run --rm -p 127.0.0.1:5210:8080 -e ASPNETCORE_ENVIRONMENT=Development --tmpfs /app/Data:uid=1654,mode=0700 --tmpfs /app/Runtime:uid=1654,mode=0700 --tmpfs /app/SampleData/Outbox:uid=1654,mode=0700 mulse-service:latest
```

For persistence, replace the `/app/Data` tmpfs with a volume writable by UID `1654`, or use the Dockerfile build, which initializes the directory for a new named volume.
