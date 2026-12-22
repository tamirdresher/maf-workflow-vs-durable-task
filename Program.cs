using Comparison;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.DurableTask.Workflows;
using Microsoft.Agents.AI.Workflows;
using Microsoft.DurableTask.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.AI;

using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
var ct = timeout.Token;
if (args.Contains("--embedding-probe"))
{
    await EmbeddingProbe.Run(ct);
    return;
}
if (args.Contains("--support-start") || args.Contains("--support-resume"))
{
    await ProcessRecovery.Run(args.Contains("--support-resume"), ct);
    return;
}
if (args.Contains("--hosted-handoff-start") || args.Contains("--hosted-handoff-resume"))
{
    await HostedHandoffDiagnostic.Run(args, ct);
    return;
}
string prefix = $"article-{Guid.NewGuid():N}";
var graphs = RuntimeHost.Graphs();
var host = RuntimeHost.Build(graphs);
await host.StartAsync(ct);
var client = host.Services.GetRequiredService<DurableTaskClient>();
var workflowClient = host.Services.GetRequiredService<IWorkflowClient>();

try
{
    foreach (var (topic, approveAt) in ScriptedAgents.DocumentCases)
    {
        var input = new DocumentRequest(topic);
        ScriptedAgents.DocumentCalls.Clear();
        var native = await NativeRun<ReviewDraft>("NativeReview", input);
        VerifyDocumentCalls(native);
        ScriptedAgents.DocumentCalls.Clear();
        var graph = Graphs.Review();
        var local = await LocalRun<DocumentRequest, ReviewDraft>(graph, input);
        VerifyDocumentCalls(local);
        ScriptedAgents.DocumentCalls.Clear();
        var durable = await DurableRun<DocumentRequest, ReviewDraft>(graph, input);
        VerifyDocumentCalls(durable);
        Equal(native, local, $"review local approveAt={approveAt}");
        Equal(native, durable, $"review durable approveAt={approveAt}");
        Check(native.Round == (approveAt == 1 ? 1 : 3), "review cap");
        Check(native.Approved == (approveAt is 1 or 3), "approval is explicit, including at cap");
    }
    foreach (string topic in new[] { "Malformed review", "Null review", "Missing approval", "Missing feedback", "Null feedback", "Wrong approval type", "Empty feedback" })
    {
        var input = new DocumentRequest(topic);
        var graph = Graphs.Review();
        foreach (var run in new Func<Task<ReviewDraft>>[]
        {
            () => NativeRun<ReviewDraft>("NativeReview", input),
            () => LocalRun<DocumentRequest, ReviewDraft>(graph, input),
            () => DurableRun<DocumentRequest, ReviewDraft>(graph, input)
        })
        {
            ScriptedAgents.DocumentCalls.Clear();
            Exception? failure = null;
            try { await run(); }
            catch (Exception exception) when (exception is not OperationCanceledException) { failure = exception; }
            Check(failure is not null, $"{topic} fails without approval");
            Check(ScriptedAgents.DocumentCalls.Count(c => c.Agent == "Reviewer") == 1 &&
                ScriptedAgents.DocumentCalls.Count(c => c.Agent == "Writer") == 1, "invalid review terminates after first round");
        }
    }
    var missingReviewId = await client.ScheduleNewOrchestrationInstanceAsync("NativeReview", cancellation: ct);
    var missingReview = await client.WaitForInstanceCompletionAsync(missingReviewId, true, ct);
    Check(missingReview.RuntimeStatus == OrchestrationRuntimeStatus.Failed &&
        missingReview.FailureDetails?.ErrorMessage.Contains("Missing review input") == true,
        "typed native review missing input fails explicitly");
    if (args.Contains("--review-only"))
    {
        Console.WriteLine("REVIEW TESTS PASSED");
        return;
    }
    var supportId = await client.ScheduleNewOrchestrationInstanceAsync("NativeSupport", new SupportState(),
        options: new Microsoft.DurableTask.StartOrchestrationOptions($"{prefix}-support"), cancellation: ct);
    await WaitForStatus(supportId, "NeedCustomerInfo");
    Console.WriteLine($"WAIT NativeSupport {supportId}");
    // This first test restarts the worker host without deleting scheduler state.
    await host.StopAsync(ct);
    host.Dispose();
    host = RuntimeHost.Build(RuntimeHost.Graphs());
    await host.StartAsync(ct);
    client = host.Services.GetRequiredService<DurableTaskClient>();
    workflowClient = host.Services.GetRequiredService<IWorkflowClient>();
    await client.RaiseEventAsync(supportId, "customer-info", new CustomerInfo("customer-42"), ct);
    var supportStatus = await client.WaitForInstanceCompletionAsync(supportId, true, ct);
    var support = supportStatus.ReadOutputAs<SupportResult>() ?? throw new Exception("Missing support result");
    Check(support.Status == "Complete" && support.Turns == 5 && support.CustomerId == "customer-42", "native support wait/restart/resume");
    Check(support.Transcript.Any(m => m.Contains("duplicate charge")) && support.Transcript.Any(m => m.Contains("customer-42")), "support context");
    var capped = await NativeRun<SupportResult>("NativeSupport", new SupportState(MaxTurns: 2));
    Check(capped.Status == "BudgetExceeded" && capped.Turns == 2, "native support bounded termination");
    var invalidSupportId = await client.ScheduleNewOrchestrationInstanceAsync("NativeSupport",
        new SupportState(InvalidRoute: true), cancellation: ct);
    var invalidSupport = await client.WaitForInstanceCompletionAsync(invalidSupportId, true, ct);
    Check(invalidSupport.RuntimeStatus == OrchestrationRuntimeStatus.Failed &&
        invalidSupport.FailureDetails?.ErrorMessage.Contains("Disallowed handoff") == true, "native disallowed transition fails closed");

    var scenario = new HandoffScenario();
    var handoff = scenario.Build();
    var handoffAgent = handoff.AsAIAgent();
    var session = await handoffAgent.CreateSessionAsync(ct);
    var first = await handoffAgent.RunAsync("My service has an error and I was charged twice.", session, cancellationToken: ct);
    Console.WriteLine($"HANDOFF_FIRST {first.Text}; calls={string.Join(",", scenario.Calls)}");
    Check(first.Text.Contains("customer ID"), "general handoff asks for information");
    var checkpoint = await handoffAgent.SerializeSessionAsync(session, cancellationToken: ct);
    var reconstructed = new HandoffScenario();
    var reconstructedGraph = reconstructed.Build();
    Check(handoff.ReflectExecutors().Keys.Order().SequenceEqual(reconstructedGraph.ReflectExecutors().Keys.Order()),
        "versioned handoff participant IDs survive graph reconstruction");
    var reconstructedAgent = reconstructedGraph.AsAIAgent();
    var restoredHandoffSession = await reconstructedAgent.DeserializeSessionAsync(checkpoint, cancellationToken: ct);
    var reconstructedReply = await reconstructedAgent.RunAsync("My customer ID is customer-42.", restoredHandoffSession, cancellationToken: ct);
    Check(reconstructedReply.Text.Contains("ASSESSMENT_COMPLETE") && reconstructed.Calls.SequenceEqual(new[] { "Refund" }),
        "reconstructed general handoff checkpoint resumes only Refund (scripted marker observation)");
    Check(reconstructed.RefundContext.Any(m => m.Contains("charged twice")),
        "reconstructed handoff retains original customer context");
    var second = await handoffAgent.RunAsync("My customer ID is customer-42.", session, cancellationToken: ct);
    Check(second.Text.Contains("ASSESSMENT_COMPLETE"), "general handoff resumes active specialist");
    Check(scenario.Calls.SequenceEqual(new[] { "Triage", "Technical", "Billing", "Refund", "Refund" }), "handoff order");
    Check(scenario.RefundContext.Any(m => m.Contains("charged twice")) && scenario.RefundContext.Any(m => m.Contains("customer-42")), "handoff context propagation");
    Check(scenario.OfferedHandoffs["Triage"].Length == 1, "handoff allowlist");
    var invalidScenario = new HandoffScenario { InvalidRoute = true };
    await invalidScenario.Build().AsAIAgent().RunAsync("My service failed.", cancellationToken: ct);
    Check(!invalidScenario.Calls.Contains("Refund"), "general disallowed handoff never invokes Refund");
    int autonomousCalls = 0;
    var autonomousAgent = new ChatClientAgent(new ScriptedChatClient((_, _) =>
    {
        autonomousCalls++;
        return new ChatResponse(new ChatMessage(ChatRole.Assistant, "Continue investigating."));
    }), name: "Autonomous");
    var autonomousGraph = AgentWorkflowBuilder.CreateHandoffBuilderWith(autonomousAgent)
        .WithAutonomousMode(turnLimit: 2).Build();
    await autonomousGraph.AsAIAgent().RunAsync("Investigate.", cancellationToken: ct);
    Check(autonomousCalls is >= 1 and <= 3, "general autonomous per-agent continuation budget");
    await host.StopAsync(ct);
    host.Dispose();
    await ProbeDurableHandoff();
    host = RuntimeHost.Build(RuntimeHost.Graphs());
    await host.StartAsync(ct);
    client = host.Services.GetRequiredService<DurableTaskClient>();
    workflowClient = host.Services.GetRequiredService<IWorkflowClient>();

    foreach (var profile in new[] { Scenarios.CustomerA, Scenarios.CustomerB })
    {
        var nativeId = await client.ScheduleNewOrchestrationInstanceAsync("NativeContracts", profile, cancellation: ct);
        if (profile.HumanApproval)
        {
            await WaitForStatus(nativeId, profile.Name);
            await client.RaiseEventAsync(nativeId, "contract-approval", new ApprovalReply(true, "scripted-human"), ct);
        }
        var nativeMetadata = await client.WaitForInstanceCompletionAsync(nativeId, true, ct);
        var native = nativeMetadata.ReadOutputAs<ContractReport>() ?? throw new Exception("Missing report");
        var graph = graphs.Single(g => g.Name == $"{profile.Name}Graph");
        var local = await LocalRun<string, ContractReport>(graph, "contract");
        var durable = await DurableRun<string, ContractReport>(graph, "contract");
        Equal(native, local, $"{profile.Name} local");
        Equal(native, durable, $"{profile.Name} durable");
    }
    foreach (var invalid in new[] { new ContractProfile("bad", ["Security"], false), new ContractProfile("bad", ["Legal", "Unknown"], false) })
    {
        try { Graphs.Contracts(invalid); throw new Exception("Invalid profile accepted"); }
        catch (ArgumentException) { Console.WriteLine("PASS invalid contract profile"); }
    }

    var researchGraph = graphs.Single(g => g.Name == "ResearchGraph");
    var researchNative = await NativeRun<string>("NativeResearch", "durability");
    Equal(researchNative, await LocalRun<string, string>(researchGraph, "durability"), "research local");
    Equal(researchNative, await DurableRun<string, string>(researchGraph, "durability"), "research durable");
    AIAgent asAgent = Graphs.Research(chatProtocol: true).AsAIAgent(includeWorkflowOutputsInResponse: true);
    var researchSession = await asAgent.CreateSessionAsync(ct);
    var agentResponse = await asAgent.RunAsync("durability", researchSession, cancellationToken: ct);
    Console.WriteLine($"AS_AGENT {agentResponse.Text}");
    Check(agentResponse.Text.Contains("durability"), "research workflow as agent result");
    var secondAgentResponse = await asAgent.RunAsync("new-topic", researchSession, cancellationToken: ct);
    Check(secondAgentResponse.Text.Contains("new-topic"), "workflow as agent session second execution");
    var serializedSession = await asAgent.SerializeSessionAsync(researchSession, cancellationToken: ct);
    var restoredSession = await asAgent.DeserializeSessionAsync(serializedSession, cancellationToken: ct);
    var restoredResponse = await asAgent.RunAsync("restored-topic", restoredSession, cancellationToken: ct);
    Check(restoredResponse.Text.Contains("restored-topic"), "general workflow-as-agent session serialization");
    var nativeAdapter = new DurableResearchChatClient(client);
    AIAgent nativeAsAgent = new ChatClientAgent(nativeAdapter, name: "NativeResearchAdapter");
    var nativeSession = await nativeAsAgent.CreateSessionAsync(ct);
    Equal(researchNative, (await nativeAsAgent.RunAsync("durability", nativeSession, cancellationToken: ct)).Text, "application native AIAgent adapter");
    Check((await nativeAsAgent.RunAsync("adapter-topic", nativeSession, cancellationToken: ct)).Text.Contains("adapter-topic")
        && nativeAdapter.InstanceIds.Count == 2, "native adapter uses a new orchestration per request");

    var innerAgent = Graphs.Research(chatProtocol: true).AsAIAgent(name: "HostedResearch",
        includeWorkflowOutputsInResponse: true);
    var outer = new WorkflowBuilder(innerAgent).WithName("HostedResearchOuter").WithOutputFrom(innerAgent).Build();
    var outerResponse = await outer.AsAIAgent().RunAsync("embedded-topic", cancellationToken: ct);
    Check(outerResponse.Text.Contains("embedded-topic"), "general workflow-as-agent embedded in another workflow");
    await host.StopAsync(ct);
    host.Dispose();
    await EmbeddingProbe.Run(ct);
    host = RuntimeHost.Build(RuntimeHost.Graphs());
    await host.StartAsync(ct);
    client = host.Services.GetRequiredService<DurableTaskClient>();
    workflowClient = host.Services.GetRequiredService<IWorkflowClient>();

    Equal("Fulfill:order-42", await NativeRun<string>("NativeOrder", "order-42"), "native business plus durable graph");
    Equal("Fulfill:order-42", await NativeRun<string>("NativeOrder", "order-42"), "simulated idempotent repeated order");
    Check(RuntimeHost.BusinessEffects.Keys.Count(k => k == "order-42/Charge") == 1, "one simulated charge ledger entry");
    Equal("Rejected", await NativeRun<string>("NativeOrder", "order-deny"), "fraud rejection stays application controlled");
    Check(!RuntimeHost.BusinessEffects.ContainsKey("order-deny/Charge") &&
        RuntimeHost.BusinessEffects.ContainsKey("order-deny/ReleaseInventory"), "reject releases inventory and never charges");
    Check(ConcurrencyProbe.Maximum >= 2, "real overlapping executor/activity I/O observed; not a benchmark");
    Console.WriteLine("ALL TESTS PASSED (scope and negative probes printed above)");
}
finally
{
    await host.StopAsync(CancellationToken.None);
    host.Dispose();
}

