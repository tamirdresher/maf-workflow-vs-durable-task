using System.Text.Json;
using Microsoft.Agents.AI.Workflows;

namespace Comparison;

public sealed class Step<TIn, TOut>(string id, Func<TIn, TOut> action) : Executor<TIn, TOut>(id)
{
    public override ValueTask<TOut> HandleAsync(TIn message, IWorkflowContext context, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(action(message));
}

public sealed class DocumentResearchStep() : Executor<DocumentRequest, ReviewDraft>("ReviewResearch")
{
    private readonly Microsoft.Agents.AI.AIAgent _agent = ScriptedAgents.DocumentAgent("Researcher");
    public override async ValueTask<ReviewDraft> HandleAsync(DocumentRequest request, IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        if (request is null) throw new ArgumentException("Missing review input");
        if (string.IsNullOrWhiteSpace(request.Topic)) throw new ArgumentException("A document topic is required.");
        var research = await _agent.RunAsync($"Research a document about {request.Topic}.", cancellationToken: cancellationToken);
        return new(request.Topic, Research: research.Text);
    }
}

public sealed class DocumentWritingStep() : Executor<ReviewDraft, ReviewDraft>("ReviewWrite")
{
    private readonly Microsoft.Agents.AI.AIAgent _agent = ScriptedAgents.DocumentAgent("Writer");
    public override async ValueTask<ReviewDraft> HandleAsync(ReviewDraft message, IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        var draft = await _agent.RunAsync(
            $"Write a document about {message.Topic}.\nResearch: {message.Research}\nPrevious draft: {message.Draft}\nFeedback: {message.Feedback}", cancellationToken: cancellationToken);
        return message with { Round = message.Round + 1, Draft = draft.Text };
    }
}

public sealed class DocumentReviewStep() : Executor<ReviewDraft, ReviewDraft>("ReviewCheck")
{
    private readonly Microsoft.Agents.AI.AIAgent _agent = ScriptedAgents.DocumentAgent("Reviewer");
    public override async ValueTask<ReviewDraft> HandleAsync(ReviewDraft message, IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        var review = await _agent.RunAsync<ReviewDecision>(
            $"Review this document about {message.Topic}. Return JSON with approved (boolean) and feedback (nonempty string).\nDraft: {message.Draft}",
            serializerOptions: JsonSerializerOptions.Web, cancellationToken: cancellationToken);
        var decision = review.Result ?? throw new InvalidOperationException("Missing review decision.");
        if (string.IsNullOrWhiteSpace(decision.Feedback)) throw new InvalidOperationException("Review feedback is required.");
        return message with { Approved = decision.Approved, Feedback = decision.Feedback };
    }
}

public sealed class ContractReviewStep(string id, string source) : Executor<TextValue, Finding>(id)
{
    public override async ValueTask<Finding> HandleAsync(TextValue message, IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        await ConcurrencyProbe.Run(source, message.Value, cancellationToken);
        return new(source, message.Value);
    }
}

public sealed class FraudAgentStep() : Executor<TextValue, TextValue>("FraudAgent")
{
    private readonly Microsoft.Agents.AI.AIAgent _agent = ScriptedAgents.Json<TextValue, TextValue>("FraudAnalyst",
        input => new(input.Value.Contains("deny") ? "deny" : "allow"));
    public override async ValueTask<TextValue> HandleAsync(TextValue message, IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        var response = await _agent.RunAsync(Scenarios.Serialize(message), cancellationToken: cancellationToken);
        return Scenarios.Deserialize<TextValue>(response.Text);
    }
}

public sealed class ChatResearchPlanner() : ChatProtocolExecutor("ChatPlanResearch",
    new ChatProtocolExecutorOptions { StringMessageChatRole = Microsoft.Extensions.AI.ChatRole.User, AutoSendTurnToken = false })
{
    protected override ProtocolBuilder ConfigureProtocol(ProtocolBuilder builder) =>
        base.ConfigureProtocol(builder).SendsMessage<TextValue>();

    protected override ValueTask TakeTurnAsync(List<Microsoft.Extensions.AI.ChatMessage> messages, IWorkflowContext context,
        bool? emitEvents, CancellationToken cancellationToken = default) =>
        context.SendMessageAsync(new TextValue($"Plan:{messages.Last(m => m.Role == Microsoft.Extensions.AI.ChatRole.User).Text}"),
            cancellationToken: cancellationToken);
}

public sealed class ApprovalRequestStep(string id) : Executor<ApprovalInput, ApprovalInput>(id)
{
    public override async ValueTask<ApprovalInput> HandleAsync(ApprovalInput message, IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        await context.QueueStateUpdateAsync("request", message, "contracts", cancellationToken);
        return message;
    }
}

public sealed class ApprovalReportStep(string id) : Executor<ApprovalReply, ContractReport>(id)
{
    public override async ValueTask<ContractReport> HandleAsync(ApprovalReply message, IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(message.Actor)) throw new ArgumentException("Approval requires an actor; real authentication belongs to the application.");
        var request = await context.ReadStateAsync<ApprovalInput>("request", "contracts", cancellationToken)
            ?? throw new InvalidOperationException("Missing approval context.");
        return new(request.Name, request.Findings, message.Approved);
    }
}

