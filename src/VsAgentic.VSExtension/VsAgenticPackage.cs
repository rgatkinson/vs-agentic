using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using VsAgentic.Services.Abstractions;
using VsAgentic.Services.DependencyInjection;
using VsAgentic.Services.Services;
using VsAgentic.UI;
using VsAgentic.UI.Controls;
using VsAgentic.UI.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Shell.TableManager;
using Serilog;
using VsAgentic.Services.Configuration;
using VsAgentic.Services.Diagnostics;
using VsAgentic.Services.IdeContext;
using VsAgentic.VSExtension.Editor;
using VsAgentic.VSExtension.IdeContext;
using VsAgentic.VSExtension.Notifications;
using VsAgentic.VSExtension.Options;
using VsAgentic.VSExtension.ToolWindows;
using Task = System.Threading.Tasks.Task;

namespace VsAgentic.VSExtension;

[PackageRegistration(UseManagedResourcesOnly = true, AllowsBackgroundLoading = true)]
[ProvideBindingPath]
[ProvideAutoLoad(UIContextGuids80.NoSolution, PackageAutoLoadFlags.BackgroundLoad)]
[ProvideAutoLoad(UIContextGuids80.SolutionExists, PackageAutoLoadFlags.BackgroundLoad)]
[ProvideOptionPage(typeof(VsAgenticOptionsPage), "VsAgentic", "General", 0, 0, true)]
[ProvideOptionPage(typeof(DictationOptionsPage), "VsAgentic", "Dictation", 0, 0, true)]
[ProvideToolWindow(typeof(SessionListToolWindow), Style = VsDockStyle.Tabbed, Window = EnvDTE.Constants.vsWindowKindSolutionExplorer)]
[ProvideToolWindow(typeof(ChatSessionToolWindow), Style = VsDockStyle.MDI, MultiInstances = true, Transient = true)]
[Guid("c3d4e5f6-a7b8-4c9d-0e1f-2a3b4c5d6e7f")]
public sealed class VsAgenticPackage : AsyncPackage, IVsSolutionEvents, IVsSolutionEvents7
{
    private static VsAgenticPackage? _instance;

    // Exposed so tool windows can bind when VS restores them
    internal static SessionListViewModel? SessionListVM => _instance?._sessionListViewModel;

    private SessionListViewModel? _sessionListViewModel;
    private ISessionStore? _sessionStore;
    private string? _solutionDirectory;

    // The chat windows, open or being opened, by SessionInfo.Id. The one
    // record of them: closing a window, switching the workspace and finding a
    // session's window all go through it.
    private readonly Dictionary<string, OpenChat> _openChats = new();

    // Counts workspace switches. A switch that a later one overtook while it
    // awaited stops there, so the last solution event decides the workspace.
    private int _workspaceGeneration;

    // The workspace switches under way. Until they are done, the list can still
    // show the old workspace, and a new session is created in the one it shows.
    private int _workspaceSwitches;

    // New chats with unsent input, closed in the user profile because a solution
    // opened, until they are opened again in it. Here and not in the switch that
    // closed them: one that a later switch overtook leaves them to that one.
    private readonly List<(SessionInfo Session, UnsentInput Input, bool HadFocus)> _newChatsToMove = new();

    // Set at the end of InitializeAsync. The list can be on screen before that.
    private bool _isInitialized;

    private static readonly SemaphoreSlim _openSessionGate = new(1, 1);
    private int _nextWindowId;
    private uint _solutionEventsCookie;
    private Action<double>? _persistZoom;
    private DispatcherTimer? _zoomSaveTimer;
    private EditorContextTracker? _editorContext;
    private AttentionNotifier? _attention;

    // Shared by every chat: each one's MCP server offers these providers' tools.
    private readonly List<IIdeContextProvider> _ideContextProviders = new();
    private DebuggerStateTracker? _debuggerState;
    private ErrorListReader? _errorList;
    private ReviewFindingsTable? _reviewFindings;
    private SolutionFolderTracker? _solutionFolders;

    // For "Add to VsAgentic Chat" and "Fix in VsAgentic Chat": the chat the
    // user was in last, and what waits for a window still being opened, by the
    // id of the session it is for.
    private string? _lastActiveSessionId;
    private readonly Dictionary<string, Action<ChatSessionControl>> _pendingDeliveries = new(StringComparer.Ordinal);

    /// <summary>
    /// A chat window and what it was opened on. Its workspace is fixed when it
    /// opens: the chat runs and saves there even after the solution changes.
    /// </summary>
    private sealed class OpenChat
    {
        public OpenChat(SessionInfo session, string workspaceFolder, int windowId)
        {
            Session = session;
            WorkspaceFolder = workspaceFolder;
            WindowId = windowId;
        }

        public SessionInfo Session { get; }
        public string WorkspaceFolder { get; }
        public int WindowId { get; }

        /// <summary>Null until the window is up.</summary>
        public ChatSessionToolWindow? Window { get; set; }

        /// <summary>Null until the window is up.</summary>
        public ChatSessionViewModel? ViewModel { get; set; }

        /// <summary>
        /// Set when the window closes, also while it is still being opened, so
        /// the code opening it stops rather than wiring up a closed chat.
        /// </summary>
        public bool IsClosed { get; set; }
    }

    public static bool IsLoaded => _instance is not null;

    /// <summary>
    /// Runs the setup check for the button in Tools → Options, without a
    /// chat. Null when the package is not loaded.
    /// </summary>
    internal static System.Threading.Tasks.Task<SetupCheckReport>? RunSetupCheckFromOptionsAsync(CancellationToken ct)
    {
        var package = _instance;
        return package is null ? null : SetupCheckHost.RunAsync(package, package._solutionDirectory, null, null, ct);
    }

    /// <summary>
    /// Runs a fix from the setup check dialog in Tools → Options. Null when
    /// the package is not loaded.
    /// </summary>
    internal static System.Threading.Tasks.Task<string?>? ApplySetupFixFromOptionsAsync(
        VsAgentic.Services.Abstractions.SetupFix fix, CancellationToken ct)
    {
        var package = _instance;
        return package is null ? null : SetupFixHost.ApplyAsync(package, fix, ct);
    }

    // The options of every chat created in this Visual Studio, so a path to
    // claude.exe set by the setup check reaches chats already open. Weak: a
    // closed chat's options go with it. UI thread only.
    private readonly List<WeakReference<VsAgenticOptions>> _chatOptions = new();

