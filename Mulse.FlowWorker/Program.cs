using System.IO.Pipes;
using System.Text.Json;
using Mulse.Modules.Abstractions;
using Mulse.Modules.BuiltIn.Parse;
using Mulse.Modules.Execution;
using Mulse.Modules.Payloads;
using Mulse.Modules.Pipeline;
using Mulse.WorkerProtocol;
using Wire = Mulse.WorkerProtocol.WorkerProtocol;

namespace Mulse.FlowWorker;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Length != 1 || string.IsNullOrWhiteSpace(args[0]))
        {
            Console.Error.WriteLine("A private worker pipe name is required.");
            return 2;
        }

        var token = await Console.In.ReadLineAsync().ConfigureAwait(false);
        if (token is null || token.Length != 64)
        {
            Console.Error.WriteLine("Worker bootstrap credential was not provided.");
            return 2;
        }

        new Thread(MonitorParentLifetime) { IsBackground = true, Name = "worker-parent-lifetime" }.Start();
        try
        {
            await using var pipe = new NamedPipeClientStream(".", args[0], PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await pipe.ConnectAsync(timeout.Token).ConfigureAwait(false);
            await Wire.WriteAsync(pipe, new("hello", Wire.Version,
                Token: token, ProcessId: Environment.ProcessId), timeout.Token).ConfigureAwait(false);
            var initialization = await Wire.ReadAsync(pipe, timeout.Token).ConfigureAwait(false);
            if (initialization.Type != "initialize" || initialization.Version != Wire.Version
                || string.IsNullOrWhiteSpace(initialization.FlowId) || string.IsNullOrWhiteSpace(initialization.Generation))
                throw new InvalidDataException("Invalid worker initialization message.");

            var generation = initialization.Generation;
            await Wire.WriteAsync(pipe, new("ready", Wire.Version,
                FlowId: initialization.FlowId, Generation: generation), timeout.Token).ConfigureAwait(false);
            WorkerJournalClient? journal = null;
            string? journalExecutionId = null;
            await using var moduleHost = new WorkerModuleHost();
            try
            {
                while (true)
                {
                    var message = await Wire.ReadAsync(pipe, CancellationToken.None).ConfigureAwait(false);
                    if (message.Version != Wire.Version || message.Generation != generation
                        || string.IsNullOrWhiteSpace(message.RequestId))
                        throw new InvalidDataException("Invalid worker control message.");
                    string? responseType;
                    if (message.Type == "load-parse-package")
                    {
                        if (string.IsNullOrWhiteSpace(message.PackageId) || string.IsNullOrWhiteSpace(message.PackageGeneration)
                            || string.IsNullOrWhiteSpace(message.PackageAssemblyPath))
                            throw new InvalidDataException("Invalid parse package load request.");
                        try
                        {
                            await moduleHost.LoadParsePackageAsync(message.PackageId, message.PackageGeneration,
                                message.PackageAssemblyPath, CancellationToken.None).ConfigureAwait(false);
                            await Wire.WriteAsync(pipe, new("package-loaded", Wire.Version, FlowId: initialization.FlowId,
                                Generation: generation, RequestId: message.RequestId, PackageId: message.PackageId,
                                PackageGeneration: message.PackageGeneration), CancellationToken.None).ConfigureAwait(false);
                        }
                        catch (Exception exception) when (exception is not WorkerModuleCleanupException and not OutOfMemoryException and not StackOverflowException)
                        {
                            Console.Error.WriteLine($"Worker package load failed for {message.PackageId}: {exception.GetType().Name}");
                            await Wire.WriteAsync(pipe, new("package-load-failed", Wire.Version, FlowId: initialization.FlowId,
                                Generation: generation, RequestId: message.RequestId, PackageId: message.PackageId,
                                PackageGeneration: message.PackageGeneration, State: "LoadFailed"), CancellationToken.None).ConfigureAwait(false);
                        }
                        responseType = null;
                    }
                    else if (message.Type == "journal-connect")
                    {
                        if (journal is not null || string.IsNullOrWhiteSpace(message.JournalPipe)
                            || string.IsNullOrWhiteSpace(message.ExecutionId) || message.Token is null)
                            throw new InvalidDataException("Invalid worker journal setup.");
                        var journalPipe = new NamedPipeClientStream(".", message.JournalPipe, PipeDirection.InOut,
                            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                        using var connectTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                        try
                        {
                            await journalPipe.ConnectAsync(connectTimeout.Token).ConfigureAwait(false);
                            journal = await WorkerJournalClient.ConnectAsync(journalPipe, message.Token, initialization.FlowId,
                                message.ExecutionId, generation, connectTimeout.Token).ConfigureAwait(false);
                            journalExecutionId = message.ExecutionId;
                        }
                        catch { await journalPipe.DisposeAsync().ConfigureAwait(false); throw; }
                        responseType = "journal-connected";
                    }
                    else if (message.Type == "journal-probe")
                    {
                        if (journal is null || string.IsNullOrWhiteSpace(message.Stage))
                            throw new InvalidDataException("The worker journal is not connected or the stage is missing.");
                        await journal.StageAsync(message.Stage, "Started", null, false, CancellationToken.None).ConfigureAwait(false);
                        responseType = "journal-probed";
                    }
                    else if (message.Type == "journal-finish")
                    {
                        if (journal is null || message.State is null)
                            throw new InvalidDataException("The worker journal is not connected or the finish state is missing.");
                        await journal.FinishAsync(message.State, message.Detail, CancellationToken.None).ConfigureAwait(false);
                        responseType = "journal-finished";
                    }
                    else if (message.Type == "invoke-deliver-stage")
                    {
                        await ExecuteDeliveryStageAsync(pipe, message, initialization.FlowId!, generation,
                            moduleHost, journal, journalExecutionId).ConfigureAwait(false);
                        responseType = null;
                    }
                    else if (message.Type is "invoke-fetch-stage" or "invoke-parse-stage" or "invoke-augment-stage" or "invoke-render-stage")
                    {
                        var isBuiltInParse = message.Type == "invoke-parse-stage" && message.ModuleId == "json-parse";
                        if (message.FlowId != initialization.FlowId || string.IsNullOrWhiteSpace(message.Stage)
                            || string.IsNullOrWhiteSpace(message.ModuleId) || string.IsNullOrWhiteSpace(message.ExecutionId) || message.StartedAt is null
                            || message.Settings is null || message.Step is null
                            || journal is null || message.ExecutionId != journalExecutionId)
                            throw new InvalidDataException("Invalid worker-stage invocation context or missing execution journal.");
                        if (!isBuiltInParse && (string.IsNullOrWhiteSpace(message.PackageId)
                            || string.IsNullOrWhiteSpace(message.PackageGeneration)))
                            throw new InvalidDataException("Plugin stages require a loaded package generation.");
                        if (isBuiltInParse && (message.PackageId is not null || message.PackageGeneration is not null))
                            throw new InvalidDataException("Built-in parse requests cannot specify a plugin package generation.");
                        var inputEnvelope = await WorkerBatchProtocol.ReadEnvelopeAsync(pipe, CancellationToken.None).ConfigureAwait(false);
                        var inputStreams = inputEnvelope.Payloads.Select(_ => (Stream)new MemoryStream()).ToArray();
                        try
                        {
                            await WorkerBatchProtocol.ReadPayloadsAsync(pipe, inputStreams, inputEnvelope, CancellationToken.None).ConfigureAwait(false);
                            var inputPayloads = inputEnvelope.Payloads.Select((descriptor, index) =>
                            {
                                inputStreams[index].Position = 0;
                                return new IntegrationPayload(descriptor.Name, BinaryData.FromStream(inputStreams[index]),
                                    descriptor.ContentType, descriptor.Metadata);
                            }).ToArray();
                            if (journal is not null)
                            {
                                foreach (var inputStream in inputStreams) inputStream.Position = 0;
                                await journal.StageWithBatchAsync(message.Stage, "Started", null, false, inputEnvelope, inputStreams, CancellationToken.None).ConfigureAwait(false);
                            }
                            var context = WorkerStageContextMapper.Create(initialization.FlowId!, message.ExecutionId, message.StartedAt.Value, message.StageContext);
                            var step = new ModuleStepDefinition
                            {
                                Module = message.ModuleId,
                                Name = message.Step.Name,
                                Settings = new Dictionary<string, string>(message.Settings,
                                    message.Step.SettingsCaseInsensitive ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal),
                                Retry = WorkerStageContextMapper.ToRetry(message.Step.Retry)
                            };
                            IntegrationBatch result;
                            WorkerBatchEnvelope outputEnvelope;
                            WorkerMessage completion;
                            try
                            {
                                var batch = new IntegrationBatch(inputPayloads) { SourceReceipt = inputEnvelope.SourceReceipt };
                                result = await InvokeAndDrainAsync(context, () => isBuiltInParse
                                    ? new JsonParseModule().ParseAsync(context, batch, step, CancellationToken.None)
                                    : moduleHost.InvokeAsync(message.Type switch
                                    {
                                        "invoke-fetch-stage" => ModuleKind.Fetch,
                                        "invoke-parse-stage" => ModuleKind.Parse,
                                        "invoke-augment-stage" => ModuleKind.OrchestrationAugment,
                                        _ => ModuleKind.Render
                                    }, message.PackageId!, message.PackageGeneration!, message.ModuleId, context, batch, step,
                                        journal is not null, CancellationToken.None)).ConfigureAwait(false);
                                if (result.Payloads.Count > WorkerBatchProtocol.MaxPayloadCount)
                                    throw new InvalidDataException("Worker stage returned too many payloads.");
                                outputEnvelope = new WorkerBatchEnvelope(result.Payloads.Select(payload =>
                                    new WorkerPayloadDescriptor(payload.Name, payload.ContentType, payload.Content.ToMemory().Length, payload.Metadata)).ToArray(),
                                    result.SourceReceipt);
                                WorkerBatchProtocol.ValidateEnvelope(outputEnvelope);
                                completion = new WorkerMessage("stage-completed", Wire.Version, FlowId: initialization.FlowId,
                                    Generation: generation, RequestId: message.RequestId, Stage: message.Stage,
                                    StageContext: WorkerStageContextMapper.Capture(context));
                                Wire.ValidateMessage(completion);
                            }
                            catch (WorkerModuleGenerationException)
                            {
                                if (journal is not null)
                                    await journal.StageAsync(message.Stage, "Failed", "Package generation unavailable", false, CancellationToken.None).ConfigureAwait(false);
                                await Wire.WriteAsync(pipe, new("stage-failed", Wire.Version, FlowId: initialization.FlowId,
                                    Generation: generation, RequestId: message.RequestId, Stage: message.Stage,
                                    State: "PackageGenerationUnavailable"), CancellationToken.None).ConfigureAwait(false);
                                responseType = null;
                                continue;
                            }
                            catch (WorkerFetchOutcomeUnsupportedException)
                            {
                                if (journal is not null)
                                    await journal.StageAsync(message.Stage, "Failed", "Fetch outcome callbacks are unsupported", false, CancellationToken.None).ConfigureAwait(false);
                                await Wire.WriteAsync(pipe, new("stage-failed", Wire.Version, FlowId: initialization.FlowId,
                                    Generation: generation, RequestId: message.RequestId, Stage: message.Stage,
                                    State: "FetchOutcomeUnsupported"), CancellationToken.None).ConfigureAwait(false);
                                responseType = null;
                                continue;
                            }
                            catch (JsonException)
                            {
                                if (journal is not null)
                                    await journal.StageAsync(message.Stage, "Failed", "Invalid input", false, CancellationToken.None).ConfigureAwait(false);
                                await Wire.WriteAsync(pipe, new("stage-failed", Wire.Version, FlowId: initialization.FlowId,
                                    Generation: generation, RequestId: message.RequestId, Stage: message.Stage, State: "InvalidInput"),
                                    CancellationToken.None).ConfigureAwait(false);
                                responseType = null;
                                continue;
                            }
                            catch (Exception exception) when (exception is not WorkerModuleCleanupException and not WorkerWorkDrainException and not OutOfMemoryException and not StackOverflowException)
                            {
                                Console.Error.WriteLine($"Worker module stage failed: {exception.GetType().Name}");
                                if (journal is not null)
                                    await journal.StageAsync(message.Stage, "Failed", "Module failed", false, CancellationToken.None).ConfigureAwait(false);
                                await Wire.WriteAsync(pipe, new("stage-failed", Wire.Version, FlowId: initialization.FlowId,
                                    Generation: generation, RequestId: message.RequestId, Stage: message.Stage, State: "ModuleFailed"),
                                    CancellationToken.None).ConfigureAwait(false);
                                responseType = null;
                                continue;
                            }
                            var outputStreams = result.Payloads.Select(payload => payload.Content.ToStream()).ToArray();
                            try
                            {
                                if (journal is not null)
                                {
                                    await journal.StageWithBatchAsync(message.Stage, "Succeeded", null, false, outputEnvelope, outputStreams, CancellationToken.None).ConfigureAwait(false);
                                    foreach (var outputStream in outputStreams) outputStream.Position = 0;
                                }
                                await Wire.WriteAsync(pipe, completion, CancellationToken.None).ConfigureAwait(false);
                                await WorkerBatchProtocol.WriteEnvelopeAsync(pipe, outputEnvelope, CancellationToken.None).ConfigureAwait(false);
                                await WorkerBatchProtocol.WritePayloadsAsync(pipe, outputStreams, outputEnvelope, CancellationToken.None).ConfigureAwait(false);
                            }
                            finally
                            {
                                foreach (var outputStream in outputStreams) await outputStream.DisposeAsync().ConfigureAwait(false);
                            }
                            responseType = null;
                        }
                        finally
                        {
                            foreach (var inputStream in inputStreams) await inputStream.DisposeAsync().ConfigureAwait(false);
                        }
                    }
                    else if (message.Type == "batch-echo")
                    {
                        var envelope = await WorkerBatchProtocol.ReadEnvelopeAsync(pipe, CancellationToken.None).ConfigureAwait(false);
                        var payloads = envelope.Payloads.Select(_ => (Stream)new MemoryStream()).ToArray();
                        try
                        {
                            await WorkerBatchProtocol.ReadPayloadsAsync(pipe, payloads, envelope, CancellationToken.None).ConfigureAwait(false);
                            foreach (var payload in payloads) payload.Position = 0;
                            await Wire.WriteAsync(pipe, new("batch-echoed", Wire.Version,
                                Generation: generation, RequestId: message.RequestId), CancellationToken.None).ConfigureAwait(false);
                            await WorkerBatchProtocol.WriteEnvelopeAsync(pipe, envelope, CancellationToken.None).ConfigureAwait(false);
                            await WorkerBatchProtocol.WritePayloadsAsync(pipe, payloads, envelope, CancellationToken.None).ConfigureAwait(false);
                            responseType = null;
                        }
                        finally
                        {
                            foreach (var payload in payloads) await payload.DisposeAsync().ConfigureAwait(false);
                        }
                    }
                    else responseType = message.Type switch
                    {
                        "ping" => "pong",
                        "stop" => "stopped",
                        _ => throw new InvalidDataException("Unsupported worker control message.")
                    };
                    if (message.Type == "stop" && journal is not null) { await journal.DisposeAsync().ConfigureAwait(false); journal = null; }
                    if (responseType is not null)
                        await Wire.WriteAsync(pipe, new(responseType, Wire.Version,
                            Generation: generation, RequestId: message.RequestId), CancellationToken.None).ConfigureAwait(false);
                    if (message.Type == "stop") return 0;
                }
            }
            finally { if (journal is not null) await journal.DisposeAsync().ConfigureAwait(false); }
        }
        catch (EndOfStreamException)
        {
            return 0;
        }
        catch (WorkerModuleCleanupException)
        {
            Console.Error.WriteLine("Worker plugin cleanup failed; terminating the worker.");
            return 1;
        }
        catch (WorkerWorkDrainException)
        {
            Console.Error.WriteLine("Worker plugin work or external effect has an uncertain outcome; terminating the worker.");
            return 1;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or OperationCanceledException)
        {
            Console.Error.WriteLine($"Worker control channel failed: {exception.Message}");
            return 1;
        }
    }

    private static async Task ExecuteDeliveryStageAsync(Stream pipe, WorkerMessage message, string flowId, string generation,
        WorkerModuleHost moduleHost, WorkerJournalClient? journal, string? journalExecutionId)
    {
        if (message.FlowId != flowId || string.IsNullOrWhiteSpace(message.Stage)
            || string.IsNullOrWhiteSpace(message.ModuleId) || string.IsNullOrWhiteSpace(message.ExecutionId)
            || message.StartedAt is null || message.Settings is null || message.Step is null
            || string.IsNullOrWhiteSpace(message.PackageId) || string.IsNullOrWhiteSpace(message.PackageGeneration)
            || journal is null || message.ExecutionId != journalExecutionId)
            throw new InvalidDataException("Delivery stages require a valid package and assigned execution journal.");

        var envelope = await WorkerBatchProtocol.ReadEnvelopeAsync(pipe, CancellationToken.None).ConfigureAwait(false);
        var streams = envelope.Payloads.Select(_ => (Stream)new MemoryStream()).ToArray();
        try
        {
            await WorkerBatchProtocol.ReadPayloadsAsync(pipe, streams, envelope, CancellationToken.None).ConfigureAwait(false);
            var context = WorkerStageContextMapper.Create(flowId, message.ExecutionId, message.StartedAt.Value, message.StageContext);
            var step = new ModuleStepDefinition
            {
                Module = message.ModuleId,
                Name = message.Step.Name,
                Settings = new Dictionary<string, string>(message.Settings,
                    message.Step.SettingsCaseInsensitive ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal),
                Retry = WorkerStageContextMapper.ToRetry(message.Step.Retry)
            };
            foreach (var stream in streams) stream.Position = 0;
            await journal.StageWithBatchAsync(message.Stage, "Started", null, false, envelope, streams, CancellationToken.None).ConfigureAwait(false);

            try
            {
                if (step.Settings.TryGetValue("expectsResponse", out var expected)
                    && bool.TryParse(expected, out var captureResponse) && captureResponse)
                    throw new WorkerDeliveryUnsupportedException("Response-capturing delivery is not supported by this worker stage.");
                var deliverModule = moduleHost.PrepareDelivery(message.PackageId, message.PackageGeneration, step.Module, pinForExecution: true);
                var action = new WorkerDeliveryAction(step.Module, step.Name, step.Settings, message.Step.SettingsCaseInsensitive,
                    message.Step.Retry, RequireConfirmation: false);
                foreach (var stream in streams) stream.Position = 0;
                var intent = await journal.PrepareDeliveryIntentAsync(message.Stage, action, envelope, streams, CancellationToken.None).ConfigureAwait(false);
                if (intent.State != "Succeeded")
                {
                    if (intent.State != "Prepared")
                    {
                        if (intent.State == "InFlight")
                            await journal.DeliveryStateAsync(message.Stage, "Unknown", CancellationToken.None).ConfigureAwait(false);
                        await journal.StageAsync(message.Stage, "Failed", "Delivery outcome is uncertain; replay was blocked", false, CancellationToken.None).ConfigureAwait(false);
                        await Wire.WriteAsync(pipe, new("stage-failed", Wire.Version, FlowId: flowId, Generation: generation,
                            RequestId: message.RequestId, Stage: message.Stage, State: "DeliveryOutcomeUnknown"), CancellationToken.None).ConfigureAwait(false);
                        return;
                    }

                    await journal.DeliveryStateAsync(message.Stage, "InFlight", CancellationToken.None).ConfigureAwait(false);
                    var payloads = envelope.Payloads.Select((descriptor, index) =>
                    {
                        streams[index].Position = 0;
                        var metadata = descriptor.MetadataCaseInsensitive
                            ? new Dictionary<string, string>(descriptor.Metadata, StringComparer.OrdinalIgnoreCase)
                            : descriptor.Metadata;
                        return new IntegrationPayload(descriptor.Name, BinaryData.FromStream(streams[index]), descriptor.ContentType, metadata);
                    }).ToArray();
                    try
                    {
                        await InvokeAndDrainAsync(context, async () =>
                        {
                            await moduleHost.InvokeDeliveryAsync(deliverModule, context,
                                new IntegrationBatch(payloads) { SourceReceipt = envelope.SourceReceipt }, step, CancellationToken.None).ConfigureAwait(false);
                            return true;
                        }).ConfigureAwait(false);
                    }
                    catch
                    {
                        await journal.DeliveryStateAsync(message.Stage, "Unknown", CancellationToken.None).ConfigureAwait(false);
                        throw;
                    }
                    await journal.DeliveryStateAsync(message.Stage, "Succeeded", CancellationToken.None).ConfigureAwait(false);
                }

                var completionContext = WorkerStageContextMapper.Capture(context);
                var completion = new WorkerMessage("delivery-completed", Wire.Version, FlowId: flowId, Generation: generation,
                    RequestId: message.RequestId, Stage: message.Stage, StageContext: completionContext);
                Wire.ValidateMessage(completion);
                foreach (var stream in streams) stream.Position = 0;
                await journal.StageWithBatchAsync(message.Stage, "Succeeded", null, false, envelope, streams, CancellationToken.None).ConfigureAwait(false);
                await Wire.WriteAsync(pipe, completion, CancellationToken.None).ConfigureAwait(false);
            }
            catch (WorkerDeliveryUnsupportedException)
            {
                await journal.StageAsync(message.Stage, "Failed", "Delivery contract is unsupported", false, CancellationToken.None).ConfigureAwait(false);
                await Wire.WriteAsync(pipe, new("stage-failed", Wire.Version, FlowId: flowId, Generation: generation,
                    RequestId: message.RequestId, Stage: message.Stage, State: "DeliveryUnsupported"), CancellationToken.None).ConfigureAwait(false);
            }
            catch (WorkerModuleGenerationException)
            {
                await journal.StageAsync(message.Stage, "Failed", "Package generation unavailable", false, CancellationToken.None).ConfigureAwait(false);
                await Wire.WriteAsync(pipe, new("stage-failed", Wire.Version, FlowId: flowId, Generation: generation,
                    RequestId: message.RequestId, Stage: message.Stage, State: "PackageGenerationUnavailable"), CancellationToken.None).ConfigureAwait(false);
            }
            catch (WorkerDeliveryIntentHeldException)
            {
                await journal.DeliveryStateAsync(message.Stage, "Unknown", CancellationToken.None).ConfigureAwait(false);
                await journal.StageAsync(message.Stage, "Failed", "Delivery outcome is uncertain; replay was blocked", false, CancellationToken.None).ConfigureAwait(false);
                await Wire.WriteAsync(pipe, new("stage-failed", Wire.Version, FlowId: flowId, Generation: generation,
                    RequestId: message.RequestId, Stage: message.Stage, State: "DeliveryOutcomeUnknown"), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not WorkerWorkDrainException and not OutOfMemoryException and not StackOverflowException)
            {
                Console.Error.WriteLine($"Worker delivery stage failed: {exception.GetType().Name}");
                await journal.StageAsync(message.Stage, "Failed", "Delivery failed; outcome requires reconciliation", false, CancellationToken.None).ConfigureAwait(false);
                await Wire.WriteAsync(pipe, new("stage-failed", Wire.Version, FlowId: flowId, Generation: generation,
                    RequestId: message.RequestId, Stage: message.Stage, State: "ModuleFailed"), CancellationToken.None).ConfigureAwait(false);
            }
        }
        finally
        {
            foreach (var stream in streams) await stream.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task<T> InvokeAndDrainAsync<T>(FlowExecutionContext context, Func<Task<T>> invoke)
    {
        Exception? failure = null;
        try { return await invoke().ConfigureAwait(false); }
        catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
        {
            failure = exception;
            throw;
        }
        finally
        {
            try { await context.Work.CloseAndDrainAsync().ConfigureAwait(false); }
            catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
            {
                throw new WorkerWorkDrainException(failure is null ? exception : new AggregateException(failure, exception));
            }
        }
    }

    private sealed class WorkerWorkDrainException(Exception inner) : Exception("Worker work drainage was not confirmed.", inner);

    private static void MonitorParentLifetime()
    {
        try
        {
            var value = Console.In.Read();
            Console.Error.WriteLine(value < 0 ? "Worker parent lifetime channel closed." : "Unexpected worker parent lifetime data.");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
        {
            Console.Error.WriteLine($"Worker parent lifetime channel failed: {exception.GetType().Name}");
        }

        try { System.Diagnostics.Process.GetCurrentProcess().Kill(); }
        catch (Exception exception) { Environment.FailFast("Unable to terminate a worker after parent lifetime channel loss.", exception); }
    }
}