async Task<T> NativeRun<T>(string name, object input)
{
    string id = await client.ScheduleNewOrchestrationInstanceAsync(name, input, cancellation: ct);
    var status = await client.WaitForInstanceCompletionAsync(id, true, ct);
    if (status.RuntimeStatus != OrchestrationRuntimeStatus.Completed) throw new Exception($"{name}: {status.FailureDetails?.ErrorMessage}");
    return status.ReadOutputAs<T>() ?? throw new Exception("Missing native output");
}

void VerifyDocumentCalls(ReviewDraft result)
{
    var calls = ScriptedAgents.DocumentCalls.ToArray();
    Check(calls.Count(c => c.Agent == "Researcher") == 1 &&
        calls.Count(c => c.Agent == "Writer") == result.Round &&
        calls.Count(c => c.Agent == "Reviewer") == result.Round, "research once and bounded agent rounds");
    Check(calls.All(c => c.Prompt.Contains($"about {result.Topic}.")) &&
        calls.Where(c => c.Agent == "Writer").All(c => c.Prompt.Contains(result.Research)), "topic and research reach agents");
    Check(calls.Where(c => c.Agent == "Writer").Skip(1).All(c =>
        c.Prompt.Contains("Feedback: Explain the recovery boundary.") && c.Prompt.Contains("Previous draft: Document based on")),
        "feedback and previous draft reach every revision");
}

