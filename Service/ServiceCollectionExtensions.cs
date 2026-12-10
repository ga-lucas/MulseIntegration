using Mulse.Modules;

namespace Service;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddMulsePlatform(this IServiceCollection services, IConfiguration configuration, string contentRootPath)
    {
        services.AddHttpClient();
        services.AddSingleton(TimeProvider.System);
        services.Configure<MulseOptions>(configuration.GetSection("Mulse"));
        services.AddOptions<FlowHistoryOptions>().Bind(configuration.GetSection("Persistence:History"))
            .Validate(options => options.RetentionDays is >= 1 and <= 36500, "History RetentionDays must be between 1 and 36500.")
            .Validate(options => options.MaxPendingMessages is >= 1 and <= 1000000, "History MaxPendingMessages must be between 1 and 1000000.").ValidateOnStart();
        services.AddWorkspacePersistence(configuration, contentRootPath);
        services.AddSingleton<IRuntimeConfigurationStore, RuntimeConfigurationStore>();
        services.AddSingleton<WorkspaceBackupService>();
        services.AddSingleton<StorageMigrationService>();
        services.AddSingleton<IModuleCatalog, ModuleCatalog>();
        services.AddSingleton<IModuleInvoker, ModuleInvoker>();
        services.AddSingleton<Mulse.Modules.Abstractions.IAugmentModuleInvoker, AugmentModuleInvoker>();
        services.AddSingleton<Mulse.Modules.Abstractions.IRenderModuleInvoker, RenderModuleInvoker>();
        services.AddSingleton<Mulse.Modules.Abstractions.IDeliverModuleInvoker, DeliverModuleInvoker>();
        services.AddSingleton<IFlowDefinitionService, FlowDefinitionService>();
        services.AddSingleton<IFlowDesignService, FlowDesignService>();
        services.AddSingleton<IBizTalkImportService, BizTalkImportService>();
        services.AddSingleton<IFlowOrchestrationStateStore, FlowOrchestrationStateStore>();
        services.AddSingleton<IFlowRetryStateStore, FlowRetryStateStore>();
        services.AddSingleton<IConfigValueResolver, ConfigValueResolver>();
        services.AddSingleton<IHttpInboundRegistry, HttpInboundRegistry>();
        services.AddOptions<ProcessingOptions>().Bind(configuration.GetSection("Processing"))
            .Validate(options => options.ShutdownDrainSeconds is >= 1 and <= 3600 && options.MaxConcurrentExecutions is >= 1 and <= 10000
                && options.MaxConcurrentExecutionsPerFlow is >= 1 and <= 10000,
                "Processing ShutdownDrainSeconds must be 1-3600 and execution limits must be 1-10000.").ValidateOnStart();
        if (configuration.GetValue<bool>("FlowWorkers:IsolatedDataStages")
            || configuration.GetValue<bool>("FlowWorkers:IsolatedJsonParsing"))
        {
            var dotnetPath = configuration["FlowWorkers:DotnetPath"];
            var workerAssemblyPath = configuration["FlowWorkers:AssemblyPath"];
            var workerExecutablePath = configuration["FlowWorkers:WorkerExecutablePath"];
            string workerHostPath;
            if (!string.IsNullOrWhiteSpace(workerExecutablePath))
            {
                if (!string.IsNullOrWhiteSpace(dotnetPath) || !string.IsNullOrWhiteSpace(workerAssemblyPath))
                    throw new InvalidOperationException("Configure either FlowWorkers:WorkerExecutablePath or the FlowWorkers:DotnetPath and FlowWorkers:AssemblyPath pair, not both.");
                if (!Path.IsPathFullyQualified(workerExecutablePath) || !File.Exists(workerExecutablePath))
                    throw new InvalidOperationException("FlowWorkers:WorkerExecutablePath must name an existing absolute worker executable when isolated data stages are enabled.");
                workerHostPath = workerExecutablePath;
                workerAssemblyPath = null;
            }
            else
            {
                if (string.IsNullOrWhiteSpace(dotnetPath) || !Path.IsPathFullyQualified(dotnetPath) || !File.Exists(dotnetPath))
                    throw new InvalidOperationException("FlowWorkers:DotnetPath must name an existing absolute .NET host executable when isolated data stages are enabled.");
                if (string.IsNullOrWhiteSpace(workerAssemblyPath) || !Path.IsPathFullyQualified(workerAssemblyPath) || !File.Exists(workerAssemblyPath))
                    throw new InvalidOperationException("FlowWorkers:AssemblyPath must name an existing absolute Mulse.FlowWorker.dll when isolated data stages are enabled.");
                workerHostPath = dotnetPath;
            }

            var workerOptions = new WorkerSupervisorOptions(
                configuration.GetValue("FlowWorkers:MaxWorkers", 8),
                configuration.GetValue("FlowWorkers:MaxTrackedFlows", 256),
                TimeSpan.FromSeconds(configuration.GetValue("FlowWorkers:StartupTimeoutSeconds", 15)),
                TimeSpan.FromSeconds(configuration.GetValue("FlowWorkers:HeartbeatIntervalSeconds", 10)),
                TimeSpan.FromSeconds(configuration.GetValue("FlowWorkers:HeartbeatTimeoutSeconds", 5)),
                TimeSpan.FromSeconds(configuration.GetValue("FlowWorkers:StopTimeoutSeconds", 10)),
                TimeSpan.FromSeconds(configuration.GetValue("FlowWorkers:InitialBackoffSeconds", 1)),
                TimeSpan.FromSeconds(configuration.GetValue("FlowWorkers:MaxBackoffSeconds", 60)),
                TimeSpan.FromSeconds(configuration.GetValue("FlowWorkers:StablePeriodSeconds", 60)),
                TimeSpan.FromSeconds(configuration.GetValue("FlowWorkers:IdleTimeoutSeconds", 300)),
                TimeSpan.FromSeconds(configuration.GetValue("FlowWorkers:StageTimeoutSeconds", 300)));
            services.AddSingleton(serviceProvider => new WorkerSupervisor(workerOptions,
                serviceProvider.GetRequiredService<TimeProvider>(),
                serviceProvider.GetRequiredService<ILogger<WorkerSupervisor>>(),
                async (flowId, cancellationToken) => await WorkerProcess.StartAsync(flowId, workerHostPath, workerAssemblyPath,
                    workerOptions.StartupTimeout, cancellationToken).ConfigureAwait(false)));
            services.AddSingleton<IIsolatedDataStageExecutor>(serviceProvider => serviceProvider.GetRequiredService<WorkerSupervisor>());
            services.AddHostedService(serviceProvider => serviceProvider.GetRequiredService<WorkerSupervisor>());
            if (configuration.GetValue<bool>("FlowWorkers:ValidateOnStartup"))
                services.AddHostedService<WorkerStartupValidationService>();
        }
        services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(
            configuration.GetValue("Processing:ShutdownDrainSeconds", 90) + 30));
        services.AddSingleton<ProcessingCoordinator>();
        services.AddHostedService(serviceProvider => serviceProvider.GetRequiredService<ProcessingCoordinator>());
        services.AddSingleton<FlowRuntime>();
        services.AddSingleton<IFlowRuntime>(serviceProvider => new CoordinatedFlowRuntime(
            serviceProvider.GetRequiredService<FlowRuntime>(), serviceProvider.GetRequiredService<ProcessingCoordinator>()));
        services.AddHostedService<ModuleSynchronizationService>();
        services.AddHostedService<ScheduledFlowService>();
        services.AddHostedService<PushTriggeredFlowService>();
        services.AddHostedService<RetryDrivenFlowService>();
        services.AddHostedService<BatchDeadlineFlowService>();

        return services;
    }
}

internal sealed class WorkerStartupValidationService(WorkerSupervisor supervisor,
    ILogger<WorkerStartupValidationService> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var probeFlowId = $"__worker-startup-probe-{Guid.NewGuid():N}";
        await supervisor.EnsureStartedAsync(probeFlowId, cancellationToken).ConfigureAwait(false);
        await supervisor.StopAsync(probeFlowId, cancellationToken).ConfigureAwait(false);
        logger.LogInformation("Flow worker startup probe completed successfully.");
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
