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

Service publish output includes an experimental worker in `flow-worker` (`Mulse.FlowWorker.exe` on Windows, `Mulse.FlowWorker` on Linux). Framework-dependent deployments require the .NET and ASP.NET Core runtimes; self-contained publishes include the worker runtime. Publishing the worker does not enable isolation: production flows and hot-loaded modules still run in the service process. See `docs\flow-worker-isolation-plan.md` for the remaining release gates. Publish into a clean output directory when changing deployment options; separate concurrent builds or publishes in the same checkout are not supported.

Run `pwsh -NoProfile -File deploy\test-worker-publish.ps1` from the repository root to publish and check framework-dependent, self-contained and single-file service outputs for the current Windows or Linux runtime. The script uses temporary output directories and repeats the framework-dependent publish; `-KeepArtifacts` retains them for inspection. It tests worker startup, parsing, fixture plugin replacement, a plugin-triggered worker exit, independent worker responsiveness and shutdown. For single-file output it verifies that the Copilot runtime files are deployed outside the bundle; the service executable is bundled but these files and the worker remain separate. It does not test production flow execution, arbitrary plugins, Copilot functionality or the single-file service itself. The GitHub Actions worker workflow runs these checks and the worker lifecycle tests on Windows and Linux; its first hosted run remains to be verified.

For an individual published worker, build `Service.WorkerTestHost` and run `dotnet Service.WorkerTestHost\bin\Debug\net11.0\Service.WorkerTestHost.dll published-smoke <absolute-path-to-worker-apphost>`. The fixture assembly and its dependencies must be readable by the worker.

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
