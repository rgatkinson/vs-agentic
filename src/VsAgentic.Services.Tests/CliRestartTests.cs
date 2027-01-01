using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using VsAgentic.Services.Abstractions;
using VsAgentic.Services.ClaudeCli;
using VsAgentic.Services.ClaudeCli.Permissions;
using VsAgentic.Services.ClaudeCli.Questions;
using VsAgentic.Services.Configuration;
using Xunit;

namespace VsAgentic.Services.Tests;

/// <summary>
/// A new CLI process starts only after the one before it is cleaned up. Otherwise
/// the clean-up takes its background tasks away, or it gets no answer to the
/// user. The processes are real, but it is the fake CLI that runs.
/// </summary>
public sealed class CliRestartTests : IDisposable
{
    // For a turn that never ends, which is one of the ways this can fail.
    private static readonly TimeSpan TurnTimeout = TimeSpan.FromSeconds(30);

    private readonly ClaudeCliChatService _chat;
    private readonly Output _output = new();
    private readonly ConcurrentQueue<(string StepId, BackgroundStepState State)> _steps = new();

    // The dispatcher is held in the first list of background tasks that this
    // accepts, until the test lets it go.
    private Func<IReadOnlyList<BackgroundTask>, bool>? _holdOn;
    private readonly ManualResetEventSlim _held = new();
    private readonly ManualResetEventSlim _letGo = new();

    private readonly IOptions<VsAgenticOptions> _options = Options.Create(new VsAgenticOptions
    {
        ClaudeCliPath = Path.Combine(AppContext.BaseDirectory, "fake-claude.exe"),
        WorkingDirectory = AppContext.BaseDirectory,
    });

    private ClaudeCliProcessHost NewHost() => new(
        _options,
        new PermissionBroker(NullLogger<PermissionBroker>.Instance),
        new UserQuestionBroker(NullLogger<UserQuestionBroker>.Instance),
        NullLogger<ClaudeCliProcessHost>.Instance)
    {
        // The fake CLI starts no MCP server, so none is unpacked into the user's profile.
        HelperExePath = Path.Combine(AppContext.BaseDirectory, "no-helper.exe"),
    };

    public CliRestartTests()
    {
        _chat = new ClaudeCliChatService(_options, _output, NewHost(), NullLogger<ClaudeCliChatService>.Instance);
        _chat.StepBackgroundStateChanged += (stepId, state, _, _) => _steps.Enqueue((stepId, state));
        _chat.BackgroundTasksChanged += tasks =>
        {
            if (Volatile.Read(ref _holdOn) is not { } holdOn || !holdOn(tasks)) return;
            Volatile.Write(ref _holdOn, null);
            _held.Set();
            _letGo.Wait(TurnTimeout);
        };
    }

    public void Dispose()
    {
        _letGo.Set();
        _chat.Dispose();
    }