async Task<T> DurableRun<TInput, T>(Workflow graph, TInput input) where TInput : notnull
{
    var run = await workflowClient.StreamAsync(graph, input, cancellationToken: ct);
    await foreach (var evt in run.WatchStreamAsync(ct))
    {
        if (evt is DurableWorkflowWaitingForInputEvent request)
            await run.SendResponseAsync(request, new ApprovalReply(true, "scripted-human"), ct);
        if (evt is DurableWorkflowFailedEvent failure) throw new Exception($"Durable graph {graph.Name}: {failure.ErrorMessage}");
        if (evt is DurableWorkflowCompletedEvent result)
        {
            Console.WriteLine($"DURABLE {graph.Name} {run.RunId} {result.Result}");
            string value = result.Result ?? throw new Exception("Missing durable result");
            return value is T direct ? direct : Scenarios.Deserialize<T>(value);
        }
    }
    throw new Exception("No durable completion");
}

async Task<T> LocalRun<TInput, T>(Workflow graph, TInput input) where TInput : notnull
{
    await using var run = await InProcessExecution.RunAsync(graph, input, cancellationToken: ct);
    foreach (var evt in run.OutgoingEvents)
    {
        if (evt is WorkflowErrorEvent error) throw error.Exception ?? new Exception($"Local workflow error: {error.Data}");
    }
    foreach (var request in run.OutgoingEvents.OfType<RequestInfoEvent>().ToArray())
        await run.ResumeAsync([request.Request.CreateResponse(new ApprovalReply(true, "scripted-human"))], ct);
    var outputs = run.OutgoingEvents.OfType<WorkflowOutputEvent>().ToArray();
    return outputs.LastOrDefault()?.Data is T result ? result : throw new Exception($"No local output for {graph.Name}");
}