// The current in-process fan-in delivers individual messages; the durable extension batches them.
// This small application adapter accepts both contracts using the same persisted accumulator.
public sealed class BatchAggregator<TMessage, TOut>(string id, int expected, Func<TMessage[], TOut> aggregate, bool yieldOutput = false) : Executor<TMessage[]>(id)
    where TMessage : notnull where TOut : notnull
{
    protected override ProtocolBuilder ConfigureProtocol(ProtocolBuilder builder) =>
        base.ConfigureProtocol(builder)
            .ConfigureRoutes(routes => routes.AddHandler<TMessage>(HandleOneAsync))
            .SendsMessage<TOut>().YieldsOutput<TOut>();

    private ValueTask HandleOneAsync(TMessage message, IWorkflowContext context, CancellationToken cancellationToken) =>
        HandleAsync([message], context, cancellationToken);

    public override async ValueTask HandleAsync(TMessage[] messages, IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        var pending = await context.ReadOrInitStateAsync("pending", () => new List<TMessage>(), cancellationToken);
        pending.AddRange(messages);
        if (pending.Count > expected) throw new InvalidOperationException("Too many fan-in messages.");
        await context.QueueStateUpdateAsync("pending", pending, cancellationToken);
        if (pending.Count == expected)
        {
            var result = aggregate(pending.ToArray());
            await context.SendMessageAsync(result, cancellationToken: cancellationToken);
            if (yieldOutput) await context.YieldOutputAsync(result, cancellationToken);
            await context.QueueStateUpdateAsync("pending", new List<TMessage>(), cancellationToken);
        }
    }
}

public static class Graphs
{
    public static Workflow Review()
    {
        var research = new DocumentResearchStep();
        var writer = new DocumentWritingStep();
        var reviewer = new DocumentReviewStep();
        var finish = new Step<ReviewDraft, ReviewDraft>("ReviewFinish", x => x);
        return new WorkflowBuilder(research).WithName("ReviewGraph")
            .AddEdge(research, writer).AddEdge(writer, reviewer)
            .AddEdge<ReviewDraft>(reviewer, writer, x => x is not null && Scenarios.ContinueReview(x))
            .AddEdge<ReviewDraft>(reviewer, finish, x => x is not null && Scenarios.FinishReview(x))
            .WithOutputFrom(finish).Build();
    }

    // The supported config surface is intentionally small; this is not a general graph interpreter.
    public static Workflow Contracts(ContractProfile profile)
    {
        Scenarios.Validate(profile);
        string prefix = profile.Name;
        var extract = new Step<string, TextValue>($"{prefix}Extract", x => new($"Extracted:{x}"));
        var reviewers = profile.Reviewers.Select(r =>
            new ContractReviewStep($"{prefix}{r}", r)).ToArray();
        var aggregate = new BatchAggregator<Finding, ApprovalInput>($"{prefix}Aggregate", reviewers.Length,
            findings => new(profile.Name, findings.Select(x => $"{x.Source}:{x.Value}").Order().ToArray()));
        var builder = new WorkflowBuilder(extract).WithName($"{prefix}Graph")
            .AddFanOutEdge(extract, reviewers.Select(r => (ExecutorBinding)r))
            .AddFanInBarrierEdge(reviewers.Select(r => (ExecutorBinding)r), aggregate);
        if (profile.HumanApproval)
        {
            var human = RequestPort.Create<ApprovalInput, ApprovalReply>($"{prefix}HumanApproval");
            var save = new ApprovalRequestStep($"{prefix}SaveApproval");
            var report = new ApprovalReportStep($"{prefix}Report");
            return builder.AddEdge(aggregate, save).AddEdge(save, human).AddEdge(human, report).WithOutputFrom(report).Build();
        }
        var directReport = new Step<ApprovalInput, ContractReport>($"{prefix}Report",
            input => new(input.Name, input.Findings, true));
        return builder.AddEdge(aggregate, directReport).WithOutputFrom(directReport).Build();
    }

    public static Workflow Research(bool chatProtocol = false)
    {
        // A workflow-as-agent resumes with a new runner on later turns. Factories avoid sharing
        // non-resettable executor instances while the workflow context restores checkpoint state.
        static ExecutorBinding Bind<T>(string id, Func<T> create) where T : Executor =>
            ExecutorBindingExtensions.BindExecutor<T>((_, _) => ValueTask.FromResult(create()), id);

        ExecutorBinding planner = chatProtocol ? Bind("ChatPlanResearch", () => new ChatResearchPlanner()) :
            Bind("PlanResearch", () => new Step<string, TextValue>("PlanResearch", x => new($"Plan:{x}")));
        var web = Bind("WebResearch", () => new Step<TextValue, Finding>("WebResearch", x => new("Web", x.Value)));
        var internalResearch = Bind("InternalResearch", () => new Step<TextValue, Finding>("InternalResearch", x => new("Internal", x.Value)));
        var synthesize = Bind("SynthesizeResearch", () => new BatchAggregator<Finding, TextValue>("SynthesizeResearch", 2,
            x => new(string.Join("|", x.Select(f => $"{f.Source}:{f.Value}").Order()))));
        var output = Bind("ResearchOutput", () => new Step<TextValue, string>("ResearchOutput", x => x.Value));
        return new WorkflowBuilder(planner).WithName(chatProtocol ? "ChatResearchGraph" : "ResearchGraph")
            .AddFanOutEdge(planner, [web, internalResearch])
            .AddFanInBarrierEdge([web, internalResearch], synthesize)
            .AddEdge(synthesize, output).WithOutputFrom(output).Build();
    }

    public static Workflow Fraud()
    {
        var screen = new Step<string, TextValue>("FraudScreen", x => new($"screen:{x}"));
        var analyst = new FraudAgentStep();
        var decision = new Step<TextValue, string>("FraudDecision", x => x.Value);
        return new WorkflowBuilder(screen).WithName("FraudGraph")
            .AddEdge(screen, analyst).AddEdge(analyst, decision).WithOutputFrom(decision).Build();
    }
}
