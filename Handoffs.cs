using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.AI;

namespace Comparison;

public sealed class HandoffScenario
{
    public List<string> Calls { get; } = [];
    public List<string> RefundContext { get; } = [];
    public Dictionary<string, string[]> OfferedHandoffs { get; } = [];
    public bool InvalidRoute { get; init; }

    public Workflow Build()
    {
        var triage = Agent("Triage", "Technical");
        var technical = Agent("Technical", "Billing");
        var billing = Agent("Billing", "Refund");
        var refund = Agent("Refund", null);
        return AgentWorkflowBuilder.CreateHandoffBuilderWith(triage)
            .WithName("SupportHandoff")
            .WithHandoff(triage, technical, "Investigate service errors")
            .WithHandoff(technical, billing, "Investigate duplicate charges")
            .WithHandoff(billing, refund, "Assess refund eligibility")
            .EnableReturnToPrevious()
            .WithTerminationCondition(messages => messages.Any(m => m.Text.Contains("ASSESSMENT_COMPLETE")))
            .Build();
    }

    private AIAgent Agent(string name, string? next) =>
        new ChatClientAgent(new ScriptedChatClient((messages, options) =>
        {
            Calls.Add(name);
            if (Calls.Count > 8) throw new InvalidOperationException("Application total invocation budget exceeded.");
            var tools = options?.Tools?.Where(t => t.Name.StartsWith("handoff_to_")).Select(t => t.Name).ToArray() ?? [];
            OfferedHandoffs[name] = tools;
            if (next is not null)
            {
                string target = InvalidRoute && name == "Triage" ? "Refund" : next;
                // Invalid-route mode intentionally emits a tool not offered by the framework.
                string toolName = InvalidRoute && name == "Triage" ? $"handoff_to_{target}" : tools.Single();
                return new ChatResponse(new ChatMessage(ChatRole.Assistant,
                    [new TextContent($"{name} -> {target}"), new FunctionCallContent($"call-{Calls.Count}", toolName)]));
            }
            RefundContext.AddRange(messages.Select(m => $"{m.Role}:{m.Text}"));
            bool supplied = messages.Any(m => m.Role == ChatRole.User && m.Text.Contains("customer-42"));
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, supplied
                ? "ASSESSMENT_COMPLETE: customer-42; no refund executed."
                : "Please provide your customer ID."));
        }), new ChatClientAgentOptions
        {
            Id = $"support-{name}-v1",
            Name = name,
            Description = $"Scripted {name} specialist"
        });
}