async Task WaitForStatus(string id, string marker)
{
    while (true)
    {
        var metadata = await client.GetInstanceAsync(id, true, ct);
        if (metadata?.SerializedCustomStatus?.Contains(marker, StringComparison.OrdinalIgnoreCase) == true) return;
        if (metadata?.RuntimeStatus == OrchestrationRuntimeStatus.Failed) throw new Exception(metadata.FailureDetails?.ErrorMessage);
        await Task.Delay(100, ct);
    }
}

async Task ProbeDurableHandoff()
{
    var driven = new HandoffScenario();
    await using (var local = await InProcessExecution.RunAsync(driven.Build(),
        "My service failed and I was charged twice.", cancellationToken: ct))
        Check(driven.Calls.SequenceEqual(new[] { "Triage", "Technical", "Billing", "Refund" }),
            "general RunAsync supplies a chat-turn driver for the handoff graph");
    var buffered = new HandoffScenario();
    await using (var local = await InProcessExecution.OpenStreamingAsync(buffered.Build(), cancellationToken: ct))
    {
        await local.TrySendMessageAsync("My service failed and I was charged twice.");
        await foreach (var evt in local.WatchStreamAsync(ct))
            if (evt is WorkflowErrorEvent error) throw error.Exception ?? new Exception("Local protocol probe failed.");
        Check(buffered.Calls.Count == 0, "open local chat stream buffers input without TurnToken");
        await local.TrySendMessageAsync(new TurnToken(emitEvents: true));
        await foreach (var evt in local.WatchStreamAsync(ct))
            if (evt is WorkflowErrorEvent error) throw error.Exception ?? new Exception("Local turn-driver probe failed.");
        Check(buffered.Calls.SequenceEqual(new[] { "Triage", "Technical", "Billing", "Refund" }),
            "explicit local TurnToken drives the buffered handoff through all specialists");
    }
    var scenario = new HandoffScenario();
    using var handoffHost = RuntimeHost.Build([scenario.Build()], includeNativeAgents: false);
    try
    {
        await handoffHost.StartAsync(ct);
        var hc = handoffHost.Services.GetRequiredService<IWorkflowClient>();
        var durableClient = handoffHost.Services.GetRequiredService<DurableTaskClient>();
        foreach (bool chatMessages in new[] { false, true })
        {
            var run = chatMessages
                ? await hc.RunAsync("SupportHandoff", new List<ChatMessage>
                    { new(ChatRole.User, "My service failed and I was charged twice.") }, cancellationToken: ct)
                : await hc.RunAsync("SupportHandoff", "My service failed and I was charged twice.", cancellationToken: ct);
            using var probeTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            probeTimeout.CancelAfter(TimeSpan.FromSeconds(20));
            var metadata = await durableClient.WaitForInstanceCompletionAsync(run.RunId, true, probeTimeout.Token);
            Console.WriteLine($"DURABLE_HANDOFF_PROBE chatMessages={chatMessages} {metadata.RuntimeStatus} {metadata.SerializedOutput}");
            Check(metadata.RuntimeStatus == OrchestrationRuntimeStatus.Completed && scenario.Calls.Count == 0,
                "durable client chat-turn interoperability limitation: no turn driver and no agent execution");
            var output = Scenarios.Deserialize<System.Text.Json.JsonElement>(metadata.SerializedOutput ?? throw new Exception("Missing probe result"));
            Check(output.GetProperty("result").GetString() == "", "durable handoff has empty result, not successful support");
        }
    }
    finally { await handoffHost.StopAsync(CancellationToken.None); }
}

void Equal<T>(T expected, T actual, string label) => Check(Scenarios.Serialize(expected) == Scenarios.Serialize(actual),
    $"{label}: expected {Scenarios.Serialize(expected)}, actual {Scenarios.Serialize(actual)}");
void Check(bool condition, string label)
{
    if (!condition) throw new Exception($"FAIL {label}");
    Console.WriteLine($"PASS {label}");
}
