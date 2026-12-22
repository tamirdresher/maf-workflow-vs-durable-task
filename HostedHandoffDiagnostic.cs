using Microsoft.Agents.AI;
using Microsoft.Agents.AI.DurableTask;
using Microsoft.Agents.AI.Workflows;
using Microsoft.DurableTask.Client;
using Microsoft.DurableTask.Client.AzureManaged;
using Microsoft.DurableTask.Worker;
using Microsoft.DurableTask.Worker.AzureManaged;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Comparison;

public record DiagnosticMessage(string Role, string? AuthorName, string Text, string[] ContentTypes);
public record DiagnosticResponse(string RawText, DiagnosticMessage[] Messages, bool InformationMarkerObserved, bool CompletionMarkerObserved);
public record DiagnosticOutcome(DiagnosticResponse First, DiagnosticResponse? Second = null);
public record DiagnosticReceipt(string RunId, int StartPid, string[] ExecutorIds, bool WaitObserved, bool LocalWarmup);

// Explicit diagnostic, never called by the normal suite or production hosting setup.
// Marker checks describe this scripted fixture, not final business result selection or refund authority.
public static class HostedHandoffDiagnostic
{
    private static readonly string ReceiptPath = Path.Combine(".state", "hosted-handoff-diagnostic.json");

