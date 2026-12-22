using System.Collections.Concurrent;
using Microsoft.Agents.AI.DurableTask;
using Microsoft.Agents.AI.DurableTask.Workflows;
using Microsoft.Agents.AI.Workflows;
using Microsoft.DurableTask.Client;
using Microsoft.DurableTask.Client.AzureManaged;
using Microsoft.DurableTask.Worker;
using Microsoft.DurableTask.Worker.AzureManaged;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Comparison;

public static class RuntimeHost
{
    // Simulated idempotency store. Production needs an atomic, externally persisted business ledger.
    public static ConcurrentDictionary<string, string> BusinessEffects { get; } = new();
    public static ConcurrentDictionary<string, Lazy<Task<string>>> FraudRuns { get; } = new();
    public static List<Workflow> Graphs() =>
        [Comparison.Graphs.Review(), Comparison.Graphs.Contracts(Scenarios.CustomerA),
            Comparison.Graphs.Contracts(Scenarios.CustomerB), Comparison.Graphs.Research(), Comparison.Graphs.Fraud()];

    public static IHost Build(IEnumerable<Workflow> graphs, bool includeNativeAgents = true, bool diagnostics = false)
    {
        string connection = Environment.GetEnvironmentVariable("DURABLE_TASK_SCHEDULER_CONNECTION_STRING")
            ?? "Endpoint=http://127.0.0.1:18080;TaskHub=default;Authentication=None";
        IHost? host = null;
        host = Host.CreateDefaultBuilder()
            .ConfigureLogging(logging =>
            {
                logging.ClearProviders();
                if (diagnostics) logging.AddConsole().SetMinimumLevel(LogLevel.Warning);
            })
            .ConfigureServices(services =>
            {
                services.ConfigureDurableOptions(options =>
                {
                    if (includeNativeAgents)
                    {
                        foreach (var agent in ScriptedAgents.NativeAgents()) options.Agents.AddAIAgent(agent);
                    }
                    foreach (var graph in graphs) options.Workflows.AddWorkflow(graph);
                },
                workerBuilder: worker =>
                {
                    worker.UseDurableTaskScheduler(connection);
                    worker.AddTasks(tasks =>
                    {
                        tasks.AddOrchestrator<NativeReviewOrchestrator>("NativeReview");
                        tasks.AddOrchestratorFunc<SupportState, SupportResult>("NativeSupport", (context, _) => Native.Support(context));
                        tasks.AddOrchestratorFunc<ContractProfile, ContractReport>("NativeContracts", (context, _) => Native.Contracts(context));
                        tasks.AddOrchestratorFunc<string, string>("NativeResearch", (context, _) => Native.Research(context));
                        tasks.AddOrchestratorFunc<string, string>("NativeOrder", (context, _) => Native.Order(context));
                        tasks.AddActivityFunc<string, string>("Extract", (_, input) => Task.FromResult($"Extracted:{input}"));
                        tasks.AddActivityFunc<string[], string>("ContractReview", (_, input) => ConcurrencyProbe.Run(input[0], input[1]));
                        tasks.AddActivityFunc<string[], string>("Research", (_, input) => Task.FromResult($"{input[0]}:{input[1]}"));
                        foreach (string effect in new[] { "ValidateOrder", "ReserveInventory", "ReleaseInventory", "Charge", "Fulfill" })
                            tasks.AddActivityFunc<string, string>(effect, (_, order) =>
                                Task.FromResult(BusinessEffects.GetOrAdd($"{order}/{effect}", $"{effect}:{order}")));
                        tasks.AddActivityFunc<string, string>("FraudBridge", (_, order) =>
                            FraudRuns.GetOrAdd(order, _ => new Lazy<Task<string>>(() => RunFraud(host!.Services, order))).Value);
                    });
                },
                clientBuilder: client => client.UseDurableTaskScheduler(connection));
            }).Build();
        return host;
    }

    private static async Task<string> RunFraud(IServiceProvider services, string order)
    {
        var workflowClient = services.GetRequiredService<IWorkflowClient>();
        var run = await workflowClient.RunAsync("FraudGraph", order);
        return await ((IAwaitableWorkflowRun)run).WaitForCompletionAsync<string>()
            ?? throw new InvalidOperationException("Missing fraud outcome.");
    }
}