    private async Task<string> SendAsync(string message, CancellationToken stop = default)
    {
        using var timeout = new CancellationTokenSource(TurnTimeout);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, stop);
        var reply = "";
        await foreach (var text in _chat.SendMessageAsync(message, cancellationToken: either.Token)) reply += text;
        return reply;
    }

    private string RunningStep() => _steps.Last(s => s.State == BackgroundStepState.Running).StepId;

    public enum End { Stopped, StoppedDuringAnEvent, Crashed }

    /// <summary>
    /// Starts a background command, ends the process, and holds its dispatcher:
    /// while it cleans up, or before that while it still reads an event.
    /// </summary>
    /// <returns>The turn that the end cut off, if any.</returns>
    private async Task<Task> EndAndHoldAsync(End end)
    {
        await SendAsync("start-task");
        Volatile.Write(ref _holdOn, tasks => tasks.Count == (end == End.StoppedDuringAnEvent ? 1 : 0));

        Task turn = Task.CompletedTask;
        if (end == End.Crashed) turn = SendAsync("crash");
        if (end == End.StoppedDuringAnEvent)
        {
            turn = SendAsync("end-task");
            Assert.True(_held.Wait(TurnTimeout));
        }
        if (end != End.Crashed) _chat.ClearHistory();
        Assert.True(_held.Wait(TurnTimeout));
        return turn;
    }

    private async Task AssertTaskIsKeptAsync(string oldStep)
    {
        var step = RunningStep();
        Assert.NotEqual(oldStep, step);
        Assert.Equal("npm run dev", Assert.Single(_chat.BackgroundTasks).Description);

        await SendAsync("end-task");
        Assert.Equal(new[] { BackgroundStepState.Running, BackgroundStepState.Completed }, _steps.Where(s => s.StepId == step).Select(s => s.State));
    }

    [Theory]
    [InlineData(End.Stopped)]
    [InlineData(End.StoppedDuringAnEvent)]
    [InlineData(End.Crashed)]
    public async Task A_new_process_starts_after_the_clean_up_of_the_old_one(End end)
    {
        var oldTurn = await EndAndHoldAsync(end);
        var oldStep = RunningStep();

        var turn = SendAsync("start-task");
        await Task.WhenAny(turn, Task.Delay(1000));
        Assert.False(turn.IsCompleted);
        Assert.Equal(oldStep, RunningStep());

        _letGo.Set();
        await turn;
        await oldTurn;
        await AssertTaskIsKeptAsync(oldStep);
    }

    // Nothing is held here. A program that the crashed process started keeps its
    // output open, so without a new process its events end only after some seconds.
    [Fact]
    public async Task A_message_right_after_a_crash_is_answered_at_once()
    {
        await SendAsync("start-task");
        var oldStep = RunningStep();
        var oldTurn = SendAsync("crash-leaving-a-child");
        await Task.Delay(1000);
        Assert.False(oldTurn.IsCompleted);

        var turn = SendAsync("start-task");
        Assert.Same(turn, await Task.WhenAny(turn, Task.Delay(2500)));
        await oldTurn;
        await AssertTaskIsKeptAsync(oldStep);
    }

    [Fact]
    public async Task A_chat_cleared_during_the_wait_does_not_go_on_with_the_old_conversation()
    {
        await EndAndHoldAsync(End.Crashed);
        var turn = SendAsync("tell-resumed");
        await Task.Delay(300);
        Assert.False(turn.IsCompleted);

        _chat.ClearHistory();
        _letGo.Set();
        Assert.Equal("new conversation", await turn);
    }

    [Fact]
    public async Task A_cleared_chat_does_not_go_by_what_the_old_process_still_says_of_its_session()
    {
        await SendAsync("start-task");
        Volatile.Write(ref _holdOn, tasks => tasks.Count == 1);
        var held = SendAsync("end-task");
        Assert.True(_held.Wait(TurnTimeout));
        // The init event of this turn waits behind the event that is held.
        var behind = SendAsync("tell-resumed");
        await Task.Delay(500);

        _chat.ClearHistory();
        _letGo.Set();
        await Task.WhenAll(held, behind);
        Assert.Equal("new conversation", await SendAsync("tell-resumed"));
    }

    [Fact]
    public async Task Stop_ends_the_wait_and_is_not_an_error()
    {
        await EndAndHoldAsync(End.Stopped);

        using var stop = new CancellationTokenSource(500);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SendAsync("start-task", stop.Token));
        Assert.Empty(_output.Errors);

        _letGo.Set();
        await SendAsync("start-task");
        Assert.Single(_chat.BackgroundTasks);
    }

    // Here the dispatcher is done at once. What takes time is the process itself.
    [Fact]
    public async Task Stop_while_the_old_process_still_ends_is_not_an_error()
    {
        await SendAsync("take-long-to-end");
        _chat.ClearHistory();

        using var stop = new CancellationTokenSource(500);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SendAsync("start-task", stop.Token));
        Assert.Empty(_output.Errors);
        Assert.Empty(_steps);
    }

    // The last moment at which a chat can be cleared and the start still goes ahead.
    [Fact]
    public async Task A_session_that_is_given_up_just_before_the_launch_is_not_resumed()
    {
        using var host = NewHost();
        string? session = "s1";
        host.SessionToResume = () => session;
        await host.EnsureStartedAsync(_ =>
        {
            session = null;
            host.Stop();
            return Task.CompletedTask;
        }, CancellationToken.None);

        await host.WriteLineAsync("tell-resumed", CancellationToken.None);
        using var timeout = new CancellationTokenSource(TurnTimeout);
        var said = "";
        while (!said.Contains("\"result\"")) said += (await host.EventReader.ReadAsync(timeout.Token)).GetRawText();
        Assert.Contains("new conversation", said);
    }

    private sealed class Output : IOutputListener
    {
        public ConcurrentQueue<string> Errors { get; } = new();

        public void OnStepStarted(OutputItem item) { }
        public void OnStepUpdated(OutputItem item) { }
        public void OnStepCompleted(OutputItem item)
        {
            if (item.Status == OutputItemStatus.Error) Errors.Enqueue(item.Title + " " + item.Body);
        }
    }
}
