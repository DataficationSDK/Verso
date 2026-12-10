using System.Collections.Concurrent;
using System.Text.Json;
using Verso.Extensions;
using Verso.Host.Channels;
using Verso.Host.Dto;
using Verso.Host.Handlers;
using Verso.Host.Layouts;
using Verso.Host.Protocol;

namespace Verso.Host;

public sealed class NotebookSession : IAsyncDisposable
{
    public Scaffold Scaffold { get; }
    public ExtensionHost ExtensionHost { get; }
    public string NotebookId { get; }

    internal LayoutSessionFrameTracker FrameTracker { get; }

    private CancellationTokenSource? _executionCts;
    private readonly Action<string, object?> _sendNotification;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> _pendingConsents = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<string?>> _pendingInputs = new();
    private int _consentCounter;
    private int _inputCounter;

    public NotebookSession(
        string notebookId,
        Scaffold scaffold,
        ExtensionHost extensionHost,
        Action<string, object?> sendNotification)
    {
        NotebookId = notebookId;
        Scaffold = scaffold;
        ExtensionHost = extensionHost;
        _sendNotification = sendNotification;
        FrameTracker = new LayoutSessionFrameTracker(
            notebookId,
            extensionHost,
            () => new LayoutHandler.HostVersoContext(scaffold));

        // Notify the client when extensions are dynamically loaded (e.g. via #!extension)
        // or enabled/disabled at runtime, so the WASM UI can refresh its cached
        // extension/layout/theme lists.
        ExtensionHost.OnExtensionLoaded += HandleExtensionLoaded;
        ExtensionHost.OnExtensionStatusChanged += HandleExtensionStatusChanged;
        Scaffold.OnCellOutputUpdated += HandleCellOutputUpdated;
        Scaffold.OnKernelRestartFailed += HandleKernelRestartFailed;
        Scaffold.Debugger.Changed += HandleDebuggerChanged;
        Scaffold.InputRequester = RequestInputAsync;

        // Attaching this is what tells kernels that live output is worth producing: a session whose
        // channels have nowhere to go reports none, and a kernel that finds none writes ordinary
        // static output instead. A notebook is only open in this host because a client asked for
        // it, so there is always something on the other end of the notification.
        Scaffold.OutputChannels.Transport = new SessionOutputChannelTransport(this);

        // Every other announcement that variables changed is made by whoever finished running
        // something. A widget trait shared as a notebook variable changes it with nothing having
        // run, so without this the client's picture of the store stands still until the next cell
        // does: the variables panel keeps the old reading, and a layout watching for the change
        // never hears it. Coalesced, because a kernel publishing its scope raises this once per
        // name and a control being dragged raises it many times a second.
        Scaffold.Variables.OnVariablesChanged += HandleVariablesChanged;
    }

    /// <summary>How long the store has to be quiet before the client is told it changed.</summary>
    private static readonly TimeSpan VariableNotifyQuietPeriod = TimeSpan.FromMilliseconds(100);

    private readonly object _variableNotifyGate = new();
    private int _variableNotifyGeneration;
    private bool _disposed;