    /// <summary>
    /// Gives open chats that use <paramref name="oldPath"/> the new path; their
    /// next CLI starts with it. UI thread only.
    /// </summary>
    internal void UpdateOpenChatsCliPath(string? oldPath, string newPath)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var old = string.IsNullOrWhiteSpace(oldPath) ? "claude" : oldPath!.Trim();
        _chatOptions.RemoveAll(r => !r.TryGetTarget(out _));
        foreach (var reference in _chatOptions)
        {
            if (!reference.TryGetTarget(out var options)) continue;
            var current = string.IsNullOrWhiteSpace(options.ClaudeCliPath) ? "claude" : options.ClaudeCliPath.Trim();
            if (string.Equals(current, old, StringComparison.OrdinalIgnoreCase))
                options.ClaudeCliPath = newPath;
        }
    }

    /// <summary>The options page. UI thread only.</summary>
    internal VsAgenticOptionsPage? OptionsPage
    {
        get
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return (VsAgenticOptionsPage?)GetDialogPage(typeof(VsAgenticOptionsPage));
        }
    }

    /// <summary>The dictation settings as they are now; read when the microphone is used, so a change applies at once.</summary>
    internal static VsAgentic.Services.Dictation.SpeechSettings GetSpeechSettings()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var page = (DictationOptionsPage?)_instance?.GetDialogPage(typeof(DictationOptionsPage));
        return page?.ToSettings() ?? new VsAgentic.Services.Dictation.SpeechSettings();
    }

    /// <summary>The shortcut text from the Dictation options page.</summary>
    internal static string GetDictationShortcutText()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var page = (DictationOptionsPage?)_instance?.GetDialogPage(typeof(DictationOptionsPage));
        return page?.Shortcut ?? VsAgentic.Services.Dictation.DictationShortcut.Default;
    }

    internal static void ShowDictationOptions()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        _instance?.ShowOptionPage(typeof(DictationOptionsPage));
    }

    /// <summary>Raised on the UI thread after the package has fully initialized.</summary>
    internal static event Action? Initialized;

    protected override async Task InitializeAsync(CancellationToken cancellationToken, IProgress<ServiceProgressData> progress)
    {
        await base.InitializeAsync(cancellationToken, progress);
        _instance = this;
        InitializeLogging();

        await JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);

        _solutionDirectory = GetSolutionDirectory()
            ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        // Initialize session store
        _sessionStore = new JsonSessionStore();

        _sessionListViewModel = new SessionListViewModel();
        _sessionListViewModel.ConfirmDelete = ConfirmSessionDelete;
        _sessionListViewModel.WorkspaceReady = WaitForSolutionAsync;

        // Initialize persistence and load saved sessions
        await InitializeSessionPersistenceAsync();

        _sessionListViewModel.SessionOpenRequested += session =>
        {
            _ = JoinableTaskFactory.RunAsync(async () =>
            {
                await OpenOrActivateSessionAsync(session);
            });
        };

        _sessionListViewModel.SessionRemoved += session =>
        {
            _ = JoinableTaskFactory.RunAsync(async () =>
            {
                await CloseSessionWindowAsync(session);
            });
        };

        // Listen for clicks and menu picks on file links in rendered markdown
        ChatWebView.FileLinkRequested += OnFileLinkRequested;
        ChatWebView.FileNameResolver = ResolveFileNamesAsync;
        ChatWebView.FileLinkInfoProvider = DescribeFileLinkAsync;

        // Read on every click (on the UI thread, where WebView2 raises it), so
        // the option applies to chats that are already open.
        ChatWebView.OpenWebLinksInDefaultBrowser = () => OptionsPage?.OpenWebLinksInDefaultBrowser ?? true;

        // Emails dropped into a chat are exported to %TEMP%; remove those
        // older than a week now, not only at the next export.
        VsAgentic.Services.Mail.MailExport.CleanUpInBackground();

        InitializeZoom();
        InitializeAttentionNotifier();

        if (await GetServiceAsync(typeof(SVsShellMonitorSelection)) is IVsMonitorSelection monitorSelection)
        {
            // Read on every call, so turning the option off in Tools → Options
            // takes effect in chats that are already open.
            var editorOptions = (VsAgenticOptionsPage?)GetDialogPage(typeof(VsAgenticOptionsPage));
            _editorContext = new EditorContextTracker(
                monitorSelection, () => editorOptions?.SuggestEditorContext ?? true);
            _ideContextProviders.Add(new EditorIdeContextProvider(_editorContext));
        }

        // Subscribed now rather than on Claude's first question: a source
        // hands over its entries when it is subscribed, and the first call
        // should not find the list still filling.
        try
        {
            if (await GetServiceAsync(typeof(SComponentModel)) is IComponentModel componentModel &&
                componentModel.GetService<ITableManagerProvider>() is { } tableManagerProvider)
            {
                _errorList = new ErrorListReader(tableManagerProvider.GetTableManager(StandardTables.ErrorsTable));
                _ideContextProviders.Add(new DiagnosticsIdeContextProvider(_errorList, _editorContext));
                ErrorListProblems.Attach(_errorList);
            }
        }
        catch (Exception ex)
        {
            // Claude then has no get_diagnostics; everything else works.
            System.Diagnostics.Debug.WriteLine($"VsAgentic: Could not read the Error List: {ex}");
        }

        // The tool is added per chat (CreateChatViewModel), so each chat
        // replaces and removes only its own findings.
        try
        {
            if (await GetServiceAsync(typeof(SComponentModel)) is IComponentModel componentModel &&
                componentModel.GetService<ITableManagerProvider>() is { } tableManagerProvider)
                _reviewFindings = new ReviewFindingsTable(tableManagerProvider.GetTableManager(StandardTables.ErrorsTable));
        }
        catch (Exception ex)
        {
            // Claude then has no report_review_findings and the chat no Review button.
            System.Diagnostics.Debug.WriteLine($"VsAgentic: Could not add the review findings to the Error List: {ex}");
        }

        try
        {
            if (await GetServiceAsync(typeof(SComponentModel)) is IComponentModel componentModel)
                AddRoslynProvider(componentModel);
        }
        catch (Exception ex)
        {
            // Visual Studio without the C# and Visual Basic language services:
            // Claude then has no symbol tools; everything else works.
            System.Diagnostics.Debug.WriteLine($"VsAgentic: Could not add the Roslyn tools: {ex}");
        }

        // Advised now rather than on Claude's first question: the exception
        // that stopped the program is reported once, when it happens.
        try
        {
            if (await GetServiceAsync(typeof(SVsShellDebugger)) is IVsDebugger debugger)
            {
                _debuggerState = new DebuggerStateTracker(debugger);
                _ideContextProviders.Add(new DebuggerIdeContextProvider(_debuggerState));
            }
        }
        catch (Exception ex)
        {
            // Claude then has no get_debug_context; everything else works.
            System.Diagnostics.Debug.WriteLine($"VsAgentic: Could not follow the debugger: {ex}");
        }

        // Listen for solution open/close/switch events
        if (await GetServiceAsync(typeof(SVsSolution)) is IVsSolution solutionService)
        {
            solutionService.AdviseSolutionEvents(this, out _solutionEventsCookie);

            // A solution opened before the package loaded raises no event.
            _solutionFolders = new SolutionFolderTracker(solutionService, JoinableTaskFactory);
            _solutionFolders.ScheduleRefresh();

            // A solution or folder that opened since the folder was read above
            // raised its event before anyone listened. Does nothing when it is
            // the same.
            await SwitchWorkspaceAsync(GetSolutionDirectory()
                ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        }

        _isInitialized = true;
        Initialized?.Invoke();

        // Read on the main thread we are still on, so the update checks below can run
        // on a background thread without touching GetDialogPage from off it.
        var updateOptions = (VsAgenticOptionsPage?)GetDialogPage(typeof(VsAgenticOptionsPage));

        // Check the Marketplace for a newer published version and surface an InfoBar
        // if one is available. Fire-and-forget on a background task with a small delay
        // so we don't compete with VS startup work.
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10), DisposalToken);
                await new UpdateChecker(this).CheckAsync(DisposalToken);

                // Then the CLI the extension drives. It is installed and updated
                // outside Visual Studio, so a stale one is otherwise invisible from
                // here — run second so the extension's own banner comes first.
                if (updateOptions is not null)
                    await new ClaudeCliUpdateChecker(this, updateOptions).CheckAsync(DisposalToken);
            }
            catch (OperationCanceledException) { }
        }, cancellationToken);
    }

    // A method of its own, so that a missing Roslyn assembly fails here, inside
    // the caller's try, and not when InitializeAsync is compiled.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void AddRoslynProvider(IComponentModel componentModel)
        => _ideContextProviders.Add(new RoslynIdeContextProvider(componentModel, _editorContext));

    /// <summary>
    /// Seeds the shared chat zoom from the persisted setting and writes every
    /// later change straight back. Zoom is set from the chat window rather than
    /// from Tools → Options, so nothing else would ever save it.
    /// </summary>
    // The debugger setting as last applied, so OnOptionsApplied can tell
    // whether the user changed it or only another option.
    private DebuggerAccessLevel _appliedDebuggerAccess = DebuggerAccessLevel.Off;

    // The zoom percent last applied or saved, so OnOptionsApplied can tell
    // whether the user typed a new zoom or only changed another option.
    private int _appliedZoomPercent = 100;

    private void InitializeZoom()
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        var optionsPage = (VsAgenticOptionsPage?)GetDialogPage(typeof(VsAgenticOptionsPage));
        if (optionsPage is null) return;

        optionsPage.Applied += OnOptionsApplied;
        _appliedDebuggerAccess = optionsPage.DebuggerAccess;

        ChatZoom.Initialize(optionsPage.ZoomPercent / 100.0);
        _appliedZoomPercent = optionsPage.ZoomPercent;

        // Coalesced rather than written per step: SaveSettingsToStorage
        // reflects over the whole page and hits the settings store, and one
        // spin of the wheel is a dozen steps. Writing inline would stutter the
        // very gesture this feature exists for.
        _zoomSaveTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(500)
        };
        _zoomSaveTimer.Tick += (_, _) => SaveZoomSetting(optionsPage);

        _persistZoom = _ =>
        {
            _zoomSaveTimer.Stop();
            _zoomSaveTimer.Start();
        };
        ChatZoom.Changed += _persistZoom;

        // A value that is not a step (saved before snapping was written back)
        // is replaced by the step the chats use, so the page shows that.
        if (optionsPage.ZoomPercent != (int)Math.Round(ChatZoom.Level * 100))
            SaveZoomSetting(optionsPage);
    }

    /// <summary>
    /// Sets up the Windows notifications and taskbar flash that call the user
    /// back to a session while they work outside Visual Studio, for example in
    /// another Visual Studio on another virtual desktop.
    /// </summary>
    private void InitializeAttentionNotifier()
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        if (GetDialogPage(typeof(VsAgenticOptionsPage)) is not VsAgenticOptionsPage optionsPage) return;

        void LogFailure(string message, Exception? ex) =>
            Log.Warning(ex, "[Notifications] {Message}", message);

        WindowsToast? toast = null;
        if (GetToastAppId() is { } appId)
        {
            // One group per process: every Visual Studio of the same install
            // shows its toasts under the same ID.
            toast = new WindowsToast(appId, "vsagentic-" + System.Diagnostics.Process.GetCurrentProcess().Id, LogFailure);
            if (!toast.IsAvailable)
            {
                LogFailure("Windows notifications are not available on this system", null);
                toast = null;
            }
        }
        else
        {
            LogFailure("No AppUserModelID for Visual Studio; Windows notifications are off", null);
        }

        _attention = new AttentionNotifier(
            optionsPage,
            toast,
            session => OpenOrActivateSessionAsync(session),
            LogFailure);
    }

    /// <summary>
    /// The AppUserModelID of this Visual Studio's Start menu entry, which
    /// Windows needs to show a toast and uses to name it. Visual Studio's own
    /// when it set one, otherwise built from the install's instance id the same
    /// way the Start menu entry is ("VisualStudio.1d546afb").
    /// </summary>
    private string? GetToastAppId()
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        if (MainWindowAttention.GetProcessAppId() is { } processAppId)
            return processAppId;

        // "Software\Microsoft\VisualStudio\18.0_1d546afb" plus the root
        // suffix, e.g. "Exp".
        if (GetService(typeof(SVsShell)) is IVsShell shell
            && Microsoft.VisualStudio.ErrorHandler.Succeeded(
                shell.GetProperty((int)__VSSPROPID.VSSPROPID_VirtualRegistryRoot, out var root))
            && root is string registryRoot
            && Regex.Match(registryRoot, @"_([0-9a-fA-F]{8})") is { Success: true } match)
        {
            return "VisualStudio." + match.Groups[1].Value.ToLowerInvariant();
        }

        return null;
    }

    private string? GetSolutionName()
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        if (GetService(typeof(SVsSolution)) is IVsSolution solution)
        {
            solution.GetSolutionInfo(out _, out string solutionFile, out _);
            if (!string.IsNullOrEmpty(solutionFile))
            {
                // With Open Folder this is the folder itself, whose name can
                // have a dot in it.
                return Directory.Exists(solutionFile)
                    ? new DirectoryInfo(solutionFile).Name
                    : Path.GetFileNameWithoutExtension(solutionFile);
            }
        }
        return null;
    }

    private void SaveZoomSetting(VsAgenticOptionsPage optionsPage)
    {
        _zoomSaveTimer?.Stop();

        try
        {
            optionsPage.ZoomPercent = (int)Math.Round(ChatZoom.Level * 100);
            _appliedZoomPercent = optionsPage.ZoomPercent;
            optionsPage.SaveSettingsToStorage();
        }
        catch (Exception ex)
        {
            // Worst case the level is forgotten at the next restart.
            System.Diagnostics.Debug.WriteLine($"VsAgentic: Failed to persist zoom: {ex}");
        }
    }

    /// <summary>
    /// Pushes Appearance-tab changes into every chat session tool window that's
    /// already open. Each one was handed its own copy of the options when its
    /// window was created (see <see cref="CreateChatViewModel"/>), so without
    /// this a toggle would only apply the next time a session is opened.
    /// </summary>
    private void OnOptionsApplied(object? sender, EventArgs e)
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        if (sender is not VsAgenticOptionsPage optionsPage) return;

        // A changed debugger setting applies to open chats too, replacing what
        // their switch was set to: turning it off in Options must not leave a
        // chat that still reads. Applying other options leaves the switch alone.
        var debuggerAccessChanged = optionsPage.DebuggerAccess != _appliedDebuggerAccess;
        _appliedDebuggerAccess = optionsPage.DebuggerAccess;

        // A zoom typed here applies to the open chats now, not at the next
        // start. Only when the user typed one: applying another option leaves
        // the zoom alone. The snapped step is saved back at once, so the page
        // shows it (137 becomes 125), also when 137 snaps to the step already
        // in use and the level does not change. Saving does not raise
        // Applied, so this does not run again.
        if (optionsPage.ZoomPercent != _appliedZoomPercent)
        {
            ChatZoom.Set(optionsPage.ZoomPercent / 100.0);
            SaveZoomSetting(optionsPage);
        }

        foreach (var chat in _openChats.Values)
        {
            if (chat.ViewModel is { } vm && !chat.IsClosed)
            {
                vm.ApplyAppearanceOptions(
                    optionsPage.AnimateTitleWhileBusy,
                    optionsPage.AnimateTitleWhileWaiting,
                    optionsPage.FlashStatusBarWhileWaiting,
                    optionsPage.ShowCompletedIndicator,
                    optionsPage.AnimateTitleWhenComplete,
                    optionsPage.FlashStatusBarWhenComplete);
                if (debuggerAccessChanged)
                    vm.DebuggerAccess = optionsPage.DebuggerAccess;
            }
        }
    }

    private async Task InitializeSessionPersistenceAsync()
    {
        if (_sessionStore is null || _solutionDirectory is null || _sessionListViewModel is null) return;

        try
        {
            await _sessionStore.EnsureWorkspaceAsync(_solutionDirectory);
            await PurgeOldSessionsAsync(_solutionDirectory);
            await _sessionListViewModel.LoadSessionsAsync(_sessionStore, _solutionDirectory);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"VsAgentic: Failed to initialize session persistence: {ex}");
        }
    }

    private async Task PurgeOldSessionsAsync(string folder)
    {
        if (_sessionStore is null) return;

        try
        {
            var optionsPage = (VsAgenticOptionsPage?)GetDialogPage(typeof(VsAgenticOptionsPage));
            var keepDays = optionsPage?.KeepActivityDays ?? 30;

            // No chat opens meanwhile: one clicked during the clean-up would not be
            // among the open ones below, and could still be archived or deleted.
            await _openSessionGate.WaitAsync(DisposalToken);
            try
            {
                // An open chat is in use however old its last turn is. Its row in
                // the list would not show that it was archived either, and the
                // next clean-up would delete it.
                var open = _openChats.Values
                    .Where(c => !c.IsClosed && c.Session.PersistedId.HasValue && SameWorkspace(c.WorkspaceFolder, folder))
                    .Select(c => c.Session.PersistedId!.Value)
                    .ToList();
                await _sessionStore.PurgeOldSessionsAsync(folder, keepDays, open);
            }
            finally
            {
                _openSessionGate.Release();
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"VsAgentic: Failed to purge old sessions: {ex}");
        }
    }

    /// <summary>
    /// Asks before a session is deleted. The shell's message box is used rather
    /// than a WPF one so the dialog follows the Visual Studio theme and is modal
    /// to the IDE.
    /// </summary>
    private bool ConfirmSessionDelete(SessionInfo session)
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        var answer = VsShellUtilities.ShowMessageBox(
            this,
            "Its messages, images and conversation history are deleted from disk and cannot be restored.",
            $"Delete the session \"{session.Name}\"?",
            OLEMSGICON.OLEMSGICON_WARNING,
            OLEMSGBUTTON.OLEMSGBUTTON_YESNO,
            // Cancelling is the safe answer, so it is the one Enter picks.
            OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_SECOND);

        return answer == (int)Microsoft.VisualStudio.VSConstants.MessageBoxResult.IDYES;
    }

    /// <summary>
    /// Creates the one file logger that the package and all chats share. Each
    /// chat used to create its own: the file of the previous chat stayed
    /// locked, so every chat wrote to a new <c>_NNN</c> file.
    /// </summary>
    private static void InitializeLogging()
    {
        var logPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "VsAgentic", "logs", "vsagentic-.log");

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .MinimumLevel.Override("Microsoft", Serilog.Events.LogEventLevel.Warning)
            .MinimumLevel.Override("System", Serilog.Events.LogEventLevel.Warning)
            .WriteTo.File(logPath, rollingInterval: Serilog.RollingInterval.Day,
                outputTemplate: "{Timestamp:HH:mm:ss.fff} [{Level:u3}] [{SourceContext}] {Message:lj}{NewLine}{Exception}")
            .CreateLogger();
    }

    /// <param name="workingDir">
    /// The workspace folder of the session, which the CLI runs in. Passed in
    /// rather than read from <see cref="_solutionDirectory"/>: while a solution
    /// opens or closes, the list can still show the previous workspace's
    /// sessions.
    /// </param>
    private ChatSessionViewModel CreateChatViewModel(string workingDir)
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        var services = new ServiceCollection();

        // The package owns the shared logger (see InitializeLogging). A chat
        // must not dispose it: closing one chat would silence every other chat
        // and the package for the rest of the Visual Studio session.
        services.AddLogging(builder => builder.AddSerilog(dispose: false));

        // Read persisted settings from Tools → Options → VsAgentic
        var optionsPage = (VsAgenticOptionsPage?)GetDialogPage(typeof(VsAgenticOptionsPage));

        var outputListener = new OutputListener();
        services.AddSingleton(outputListener);
        services.AddSingleton<IOutputListener>(outputListener);
        foreach (var ideContextProvider in _ideContextProviders)
            services.AddSingleton(ideContextProvider);
        // From a factory, so the chat's service provider disposes it when the
        // chat closes, and the chat's findings leave the Error List with it.
        if (_reviewFindings is { } reviewFindings)
            services.AddSingleton<IIdeContextProvider>(_ => new ReviewIdeContextProvider(reviewFindings, workingDir));
        if (_solutionFolders is not null)
            services.AddSingleton<IWorkspaceFolders>(_solutionFolders);
        services.AddVsAgenticServices(options =>
        {
            options.WorkingDirectory = workingDir;

            if (optionsPage is not null)
            {
                options.ClaudeCliPath = optionsPage.ClaudeCliPath;
                options.CliPermissionMode = optionsPage.CliPermissionMode;
                options.Model = optionsPage.Model;
                options.Effort = optionsPage.Effort;
                options.ShowThinkingSummaries = optionsPage.ShowThinkingSummaries;
                options.CommitAttribution = optionsPage.CommitAttribution;
                options.CommitAttributionText = optionsPage.CommitAttributionText;
                options.PullRequestAttributionText = optionsPage.PullRequestAttributionText;
                options.UseClaudeMcpServers = optionsPage.UseClaudeMcpServers;
                options.UseChrome = optionsPage.UseChrome;
                options.AddProjectFoldersOutsideSolution = optionsPage.AddProjectFoldersOutsideSolution;
                options.BackgroundCommandLimit = optionsPage.BackgroundCommandLimit;
                options.UsagePlan = optionsPage.UsagePlan;
                options.FiveHourTokenBudget = optionsPage.FiveHourTokenBudget;
                options.WeeklyTokenBudget = optionsPage.WeeklyTokenBudget;
                options.AnimateTitleWhileBusy = optionsPage.AnimateTitleWhileBusy;
                options.AnimateTitleWhileWaiting = optionsPage.AnimateTitleWhileWaiting;
                options.FlashStatusBarWhileWaiting = optionsPage.FlashStatusBarWhileWaiting;
                options.ShowCompletedIndicator = optionsPage.ShowCompletedIndicator;
                options.AnimateTitleWhenComplete = optionsPage.AnimateTitleWhenComplete;
                options.FlashStatusBarWhenComplete = optionsPage.FlashStatusBarWhenComplete;
            }
        });

        var provider = services.BuildServiceProvider();

        // ChatWebView is instantiated by XAML, so it gets its logger handed to
        // it rather than injected.
        var loggerFactory = provider.GetService<Microsoft.Extensions.Logging.ILoggerFactory>();
        if (loggerFactory is not null)
            VsAgentic.UI.Controls.ChatWebView.Logger = loggerFactory.CreateLogger("VsAgentic.UI.Controls.ChatWebView");

        var chatService = provider.GetRequiredService<IChatService>();
        var optionsAccessor = provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<VsAgentic.Services.Configuration.VsAgenticOptions>>();
        var permissionBroker = provider.GetRequiredService<VsAgentic.Services.ClaudeCli.Permissions.IPermissionBroker>();
        var questionBroker = provider.GetRequiredService<VsAgentic.Services.ClaudeCli.Questions.IUserQuestionBroker>();
        var vmLogger = provider.GetService<Microsoft.Extensions.Logging.ILogger<ChatSessionViewModel>>();

        var vm = new ChatSessionViewModel(chatService, outputListener, optionsAccessor, permissionBroker, questionBroker, vmLogger);
        vm.EditorContextProvider = _editorContext;
        vm.IdeContext = provider.GetService<IdeContextRegistry>();
        vm.DebuggerAccess = optionsPage?.DebuggerAccess ?? DebuggerAccessLevel.Off;
        vm.DebuggerModeSource = _debuggerState;
        vm.RunSetupCheck = session => SetupCheckHost.RunAsync(this, workingDir, session, vmLogger, DisposalToken);
        vm.ApplySetupFix = fix => SetupFixHost.ApplyAsync(this, fix, DisposalToken);
        _chatOptions.Add(new WeakReference<VsAgenticOptions>(optionsAccessor.Value));

        // The status bar pickers only change this session; persisting the choice so
        // the next one starts the same way is the host's side of the deal.
        if (optionsPage is not null)
        {
            vm.ModelEffortChanged += (alias, effort) =>
            {
                try
                {
                    optionsPage.Model = alias;
                    optionsPage.Effort = effort;
                    optionsPage.SaveSettingsToStorage();
                }
                catch (Exception ex)
                {
                    // Worst case the choice is forgotten at the next restart.
                    Log.Warning(ex, "Could not persist the model/effort choice");
                }
            };
        }

        vm.SetServiceScope(provider);
        return vm;
    }

    private string? GetSolutionDirectory()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (GetService(typeof(SVsSolution)) is IVsSolution solution)
        {
            solution.GetSolutionInfo(out string solutionDir, out _, out _);
            if (!string.IsNullOrEmpty(solutionDir))
                return solutionDir;
        }
        return null;
    }

    /// <summary>
    /// Whether a solution is opening that is not the workspace yet. A new
    /// solution counts until Visual Studio says that it is open, which it puts
    /// off while it creates the first project.
    /// </summary>
    private bool IsSolutionOpening()
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        if (GetService(typeof(SVsSolution)) is not IVsSolution solution) return false;

        // Its projects can still be loading. The folder is all a chat needs.
        if (SameWorkspace(_solutionDirectory, GetSolutionDirectory())) return false;

        return IsTrue((int)__VSPROPID.VSPROPID_IsSolutionOpening)
            || IsTrue((int)__VSPROPID2.VSPROPID_IsOpenNotificationPending);

        bool IsTrue(int property)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return Microsoft.VisualStudio.ErrorHandler.Succeeded(solution.GetProperty(property, out var value)) && value is true;
        }
    }

    /// <summary>
    /// Waits while a solution is opening, and then until the list shows its
    /// sessions. The list is on screen seconds before the solution is open, and
    /// a new session is created in the workspace the list shows: without the
    /// wait, one created in between would run in the user profile.
    /// </summary>
    private async Task WaitForSolutionAsync()
    {
        await JoinableTaskFactory.SwitchToMainThreadAsync();
        if (!IsWorkspaceChanging()) return;

        // Asked over and over rather than taken from the solution events, so
        // the wait also ends when the opening fails or is cancelled.
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (IsWorkspaceChanging())
            await Task.Delay(100);

        // The event for the opening may be still to come. Does nothing when the
        // workspace is right already.
        await SwitchWorkspaceAsync(GetSolutionDirectory()
            ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

        Log.Information("[Workspace] A new session waited {Seconds:0.0} s for {Folder}", waited.Elapsed.TotalSeconds, _solutionDirectory);

        bool IsWorkspaceChanging()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return !_isInitialized || _workspaceSwitches > 0 || IsSolutionOpening();
        }
    }

    public static async Task ShowSessionListWindowAsync()
    {
        if (_instance is null) return;

        await _instance.JoinableTaskFactory.SwitchToMainThreadAsync();
        var window = await _instance.ShowToolWindowAsync(
            typeof(SessionListToolWindow), 0, true, _instance.DisposalToken);

        // Initialize in case the window was just created
        if (window is SessionListToolWindow slw)
        {
            slw.SessionListControl.BindIfNeeded();
        }
    }

    public static async Task ShowChatSessionWindowAsync()
    {
        if (_instance is null) return;

        await _instance.JoinableTaskFactory.SwitchToMainThreadAsync();

        await ShowSessionListWindowAsync();

        var vm = _instance._sessionListViewModel;
        if (vm is null) return;

        // While a solution is opening, the sessions counted below would be
        // those of the user profile.
        await vm.WaitForWorkspaceAsync();

        // Only create a new empty session when there are no existing sessions,
        // to avoid accumulating empty sessions on every reload/startup.
        if (vm.Sessions.Count == 0)
        {
            vm.NewSessionCommand.Execute(null);
        }
    }

    /// <summary>
    /// Attaches the editor's selection, or the whole file, to the chat the
    /// user was last in, and brings that chat forward. With no chat open, a new
    /// session takes it.
    /// </summary>
    public static async Task AddEditorContextToChatAsync()
    {
        if (_instance is null) return;

        await _instance.JoinableTaskFactory.SwitchToMainThreadAsync();

        if (_instance._editorContext?.ReadActive() is not { } context)
            return;

        await DeliverToChatAsync(chat => chat.AttachFromEditor(context));
    }

    /// <summary>
    /// Puts "Fix this error" for the given problems in the input box of the
    /// chat the user was last in, with each place attached, and brings that
    /// chat forward. Nothing is sent.
    /// </summary>
    public static async Task FixInChatAsync(IEnumerable<Problem> problems)
    {
        if (_instance is null) return;

        await _instance.JoinableTaskFactory.SwitchToMainThreadAsync();

        var distinct = FixRequest.Distinct(problems);
        if (FixRequest.BuildPrompt(distinct) is not { } text)
        {
            _instance.SetStatusBarText("VsAgentic: Select an error or a warning to fix.");
            return;
        }

        var places = FixRequest.Locations(distinct);

        // Open documents are read from their buffers here, on the UI thread;
        // the others from disk on a background thread. A place known only
        // from the last build may have moved since, so it goes without code.
        var texts = places.Select(p => !p.LineIsCurrent ? null
                                       : _instance.ReadOpenLineText(p.FilePath, p.Line, out var open) ? new LineText(open)
                                       : new LineText(null, fromDisk: true))
                          .ToList();

        if (texts.Any(t => t is { FromDisk: true }))
        {
            await Task.Run(() =>
            {
                for (var i = 0; i < places.Count; i++)
                {
                    if (texts[i] is { FromDisk: true })
                        texts[i] = new LineText(ReadDiskLineText(places[i].FilePath, places[i].Line));
                }
            });
        }

        var locations = places
            .Select((p, i) => new EditorContext(p.FilePath, p.Line, p.Line, texts[i]?.Text, isLocation: true))
            .ToList();

        await DeliverToChatAsync(chat => chat.FillFromIde(text, locations));
    }

    private sealed class LineText
    {
        public LineText(string? text, bool fromDisk = false)
        {
            Text = text;
            FromDisk = fromDisk;
        }

        public string? Text { get; }
        public bool FromDisk { get; }
    }

    /// <summary>The same, without waiting: for callers that must return at once, like the light bulb.</summary>
    internal static void StartFixInChat(IEnumerable<Problem> problems) => Start(() => FixInChatAsync(problems));

    /// <summary>
    /// Runs work for an editor extension that must not wait for it, joined to
    /// the package so it ends with Visual Studio. Nothing runs before the
    /// package has loaded.
    /// </summary>
    internal static void Start(Func<Task> work)
    {
        if (_instance is null) return;

        _ = _instance.JoinableTaskFactory.RunAsync(work);
    }

    /// <summary>
    /// "Fix in VsAgentic Chat" from the editor's context menu: the errors and
    /// warnings on the selected lines, or on the caret's line without a
    /// selection.
    /// </summary>
    public static async Task FixAtEditorCaretAsync()
    {
        if (_instance is null) return;

        await _instance.JoinableTaskFactory.SwitchToMainThreadAsync();

        if (_instance._editorContext is not { } editor) return;

        string path;
        int first, last;
        if (editor.ReadActive() is { HasSelection: true } selection)
        {
            path = selection.FilePath;
            first = selection.StartLine!.Value - 1;
            last = selection.EndLine!.Value - 1;
        }
        else if (editor.ReadCaret() is { } caret)
        {
            path = caret.Path;
            first = last = caret.Line;
        }
        else
        {
            return;
        }

        var problems = ErrorListProblems.OnLines(path, first, last);
        if (problems.Count == 0)
        {
            _instance.SetStatusBarText("VsAgentic: No error or warning on this line.");
            return;
        }

        await FixInChatAsync(problems);
    }

    /// <summary>
    /// Hands something to the chat the user was last in, and brings it
    /// forward. With no chat open, a new session takes it once its window is up.
    /// </summary>
    private static async Task DeliverToChatAsync(Action<ChatSessionControl> delivery)
    {
        if (_instance is null) return;

        await _instance.JoinableTaskFactory.SwitchToMainThreadAsync();

        var sessions = _instance._sessionListViewModel;
        if (_instance._lastActiveSessionId is { } id &&
            _instance._openChats.TryGetValue(id, out var chat) && !chat.IsClosed &&
            sessions?.Sessions.FirstOrDefault(s => s.Id == id) is { } session)
        {
            _instance._pendingDeliveries[session.Id] = delivery;
            await OpenOrActivateSessionAsync(session);
        }
        else if (sessions is not null)
        {
            // Opens through SessionOpenRequested, which delivers the context
            // once the window is up.
            var created = await sessions.NewSessionAsync();
            _instance._pendingDeliveries[created.Id] = delivery;

            // That open can still be waiting for another chat that is opening.
            // This one has something to deliver, so it waits for its turn too.
            if (_instance.FindOpenChat(created) is null)
                await OpenOrActivateSessionAsync(created, waitForOtherOpen: true);
            else
                _instance.DeliverPendingEditorContext(created.Id);
        }
    }

    private void DeliverPendingEditorContext(string sessionId)
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        if (!_pendingDeliveries.TryGetValue(sessionId, out var delivery) ||
            !_openChats.TryGetValue(sessionId, out var chat) ||
            chat.IsClosed ||
            chat.Window is not { } window)
        {
            return;
        }

        _pendingDeliveries.Remove(sessionId);
        delivery(window.ChatControl);
    }

    private const int MaxLineTextLength = 2000;

    /// <summary>
    /// The text of one line (1-based) as the editor holds it, saved or not.
    /// False when the file is not open in an editor; the caller then reads it
    /// from disk, off the UI thread. <paramref name="text"/> is null when the
    /// line is empty or too long to be worth sending.
    /// </summary>
    private bool ReadOpenLineText(string filePath, int line, out string? text)
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        text = null;
        try
        {
            if (!VsShellUtilities.IsDocumentOpen(this, filePath, Guid.Empty, out _, out _, out var frame) ||
                frame is null ||
                VsShellUtilities.GetTextView(frame) is not { } view ||
                view.GetBuffer(out var lines) != Microsoft.VisualStudio.VSConstants.S_OK)
            {
                return false;
            }

            if (lines.GetLengthOfLine(line - 1, out var length) == Microsoft.VisualStudio.VSConstants.S_OK &&
                lines.GetLineText(line - 1, 0, line - 1, length, out var bufferText) == Microsoft.VisualStudio.VSConstants.S_OK)
            {
                text = Usable(bufferText);
            }
            return true;
        }
        catch (Exception ex)
        {
            // The place goes without its code; the agent can read the file.
            System.Diagnostics.Debug.WriteLine($"VsAgentic: Could not read line {line} of {filePath}: {ex.Message}");
            return true;
        }
    }

    /// <summary>One line (1-based) of a file on disk. Not on the UI thread.</summary>
    private static string? ReadDiskLineText(string filePath, int line)
    {
        try
        {
            return File.Exists(filePath) ? Usable(File.ReadLines(filePath).Skip(line - 1).FirstOrDefault()) : null;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"VsAgentic: Could not read line {line} of {filePath}: {ex.Message}");
            return null;
        }
    }

    private static string? Usable(string? text) =>
        string.IsNullOrWhiteSpace(text) || text!.Length > MaxLineTextLength ? null : text;

    /// <param name="session">The session to show.</param>
    /// <param name="waitForOtherOpen">
    /// Waits while another chat window is being opened. Without it the call
    /// does nothing then, except for a new session, which always waits.
    /// </param>
    private static async Task OpenOrActivateSessionAsync(SessionInfo session, bool waitForOtherOpen = false)
    {
        if (_instance is not { } package) return;

        await package.JoinableTaskFactory.SwitchToMainThreadAsync();

        // Fast path: if the session already has a window, just focus it.
        // No gate required — this is cheap and non-destructive.
        if (package.FindOpenChat(session) is { } open)
        {
            try
            {
                var existing = await package.ShowToolWindowAsync(
                    typeof(ChatSessionToolWindow), open.WindowId, true, package.DisposalToken);

                if (existing?.Frame is IVsWindowFrame existingFrame)
                {
                    existingFrame.Show();
                }

                package._lastActiveSessionId = open.Session.Id;
                package.DeliverPendingEditorContext(open.Session.Id);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"VsAgentic: Failed to activate session window: {ex}");
            }
            return;
        }

        // Slow path: create a new tool window + WebView2 + restore messages.
        // Serialize with a gate so we never create multiple windows concurrently
        // (concurrent WebView2 init deadlocks the UI thread).
        // Use WaitAsync(0) to drop rapid clicks rather than queue them up. A new
        // session waits: dropped, it would stay in the list without a window.
        if (!await _openSessionGate.WaitAsync(waitForOtherOpen || session.IsActive ? Timeout.Infinite : 0, package.DisposalToken))
            return;

        // Opened by a click while this call waited: one window is enough.
        if (package.FindOpenChat(session) is not null)
        {
            _openSessionGate.Release();
            await OpenOrActivateSessionAsync(session);
            return;
        }

        OpenChat? chat = null;
        // Until the window's Closed handler is subscribed, nothing else will
        // close the window or dispose its view model if the open fails.
        var closedHandlerOwnsChat = false;
        ChatSessionViewModel? unownedViewModel = null;
        try
        {
            var folder = session.FolderPath
                ?? package._solutionDirectory
                ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            chat = new OpenChat(session, folder, package._nextWindowId++);
            package._openChats[session.Id] = chat;

            // For its notifications. Read now, while the solution is the
            // chat's own; a row of the previous workspace has only its folder.
            var solutionName = package.SameWorkspace(folder, package._solutionDirectory)
                ? package.GetSolutionName()
                : Path.GetFileName(folder.TrimEnd('\\', '/'));
            Log.Information("[Chats] Opening session {PersistedId} of {Folder} in window {WindowId}",
                session.PersistedId, folder, chat.WindowId);

            var window = await package.ShowToolWindowAsync(
                typeof(ChatSessionToolWindow), chat.WindowId, true, package.DisposalToken);

            // A workspace switch closed the chat while its window was created.
            if (chat.IsClosed)
            {
                (window?.Frame as IVsWindowFrame)?.CloseFrame((uint)__FRAMECLOSE.FRAMECLOSE_NoSave);
                return;
            }

            if (window is null)
            {
                package.ForgetOpenChat(chat);
                return;
            }

            window.Caption = session.Name;

            if (window is ChatSessionToolWindow chatWindow)
            {
                ChatSessionViewModel viewModel;
                try
                {
                    viewModel = package.CreateChatViewModel(folder);
                }
                catch (Exception ex)
                {
                    viewModel = new ChatSessionViewModel(
                        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
                    System.Diagnostics.Debug.WriteLine($"VsAgentic: Failed to create chat service: {ex}");
                    MessageBox.Show($"VsAgentic service init failed:\n\n{ex.Message}\n\n{ex.InnerException?.Message}", "VsAgentic Debug", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                unownedViewModel = viewModel;

                // Wire up the UI event handlers BEFORE restoring messages,
                // so the MessagesRestored event is received by the WebView.
                chatWindow.ChatControl.Initialize(viewModel);

                chat.Window = chatWindow;
                chat.ViewModel = viewModel;
                package._lastActiveSessionId = session.Id;
                chatWindow.ChatControl.IsKeyboardFocusWithinChanged += (_, e) =>
                {
                    if (e.NewValue is true)
                        package._lastActiveSessionId = session.Id;
                };

                // A rename in the session list flows into the open window:
                // caption and generated-title suppression follow the new name.
                System.ComponentModel.PropertyChangedEventHandler onSessionChanged = (_, e) =>
                {
                    if (e.PropertyName != nameof(SessionInfo.Name)) return;
                    if (viewModel.SessionTitle == session.Name) return;

                    viewModel.HasCustomTitle = session.HasCustomTitle;
                    viewModel.SessionTitle = session.Name;
                };

                // Clean up when the window closes — the user's X, or a workspace
                // switch closing an idle chat: dispose the view model (kills CLI
                // process + pipe server) and forget the window so re-opening
                // creates a fresh one. Subscribed before the restore below
                // awaits, because the window can close during that wait too, and
                // a chat closed unsubscribed would never be disposed.
                chatWindow.Closed += () =>
                {
                    package.ForgetOpenChat(chat);
                    if (package._lastActiveSessionId == session.Id)
                        package._lastActiveSessionId = null;
                    session.PropertyChanged -= onSessionChanged;
                    session.IsActive = false;
                    package._attention?.Untrack(viewModel);
                    viewModel.Dispose();
                    Log.Information("[Chats] Closed session {PersistedId} of {Folder} (window {WindowId})",
                        session.PersistedId, chat.WorkspaceFolder, chat.WindowId);
                };
                closedHandlerOwnsChat = true;
                unownedViewModel = null;

                // Enable persistence on the view model
                if (session.PersistedId.HasValue && package._sessionStore is not null)
                {
                    viewModel.EnablePersistence(package._sessionStore, folder, session.PersistedId.Value);

                    // Restore messages from a previously saved session
                    if (!session.IsActive)
                    {
                        await viewModel.RestoreFromStoreAsync();

                        // Closed while it restored; Closed has disposed it.
                        if (chat.IsClosed) return;

                        session.IsActive = true;
                        if (!string.IsNullOrEmpty(viewModel.SessionTitle) && viewModel.SessionTitle != "New Session")
                        {
                            // Keep the persisted title
                        }
                        else
                        {
                            viewModel.SessionTitle = session.Name;
                        }
                    }
                }

                // Link the view model to its session entry so cost updates flow back to the list
                viewModel.SessionInfo = session;
                viewModel.HasCustomTitle = session.HasCustomTitle;
                package._attention?.Track(viewModel, session, solutionName);

                session.PropertyChanged += onSessionChanged;

                // The session the user works in goes to the top of the list.
                viewModel.TurnStarted += () => package._sessionListViewModel?.OnTurnStarted(session);

                // Sync generated title back to session list (plain title)
                // and window caption (animated DisplayTitle with activity
                // indicator prefix).
                viewModel.PropertyChanged += (_, e) =>
                {
                    ThreadHelper.ThrowIfNotOnUIThread();

                    if (e.PropertyName == nameof(ChatSessionViewModel.SessionTitle))
                    {
                        session.Name = viewModel.SessionTitle;
                    }
                    else if (e.PropertyName == nameof(ChatSessionViewModel.DisplayTitle))
                    {
                        if (window.Frame is IVsWindowFrame f)
                        {
                            window.Caption = viewModel.DisplayTitle;
                        }
                    }
                };
            }

            if (window.Frame is IVsWindowFrame frame)
            {
                frame.Show();
            }

            package.DeliverPendingEditorContext(session.Id);
        }
        catch (Exception ex)
        {
            // A window that never came up must not stay on record: the next
            // click would take the fast path to a window that is not there.
            // With no Closed handler yet, close the window and dispose the
            // view model here, or they are left behind with no owner.
            if (chat is not null && !closedHandlerOwnsChat)
            {
                package.ForgetOpenChat(chat);
                try
                {
                    var orphan = package.FindToolWindow(typeof(ChatSessionToolWindow), chat.WindowId, false);
                    (orphan?.Frame as IVsWindowFrame)?.CloseFrame((uint)__FRAMECLOSE.FRAMECLOSE_NoSave);
                    unownedViewModel?.Dispose();
                }
                catch (Exception cleanupEx)
                {
                    System.Diagnostics.Debug.WriteLine($"VsAgentic: Failed to clean up a chat window that did not open: {cleanupEx}");
                }
            }

            MessageBox.Show($"VsAgentic error: {ex.Message}", "VsAgentic", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            // Whatever waited for this window has had its chance. An open that
            // failed or was closed must not leave it for the next time the
            // session is opened. What waits for another chat stays.
            package._pendingDeliveries.Remove(session.Id);
            _openSessionGate.Release();
        }
    }

    /// <summary>
    /// The window open on a session, if any. Looked up by entry first, then
    /// by workspace and saved id: an entry of the list is not the only one a
    /// saved session can have, and a second window on the same conversation
    /// would run a second CLI on it, both appending to the same transcript.
    /// </summary>
    private OpenChat? FindOpenChat(SessionInfo session)
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        if (_openChats.TryGetValue(session.Id, out var chat) && !chat.IsClosed)
            return chat;

        return session.PersistedId is int id && session.FolderPath is { } folder
            ? FindOpenChat(folder, id)
            : null;
    }

    private OpenChat? FindOpenChat(string workspaceFolder, int persistedId)
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        return _openChats.Values.FirstOrDefault(c =>
            !c.IsClosed && c.Session.PersistedId == persistedId && SameWorkspace(c.WorkspaceFolder, workspaceFolder));
    }

    /// <summary>
    /// Marks a chat closed and drops it from <see cref="_openChats"/>, unless
    /// a newer window for the session has taken its place there.
    /// </summary>
    private void ForgetOpenChat(OpenChat chat)
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        chat.IsClosed = true;
        if (_openChats.TryGetValue(chat.Session.Id, out var current) && ReferenceEquals(current, chat))
            _openChats.Remove(chat.Session.Id);
    }

    /// <summary>
    /// Closes a chat's window. Its Closed handler disposes the chat; a window
    /// still being created has none yet, and the code creating it stops when
    /// it sees the chat closed.
    /// </summary>
    private void CloseChatWindow(OpenChat chat)
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        ForgetOpenChat(chat);
        chat.Session.IsActive = false;

        var window = FindToolWindow(typeof(ChatSessionToolWindow), chat.WindowId, false);
        if (window?.Frame is IVsWindowFrame frame)
        {
            frame.CloseFrame((uint)__FRAMECLOSE.FRAMECLOSE_NoSave);
        }
    }

    /// <summary>
    /// Whether two folders are the same workspace, as the session store
    /// names them: "C:\Src\" and "c:\src" are.
    /// </summary>
    private bool SameWorkspace(string? a, string? b)
    {
        if (a is null || b is null) return false;

        return _sessionStore is { } store
            ? store.GetWorkspaceId(a) == store.GetWorkspaceId(b)
            : string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// What closing the chat would cut short: a turn, a question or
    /// permission request waiting for the user, or a background task (a dev
    /// server, a Monitor) that ends with its CLI.
    /// </summary>
    private static bool HasRunningWork(ChatSessionViewModel? viewModel) =>
        viewModel is not null && (viewModel.IsWorking || viewModel.Activity == SessionActivity.AwaitingUser);

    private static async Task CloseSessionWindowAsync(SessionInfo session)
    {
        if (_instance is null) return;

        await _instance.JoinableTaskFactory.SwitchToMainThreadAsync();

        if (_instance.FindOpenChat(session) is { } chat)
        {
            _instance.CloseChatWindow(chat);
            session.IsActive = false;
        }
    }

    /// <summary>
    /// Switches the session list to a new workspace directory. Closes the
    /// idle chat windows of other workspaces and keeps the ones with work
    /// running (see <see cref="HasRunningWork"/>). Closing and reopening a
    /// solution runs this twice, through the user profile and back; a chat
    /// kept open through that gets its own row back in the list, so the list
    /// and the window stay one session. The old rows can be clicked until the
    /// new ones are read, so a chat opened in between is closed after that.
    /// A chat started without a solution moves to the solution that opens when
    /// nothing was sent in it yet but something is typed or attached.
    /// </summary>
    private async Task SwitchWorkspaceAsync(string newSolutionDirectory)
    {
        await JoinableTaskFactory.SwitchToMainThreadAsync();

        if (_sessionStore is not { } store || _sessionListViewModel is not { } list) return;
        if (SameWorkspace(_solutionDirectory, newSolutionDirectory)) return;

        var generation = ++_workspaceGeneration;
        Log.Information("[Workspace] Switching from {OldFolder} to {NewFolder}", _solutionDirectory, newSolutionDirectory);

        _workspaceSwitches++;
        try
        {
            // Copies, because closing a window removes it from _openChats.
            var openBefore = _openChats.Values.ToList();
            if (SameWorkspace(_solutionDirectory, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)))
            {
                foreach (var chat in openBefore)
                    KeepIfUnsent(chat);
            }
            foreach (var chat in openBefore)
                CloseIfIdleElsewhere(chat, newSolutionDirectory);

            // Switch to the new workspace
            _solutionDirectory = newSolutionDirectory;

            try
            {
                await store.EnsureWorkspaceAsync(newSolutionDirectory);
            }
            catch (Exception ex)
            {
                // The list switches all the same. Otherwise new chats would run
                // in the previous folder; without a store they only go unsaved.
                Log.Error(ex, "[Workspace] Could not create the session folder of {Folder}", newSolutionDirectory);
            }
            if (generation != _workspaceGeneration) return;

            // Before the clean-up, so the sessions of the old folder do not stay
            // in the list while it runs.
            try
            {
                if (await ShowSessionsAsync())
                    Log.Information("[Workspace] Showing the sessions of {Folder}", newSolutionDirectory);
            }
            catch (Exception ex)
            {
                // The new chats below still have to be opened again.
                Log.Error(ex, "[Workspace] Could not read the sessions of {Folder}", newSolutionDirectory);
            }
            if (generation != _workspaceGeneration) return;

            // The old rows are gone, also when the new ones could not be read. A
            // chat kept above stays, even if its work ended since: the user has
            // not seen the result yet.
            foreach (var chat in _openChats.Values.Except(openBefore).ToList())
            {
                // Something is written in it, or on its way there from
                // "Fix in VsAgentic Chat". Closing would lose that.
                if (HasUnsentInput(chat)) continue;
                CloseIfIdleElsewhere(chat, newSolutionDirectory);
            }

            await MoveNewChatsAsync(list, generation);
            if (generation != _workspaceGeneration) return;

            // The clean-up at start-up only covered the folder known when the
            // package loaded. That is the user profile when the package loads
            // before the solution, which is the usual order.
            await PurgeOldSessionsAsync(newSolutionDirectory);
            if (generation != _workspaceGeneration) return;

            // Again, for what the clean-up archived or deleted.
            await ShowSessionsAsync();

            Task<bool> ShowSessionsAsync() =>
                list.LoadSessionsAsync(store, newSolutionDirectory, id => FindOpenChat(newSolutionDirectory, id)?.Session);
        }
        catch (Exception ex)
        {
            // Logged rather than thrown: this runs from a solution event, as a
            // task nothing waits on, so a throw would vanish.
            Log.Error(ex, "[Workspace] Could not switch to {Folder}", newSolutionDirectory);
        }
        finally
        {
            _workspaceSwitches--;
        }
    }

    /// <summary>
    /// Takes note of a chat of the current workspace in which nothing was sent
    /// yet but something is typed or attached, so that
    /// <see cref="MoveNewChatsAsync"/> can open it again elsewhere. An empty one
    /// just closes: moved, each would leave an empty session in the solution.
    /// </summary>
    private void KeepIfUnsent(OpenChat chat)
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        if (chat.IsClosed || HasRunningWork(chat.ViewModel) || !SameWorkspace(chat.WorkspaceFolder, _solutionDirectory)) return;
        if (chat.Session is not { HasCustomTitle: false, IsPinned: false, IsArchived: false }) return;
        if (!HasUnsentInput(chat) || chat.ViewModel?.GetUnsentInputOfNewChat() is not { } input) return;

        _newChatsToMove.Add((chat.Session, input, chat.Window?.ChatControl.IsKeyboardFocusWithin ?? false));
    }

    /// <summary>
    /// Opens the chats of <see cref="_newChatsToMove"/> again in the workspace
    /// the list shows. One that cannot move opens where it was, so what the
    /// user typed is not lost.
    /// </summary>
    private async Task MoveNewChatsAsync(SessionListViewModel list, int generation)
    {
        while (generation == _workspaceGeneration && _newChatsToMove.Count > 0)
        {
            var (session, input, hadFocus) = _newChatsToMove[0];
            _newChatsToMove.RemoveAt(0);

            var moved = await list.MoveNewSessionAsync(session);
            Log.Information("[Workspace] Opening a new chat again, moved: {Moved}, as session {PersistedId} of {Folder}",
                moved, session.PersistedId, session.FolderPath);

            await OpenOrActivateSessionAsync(session, waitForOtherOpen: true);
            if (FindOpenChat(session)?.Window is { } window)
                window.ChatControl.SetUnsentInput(input, hadFocus);
        }
    }

    /// <summary>
    /// Closes a chat of another workspace than <paramref name="solutionDirectory"/>,
    /// unless it has work running.
    /// </summary>
    private void CloseIfIdleElsewhere(OpenChat chat, string solutionDirectory)
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        if (chat.IsClosed || SameWorkspace(chat.WorkspaceFolder, solutionDirectory)) return;

        if (HasRunningWork(chat.ViewModel))
        {
            Log.Information("[Workspace] Keeping session {PersistedId} of {Folder} open: it has work running",
                chat.Session.PersistedId, chat.WorkspaceFolder);
            return;
        }

        Log.Information("[Workspace] Closing idle session {PersistedId} of {Folder}",
            chat.Session.PersistedId, chat.WorkspaceFolder);
        CloseChatWindow(chat);
    }

    private bool HasUnsentInput(OpenChat chat) =>
        _pendingDeliveries.ContainsKey(chat.Session.Id)
        || (chat.ViewModel is { } viewModel
            && (!string.IsNullOrWhiteSpace(viewModel.InputText) || viewModel.PendingAttachments.Count > 0));

    // --- IVsSolutionEvents implementation ---

    int IVsSolutionEvents.OnAfterOpenSolution(object pUnkReserved, int fNewSolution)
    {
        _solutionFolders?.ScheduleRefresh();
        _ = JoinableTaskFactory.RunAsync(async () =>
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync();
            var newDir = GetSolutionDirectory()
                ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            await SwitchWorkspaceAsync(newDir);
        });
        return Microsoft.VisualStudio.VSConstants.S_OK;
    }

    int IVsSolutionEvents.OnBeforeCloseSolution(object pUnkReserved) => Microsoft.VisualStudio.VSConstants.S_OK;
    int IVsSolutionEvents.OnAfterCloseSolution(object pUnkReserved)
    {
        _solutionFolders?.Clear();
        _ = JoinableTaskFactory.RunAsync(async () =>
        {
            var fallback = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            await SwitchWorkspaceAsync(fallback);
        });
        return Microsoft.VisualStudio.VSConstants.S_OK;
    }

    // Projects added, removed, loaded or unloaded change the folders a chat
    // starts with. The list is built again once VS is idle, after the change.
    int IVsSolutionEvents.OnAfterOpenProject(IVsHierarchy pHierarchy, int fAdded) => RefreshSolutionFolders();
    int IVsSolutionEvents.OnQueryCloseProject(IVsHierarchy pHierarchy, int fRemoving, ref int pfCancel) => Microsoft.VisualStudio.VSConstants.S_OK;
    int IVsSolutionEvents.OnBeforeCloseProject(IVsHierarchy pHierarchy, int fRemoved) => RefreshSolutionFolders();
    int IVsSolutionEvents.OnAfterLoadProject(IVsHierarchy pStubHierarchy, IVsHierarchy pRealHierarchy) => RefreshSolutionFolders();
    int IVsSolutionEvents.OnQueryUnloadProject(IVsHierarchy pRealHierarchy, ref int pfCancel) => Microsoft.VisualStudio.VSConstants.S_OK;
    int IVsSolutionEvents.OnBeforeUnloadProject(IVsHierarchy pRealHierarchy, IVsHierarchy pStubHierarchy) => RefreshSolutionFolders();

    private int RefreshSolutionFolders()
    {
        _solutionFolders?.ScheduleRefresh();
        return Microsoft.VisualStudio.VSConstants.S_OK;
    }
    int IVsSolutionEvents.OnQueryCloseSolution(object pUnkReserved, ref int pfCancel) => Microsoft.VisualStudio.VSConstants.S_OK;

    // --- IVsSolutionEvents7 implementation ---

    // A folder opened with Open Folder is the workspace, like the folder of a
    // solution. Visual Studio reports it here and not as an opened solution.
    void IVsSolutionEvents7.OnAfterOpenFolder(string folderPath)
    {
        _solutionFolders?.ScheduleRefresh();
        _ = JoinableTaskFactory.RunAsync(async () =>
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync();
            // The solution service writes the folder with a trailing backslash.
            // Its form is preferred, so one folder does not get two session lists.
            var newDir = GetSolutionDirectory()
                ?? folderPath.TrimEnd('\\', '/') + "\\";
            await SwitchWorkspaceAsync(newDir);
        });
    }

    void IVsSolutionEvents7.OnBeforeCloseFolder(string folderPath) { }
    void IVsSolutionEvents7.OnQueryCloseFolder(string folderPath, ref int pfCancel) { }

    void IVsSolutionEvents7.OnAfterCloseFolder(string folderPath)
    {
        _solutionFolders?.Clear();
        _ = JoinableTaskFactory.RunAsync(async () =>
        {
            var fallback = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            await SwitchWorkspaceAsync(fallback);
        });
    }

    void IVsSolutionEvents7.OnAfterLoadAllDeferredProjects() { }

    /// <summary>
    /// The folder a chat works in. It can be one of another solution, kept open
    /// by its work.
    /// </summary>
    private string? WorkspaceFolderOf(ChatWebView view) =>
        _openChats.Values.FirstOrDefault(c => ReferenceEquals(c.Window?.ChatControl.ChatWebView, view))?.WorkspaceFolder
            ?? _solutionDirectory;

    private void OnFileLinkRequested(ChatWebView view, string rawPath, FileLinkAction action)
    {
        _ = JoinableTaskFactory.RunAsync(async () =>
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync();

            var folder = WorkspaceFolderOf(view);
            var filePath = ParseLinkPath(rawPath, out var lineMatch);
            int line = 0;

            var resolved = ResolveLinkedPath(filePath, folder);
            if (resolved is null)
            {
                // Say so where the user can see it. A click that does nothing
                // looks like a broken link rather than a missing file.
                SetStatusBarText($"VsAgentic: File not found: {filePath}");
                return;
            }

            // TryParse, because the regex only checks that the suffix is digits.
            // "foo.cs:99999999999" overflows, and the throw would land in the
            // outer fire-and-forget task where nobody sees it. Line 0 means
            // "open the file and leave the caret alone", which is the right
            // outcome for a number no editor could scroll to anyway.
            if (lineMatch.Success)
                int.TryParse(lineMatch.Groups[1].Value, out line);

            try
            {
                switch (action)
                {
                    case FileLinkAction.Open when Directory.Exists(resolved):
                        StartExplorer($"\"{resolved}\"");
                        break;

                    case FileLinkAction.Open:
                        OpenDocumentAtLine(resolved, line);
                        break;

                    case FileLinkAction.OpenWithDefaultApp:
                        OpenWithDefaultApp(resolved, folder);
                        break;

                    case FileLinkAction.CopyPath:
                        Clipboard.SetText(resolved);
                        SetStatusBarText($"VsAgentic: Copied {resolved}");
                        break;

                    case FileLinkAction.ShowInExplorer:
                        StartExplorer($"/select,\"{resolved}\"");
                        break;

                    case FileLinkAction.CopyContents when WorkspaceRoot(folder) is not { } root || !LinkedFileSafety.IsInside(root, resolved):
                        // The link comes from Claude's reply. Copying a key or
                        // a credentials file would put it in the clipboard
                        // history and the next paste.
                        SetStatusBarText($"VsAgentic: Not copying {Path.GetFileName(resolved)}: only files in the repository are copied");
                        break;

                    case FileLinkAction.CopyContents:
                        var text = File.Exists(resolved) ? FileOpening.ReadText(resolved) : null;
                        if (text is null)
                        {
                            var problem = File.Exists(resolved) ? FileOpening.TextProblem(resolved) ?? "cannot be read" : "folder";
                            SetStatusBarText($"VsAgentic: Not copying {Path.GetFileName(resolved)}: {problem}");
                            break;
                        }
                        if (text.Length == 0)
                        {
                            SetStatusBarText($"VsAgentic: {Path.GetFileName(resolved)} is empty");
                            break;
                        }
                        Clipboard.SetText(text);
                        SetStatusBarText($"VsAgentic: Copied the contents of {Path.GetFileName(resolved)}");
                        break;
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"VsAgentic: File link action {action} failed for {resolved}: {ex.Message}");
                SetStatusBarText($"VsAgentic: {action} failed for {resolved}");
            }
        });
    }

    /// <summary>
    /// Opens Explorer and releases the handle. We never wait on it or read its
    /// exit code, so holding the <see cref="System.Diagnostics.Process"/> only
    /// keeps a native handle alive for the life of Visual Studio.
    /// </summary>
    private static void StartExplorer(string arguments)
    {
        using var process = System.Diagnostics.Process.Start("explorer.exe", arguments);
    }

    /// <summary>
    /// Finds the file or folder a link in the chat points at, or null if there
    /// is none. The CLI runs in the chat's workspace folder, but the model often
    /// writes a path relative to the repository root, which can sit above it
    /// (a solution kept in src\, say). So a relative path is also tried against
    /// each parent up to the repository root. Outside a repository only the
    /// workspace folder counts: further up, a match would be a coincidence.
    /// </summary>
    private static string? ResolveLinkedPath(string path, string? workspaceFolder)
    {
        try
        {
            // The link text comes from model output, so a UNC path can name any
            // host. The existence check below would connect to it over SMB, and
            // Open or Show in Explorer would then open Explorer on the share.
            // Device paths (\\?\, \\.\) are refused by the same test.
            if (path.StartsWith(@"\\", StringComparison.Ordinal)) return null;

            if (Path.IsPathRooted(path))
                return PathExists(path) ? Path.GetFullPath(path) : null;

            if (workspaceFolder is null) return null;

            var start = new DirectoryInfo(workspaceFolder);
            var stop = FindRepositoryRoot(start) ?? start;
            for (var dir = start; dir is not null; dir = dir.Parent)
            {
                var candidate = Path.GetFullPath(Path.Combine(dir.FullName, path));
                if (PathExists(candidate)) return candidate;
                if (SameDirectory(dir, stop)) break;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            // Not a valid path at all, e.g. a link the regex took for one
        }
        return null;
    }

    private static bool PathExists(string path) => File.Exists(path) || Directory.Exists(path);

    /// <summary>
    /// Opens a linked file in the program Windows uses for its type. The link
    /// comes from Claude's reply, so only files in the repository (or the
    /// solution folder) open, a plain document opens at once, anything else
    /// is confirmed with its full path and program first, and a program or a
    /// script never runs. The user can turn the question off for web pages.
    /// </summary>
    private void OpenWithDefaultApp(string resolved, string? workspaceFolder)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var name = Path.GetFileName(resolved.TrimEnd('\\'));

        if (WorkspaceRoot(workspaceFolder) is not { } root || !LinkedFileSafety.IsInside(root, resolved))
        {
            SetStatusBarText($"VsAgentic: Not opening {name}: only files in the repository open in their app");
            return;
        }

        if (Directory.Exists(resolved))
        {
            StartExplorer($"\"{resolved}\"");
            return;
        }

        var decision = LinkedFileSafety.Classify(resolved);
        if (decision == DefaultAppDecision.Refuse)
        {
            SetStatusBarText($"VsAgentic: Not opening {name}: it would run as a program");
            return;
        }

        var isWebPage = LinkedFileSafety.IsWebPage(resolved);
        var options = isWebPage ? GetDialogPage(typeof(VsAgenticOptionsPage)) as VsAgenticOptionsPage : null;
        if (decision == DefaultAppDecision.Confirm && options is not { OpenHtmlWithoutAsking: true })
        {
            if (FileOpening.DefaultApp(Path.GetExtension(resolved)) is not { } program)
            {
                SetStatusBarText($"VsAgentic: Not opening {name}: no program is set for this file type");
                return;
            }

            var question = $"Open {name} with {program.Name}?";
            var details = $"{resolved}\n\nProgram: {program.Name}" +
                (program.Executable is { } exe ? $"\n{exe}" : "");

            if (options is not null)
            {
                var dialog = new OpenWebPageDialog(question, details +
                    "\n\nThe link comes from Claude's reply. A web page can run scripts in the browser.");
                if (dialog.ShowModal() != true) return;
                if (dialog.DontAskAgain)
                {
                    options.OpenHtmlWithoutAsking = true;
                    try { options.SaveSettingsToStorage(); } catch { /* kept for this run even if saving fails */ }
                }
            }
            else
            {
                var answer = VsShellUtilities.ShowMessageBox(
                    this,
                    details +
                    "\n\nThe link comes from Claude's reply. This file type is not a plain document, " +
                    "and the program may do more than show it.",
                    question,
                    OLEMSGICON.OLEMSGICON_WARNING,
                    OLEMSGBUTTON.OLEMSGBUTTON_YESNO,
                    // Not opening is the safe answer, so it is the one Enter picks.
                    OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_SECOND);
                if (answer != (int)Microsoft.VisualStudio.VSConstants.MessageBoxResult.IDYES) return;
            }
        }

        using (System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(resolved) { UseShellExecute = true }))
        {
        }
    }

    /// <summary>
    /// The folder chat links may act on beyond opening in the editor: the
    /// repository the chat's workspace folder sits in, or that folder outside
    /// one. None for a chat without a solution (it works in the user profile),
    /// and none when the folder would be the profile, contain it or be a drive
    /// root (see <see cref="LinkedFileSafety.Boundary"/>).
    /// </summary>
    private static string? WorkspaceRoot(string? workspaceFolder) =>
        LinkedFileSafety.Boundary(workspaceFolder, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    /// <summary>
    /// Turns the path of a chat link into a Windows path: drops a ":line"
    /// suffix (returned in <paramref name="lineMatch"/>), reads a file URI or
    /// percent-encoding, and converts an MSYS path ("/c/foo") and forward
    /// slashes.
    /// </summary>
    private static string ParseLinkPath(string rawPath, out Match lineMatch)
    {
        // Optional :line suffix (e.g. "file.cs:42" or "file.cs:42-51")
        lineMatch = Regex.Match(rawPath, @":(\d+)(?:-\d+)?$");
        var filePath = lineMatch.Success ? rawPath.Substring(0, lineMatch.Index) : rawPath;

        // A markdown link can carry a file URI or percent-encoded characters
        if (filePath.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
            && Uri.TryCreate(filePath, UriKind.Absolute, out var fileUri))
            filePath = fileUri.LocalPath;
        else
            filePath = Uri.UnescapeDataString(filePath);

        // Convert MSYS/Git-Bash style paths ("/c/foo/bar") to Windows form ("c:\foo\bar")
        var msysMatch = Regex.Match(filePath, @"^/([A-Za-z])/");
        if (msysMatch.Success)
            filePath = msysMatch.Groups[1].Value + ":/" + filePath.Substring(3);

        return filePath.Replace('/', '\\');
    }

    /// <summary>Program icons by executable, as PNG data URIs; "" when there is none.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> AppIcons =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// What the file link menu offers for a link: the program the file opens
    /// in, with its icon, and whether the file is text to copy. Runs off the
    /// UI thread; the menu is already open and fills this in when it comes.
    /// </summary>
    private Task<FileLinkInfo?> DescribeFileLinkAsync(ChatWebView view, string rawPath)
    {
        // Looked up here, on the UI thread, which owns the list of chats.
        var folder = WorkspaceFolderOf(view);
        return Task.Run<FileLinkInfo?>(() => DescribeFileLink(rawPath, folder));
    }

    private static FileLinkInfo DescribeFileLink(string rawPath, string? workspaceFolder)
    {
        var resolved = ResolveLinkedPath(ParseLinkPath(rawPath, out _), workspaceFolder);
        if (resolved is null) return new FileLinkInfo(false, null, null, false, "file not found");

        // Nothing is read from a file outside the repository: not its type's
        // program, not whether it is text.
        if (WorkspaceRoot(workspaceFolder) is not { } root || !LinkedFileSafety.IsInside(root, resolved))
            return new FileLinkInfo(true, null, null, false, null, OutsideWorkspace: true);

        if (Directory.Exists(resolved)) return new FileLinkInfo(true, "File Explorer", null, false, "folder");

        var isProgram = LinkedFileSafety.Classify(resolved) == DefaultAppDecision.Refuse;
        string? name = null, icon = null;
        if (!isProgram && FileOpening.DefaultApp(Path.GetExtension(resolved)) is { } app)
        {
            name = app.Name;
            if (app.Executable is { } exe)
                icon = AppIcons.GetOrAdd(exe, IconDataUri);
        }
        return new FileLinkInfo(true, name, string.IsNullOrEmpty(icon) ? null : icon, isProgram, FileOpening.TextProblem(resolved));
    }

    private static string IconDataUri(string executable)
    {
        try
        {
            using var icon = System.Drawing.Icon.ExtractAssociatedIcon(executable);
            if (icon is null) return "";
            using var bitmap = icon.ToBitmap();
            using var stream = new MemoryStream();
            bitmap.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
            return "data:image/png;base64," + Convert.ToBase64String(stream.ToArray());
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or System.Runtime.InteropServices.ExternalException)
        {
            return "";
        }
    }

    /// <summary>
    /// Looks up file names the model wrote without a folder. The search runs
    /// where <see cref="ResolveLinkedPath"/> looks for a relative path: the
    /// repository the chat's workspace folder sits in, or that folder outside
    /// one. It runs off the UI thread, since a large repository takes a while.
    /// </summary>
    private Task<IReadOnlyDictionary<string, string>> ResolveFileNamesAsync(ChatWebView view, IReadOnlyList<string> names)
    {
        if (WorkspaceRoot(WorkspaceFolderOf(view)) is not { } root)
            return Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>());

        return Task.Run(() => FileNameSearch.Find(names, root));
    }

    private static DirectoryInfo? FindRepositoryRoot(DirectoryInfo start)
    {
        for (var dir = start; dir is not null; dir = dir.Parent)
        {
            // .git is a file, not a folder, in a worktree or a submodule
            if (PathExists(Path.Combine(dir.FullName, ".git"))) return dir;
        }
        return null;
    }

    private static bool SameDirectory(DirectoryInfo a, DirectoryInfo b) =>
        string.Equals(
            a.FullName.TrimEnd(Path.DirectorySeparatorChar),
            b.FullName.TrimEnd(Path.DirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);

    private void OpenDocumentAtLine(string filePath, int line)
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        VsShellUtilities.OpenDocument(this, filePath, Guid.Empty,
            out _, out _, out IVsWindowFrame? frame);
        frame?.Show();

        if (line > 0 && frame is not null)
        {
            // Navigate to the specific line
            if (VsShellUtilities.GetTextView(frame) is var textView && textView is not null)
            {
                textView.SetCaretPos(line - 1, 0);
                textView.CenterLines(line - 1, 1);
            }
        }
    }

    private void SetStatusBarText(string text)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (GetService(typeof(SVsStatusbar)) is IVsStatusbar statusBar)
            statusBar.SetText(text);
    }

    protected override void Dispose(bool disposing)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (disposing)
        {
            ChatWebView.FileLinkRequested -= OnFileLinkRequested;
            ChatWebView.FileNameResolver = null;
            ChatWebView.FileLinkInfoProvider = null;

            _editorContext?.Dispose();
            _editorContext = null;

            _attention?.Dispose();
            _attention = null;

            _debuggerState?.Dispose();
            _debuggerState = null;

            ErrorListProblems.Detach();
            _errorList?.Dispose();
            _errorList = null;

            if (_persistZoom is not null)
            {
                ChatZoom.Changed -= _persistZoom;
                _persistZoom = null;
            }

            if (GetDialogPage(typeof(VsAgenticOptionsPage)) is VsAgenticOptionsPage optionsPage)
            {
                optionsPage.Applied -= OnOptionsApplied;

                // A zoom step in the last half-second still has its write pending;
                // flush it rather than lose it on the way out.
                if (_zoomSaveTimer is { IsEnabled: true })
                {
                    SaveZoomSetting(optionsPage);
                }
            }
            _zoomSaveTimer?.Stop();

            if (_solutionEventsCookie != 0)
            {
                if (GetService(typeof(SVsSolution)) is IVsSolution solutionService)
                {
                    solutionService.UnadviseSolutionEvents(_solutionEventsCookie);
                }
                _solutionEventsCookie = 0;
            }

            Log.CloseAndFlush();
        }
        base.Dispose(disposing);
    }
}
