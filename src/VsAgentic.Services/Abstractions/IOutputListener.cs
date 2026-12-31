namespace VsAgentic.Services.Abstractions;

public enum OutputItemStatus
{
    Pending,
    Success,
    Error,
    Info
}

public enum OutputBodyMode
{
    Markdown,
    Html
}

public record OutputItem
{
    public required string Id { get; init; }
    public required string ToolName { get; init; }
    public required string Title { get; set; }
    public OutputItemStatus Status { get; set; } = OutputItemStatus.Pending;
    public OutputBodyMode BodyMode { get; set; } = OutputBodyMode.Markdown;
    public string? Body { get; set; }
    public string? Delta { get; set; }

    /// <summary>
    /// For a shell command: what it does, in the words Claude gave with the
    /// call. Shown in place of the command, which is the <see cref="Body"/>.
    /// Null when Claude gave none, and for every other step.
    /// </summary>
    public string? DisplayText { get; init; }

    /// <summary>
    /// Images the tool returned, such as a file Read opened or a screenshot an
    /// MCP tool took. Set when the step completes; null when there were none.
    /// </summary>
    public IReadOnlyList<ChatImageAttachment>? Images { get; set; }

    /// <summary>
    /// The id of the Agent step this step ran under, when a subagent produced
    /// it. Null for steps of the main conversation. Subagents can start
    /// subagents of their own, so the parent may itself have a parent.
    /// </summary>
    public string? ParentId { get; init; }
}

/// <summary>
/// Tool names of the steps that report on the session rather than on a tool
/// call: an API retry, a compaction, a notice from the CLI or a hook, a
/// start-up hook that runs. The transcript shows these as a line of their own
/// instead of folding them into the turn's activity row, and their title can
/// change while they are open.
/// </summary>
public static class SessionLineSteps
{
    public const string Retry = "Retry";
    public const string Compact = "Compact";
    public const string CliMessage = "CliMessage";
    public const string Hook = "Hook";

    public static bool Contains(string? toolName) =>
        toolName is Retry or Compact or CliMessage or Hook;
}

/// <summary>
/// The step for a progress update: a short note Claude writes for the user
/// before a tool call, on what it found and what it does next. Its text comes
/// in one <see cref="OutputItem.Delta"/>, and the step completes at once.
/// </summary>
public static class ProgressUpdateStep
{
    public const string ToolName = "ProgressUpdate";
}

/// <summary>
/// The step for what the user answered when Claude asked in the middle of a
/// turn: on a question card (AskUserQuestion), or in words on a permission
/// prompt or a plan. The card or prompt is gone by then, so this is all the chat
/// keeps of the answer. It quotes what was asked, except a plan, which stands in
/// the chat as a card. Its text comes in one <see cref="OutputItem.Delta"/>, and
/// the step completes at once.
/// </summary>
public static class QuestionAnswerStep
{
    public const string ToolName = "QuestionAnswer";
}

public interface IOutputListener
{
    /// <summary>
    /// Called when a new step begins. The item starts with Pending status.
    /// </summary>
    void OnStepStarted(OutputItem item);

    /// <summary>
    /// Called when a step's body or status is updated (e.g. streaming text).
    /// </summary>
    void OnStepUpdated(OutputItem item);

    /// <summary>
    /// Called when a step completes (status should be Success or Error).
    /// </summary>
    void OnStepCompleted(OutputItem item);
}