    /// <summary>
    /// Counted rather than cancelled. A superseded wait wakes once and finds it is no longer the
    /// latest, which costs a timer; cancelling would mean a token source per change, disposed
    /// while another thread is still waiting on it, and anything thrown in there surfaces to the
    /// notebook as a background failure rather than staying where it happened.
    /// </summary>
    private void HandleVariablesChanged()
    {
        int generation;
        lock (_variableNotifyGate)
        {
            if (_disposed) return;
            generation = ++_variableNotifyGeneration;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(VariableNotifyQuietPeriod).ConfigureAwait(false);

                lock (_variableNotifyGate)
                {
                    if (_disposed || generation != _variableNotifyGeneration) return;
                }

                SendNotification(Protocol.MethodNames.VariableChanged);
            }
            catch { /* the client has gone; the session tears down on its own */ }
        });
    }

    private readonly object _debugNotifyGate = new();

    /// <summary>
    /// Raised by the debugger on whichever thread changed it, which for a stop is the cell's own.
    /// The state is read and written out under one lock so that two changes close together reach
    /// the client in the order they were read, and the last thing it hears is how things stand.
    /// </summary>
    private void HandleDebuggerChanged()
    {
        lock (_debugNotifyGate)
        {
            SendNotification(
                Protocol.MethodNames.DebugStateChanged,
                Handlers.DebugHandler.Snapshot(Scaffold.Debugger));
        }
    }

    private void HandleKernelRestartFailed(string? kernelId, Exception ex)
    {
        SendNotification(Protocol.MethodNames.KernelFaulted, new
        {
            kernelId,
            message = ex.Message
        });
    }

    private void HandleExtensionLoaded(Abstractions.IExtension extension)
    {
        SendNotification(Protocol.MethodNames.ExtensionChanged, null);
    }

    private void HandleExtensionStatusChanged(string extensionId, Abstractions.ExtensionStatus status)
    {
        SendNotification(Protocol.MethodNames.ExtensionChanged, null);
    }

    private void HandleCellOutputUpdated(Guid cellId)
    {
        var cell = Scaffold.GetCell(cellId);
        SendNotification(Protocol.MethodNames.OutputUpdate, new
        {
            cellId = cellId.ToString(),
            outputs = cell?.Outputs.Select(Handlers.NotebookHandler.MapOutput).ToList()
                ?? new List<Dto.CellOutputDto>()
        });
    }

    public CancellationToken GetExecutionToken()
    {
        _executionCts?.Dispose();
        _executionCts = new CancellationTokenSource();
        return _executionCts.Token;
    }

    public void CancelExecution()
    {
        // The CTS is disposed and replaced at the start of the next run; a cancel that
        // races that swap should be a no-op rather than an RPC error.
        try
        {
            _executionCts?.Cancel();
        }
        catch (ObjectDisposedException) { }
    }

    public void SendNotification(string method, object? @params = null)
    {
        _sendNotification(method, @params);
    }

    /// <summary>
    /// Dispatches a <c>layout/updated</c> notification on behalf of an active layout's
    /// interaction handler. The host wraps the payload with <c>notebookId</c> automatically
    /// (see <see cref="HostSession.AddSession"/>), so callers supply only the identity
    /// pair, the originating frame, and the requested scope.
    /// </summary>
    public void SendLayoutUpdated(string extensionId, string layoutId, string frameInstanceId, string scope, Guid? cellId = null)
    {
        object payload = cellId is null
            ? new { extensionId, layoutId, frameInstanceId, scope }
            : new { extensionId, layoutId, frameInstanceId, scope, cellId = cellId.Value.ToString() };

        SendNotification(Protocol.MethodNames.LayoutUpdated, payload);
    }

    /// <summary>
    /// Tells the client that a panel's content changed and should be fetched again.
    /// </summary>
    public void SendPanelUpdated(string extensionId, string panelId)
        => SendNotification(Protocol.MethodNames.PanelUpdated, new { extensionId, panelId });

    /// <summary>
    /// Sends an extension consent request notification to the client and awaits the response.
    /// </summary>
    public async Task<bool> RequestConsentAsync(
        IReadOnlyList<Abstractions.ExtensionConsentInfo> extensions,
        CancellationToken cancellationToken)
    {
        var requestId = $"consent-{Interlocked.Increment(ref _consentCounter)}";
        var tcs = new TaskCompletionSource<bool>();
        _pendingConsents[requestId] = tcs;

        using var registration = cancellationToken.Register(
            () => { tcs.TrySetResult(false); _pendingConsents.TryRemove(requestId, out _); });

        SendNotification(Protocol.MethodNames.ExtensionConsentRequest, new
        {
            requestId,
            extensions = extensions.Select(e => new
            {
                packageId = e.PackageId,
                version = e.Version,
                source = e.Source,

                // Lower-cased so the client reads it without an enum converter, matching how
                // the rest of these payloads travel.
                kind = e.Kind.ToString().ToLowerInvariant(),
                target = e.Target
            }).ToArray()
        });

        return await tcs.Task;
    }

    /// <summary>
    /// Resolves a pending consent request from the client response.
    /// </summary>
    public void ResolveConsent(string requestId, bool approved)
    {
        if (_pendingConsents.TryRemove(requestId, out var tcs))
            tcs.TrySetResult(approved);
    }

    /// <summary>
    /// Sends an interactive input request notification to the client and awaits the response.
    /// </summary>
    public async Task<string?> RequestInputAsync(
        Guid cellId,
        string prompt,
        bool isPassword,
        CancellationToken cancellationToken)
    {
        var requestId = $"input-{Interlocked.Increment(ref _inputCounter)}";
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingInputs[requestId] = tcs;

        using var registration = cancellationToken.Register(() =>
        {
            if (_pendingInputs.TryRemove(requestId, out var pending))
                pending.TrySetCanceled(cancellationToken);
        });

        SendNotification(Protocol.MethodNames.InputRequest, new
        {
            requestId,
            cellId = cellId.ToString(),
            prompt,
            isPassword
        });

        return await tcs.Task.ConfigureAwait(false);
    }

    /// <summary>
    /// Resolves a pending input request from the client response.
    /// </summary>
    public void ResolveInput(string requestId, string? value, bool cancelled)
    {
        if (!_pendingInputs.TryRemove(requestId, out var tcs))
            return;

        // A dismissed prompt is an answer of null, which is what the input contract promises and
        // what the server host gives too. Faulting the request instead would surface as an
        // exception in the cell, and would look the same as the cell itself being interrupted,
        // which is the one case that still cancels the request (see RequestInputAsync).
        tcs.TrySetResult(cancelled ? null : value ?? string.Empty);
    }

    public async ValueTask DisposeAsync()
    {
        ExtensionHost.OnExtensionLoaded -= HandleExtensionLoaded;
        ExtensionHost.OnExtensionStatusChanged -= HandleExtensionStatusChanged;
        Scaffold.OnCellOutputUpdated -= HandleCellOutputUpdated;
        Scaffold.OnKernelRestartFailed -= HandleKernelRestartFailed;

        // Before the scaffold goes, which turns debugging off on its way out and would otherwise
        // announce that to a client that has already let go of the session.
        Scaffold.Debugger.Changed -= HandleDebuggerChanged;
        Scaffold.InputRequester = null;
        Scaffold.Variables.OnVariablesChanged -= HandleVariablesChanged;

        lock (_variableNotifyGate)
        {
            _disposed = true;
            _variableNotifyGeneration++;
        }

        // Detached before the scaffold is disposed below, so the channels it closes on the way out
        // do not write notifications for a session the client has already let go of.
        Scaffold.OutputChannels.Transport = null;

        // Cancel any pending consent requests
        foreach (var tcs in _pendingConsents.Values)
            tcs.TrySetResult(false);
        _pendingConsents.Clear();

        foreach (var tcs in _pendingInputs.Values)
            tcs.TrySetCanceled();
        _pendingInputs.Clear();

        _executionCts?.Dispose();
        await FrameTracker.DisposeAsync();
        await Scaffold.DisposeAsync();
        await ExtensionHost.DisposeAsync();
    }
}

