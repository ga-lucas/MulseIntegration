using System.IO.Pipes;
using System.Text.Json;
using System.Xml;
using Mulse.Modules.BuiltIn.Parse;
using Mulse.Modules.BuiltIn.Render;
using Mulse.CompatibilityPack;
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
            try
            {
                while (true)
                {
                    var message = await Wire.ReadAsync(pipe, CancellationToken.None).ConfigureAwait(false);
                    if (message.Version != Wire.Version || message.Generation != generation
                        || string.IsNullOrWhiteSpace(message.RequestId))
                        throw new InvalidDataException("Invalid worker control message.");
                    string? responseType;
                    if (message.Type == "journal-connect")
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
                    else if (message.Type == "resume-parse-retry")
                    {
                        if (journal is null || message.FlowId != initialization.FlowId || string.IsNullOrWhiteSpace(message.ExecutionId)
                            || message.ExecutionId != journalExecutionId || string.IsNullOrWhiteSpace(message.Stage))
                            throw new InvalidDataException("Invalid worker retry request or journal execution identity.");
                        var count = await WorkerParseRetry.RunAsync(journal, initialization.FlowId, message.ExecutionId, message.Stage, CancellationToken.None).ConfigureAwait(false);
                        await Wire.WriteAsync(pipe, new(count is null ? "retry-held" : "retry-checkpointed", Wire.Version,
                            FlowId: initialization.FlowId, Generation: generation, RequestId: message.RequestId,
                            Stage: message.Stage, State: count?.ToString(System.Globalization.CultureInfo.InvariantCulture)), CancellationToken.None).ConfigureAwait(false);
                        responseType = null;
                    }
                    else if (message.Type is "invoke-parse-stage" or "invoke-render-stage")
                    {
                        var isRender = message.Type == "invoke-render-stage";
                        if (message.FlowId != initialization.FlowId || message.Stage is null
                            || message.ModuleId is null || string.IsNullOrWhiteSpace(message.ExecutionId) || message.StartedAt is null
                            || (journal is not null && message.ExecutionId != journalExecutionId))
                            throw new InvalidDataException("Invalid data-stage invocation context or journal execution identity.");
                        var moduleId = message.ModuleId.ToLowerInvariant();
                        if (!(isRender ? WorkerStageModules.SupportsRender(moduleId) : WorkerStageModules.SupportsParse(moduleId)))
                            throw new InvalidDataException($"Module '{message.ModuleId}' is not hosted by this worker build.");
                        if (journal is not null)
                            await journal.StageAsync(message.Stage, "Started", null, false, CancellationToken.None).ConfigureAwait(false);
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
                            var context = new FlowExecutionContext(initialization.FlowId!, message.ExecutionId, message.StartedAt.Value);
                            var step = new ModuleStepDefinition
                            {
                                Module = moduleId,
                                Settings = message.Settings is null
                                    ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                                    : new Dictionary<string, string>(message.Settings, StringComparer.OrdinalIgnoreCase)
                            };
                            IntegrationBatch parsed;
                            try
                            {
                                var inputBatch = new IntegrationBatch(inputPayloads);
                                parsed = message.Type switch
                                {
                                    "invoke-parse-stage" => moduleId switch
                                    {
                                        WorkerStageModules.JsonParse => await new JsonParseModule().ParseAsync(context, inputBatch, step, CancellationToken.None).ConfigureAwait(false),
                                        WorkerStageModules.FlatFileParse => await new FlatFileParseModule().ParseAsync(context, inputBatch, step, CancellationToken.None).ConfigureAwait(false),
                                        WorkerStageModules.XmlXsdParse => await new XmlXsdParseModule().ParseAsync(context, inputBatch, step, CancellationToken.None).ConfigureAwait(false),
                                        WorkerStageModules.XmlEnvelopeDebatchParse => await new XmlEnvelopeDebatchParseModule().ParseAsync(context, inputBatch, step, CancellationToken.None).ConfigureAwait(false),
                                        _ => throw new InvalidDataException("Unsupported parse module.")
                                    },
                                    "invoke-render-stage" => moduleId switch
                                    {
                                        WorkerStageModules.JsonRender => await new JsonRenderModule().RenderAsync(context, inputBatch, step, CancellationToken.None).ConfigureAwait(false),
                                        WorkerStageModules.XmlRender => await new XmlRenderModule().RenderAsync(context, inputBatch, step, CancellationToken.None).ConfigureAwait(false),
                                        WorkerStageModules.XmlPartsRender => await new XmlPartsRenderModule().RenderAsync(context, inputBatch, step, CancellationToken.None).ConfigureAwait(false),
                                        WorkerStageModules.FlatFileRender => await new FlatFileRenderModule().RenderAsync(context, inputBatch, step, CancellationToken.None).ConfigureAwait(false),
                                        WorkerStageModules.XmlRemoveNamespacesRender => await new XmlRemoveNamespacesRenderModule().RenderAsync(context, inputBatch, step, CancellationToken.None).ConfigureAwait(false),
                                        WorkerStageModules.FlatFileSchemaRender => await new FlatFileSchemaRenderModule().RenderAsync(context, inputBatch, step, CancellationToken.None).ConfigureAwait(false),
                                        WorkerStageModules.XmlChildSelect => await new XmlChildSelectModule().RenderAsync(context, inputBatch, step, CancellationToken.None).ConfigureAwait(false),
                                        WorkerStageModules.XsltRender => await new XsltRenderModule().RenderAsync(context, inputBatch, step, CancellationToken.None).ConfigureAwait(false),
                                        WorkerStageModules.XmlMappingRender => await new XmlMappingRenderModule().RenderAsync(context, inputBatch, step, CancellationToken.None).ConfigureAwait(false),
                                        WorkerStageModules.SoapEnvelopeRender => await new SoapEnvelopeRenderModule().RenderAsync(context, inputBatch, step, CancellationToken.None).ConfigureAwait(false),
                                        _ => throw new InvalidDataException("Unsupported render module.")
                                    },
                                    _ => throw new InvalidDataException("Unsupported data-stage command.")
                                };
                            }
                            catch (Exception exception) when (exception is JsonException or XmlException)
                            {
                                if (journal is not null)
                                    await journal.StageAsync(message.Stage, "Failed", "Invalid input", false, CancellationToken.None).ConfigureAwait(false);
                                await Wire.WriteAsync(pipe, new("stage-failed", Wire.Version, FlowId: initialization.FlowId,
                                    Generation: generation, RequestId: message.RequestId, Stage: message.Stage, State: "InvalidInput"),
                                    CancellationToken.None).ConfigureAwait(false);
                                responseType = null;
                                continue;
                            }
                            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
                            {
                                if (journal is not null)
                                    await journal.StageAsync(message.Stage, "Failed", "Module configuration failed", false, CancellationToken.None).ConfigureAwait(false);
                                await Wire.WriteAsync(pipe, new("stage-failed", Wire.Version, FlowId: initialization.FlowId,
                                    Generation: generation, RequestId: message.RequestId, Stage: message.Stage, State: "ModuleFailure"),
                                    CancellationToken.None).ConfigureAwait(false);
                                responseType = null;
                                continue;
                            }
                            catch (Exception exception) when (exception is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
                            {
                                if (journal is not null)
                                    await journal.StageAsync(message.Stage, "Failed", "Module execution failed", false, CancellationToken.None).ConfigureAwait(false);
                                await Wire.WriteAsync(pipe, new("stage-failed", Wire.Version, FlowId: initialization.FlowId,
                                    Generation: generation, RequestId: message.RequestId, Stage: message.Stage, State: "ModuleFailure"),
                                    CancellationToken.None).ConfigureAwait(false);
                                responseType = null;
                                continue;
                            }
                            var outputEnvelope = new WorkerBatchEnvelope(parsed.Payloads.Select(payload =>
                                new WorkerPayloadDescriptor(payload.Name, payload.ContentType, payload.Content.Length, payload.Metadata)).ToArray());
                            WorkerBatchProtocol.ValidateEnvelope(outputEnvelope);
                            var outputStreams = parsed.Payloads.Select(payload => (Stream)payload.Content.ToStream()).ToArray();
                            try
                            {
                                if (journal is not null)
                                    await journal.StageAsync(message.Stage, "Succeeded", null, false, CancellationToken.None).ConfigureAwait(false);
                                await Wire.WriteAsync(pipe, new("stage-completed", Wire.Version, FlowId: initialization.FlowId,
                                    Generation: generation, RequestId: message.RequestId, Stage: message.Stage), CancellationToken.None).ConfigureAwait(false);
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
        catch (Exception exception) when (exception is IOException or InvalidDataException or OperationCanceledException)
        {
            Console.Error.WriteLine($"Worker control channel failed: {exception.Message}");
            return 1;
        }
    }
}
