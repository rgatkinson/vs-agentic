namespace VsAgentic.Services.ClaudeCli.Permissions;

/// <summary>
/// The messages a plan is sent back with. The CLI returns a denied plan to
/// Claude as an error result whose text is the message; a plan denied because
/// the turn was stopped comes back as an error too. The text tells the two
/// apart, so the plan card does not say "sent back" after a Stop.
/// </summary>
public static class PlanAnswers
{
    private const string KeepPlanningPrefix =
        "The user did not approve the plan and wants you to keep planning.";

    private const string FeedbackLead = KeepPlanningPrefix + " Their feedback: ";

    public static string KeepPlanning(string? feedback)
    {
        var text = (feedback ?? "").Trim();
        return text.Length > 0
            ? FeedbackLead + text
            : KeepPlanningPrefix + " Ask them what to change.";
    }

    /// <summary>Whether a plan's result is the user sending it back.</summary>
    public static bool IsKeepPlanning(string? resultText) =>
        resultText is not null && resultText.Contains(KeepPlanningPrefix);

    /// <summary>The feedback a plan was sent back with, from the text of its
    /// result. Null when the user gave none.</summary>
    public static string? FeedbackIn(string? resultText)
    {
        var at = resultText?.IndexOf(FeedbackLead, StringComparison.Ordinal) ?? -1;
        return at < 0 ? null : resultText!.Substring(at + FeedbackLead.Length).Trim();
    }
}
