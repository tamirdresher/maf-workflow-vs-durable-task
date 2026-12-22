using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.DurableTask;
using Microsoft.DurableTask;

namespace Comparison;

public sealed class NativeReviewOrchestrator : TaskOrchestrator<DocumentRequest, ReviewDraft>
{
    public override async Task<ReviewDraft> RunAsync(TaskOrchestrationContext context, DocumentRequest request)
    {
        if (request is null) throw new ArgumentException("Missing review input");
        if (string.IsNullOrWhiteSpace(request.Topic)) throw new ArgumentException("A document topic is required.");
        var researcher = context.GetAgent("Researcher");
        var writer = context.GetAgent("Writer");
        var reviewer = context.GetAgent("Reviewer");
        // Create each durable session once and reuse it across review rounds.
        var researchSession = await researcher.CreateSessionAsync();
        var writingSession = await writer.CreateSessionAsync();
        var reviewSession = await reviewer.CreateSessionAsync();
        var research = await researcher.RunAsync($"Research a document about {request.Topic}.", researchSession);
        var state = new ReviewDraft(request.Topic, Research: research.Text);
        for (int round = 1; round <= 3; round++)
        {
            var draft = await writer.RunAsync(
                $"Write a document about {state.Topic}.\nResearch: {state.Research}\nPrevious draft: {state.Draft}\nFeedback: {state.Feedback}", writingSession);
            var review = await reviewer.RunAsync<ReviewDecision>(
                $"Review this document about {state.Topic}. Return JSON with approved (boolean) and feedback (nonempty string).\nDraft: {draft.Text}", reviewSession, JsonSerializerOptions.Web);
            // Only the review decision is structured; malformed or incomplete results fail.
            var decision = review.Result ?? throw new InvalidOperationException("Missing review decision.");
            if (string.IsNullOrWhiteSpace(decision.Feedback)) throw new InvalidOperationException("Review feedback is required.");
            state = state with { Round = round, Draft = draft.Text, Approved = decision.Approved, Feedback = decision.Feedback };
            if (state.Approved) return state;
        }
        return state; // Not approved at the cap is returned explicitly, never called approval.
    }
}

public static class Native
{
    public static async Task<SupportResult> Support(TaskOrchestrationContext context)
    {
        var state = context.GetInput<SupportState>() ?? new SupportState();
        if (state.MaxTurns is < 1 or > 8) throw new ArgumentException("Support budget must be between 1 and 8.");
        List<string> transcript = state.Transcript?.ToList() ?? ["Customer: My service has an error and I was charged twice."];
        Dictionary<string, AgentSession> sessions = [];
        for (int turn = 0; turn < state.MaxTurns; turn++)
        {
            var agent = context.GetAgent(state.Active);
            if (!sessions.TryGetValue(state.Active, out var session))
                sessions[state.Active] = session = await agent.CreateSessionAsync();
            var decision = await Invoke<SupportState, SupportDecision>(agent, session,
                state with { Transcript = transcript.TakeLast(12).ToArray(), Turns = turn });
            transcript.Add($"{state.Active}: {decision.Message}");
            switch (decision.Action)
            {
                case "Handoff":
                    Scenarios.ValidateHandoff(state.Active, decision.Target);
                    state = state with { Active = decision.Target };
                    break;
                case "NeedInfo":
                    context.SetCustomStatus(new { NeedCustomerInfo = true, Active = state.Active });
                    var reply = await context.WaitForExternalEvent<CustomerInfo>("customer-info", TimeSpan.FromDays(2));
                    if (string.IsNullOrWhiteSpace(reply.CustomerId) || reply.CustomerId.Length > 100)
                        throw new ArgumentException("A bounded customer ID is required.");
                    transcript.Add($"Customer: {reply.CustomerId}");
                    state = state with { CustomerId = reply.CustomerId };
                    context.SetCustomStatus(null);
                    break;
                case "Complete":
                    return new("Complete", state.CustomerId, transcript.ToArray(), turn + 1);
                default:
                    throw new InvalidOperationException($"Unknown action: {decision.Action}");
            }
        }
        return new("BudgetExceeded", state.CustomerId, transcript.ToArray(), state.MaxTurns);
    }

    public static async Task<ContractReport> Contracts(TaskOrchestrationContext context)
    {
        var profile = context.GetInput<ContractProfile>() ?? throw new ArgumentException("Missing profile");
        Scenarios.Validate(profile);
        var extracted = await context.CallActivityAsync<string>("Extract", "contract");
        var findings = await Task.WhenAll(profile.Reviewers.Select(r =>
            context.CallActivityAsync<string>("ContractReview", new[] { r, extracted })));
        bool approved = true;
        if (profile.HumanApproval)
        {
            context.SetCustomStatus(new ApprovalInput(profile.Name, findings));
            approved = (await context.WaitForExternalEvent<ApprovalReply>("contract-approval", TimeSpan.FromDays(2))).Approved;
        }
        return new(profile.Name, findings.Order().ToArray(), approved);
    }

    public static async Task<string> Research(TaskOrchestrationContext context)
    {
        string plan = $"Plan:{context.GetInput<string>()}";
        var findings = await Task.WhenAll(new[] { "Web", "Internal" }.Select(source =>
            context.CallActivityAsync<string>("Research", new[] { source, plan })));
        return string.Join("|", findings.Order());
    }

    public static async Task<string> Order(TaskOrchestrationContext context)
    {
        string order = context.GetInput<string>() ?? throw new ArgumentException("Missing order ID");
        await context.CallActivityAsync<string>("ValidateOrder", order);
        await context.CallActivityAsync<string>("ReserveInventory", order);
        // Application activity adapter, not a Microsoft native subworkflow invocation API.
        var fraudTask = context.CallActivityAsync<string>("FraudBridge", order);
        using var deadlineCancellation = new CancellationTokenSource();
        var deadline = context.CreateTimer(TimeSpan.FromMinutes(5), deadlineCancellation.Token);
        if (await Task.WhenAny(fraudTask, deadline) != fraudTask)
        {
            await context.CallActivityAsync<string>("ReleaseInventory", order);
            return "DeadlineExceeded"; // Cancelling the timer/parent does not cancel a separately started child.
        }
        deadlineCancellation.Cancel();
        string fraud = await fraudTask;
        if (fraud != "allow")
        {
            await context.CallActivityAsync<string>("ReleaseInventory", order);
            return "Rejected";
        }
        var retry = TaskOptions.FromRetryPolicy(new RetryPolicy(3, TimeSpan.FromSeconds(1)));
        await context.CallActivityAsync<string>("Charge", order, retry);
        return await context.CallActivityAsync<string>("Fulfill", order);
    }

    private static async Task<TOut> Invoke<TIn, TOut>(DurableAIAgent agent, AgentSession session, TIn input)
    {
        var response = await agent.RunAsync(Scenarios.Serialize(input), session);
        return Scenarios.Deserialize<TOut>(response.Text);
    }
}
