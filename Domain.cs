using System.Text.Json;
using System.Text.Json.Serialization;

namespace Comparison;

public record DocumentRequest(string Topic);
public record ReviewDraft(string Topic, int Round = 0, string Research = "", string Draft = "", bool Approved = false, string Feedback = "");
public record ReviewDecision([property: JsonRequired] bool Approved, [property: JsonRequired] string Feedback);
public record CustomerInfo(string CustomerId);
public record SupportState(string Active = "Triage", string CustomerId = "", string[]? Transcript = null,
    int Turns = 0, bool InvalidRoute = false, int MaxTurns = 8);
public record SupportDecision(string Action, string Target, string Message);
public record SupportResult(string Status, string CustomerId, string[] Transcript, int Turns);
public record ContractProfile(string Name, string[] Reviewers, bool HumanApproval);
public record ContractReport(string Name, string[] Findings, bool Approved);
public record ApprovalInput(string Name, string[] Findings);
public record ApprovalReply(bool Approved, string Actor);
public record TextValue(string Value);
public record Finding(string Source, string Value);

public static class Scenarios
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    public static readonly ContractProfile CustomerA = new("CustomerA", ["Legal", "Security"], false);
    public static readonly ContractProfile CustomerB = new("CustomerB", ["Legal", "Risk", "Compliance"], true);
    public static readonly string[] Reviewers = ["Legal", "Security", "Risk", "Compliance"];

    public static void Validate(ContractProfile profile)
    {
        if (string.IsNullOrWhiteSpace(profile.Name) || profile.Reviewers.Length == 0 ||
            profile.Reviewers.Distinct().Count() != profile.Reviewers.Length ||
            profile.Reviewers.Any(r => !Reviewers.Contains(r)) || !profile.Reviewers.Contains("Legal"))
            throw new ArgumentException("Profile requires Legal and unique, known review dependencies.");
    }

    public static bool ContinueReview(ReviewDraft x) => !x.Approved && x.Round < 3;
    public static bool FinishReview(ReviewDraft x) => !ContinueReview(x);

    public static SupportDecision Decide(SupportState state) => state.Active switch
    {
        "Triage" => new("Handoff", state.InvalidRoute ? "Refund" : "Technical", "The error needs technical investigation."),
        "Technical" => new("Handoff", "Billing", "The service is healthy; investigate a duplicate charge."),
        "Billing" => new("Handoff", "Refund", "A duplicate charge needs refund assessment."),
        "Refund" when string.IsNullOrWhiteSpace(state.CustomerId) => new("NeedInfo", "", "Please provide your customer ID."),
        "Refund" => new("Complete", "", "Assessment complete. No payment was executed; application policy controls any refund."),
        _ => throw new InvalidOperationException($"Unknown active specialist: {state.Active}")
    };

    public static void ValidateHandoff(string from, string to)
    {
        if ((from, to) is not (("Triage", "Technical") or ("Technical", "Billing") or ("Billing", "Refund")))
            throw new InvalidOperationException($"Disallowed handoff: {from} -> {to}");
    }

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, JsonOptions);
    public static T Deserialize<T>(string value) => JsonSerializer.Deserialize<T>(value, JsonOptions)
        ?? throw new InvalidOperationException($"Missing {typeof(T).Name} response.");
}
