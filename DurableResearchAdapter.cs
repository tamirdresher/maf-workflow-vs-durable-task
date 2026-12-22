using System.Runtime.CompilerServices;
using Microsoft.DurableTask.Client;
using Microsoft.Extensions.AI;

namespace Comparison;

// Application-authored adapter. Each chat request starts a native orchestration;
// the chat session is not an orchestration instance or a durable conversation.
public sealed class DurableResearchChatClient(DurableTaskClient client) : IChatClient
{
    public List<string> InstanceIds { get; } = [];
    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        string query = messages.Last(m => m.Role == ChatRole.User).Text;
        string id = await client.ScheduleNewOrchestrationInstanceAsync("NativeResearch", query, cancellation: cancellationToken);
        InstanceIds.Add(id);
        var result = await client.WaitForInstanceCompletionAsync(id, true, cancellationToken);
        if (result.RuntimeStatus != OrchestrationRuntimeStatus.Completed)
            throw new InvalidOperationException(result.FailureDetails?.ErrorMessage ?? $"Research ended as {result.RuntimeStatus}");
        return new ChatResponse(new ChatMessage(ChatRole.Assistant, result.ReadOutputAs<string>()));
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var response = await GetResponseAsync(messages, options, cancellationToken);
        foreach (var update in response.ToChatResponseUpdates()) yield return update;
    }

    public object? GetService(Type type, object? key = null) => type == typeof(IChatClient) ? this : null;
    public void Dispose() { }
}
