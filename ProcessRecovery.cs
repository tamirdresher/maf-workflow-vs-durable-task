using Microsoft.DurableTask.Client;
using Microsoft.Extensions.DependencyInjection;

namespace Comparison;

public static class ProcessRecovery
{
    public static async Task Run(bool resume, CancellationToken cancellationToken)
    {
        string receipt = Path.Combine(".state", "support-recovery.json");
        using var host = RuntimeHost.Build(RuntimeHost.Graphs());
        await host.StartAsync(cancellationToken);
        try
        {
            var client = host.Services.GetRequiredService<DurableTaskClient>();
            if (!resume)
            {
                string id = await client.ScheduleNewOrchestrationInstanceAsync("NativeSupport", new SupportState(),
                    cancellation: cancellationToken);
                while (true)
                {
                    var state = await client.GetInstanceAsync(id, true, cancellationToken);
                    if (state?.SerializedCustomStatus?.Contains("needCustomerInfo", StringComparison.OrdinalIgnoreCase) == true) break;
                    if (state?.RuntimeStatus == OrchestrationRuntimeStatus.Failed)
                        throw new InvalidOperationException(state.FailureDetails?.ErrorMessage);
                    await Task.Delay(100, cancellationToken);
                }
                Directory.CreateDirectory(".state");
                await File.WriteAllTextAsync(receipt, Scenarios.Serialize(id), cancellationToken);
                Console.WriteLine($"PROCESS_WAIT pid={Environment.ProcessId} instance={id}; exiting before human reply");
            }
            else
            {
                string id = Scenarios.Deserialize<string>(await File.ReadAllTextAsync(receipt, cancellationToken));
                await client.RaiseEventAsync(id, "customer-info", new CustomerInfo("customer-42"), cancellationToken);
                var metadata = await client.WaitForInstanceCompletionAsync(id, true, cancellationToken);
                var result = metadata.ReadOutputAs<SupportResult>();
                if (metadata.RuntimeStatus != OrchestrationRuntimeStatus.Completed ||
                    result is not { Status: "Complete", CustomerId: "customer-42", Turns: 5 })
                    throw new InvalidOperationException("Support did not resume from durable history.");
                Console.WriteLine($"PROCESS_RESUME pid={Environment.ProcessId} instance={id}; {Scenarios.Serialize(result)}");
            }
        }
        finally { await host.StopAsync(CancellationToken.None); }
    }
}