public sealed class HostSession : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, NotebookSession> _sessions = new();
    private int _sessionCounter;
    private readonly Action<string> _sendNotification;

    public HostSession(Action<string> sendNotification)
    {
        _sendNotification = sendNotification;
    }

    public string AddSession(Scaffold scaffold, ExtensionHost extensionHost)
    {
        var id = $"nb-{Interlocked.Increment(ref _sessionCounter)}";
        var ns = new NotebookSession(id, scaffold, extensionHost, (method, @params) =>
        {
            // Embed notebookId in notification params
            var wrapped = new Dictionary<string, object?>
            {
                ["notebookId"] = id
            };
            if (@params is not null)
            {
                var json = JsonSerializer.Serialize(@params, JsonRpcMessage.SerializerOptions);
                using var doc = JsonDocument.Parse(json);
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    wrapped[prop.Name] = JsonSerializer.Deserialize<object>(prop.Value.GetRawText());
                }
            }
            var notification = JsonRpcMessage.Notification(method, wrapped);
            _sendNotification(notification);
        });
        _sessions[id] = ns;
        return id;
    }

    /// <summary>
    /// Whether a request is answered straight away, on the thread that read it, rather than
    /// waiting its turn behind whatever is already being handled.
    /// </summary>
    /// <remarks>
    /// Requests are otherwise handled one at a time, and running a cell is one of them, so anything
    /// queued behind a run waits for the cell to finish. These are the requests a running cell is
    /// itself waiting on: an answer to a consent or input prompt, a cancel, and everything that
    /// drives a stopped cell. Queue any of them and the cell and the request wait on each other.
    /// Each one only completes something already pending or changes state that guards itself.
    /// </remarks>
    public static bool IsAnsweredWhileRunning(string method) => method is
        MethodNames.ExtensionConsentResponse
        or MethodNames.InputResponse
        or MethodNames.ExecutionCancel
        or MethodNames.DebugSetEnabled
        or MethodNames.DebugSetBreakpoints
        or MethodNames.DebugResume;

    public NotebookSession GetSession(string notebookId)
    {
        if (_sessions.TryGetValue(notebookId, out var ns))
            return ns;
        throw new InvalidOperationException($"Notebook session '{notebookId}' not found.");
    }

    public async Task RemoveSessionAsync(string notebookId)
    {
        if (_sessions.TryRemove(notebookId, out var ns))
            await ns.DisposeAsync();
    }

    public async Task<string> DispatchAsync(object id, string method, JsonElement? @params)
    {
        try
        {
            object? result = method switch
            {
                MethodNames.HostShutdown => HandleShutdown(),
                MethodNames.NotebookOpen => await NotebookHandler.HandleOpenAsync(this, @params),
                MethodNames.NotebookClose => await NotebookHandler.HandleCloseAsync(this, @params),
                _ => await DispatchToSessionAsync(method, @params)
            };
            return JsonRpcMessage.Response(id, result);
        }
        catch (InvalidOperationException ex) when (ex.Message.StartsWith("Unknown method"))
        {
            return JsonRpcMessage.Error(id, JsonRpcMessage.ErrorCodes.MethodNotFound, ex.Message);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("not found") || ex.Message.Contains("Missing notebookId"))
        {
            return JsonRpcMessage.Error(id, JsonRpcMessage.ErrorCodes.InvalidParams, ex.Message);
        }
        catch (JsonException ex)
        {
            return JsonRpcMessage.Error(id, JsonRpcMessage.ErrorCodes.InvalidParams, ex.Message);
        }
        catch (Exception ex)
        {
            return JsonRpcMessage.Error(id, JsonRpcMessage.ErrorCodes.InternalError, ex.Message);
        }
    }

    private async Task<object?> DispatchToSessionAsync(string method, JsonElement? @params)
    {
        // Extract notebookId from params
        string? notebookId = null;
        if (@params?.TryGetProperty("notebookId", out var nbIdEl) == true)
            notebookId = nbIdEl.GetString();

        if (string.IsNullOrEmpty(notebookId))
            throw new InvalidOperationException("Missing notebookId in request params. Include notebookId as a sibling field in params.");

        var ns = GetSession(notebookId);

        return method switch
        {
            MethodNames.NotebookSetFilePath => NotebookHandler.HandleSetFilePath(ns, @params),
            MethodNames.NotebookSetDefaultKernel => NotebookHandler.HandleSetDefaultKernel(ns, @params),
            MethodNames.NotebookSave => await NotebookHandler.HandleSaveAsync(ns, @params),
            MethodNames.NotebookDiff => await DiffHandler.HandleDiffAsync(ns, @params),
            MethodNames.NotebookGetLanguages => NotebookHandler.HandleGetLanguages(ns),
            MethodNames.NotebookGetToolbarActions => NotebookHandler.HandleGetToolbarActions(ns),
            MethodNames.NotebookGetTheme => ThemeHandler.HandleGetTheme(ns),
            MethodNames.CellAdd => CellHandler.HandleAdd(ns, @params),
            MethodNames.CellInsert => CellHandler.HandleInsert(ns, @params),
            MethodNames.CellRemove => CellHandler.HandleRemove(ns, @params),
            MethodNames.CellMove => CellHandler.HandleMove(ns, @params),
            MethodNames.CellUpdateSource => CellHandler.HandleUpdateSource(ns, @params),
            MethodNames.CellChangeType => CellHandler.HandleChangeType(ns, @params),
            MethodNames.CellChangeLanguage => CellHandler.HandleChangeLanguage(ns, @params),
            MethodNames.CellGet => CellHandler.HandleGet(ns, @params),
            MethodNames.CellList => CellHandler.HandleList(ns),
            MethodNames.ExecutionRun => await ExecutionHandler.HandleRunAsync(ns, @params),
            MethodNames.ExecutionRunAll => await ExecutionHandler.HandleRunAllAsync(ns),
            MethodNames.ExecutionCancel => ExecutionHandler.HandleCancel(ns),
            MethodNames.DebugSetEnabled => DebugHandler.HandleSetEnabled(ns, @params),
            MethodNames.DebugSetBreakpoints => DebugHandler.HandleSetBreakpoints(ns, @params),
            MethodNames.DebugResume => DebugHandler.HandleResume(ns, @params),
            MethodNames.KernelRestart => await KernelHandler.HandleRestartAsync(ns, @params),
            MethodNames.KernelGetCompletions => await KernelHandler.HandleGetCompletionsAsync(ns, @params),
            MethodNames.KernelGetDiagnostics => await KernelHandler.HandleGetDiagnosticsAsync(ns, @params),
            MethodNames.KernelGetHoverInfo => await KernelHandler.HandleGetHoverInfoAsync(ns, @params),
            MethodNames.KernelGetSemanticTokens => await KernelHandler.HandleGetSemanticTokensAsync(ns, @params),
            MethodNames.OutputClearAll => OutputHandler.HandleClearAll(ns),
            MethodNames.CellInteract => await InteractionHandler.HandleInteractAsync(ns, @params),
            MethodNames.ChannelReady => await OutputChannelHandler.HandleReadyAsync(ns, @params),
            MethodNames.ChannelMessage => await OutputChannelHandler.HandleMessageAsync(ns, @params),
            MethodNames.NotebookGetCellTypes => NotebookHandler.HandleGetCellTypes(ns),
            MethodNames.LayoutGetLayouts => LayoutHandler.HandleGetLayouts(ns),
            MethodNames.LayoutSwitch => LayoutHandler.HandleSwitch(ns, @params),
            MethodNames.LayoutRender => await LayoutHandler.HandleRenderAsync(ns, @params),
            MethodNames.LayoutGetCellContainer => await LayoutHandler.HandleGetCellContainerAsync(ns, @params),
            MethodNames.LayoutUpdateCell => await LayoutHandler.HandleUpdateCell(ns, @params),
            MethodNames.LayoutInteract => await LayoutHandler.HandleInteractAsync(ns, @params),
            MethodNames.LayoutGetRendererPackage => await LayoutHandler.HandleGetRendererPackageAsync(ns, @params),
            MethodNames.LayoutGetStaticAssets => await LayoutHandler.HandleGetStaticAssetsAsync(ns, @params),
            MethodNames.LayoutAllocateFrameInstance => LayoutHandler.HandleAllocateFrameInstance(ns, @params),
            MethodNames.LayoutRendererMounted => await LayoutHandler.HandleRendererMountedAsync(ns, @params),
            MethodNames.LayoutRendererUnmounted => await LayoutHandler.HandleRendererUnmountedAsync(ns, @params),
            MethodNames.LogExtension => LogHandler.HandleExtensionLog(ns, @params),
            MethodNames.ThemeGetThemes => ThemeHandler.HandleGetThemes(ns),
            MethodNames.ThemeSwitch => ThemeHandler.HandleSwitchTheme(ns, @params),
            MethodNames.ExtensionList => ExtensionHandler.HandleList(ns),
            MethodNames.ExtensionEnable => await ExtensionHandler.HandleEnableAsync(ns, @params),
            MethodNames.ExtensionDisable => await ExtensionHandler.HandleDisableAsync(ns, @params),
            MethodNames.ExtensionSearch => await ExtensionHandler.HandleSearchAsync(ns, @params),
            MethodNames.ExtensionVersions => await ExtensionHandler.HandleVersionsAsync(ns, @params),
            MethodNames.ExtensionInstall => await ExtensionHandler.HandleInstallAsync(ns, @params),
            MethodNames.ExtensionInstallLocal => await ExtensionHandler.HandleInstallLocalAsync(ns, @params),
            MethodNames.ExtensionUninstall => ExtensionHandler.HandleUninstall(ns, @params),
            MethodNames.InputResponse => HandleInputResponse(ns, @params),
            MethodNames.SettingsGetDefinitions => SettingsHandler.HandleGetDefinitions(ns),
            MethodNames.SettingsGet => SettingsHandler.HandleGet(ns, @params),
            MethodNames.SettingsUpdate => await SettingsHandler.HandleUpdateAsync(ns, @params),
            MethodNames.SettingsReset => await SettingsHandler.HandleResetAsync(ns, @params),
            MethodNames.ToolbarGetEnabledStates => await ToolbarHandler.HandleGetEnabledStatesAsync(ns, @params),
            MethodNames.ToolbarExecute => await ToolbarHandler.HandleExecuteAsync(ns, @params),
            MethodNames.ParameterList => ParameterHandler.HandleList(ns),
            MethodNames.ParameterAdd => ParameterHandler.HandleAdd(ns, @params),
            MethodNames.ParameterUpdate => ParameterHandler.HandleUpdate(ns, @params),
            MethodNames.ParameterRemove => ParameterHandler.HandleRemove(ns, @params),
            MethodNames.VariableList => VariableHandler.HandleList(ns),
            MethodNames.VariableInspect => await VariableHandler.HandleInspectAsync(ns, @params),
            MethodNames.PropertiesGetSections => await PropertiesHandler.HandleGetSectionsAsync(ns, @params),
            MethodNames.PropertiesUpdateProperty => await PropertiesHandler.HandleUpdatePropertyAsync(ns, @params),
            MethodNames.PropertiesGetSupported => PropertiesHandler.HandleGetSupported(ns),
            MethodNames.PanelList => await PanelHandler.HandleListAsync(ns, @params),
            MethodNames.PanelRender => await PanelHandler.HandleRenderAsync(ns, @params),
            MethodNames.PanelInteract => await PanelHandler.HandleInteractAsync(ns, @params),
            MethodNames.ExtensionConsentResponse => HandleConsentResponse(ns, @params),
            _ => throw new InvalidOperationException($"Unknown method: {method}")
        };
    }

    private static object? HandleConsentResponse(NotebookSession ns, JsonElement? @params)
    {
        var requestId = @params?.GetProperty("requestId").GetString();
        var approved = @params?.GetProperty("approved").GetBoolean() ?? false;
        if (requestId is not null)
            ns.ResolveConsent(requestId, approved);
        return null;
    }

    private static object? HandleInputResponse(NotebookSession ns, JsonElement? @params)
    {
        var requestId = @params?.GetProperty("requestId").GetString();
        var cancelled = @params?.TryGetProperty("cancelled", out var cancelledEl) == true &&
            cancelledEl.GetBoolean();
        string? value = null;
        if (@params?.TryGetProperty("value", out var valueEl) == true &&
            valueEl.ValueKind != JsonValueKind.Null)
        {
            value = valueEl.GetString();
        }

        if (requestId is not null)
            ns.ResolveInput(requestId, value, cancelled);
        return null;
    }

    private object? HandleShutdown()
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(100);
            Environment.Exit(0);
        });
        return null;
    }

    /// <summary>
    /// Ends whatever is still running once the client has gone. A cell stopped at a breakpoint
    /// waits for an answer only the client can give, so a host left holding one would never
    /// finish the run it is in and never exit. Debugging is turned off as well as the run being
    /// cancelled, so that a run still queued behind this one cannot stop in its turn.
    /// </summary>
    /// <remarks>
    /// The run is cancelled first. Cancelling ends a stop there and then, while turning debugging
    /// off releases it with Continue, and a cell released that way carries on with its code and
    /// can reach its end before anything looks at the cancel. A stop can only be ended once, so
    /// by the time debugging is turned off there is nothing left for it to release. Each is tried
    /// on its own: turning debugging off tells the client so, and with the client gone that write
    /// can fail, which must not keep the run alive or keep the other notebooks waiting.
    /// </remarks>
    public void AbandonRunningCells()
    {
        foreach (var ns in _sessions.Values)
        {
            try { ns.CancelExecution(); }
            catch (Exception) { /* the run has still been told to stop */ }

            try { ns.Scaffold.Debugger.Enabled = false; }
            catch (Exception) { /* debugging is off before the client is told */ }
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var ns in _sessions.Values)
            await ns.DisposeAsync();
        _sessions.Clear();
    }
}
