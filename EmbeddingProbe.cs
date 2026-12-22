using Microsoft.Agents.AI.DurableTask.Workflows;
using Microsoft.Agents.AI.Workflows;
using Microsoft.DurableTask.Client;
using Microsoft.Extensions.DependencyInjection;

namespace Comparison;

public static class EmbeddingProbe
{
    public static async Task Run(CancellationToken cancellationToken)
    {
        var inner = Graphs.Research(chatProtocol: true).AsAIAgent(name: "HostedResearch",
            includeWorkflowOutputsInResponse: true);
        var outer = new WorkflowBuilder(inner).WithName("HostedResearchOuter").WithOutputFrom(inner).Build();
        foreach (var binding in outer.ReflectExecutors())
            Console.WriteLine($"EMBEDDING_BINDING {binding.Key}: {binding.Value.ExecutorType.FullName}");
        using var host = RuntimeHost.Build([outer], diagnostics: true);
        await host.StartAsync(cancellationToken);
        var client = host.Services.GetRequiredService<DurableTaskClient>();
        string? id = null;
        try
        {
            var run = await host.Services.GetRequiredService<IWorkflowClient>()
                .RunAsync(outer, "embedded-durable-topic", cancellationToken: cancellationToken);
            id = run.RunId;
            Console.WriteLine($"EMBEDDING_START {id}");
            using var observation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            observation.CancelAfter(TimeSpan.FromSeconds(20));
            try
            {
                string? result = await ((IAwaitableWorkflowRun)run).WaitForCompletionAsync<string>(observation.Token);
                Console.WriteLine($"EMBEDDING_RESULT {result}");
                if (result?.Contains("embedded-durable-topic") != true)
                    throw new InvalidOperationException("Unexpected embedded workflow result.");
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                var state = await client.GetInstanceAsync(id, true, cancellationToken);
                Console.WriteLine($"EMBEDDING_INCOMPLETE_AFTER_20S {state?.RuntimeStatus} {state?.SerializedCustomStatus} {state?.FailureDetails?.ErrorMessage}");
                throw new InvalidOperationException("Durable embedding remains unvalidated after the bounded observation.");
            }
        }
        finally
        {
            if (id is not null) await client.TerminateInstanceAsync(id, "End of bounded article compatibility probe", cancellationToken);
            await host.StopAsync(CancellationToken.None);
        }
    }
}
