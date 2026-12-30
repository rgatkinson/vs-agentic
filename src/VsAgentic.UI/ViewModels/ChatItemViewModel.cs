using CommunityToolkit.Mvvm.ComponentModel;
using VsAgentic.Services.Abstractions;

namespace VsAgentic.UI.ViewModels;

// Notice: a one-line event from the extension rather than the model, e.g.
// "a background command failed". Shown in the open, never folded with steps.
// Update: a note Claude writes for the user while it works (ProgressUpdateStep).
// Shown in the open as well, except a subagent's.
// QuestionAnswer: what the user answered when Claude asked in the middle of a
// turn (QuestionAnswerStep). Looks like a message from the user but does not
// start a turn, so it neither names the session nor answers a pinned question.
public enum ChatItemType { User, Assistant, ToolStep, Thinking, Notice, Update, QuestionAnswer }

public partial class ChatItemViewModel : ObservableObject
{
    public ChatItemType Type { get; init; }
    public string? ToolName { get; init; }
    // Set again when a step renames itself while it runs (see RetitleNotice),
    // so the saved session keeps the last title.
    public string Title { get; set; } = "";

    [ObservableProperty]
    private string _content = "";

    [ObservableProperty]
    private string? _body;

    [ObservableProperty]
    private OutputBodyMode _bodyMode = OutputBodyMode.Markdown;

    [ObservableProperty]
    private OutputItemStatus _status = OutputItemStatus.Pending;

    [ObservableProperty]
    private bool _isStreaming;

    [ObservableProperty]
    private string _expanderTitle = "";

    [ObservableProperty]
    private bool _isExpanded;

    public bool IsCompleted => !IsStreaming;

    partial void OnIsStreamingChanged(bool value) => OnPropertyChanged(nameof(IsCompleted));
}