    public static async Task Run(string[] args, CancellationToken cancellationToken)
    {
        string connection = Environment.GetEnvironmentVariable("DURABLE_TASK_SCHEDULER_CONNECTION_STRING")
            ?? throw new InvalidOperationException("Supply an explicitly owned local emulator connection for this diagnostic.");
        bool warm = args.Contains("--diagnostic-local-warmup");
        if (args.Contains("--hosted-handoff-resume") && warm)
            throw new ArgumentException("Recovery must run in a separate unwarmed process.");

        if (warm)
        {
            var local = new HandoffScenario();
            await local.Build().AsAIAgent().RunAsync("My service failed and I was charged twice.", cancellationToken: cancellationToken);
            Console.WriteLine($"DIAGNOSTIC_LOCAL_WARMUP calls={string.Join(",", local.Calls)}; counterevidence, not a production fix");
        }
        if (args.Contains("--diagnostic-client-preflight"))
        {
            using var clientProbe = new ScriptedChatClient((_, _) => new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [new TextContent("client preflight"), new FunctionCallContent("preflight", "handoff_to_probe")])));
            await clientProbe.GetResponseAsync([new(ChatRole.User, "preflight")], cancellationToken: cancellationToken);
            await foreach (var _ in clientProbe.GetStreamingResponseAsync([new(ChatRole.User, "preflight")],
                cancellationToken: cancellationToken)) { }
            Console.WriteLine("DIAGNOSTIC_CLIENT_PREFLIGHT response conversion only; no workflow execution");
        }

        var scenario = new HandoffScenario();
        var graph = scenario.Build();
        if (args.Contains("--diagnostic-protocol-preflight"))
        {
            await graph.DescribeProtocolAsync(cancellationToken);
            Console.WriteLine("DIAGNOSTIC_PROTOCOL_PREFLIGHT descriptor only; no local agent run");
        }
        string[] executorIds = graph.ReflectExecutors().Keys.Order().ToArray();
        using var host = Host.CreateDefaultBuilder().ConfigureLogging(logging => logging.ClearProviders())
            .ConfigureServices(services => services.ConfigureDurableAgents(
                options => options.AddAIAgent(graph.AsAIAgent(name: "DiagnosticHostedSupport", includeWorkflowOutputsInResponse: true)),
                workerBuilder: worker =>
                {
                    worker.UseDurableTaskScheduler(connection);
                    worker.AddTasks(tasks => tasks.AddOrchestratorFunc<string, DiagnosticOutcome>(
                        "HostedHandoffDiagnostic", (context, _) => Orchestrate(context)));
                },
                clientBuilder: client => client.UseDurableTaskScheduler(connection))).Build();
        await host.StartAsync(cancellationToken);
        try
        {
            var client = host.Services.GetRequiredService<DurableTaskClient>();
            if (args.Contains("--hosted-handoff-resume"))
            {
                var receipt = Scenarios.Deserialize<DiagnosticReceipt>(await File.ReadAllTextAsync(ReceiptPath, cancellationToken));
                if (!receipt.WaitObserved || !receipt.ExecutorIds.SequenceEqual(executorIds))
                    throw new InvalidOperationException("No observed wait or checkpoint topology does not match.");
                if (receipt.StartPid == Environment.ProcessId)
                    throw new InvalidOperationException("Recovery requires a distinct process.");
                await client.RaiseEventAsync(receipt.RunId, "diagnostic-customer-info", new CustomerInfo("customer-42"), cancellationToken);
                var metadata = await client.WaitForInstanceCompletionAsync(receipt.RunId, true, cancellationToken);
                var output = metadata.ReadOutputAs<DiagnosticOutcome>();
                Console.WriteLine($"HOSTED_DIAGNOSTIC_RESUME pid={Environment.ProcessId} instance={receipt.RunId} status={metadata.RuntimeStatus} calls={string.Join(",", scenario.Calls)}");
                Console.WriteLine($"HOSTED_DIAGNOSTIC_RAW {Scenarios.Serialize(output)}");
                if (metadata.RuntimeStatus != OrchestrationRuntimeStatus.Completed ||
                    output?.Second?.CompletionMarkerObserved != true || !scenario.Calls.SequenceEqual(new[] { "Refund" }))
                    throw new InvalidOperationException("Scripted hosted checkpoint/active-agent recovery was not reproduced.");
                return;
            }

            string id = await client.ScheduleNewOrchestrationInstanceAsync("HostedHandoffDiagnostic", "scripted fixture",
                cancellation: cancellationToken);
            while (true)
            {
                var state = await client.GetInstanceAsync(id, true, cancellationToken);
                bool waiting = state?.SerializedCustomStatus?.Contains("diagnosticNeedCustomerInfo", StringComparison.OrdinalIgnoreCase) == true;
                if (waiting || state?.RuntimeStatus is OrchestrationRuntimeStatus.Completed or OrchestrationRuntimeStatus.Failed)
                {
                    Directory.CreateDirectory(".state");
                    await File.WriteAllTextAsync(ReceiptPath, Scenarios.Serialize(
                        new DiagnosticReceipt(id, Environment.ProcessId, executorIds, waiting, warm)), cancellationToken);
                    Console.WriteLine($"HOSTED_DIAGNOSTIC_START pid={Environment.ProcessId} instance={id} localWarmup={warm} waitObserved={waiting} status={state?.RuntimeStatus} calls={string.Join(",", scenario.Calls)}");
                    Console.WriteLine($"HOSTED_DIAGNOSTIC_RAW {(waiting ? state?.SerializedCustomStatus : state?.SerializedOutput)}");
                    if (state?.RuntimeStatus == OrchestrationRuntimeStatus.Failed)
                        throw new InvalidOperationException(state.FailureDetails?.ErrorMessage);
                    if (warm && !waiting)
                        throw new InvalidOperationException("The earlier local-workflow warm counterexample was not reproduced.");
                    return;
                }
                await Task.Delay(100, cancellationToken);
            }
        }
        finally { await host.StopAsync(CancellationToken.None); }
    }

    private static async Task<DiagnosticOutcome> Orchestrate(Microsoft.DurableTask.TaskOrchestrationContext context)
    {
        var agent = context.GetAgent("DiagnosticHostedSupport");
        var session = await agent.CreateSessionAsync();
        var first = Inspect(await agent.RunAsync("My service has an error and I was charged twice.", session));
        if (!first.InformationMarkerObserved) return new(first);
        // The native outer owns this human pause and timeout; the inner handoff graph does not supply it.
        context.SetCustomStatus(new { DiagnosticNeedCustomerInfo = true, First = first });
        var reply = await context.WaitForExternalEvent<CustomerInfo>("diagnostic-customer-info", TimeSpan.FromDays(2));
        return new(first, Inspect(await agent.RunAsync($"My customer ID is {reply.CustomerId}.", session)));
    }

    private static DiagnosticResponse Inspect(AgentResponse response) => new(response.Text,
        response.Messages.Select(m => new DiagnosticMessage(m.Role.ToString(), m.AuthorName, m.Text,
            m.Contents.Select(c => c.GetType().FullName ?? c.GetType().Name).ToArray())).ToArray(),
        response.Text.Contains("customer ID"), response.Text.Contains("ASSESSMENT_COMPLETE"));
}
