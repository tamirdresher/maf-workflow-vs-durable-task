using System.Runtime.CompilerServices;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Comparison;

// Offline test double for model inference, not for orchestration or persistence.
public sealed class ScriptedChatClient(Func<IReadOnlyList<ChatMessage>, ChatOptions?, ChatResponse> respond) : IChatClient
{
    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(respond(messages.ToArray(), options));
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var response = await GetResponseAsync(messages, options, cancellationToken);
        foreach (var update in response.ToChatResponseUpdates()) yield return update;
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => serviceType == typeof(IChatClient) ? this : null;
    public void Dispose() { }
}

public static class ScriptedAgents
{
    // Approval timing and malformed replies are offline model fixtures, not prompt fields.
    public static readonly (string Topic, int ApproveAt)[] DocumentCases =
        [("Durable timers", 1), ("Workflow replay", 3), ("Agent boundaries", 0), ("External events", 5)];
    public static System.Collections.Concurrent.ConcurrentQueue<(string Agent, string Prompt)> DocumentCalls { get; } = new();

    public static AIAgent DocumentAgent(string name) =>
        new ChatClientAgent(new ScriptedChatClient((messages, _) =>
        {
            string prompt = messages.Last(m => m.Role == ChatRole.User).Text;
            DocumentCalls.Enqueue((name, prompt));
            string response;
            if (name == "Researcher")
                response = $"Verified research: {prompt}";
            else if (name == "Writer")
            {
                string previous = prompt.Split("\nPrevious draft: ", 2)[1].Split("\nFeedback: ", 2)[0];
                string feedback = prompt.Split("\nFeedback: ", 2)[1];
                response = previous.Length == 0 ? $"Document based on {prompt.Split("\nResearch: ", 2)[1].Split("\nPrevious draft: ", 2)[0]}"
                    : $"{previous}\nEditorial revision: {feedback}";
            }
            else
            {
                int round = 1 + prompt.Split("Editorial revision: ").Length - 1;
                int approveAt = DocumentCases.FirstOrDefault(c => prompt.Contains($"about {c.Topic}.")).ApproveAt;
                response = Scenarios.Serialize(new ReviewDecision(approveAt > 0 && round >= approveAt,
                    approveAt > 0 && round >= approveAt ? "Ready to publish." : "Explain the recovery boundary."));
                foreach (var invalid in new Dictionary<string, string>
                {
                    ["Malformed review"] = "not JSON",
                    ["Null review"] = "null",
                    ["Missing approval"] = "{\"feedback\":\"Looks fine.\"}",
                    ["Missing feedback"] = "{\"approved\":true}",
                    ["Null feedback"] = "{\"approved\":true,\"feedback\":null}",
                    ["Wrong approval type"] = "{\"approved\":\"yes\",\"feedback\":\"Looks fine.\"}",
                    ["Empty feedback"] = "{\"approved\":true,\"feedback\":\"\"}"
                })
                    if (prompt.Contains($"about {invalid.Key}.")) response = invalid.Value;
            }
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, response));
        }), name: name);

    public static AIAgent Json<TIn, TOut>(string name, Func<TIn, TOut> function) =>
        new ChatClientAgent(new ScriptedChatClient((messages, _) =>
            new ChatResponse(new ChatMessage(ChatRole.Assistant,
                Scenarios.Serialize(function(Scenarios.Deserialize<TIn>(messages.Last(m => m.Role == ChatRole.User).Text)))))),
            name: name);

    public static IEnumerable<AIAgent> NativeAgents()
    {
        yield return DocumentAgent("Researcher");
        yield return DocumentAgent("Writer");
        yield return DocumentAgent("Reviewer");
        foreach (string specialist in new[] { "Triage", "Technical", "Billing", "Refund" })
            yield return Json<SupportState, SupportDecision>(specialist, Scenarios.Decide);
    }
}
