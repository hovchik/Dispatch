using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia.Styling;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dispatch.App.Services;
using Dispatch.App.ViewModels.Tools;
using Dispatch.Application.Abstractions;
using Dispatch.Application.Help;
using Dispatch.Infrastructure;
using Dispatch.Application.Interop;
using Dispatch.Application.Load;
using Dispatch.Application.Requests;
using Dispatch.Application.Running;
using Dispatch.Domain;
using Dispatch.Infrastructure.Http;
using Dispatch.Infrastructure.Interop;
using Dispatch.Infrastructure.Persistence;
using Dispatch.Infrastructure.Protocols.Grpc;

namespace Dispatch.App.ViewModels;

/// <summary>Everything the main window needs besides the sidebar view models.</summary>
public sealed record MainServices(
    DatabaseInitializer Database,
    RequestTabServices Tabs,
    ISettingsRepository Settings,
    IEnvironmentRepository Environments,
    CookieJar Cookies,
    Importer Importer,
    CollectionRunner Runner,
    LoadTester LoadTester,
    Dispatch.Application.Security.SecurityScanner Scanner,
    Dispatch.Application.Minimize.RequestMinimizer Minimizer,
    Dispatch.Application.RateLimits.RateLimitProber RateLimits,
    Dispatch.Application.Probes.EndpointProbes Probes,
    IHistoryRepository HistoryStore,
    IFlowRepository Flows,
    Dispatch.Application.Flows.FlowRunner FlowRunner,
    IMonitorRepository Monitors,
    Dispatch.Application.Monitoring.MonitorService MonitorService,
    Dispatch.Infrastructure.Capture.CertificateAuthority CaptureAuthority,
    Func<Dispatch.Infrastructure.Capture.CaptureProxy> CaptureProxyFactory,
    GrpcSchemaProvider GrpcSchemas,
    Infrastructure.Auth.SystemBrowserInteraction OAuth,
    Dispatch.Infrastructure.Sync.FolderSyncService FolderSync,
    Dispatch.Application.Webhooks.IWebhookReceiver Webhooks);

/// <summary>The panels the activity rail can show in the sidebar.</summary>
public enum SidebarSection
{
    Collections,
    History,
    Environments
}

public sealed partial class MainWindowViewModel : ObservableObject, ITabHost, IHelpActions
{
    /// <summary>Settings key for the request / response layout ("rows" or "columns").</summary>
    private const string LayoutSetting = "layout";

    private readonly MainServices _services;
    private HelpViewModel? _help;
    private WebhookViewModel? _webhooks;

    public MainWindowViewModel(MainServices services, CollectionsViewModel collections, HistoryViewModel history,
        EnvironmentsViewModel environments)
    {
        _services = services;
        Collections = collections;
        History = history;
        Environments = environments;
        Palette = new CommandPaletteViewModel(PaletteItems);
        ResponseViewModel.TlsLookup = Services.TlsSummaryCache.LookupAsync;

        Collections.OpenRequested += OpenRequest;
        Collections.RequestDeleted += OnRequestDeleted;
        Collections.ActionRequested += (node, action) => _ = SafeAsync(() => RunCollectionActionAsync(node, action));
        History.OpenRequested += OpenRequest;
        History.CompareRequested += CompareHistory;
        _services.Cookies.Changed += (_, _) => _ = SaveCookiesAsync();
        _services.Tabs.Tokens.Changed += (_, _) => RefreshTokenSuggestion();
        _services.OAuth.DeviceCodeRequested += (code, uri, _completeUri) => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            _ = _services.Tabs.Clipboard.SetTextAsync(code);
            ShowInfo($"OAuth device sign-in: enter code {code} at {uri} (copied to the clipboard; the browser has been opened).", 120);
        });
    }

    public CollectionsViewModel Collections { get; }
    public HistoryViewModel History { get; }
    public EnvironmentsViewModel Environments { get; }
    public CommandPaletteViewModel Palette { get; }
    public ObservableCollection<RequestTabViewModel> Tabs { get; } = [];
    public static IReadOnlyList<RequestKind> NewRequestKinds { get; } = Enum.GetValues<RequestKind>();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTabs))]
    private RequestTabViewModel? _selectedTab;

    [ObservableProperty] private bool _isDarkTheme = true;

    /// <summary>Which sidebar panel the activity rail shows.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCollectionsActive), nameof(IsHistoryActive), nameof(IsEnvironmentsActive), nameof(SidebarTitle))]
    private SidebarSection _sidebar = SidebarSection.Collections;

    /// <summary>False when the sidebar is collapsed to give the workspace the full width.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCollectionsActive), nameof(IsHistoryActive), nameof(IsEnvironmentsActive))]
    private bool _isSidebarOpen = true;

    /// <summary>Request editor and response side by side (true) or stacked (false).</summary>
    [ObservableProperty] private bool _isSideBySide;

    [ObservableProperty] private string? _errorMessage;
    [ObservableProperty] private string? _infoMessage;

    /// <summary>The getting-started card shown over the workspace on first launch (and from Help).</summary>
    [ObservableProperty] private bool _isWelcomeOpen;

    /// <summary>The About card (Help → About Dispatch): version, build date, copyright and a short description.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CloseAboutCommand))]
    private bool _isAboutOpen;

    public AppInfo About { get; } = AppInfo.For(typeof(MainWindowViewModel).Assembly);

    public bool HasTabs => Tabs.Count > 0;
    public bool IsCollectionsActive => IsSidebarOpen && Sidebar == SidebarSection.Collections;
    public bool IsHistoryActive => IsSidebarOpen && Sidebar == SidebarSection.History;
    public bool IsEnvironmentsActive => IsSidebarOpen && Sidebar == SidebarSection.Environments;
    public string SidebarTitle => Sidebar switch
    {
        SidebarSection.History => "History",
        SidebarSection.Environments => "Environments",
        _ => "Collections"
    };
    private IDialogService Dialogs => _services.Tabs.Dialogs;

    // Opening, creating or switching to a tab offers a copied token for its Auth when it needs one.
    partial void OnSelectedTabChanged(RequestTabViewModel? value) => RefreshTokenSuggestion();

    /// <summary>Re-checks the clipboard for a token to offer the shown tab (also called when the window is activated).</summary>
    public void RefreshTokenSuggestion()
    {
        if (SelectedTab is { } tab)
            _ = SafeAsync(tab.RefreshTokenSuggestionAsync);
    }

    // ---- ITabHost ------------------------------------------------------------------------------

    public ApiEnvironment? ActiveEnvironment => Environments.ActiveModel;
    public ObservableCollection<CollectionNodeViewModel> CollectionNodes => Collections.Items;
    public RequestCollection? FindCollection(Guid? id) => Collections.Find(id);

    public Task<CollectionNodeViewModel> CreateDefaultCollectionAsync() =>
        Collections.CreateCollectionAsync("My Collection");

    public async Task OnRequestSentAsync(ApiResponse response)
    {
        await SafeAsync(History.LoadAsync);
        if (response.EnvironmentUpdates.Count > 0 || response.EnvironmentRemovals.Count > 0)
        {
            await Environments.ApplyUpdatesAsync(response.EnvironmentUpdates, response.EnvironmentRemovals);
            var parts = new List<string>();
            if (response.EnvironmentUpdates.Count > 0)
                parts.Add($"saved {string.Join(", ", response.EnvironmentUpdates.Keys)}");
            if (response.EnvironmentRemovals.Count > 0)
                parts.Add($"removed {string.Join(", ", response.EnvironmentRemovals)}");
            ShowInfo($"Environment \"{Environments.Active.Name}\": {string.Join("; ", parts)}.");
        }
    }

    public Task OnRequestSavedAsync() => SafeAsync(Collections.LoadAsync);

    public void CloseTab(RequestTabViewModel tab)
    {
        var index = Tabs.IndexOf(tab);
        if (index < 0)
            return;

        tab.SendCancelCommand.Execute(null);
        Tabs.Remove(tab);
        if (SelectedTab == tab || SelectedTab is null)
            SelectedTab = Tabs.Count == 0 ? null : Tabs[Math.Min(index, Tabs.Count - 1)];
        OnPropertyChanged(nameof(HasTabs));
    }

    public int TabCount => Tabs.Count;

    public int IndexOfTab(RequestTabViewModel tab) => Tabs.IndexOf(tab);

    public void MoveTab(RequestTabViewModel tab, int newIndex)
    {
        var index = Tabs.IndexOf(tab);
        newIndex = Math.Clamp(newIndex, 0, Tabs.Count - 1);
        if (index < 0 || index == newIndex)
            return;

        Tabs.Move(index, newIndex);
        SelectedTab = tab;
    }

    /// <summary>Opens an unsaved copy of the tab (including its unsaved edits) right next to it.</summary>
    public void DuplicateTab(RequestTabViewModel tab)
    {
        var index = Tabs.IndexOf(tab);
        if (index < 0)
            return;

        var copy = tab.ToModel().Clone(newIdentity: true);
        copy.CollectionId = null;
        copy.Name = $"{copy.Name} (copy)";
        var duplicate = new RequestTabViewModel(copy, _services.Tabs, this) { IsDirty = true };
        Tabs.Insert(index + 1, duplicate);
        SelectedTab = duplicate;
        OnPropertyChanged(nameof(HasTabs));
    }

    public void ReportError(string message) => ErrorMessage = message;

    public void ShowCode(ApiRequest request, ApiRequest resolved) =>
        Dialogs.ShowTool(new CodeSnippetViewModel(request, resolved, _services.Tabs.Clipboard));

    public void ShowMinimizer(ApiRequest request) =>
        Dialogs.ShowTool(new MinimizeViewModel(request, _services.Minimizer, Dialogs, _services.Tabs.Clipboard, () => ActiveEnvironment,
            FindCollection(request.CollectionId)?.Variables, AddTab));

    public void ShowRateLimit(ApiRequest request) =>
        Dialogs.ShowTool(new RateLimitViewModel(request, _services.RateLimits, Dialogs, () => ActiveEnvironment,
            FindCollection(request.CollectionId)?.Variables));

    public void ShowTls(ApiRequest request)
    {
        var variables = Dispatch.Application.Variables.VariableContext.For(ActiveEnvironment, FindCollection(request.CollectionId)?.Variables).Merged();
        var url = Dispatch.Application.Variables.VariableResolver.Resolve(request.Url, variables).Trim();
        var target = Uri.TryCreate(url.Contains("://", StringComparison.Ordinal) ? url : "https://" + url, UriKind.Absolute, out var uri) && uri.IdnHost.Length > 0
            ? (uri.IsDefaultPort ? uri.IdnHost : $"{uri.IdnHost}:{uri.Port}")
            : url;
        Dialogs.ShowTool(new TlsViewModel(new Dispatch.Application.Tls.TlsInspector(), Dialogs, _services.Tabs.Clipboard, target));
    }

    public void ShowEndpointProbe(ApiRequest request, Dispatch.Application.Probes.ProbeKind kind) =>
        Dialogs.ShowTool(new EndpointProbeViewModel(kind, request, _services.Probes, Dialogs, () => ActiveEnvironment,
            FindCollection(request.CollectionId)?.Variables));

    public void ShowImpact(ApiRequest request, string? currentBody, string? previousBody)
    {
        var collection = FindCollection(request.CollectionId);
        // The open tab's (possibly unsaved) version of the request replaces the stored one.
        var requests = collection?.Requests.Select(r => r.Id == request.Id ? request : r).ToList();
        var tool = new ImpactViewModel(request, currentBody, previousBody, requests,
            async () => collection is null
                ? []
                : (await _services.Flows.GetAllAsync()).Where(f => f.CollectionId == collection.Id).ToList(),
            Dialogs);
        Dialogs.ShowTool(tool);
        _ = tool.AnalyzeAsync();
    }

    public void ShowDiff(string title, ResponseViewModel left, ResponseViewModel right) =>
        Dialogs.ShowTool(new DiffViewModel(title, "Previous", "Latest", left.PrettyBody, right.PrettyBody, left.StatusText, right.StatusText));

    private void CompareHistory(HistoryEntry first, HistoryEntry second)
    {
        static string Body(HistoryEntry e) => e.Response is null ? ""
            : Application.Formatting.BodyFormatter.Pretty(e.Response.Body, e.Response.ContentType);
        static string Status(HistoryEntry e) => e.Response?.Error ?? $"{e.StatusCode} {e.Response?.ReasonPhrase}".Trim();
        Dialogs.ShowTool(new DiffViewModel($"Compare: {first.Url}", $"{first.Timestamp.ToLocalTime():g}", $"{second.Timestamp.ToLocalTime():g}",
            Body(first), Body(second), Status(first), Status(second)));
    }

    private void ShowInfo(string message, int seconds = 4)
    {
        InfoMessage = message;
        _ = Task.Delay(TimeSpan.FromSeconds(seconds)).ContinueWith(_ => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (InfoMessage == message)
                InfoMessage = null;
        }), TaskScheduler.Default);
    }

    // ---- Lifecycle -----------------------------------------------------------------------------

    public async Task InitializeAsync()
    {
        await SafeAsync(async () =>
        {
            await _services.Database.InitializeAsync();
            var theme = await _services.Settings.GetAsync(SettingKeys.Theme);
            IsDarkTheme = theme != "light";
            _isSideBySide = await _services.Settings.GetAsync(LayoutSetting) == "columns";
            OnPropertyChanged(nameof(IsSideBySide));
            _services.Cookies.Import(await _services.Settings.GetAsync(SettingKeys.Cookies));

            await Task.WhenAll(Collections.LoadAsync(), History.LoadAsync(), Environments.LoadAsync());
            IsWelcomeOpen = await _services.Settings.GetAsync(SettingKeys.WelcomeDismissed) is null;
            RestoreTabs(await _services.Settings.GetAsync(SettingKeys.OpenTabs));
            _tabsRestored = true;
        });

        if (Tabs.Count == 0)
            NewTab();
    }

    private static readonly JsonSerializerOptions TabJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private sealed record OpenTab(ApiRequest Request, bool IsDirty);

    private sealed record OpenTabsState(List<OpenTab> Tabs, int SelectedIndex);

    /// <summary>Remembers the open tabs (including unsaved edits) so the next start reopens them.</summary>
    public string SnapshotOpenTabs() => JsonSerializer.Serialize(new OpenTabsState(
        Tabs.Select(t =>
        {
            var request = t.ToModel();
            request.UpdatedAt = default; // "now" otherwise, and the autosave would see a change every time
            return new OpenTab(request, t.IsDirty);
        }).ToList(),
        SelectedTab is null ? -1 : Tabs.IndexOf(SelectedTab)), TabJson);

    private readonly SemaphoreSlim _tabSave = new(1, 1);
    private bool _tabsRestored;

    /// <summary>Does nothing when startup failed before the saved tabs were read: they must not be replaced by an empty one.</summary>
    /// <returns>Whether the tabs were saved.</returns>
    public async Task<bool> SaveOpenTabsAsync(string snapshot)
    {
        if (!_tabsRestored)
            return false;
        await _tabSave.WaitAsync(); // An autosave still running must not finish after, and overwrite, the save on exit.
        try
        {
            await _services.Settings.SetAsync(SettingKeys.OpenTabs, snapshot);
            return true;
        }
        catch
        {
            // The app may be closing; there is nowhere left to report this.
            return false;
        }
        finally
        {
            _tabSave.Release();
        }
    }

    private void RestoreTabs(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return;
        OpenTabsState? state;
        try
        {
            state = JsonSerializer.Deserialize<OpenTabsState>(json, TabJson);
        }
        catch (JsonException)
        {
            return; // A stale or corrupt snapshot is not worth failing startup over.
        }
        if (state?.Tabs is not { Count: > 0 })
            return;

        // The window is usable while this loads, so tabs may already be open: keep them, and what they show.
        var restored = new List<RequestTabViewModel>();
        foreach (var saved in state.Tabs)
        {
            var tab = new RequestTabViewModel(saved.Request, _services.Tabs, this);
            if (saved.IsDirty)
                tab.IsDirty = true;
            Tabs.Add(tab);
            restored.Add(tab);
        }
        SelectedTab ??= restored[Math.Clamp(state.SelectedIndex, 0, restored.Count - 1)];
        OnPropertyChanged(nameof(HasTabs));
    }

    private int _cookieSaveRequested;
    private int _cookieSaveRunning;

    /// <summary>
    /// The jar changes on whatever thread a response arrives, up to thousands of times a second in a load test or
    /// runner. One save runs at a time and always writes the latest jar, so saves neither pile up on the database
    /// nor finish out of order with an older jar written last.
    /// </summary>
    private async Task SaveCookiesAsync()
    {
        Volatile.Write(ref _cookieSaveRequested, 1);
        while (Volatile.Read(ref _cookieSaveRequested) == 1)
        {
            if (Interlocked.CompareExchange(ref _cookieSaveRunning, 1, 0) != 0)
                return; // The running save picks this change up.
            try
            {
                while (Interlocked.Exchange(ref _cookieSaveRequested, 0) == 1)
                    await _services.Settings.SetAsync(SettingKeys.Cookies, _services.Cookies.Export()).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Could not save cookies: {ex.Message}");
            }
            finally
            {
                Volatile.Write(ref _cookieSaveRunning, 0);
            }
        }
    }

    // ---- Commands ------------------------------------------------------------------------------

    [RelayCommand]
    private void NewTab() => NewRequest(RequestKind.Http);

    [RelayCommand]
    private void NewRequest(RequestKind kind) => AddTab(new ApiRequest
    {
        Kind = kind,
        Method = HttpVerb.Get,
        Name = RequestNaming.DefaultNameFor(kind),
        Headers = kind is RequestKind.Http or RequestKind.GraphQl or RequestKind.Soap ? DefaultHeaders.Create() : []
    });

    [RelayCommand]
    private void CloseSelectedTab()
    {
        if (SelectedTab is not null)
            CloseTab(SelectedTab);
    }

    [RelayCommand]
    private async Task SendAsync()
    {
        if (SelectedTab?.SendCommand.CanExecute(null) == true)
            await SelectedTab.SendCommand.ExecuteAsync(null);
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (SelectedTab is not null)
            await SafeAsync(() => SelectedTab.SaveCommand.ExecuteAsync(null));
    }

    [RelayCommand]
    private void ToggleTheme() => IsDarkTheme = !IsDarkTheme;

    /// <summary>Shows a sidebar panel; clicking the active one collapses the sidebar.</summary>
    [RelayCommand]
    private void ShowSidebar(SidebarSection section)
    {
        if (IsSidebarOpen && Sidebar == section)
        {
            IsSidebarOpen = false;
            return;
        }
        Sidebar = section;
        IsSidebarOpen = true;
    }

    [RelayCommand]
    private void ToggleSidebar() => IsSidebarOpen = !IsSidebarOpen;

    [RelayCommand]
    private void ToggleLayout() => IsSideBySide = !IsSideBySide;

    partial void OnIsSideBySideChanged(bool value) =>
        _ = _services.Settings.SetAsync(LayoutSetting, value ? "columns" : "rows");

    [RelayCommand]
    private void DismissError() => ErrorMessage = null;

    [RelayCommand]
    private void DismissInfo() => InfoMessage = null;

    [RelayCommand]
    private void OpenPalette() => Palette.Open();

    [RelayCommand]
    private void OpenImport() => Dialogs.ShowTool(CreateImport());

    /// <summary>Opens the import preview for a file or folder, e.g. one double-clicked in Explorer.</summary>
    public void OpenImport(string path)
    {
        var import = CreateImport();
        Dialogs.ShowTool(import);
        _ = import.PreviewPathAsync(path);
    }

    private ImportViewModel CreateImport() => new(_services.Importer, _services.Tabs.Collections,
        _services.Environments, Dialogs, async () =>
        {
            await Collections.LoadAsync();
            await Environments.LoadAsync();
        });

    [RelayCommand]
    private void OpenCookies() => Dialogs.ShowTool(new CookiesViewModel(_services.Cookies));

    [RelayCommand]
    private void OpenCapture() => Dialogs.ShowTool(new CaptureViewModel(_services.CaptureProxyFactory(), _services.CaptureAuthority,
        Dialogs, _services.Tabs.Clipboard, _services.Tabs.Collections, Collections.LoadAsync));

    [RelayCommand]
    private void OpenTlsInspector() => Dialogs.ShowTool(new TlsViewModel(new Dispatch.Application.Tls.TlsInspector(), Dialogs, _services.Tabs.Clipboard));

    [RelayCommand]
    private void OpenClientFuzz() => Dialogs.ShowTool(new ClientFuzzViewModel(_services.CaptureProxyFactory, _services.CaptureAuthority,
        Dialogs, _services.Tabs.Clipboard));

    [RelayCommand]
    private void OpenRunner() => OpenCollectionTool(CollectionAction.Run);

    /// <summary>One window for the shared receiver: reopening shows the same callbacks, and closing keeps it listening.</summary>
    [RelayCommand]
    private void OpenWebhooks() => Dialogs.ShowTool(_webhooks ??= new WebhookViewModel(_services.Webhooks, _services.Tabs.Sender,
        _services.Tabs.Collections, Dialogs, _services.Tabs.Clipboard, () => ActiveEnvironment,
        () => FindCollection(SelectedTab?.CollectionId) ?? FindCollection(Collections.Items.FirstOrDefault()?.Id),
        () => SafeAsync(Collections.LoadAsync), AddTab));

    [RelayCommand]
    private void OpenMockServer() => OpenCollectionTool(CollectionAction.Mock);

    [RelayCommand]
    private void OpenLoadTest() => OpenCollectionTool(CollectionAction.LoadTest);

    [RelayCommand]
    private void OpenFlows() => OpenCollectionTool(CollectionAction.Flows);

    [RelayCommand]
    private void OpenMonitors() => OpenCollectionTool(CollectionAction.Monitors);

    [RelayCommand]
    private void OpenSecurityScan() => OpenCollectionTool(CollectionAction.Scan);

    [RelayCommand]
    private void OpenLaws() => OpenCollectionTool(CollectionAction.Laws);

    [RelayCommand]
    private void OpenSpecCoverage() => OpenCollectionTool(CollectionAction.SpecCoverage);

    [RelayCommand]
    private void OpenSpecDiff()
    {
        var current = Collections.Items.FirstOrDefault(c => c.Id == SelectedTab?.CollectionId)?.Model;
        Dialogs.ShowTool(new SpecDiffViewModel(Collections.Items.Select(c => c.Model).ToList(), current, Dialogs,
            async collection => (await _services.Flows.GetAllAsync()).Where(f => f.CollectionId == collection.Id).ToList()));
    }

    [RelayCommand]
    private void OpenCollectionSettings() => OpenCollectionTool(CollectionAction.Settings);

    [RelayCommand]
    private void OpenLint() => OpenCollectionTool(CollectionAction.Lint);

    [RelayCommand]
    private void OpenSync() => OpenCollectionTool(CollectionAction.Sync);

    [RelayCommand]
    private void GenerateOpenApi() => OpenCollectionTool(CollectionAction.GenerateOpenApi);

    /// <summary>Compare environments: run the current collection against two environments or base URLs and diff the responses.</summary>
    [RelayCommand]
    private void OpenCompare()
    {
        var node = Collections.Items.FirstOrDefault(c => c.Id == SelectedTab?.CollectionId) ?? Collections.Items.FirstOrDefault();
        if (node is null)
        {
            ErrorMessage = "Create or import a collection first.";
            return;
        }
        var environments = Environments.Items.Where(e => !e.IsNone).Select(e => e.ToModel()).ToList();
        Dialogs.ShowTool(new CompareViewModel(node.Model, new Dispatch.Application.Compare.EnvironmentComparer(_services.Tabs.Sender), Dialogs,
            environments, ActiveEnvironment));
    }

    /// <summary>Toolbar tools act on the collection of the current tab, else the first collection.</summary>
    private void OpenCollectionTool(CollectionAction action)
    {
        var node = Collections.Items.FirstOrDefault(c => c.Id == SelectedTab?.CollectionId) ?? Collections.Items.FirstOrDefault();
        if (node is null)
        {
            ErrorMessage = "Create or import a collection first.";
            return;
        }
        _ = SafeAsync(() => RunCollectionActionAsync(node, action));
    }

    partial void OnIsDarkThemeChanged(bool value)
    {
        if (Avalonia.Application.Current is { } app)
            app.RequestedThemeVariant = value ? ThemeVariant.Dark : ThemeVariant.Light;
        _ = _services.Settings.SetAsync(SettingKeys.Theme, value ? "dark" : "light");
    }

    private async Task RunCollectionActionAsync(CollectionNodeViewModel node, CollectionAction action)
    {
        var collection = node.Model;
        switch (action)
        {
            case CollectionAction.Run:
                Dialogs.ShowTool(new RunnerViewModel(collection, _services.Runner, Dialogs, () => ActiveEnvironment,
                    (updates, removals) => Environments.ApplyUpdatesAsync(updates, removals)));
                break;
            case CollectionAction.LoadTest:
                Dialogs.ShowTool(new LoadTestViewModel(collection, _services.LoadTester, Dialogs, () => ActiveEnvironment));
                break;
            case CollectionAction.Laws:
            {
                var tool = new LawsViewModel(collection, _services.HistoryStore, _services.Runner, _services.Tabs.Collections, Dialogs,
                    () => ActiveEnvironment, () => SafeAsync(Collections.LoadAsync));
                Dialogs.ShowTool(tool);
                await tool.LoadHistoryAsync();
                break;
            }
            case CollectionAction.Scan:
                Dialogs.ShowTool(new SecurityScanViewModel(collection, _services.Scanner, Dialogs, () => ActiveEnvironment));
                break;
            case CollectionAction.SpecCoverage:
                Dialogs.ShowTool(new SpecCoverageViewModel(collection, _services.Runner, Dialogs, () => ActiveEnvironment));
                break;
            case CollectionAction.Flows:
                Dialogs.ShowTool(new FlowManagerViewModel(collection, _services.Flows, _services.FlowRunner, Dialogs, () => ActiveEnvironment));
                break;
            case CollectionAction.Monitors:
                Dialogs.ShowTool(new MonitorManagerViewModel(collection, _services.Monitors, _services.MonitorService, Dialogs, () => ActiveEnvironment));
                break;
            case CollectionAction.Mock:
                Dialogs.ShowTool(new MockServerViewModel(collection, _services.GrpcSchemas, _services.Tabs.Clipboard));
                break;
            case CollectionAction.Settings:
                Dialogs.ShowTool(new CollectionSettingsViewModel(collection, _services.Tabs.Collections, Dialogs, Collections.LoadAsync));
                break;
            case CollectionAction.Lint:
            {
                var tool = new LintViewModel(collection, _services.Settings,
                    () => ActiveEnvironment is { } active ? [active] : Environments.Items.Where(e => !e.IsNone).Select(e => e.ToModel()).ToList(),
                    request => OpenRequest(request), Dialogs);
                Dialogs.ShowTool(tool);
                await tool.LoadAsync();
                break;
            }
            case CollectionAction.Sync:
            {
                var tool = new FolderSyncViewModel(collection, _services.FolderSync, _services.Settings, Dialogs, () => SafeAsync(Collections.LoadAsync));
                Dialogs.ShowTool(tool);
                await tool.LoadAsync();
                break;
            }
            case CollectionAction.DocsHtml or CollectionAction.DocsMarkdown:
                await SafeAsync(async () =>
                {
                    var html = action == CollectionAction.DocsHtml;
                    var slug = DispatchFormat.Slug(collection.Name);
                    var path = await Dialogs.SaveFileAsync("Save API documentation", slug + (html ? "-docs.html" : "-docs.md"),
                        html ? new FileFilter("HTML page", "*.html") : new FileFilter("Markdown", "*.md"));
                    if (path is null)
                        return;
                    await File.WriteAllTextAsync(path, html ? Application.Docs.DocsGenerator.Html(collection) : Application.Docs.DocsGenerator.MarkdownText(collection));
                    if (html)
                        ShellOpener.Open(path);
                    ShowInfo($"Documentation for {collection.Requests.Count} endpoint(s) saved to {path}");
                });
                break;
            case CollectionAction.GenerateOpenApi:
                await SafeAsync(async () =>
                {
                    var slug = DispatchFormat.Slug(collection.Name);
                    var path = await Dialogs.SaveFileAsync("Generate OpenAPI spec", slug + ".openapi.yaml",
                        new FileFilter("OpenAPI YAML", "*.yaml", "*.yml"), new FileFilter("OpenAPI JSON", "*.json"));
                    if (path is null)
                        return;
                    IReadOnlyList<HistoryEntry> history = [];
                    try
                    {
                        history = await _services.HistoryStore.GetRecentAsync(5000);
                    }
                    catch (Exception)
                    {
                        // A spec without history is still a spec.
                    }
                    var spec = Application.Spec.OpenApiWriter.FromCollection(collection, history);
                    var json = path.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
                    await File.WriteAllTextAsync(path, json ? Application.Spec.OpenApiWriter.ToJson(spec) : Application.Spec.OpenApiWriter.ToYaml(spec));
                    ShowInfo($"OpenAPI spec with {Application.Spec.OpenApiWriter.OperationCount(spec)} operation(s) saved to {path}");
                });
                break;
            case CollectionAction.ExportFolder:
                await SafeAsync(async () =>
                {
                    if (await Dialogs.OpenFolderAsync("Export to folder (one file per request, git-friendly)") is { } folder)
                    {
                        var target = Path.Combine(folder, DispatchFormat.Slug(collection.Name));
                        DispatchFormat.ExportFolder(collection, target);
                        ShowExported($"Exported {collection.Requests.Count} request(s) to {target}", collection);
                    }
                });
                break;
            default:
                await SafeAsync(async () =>
                {
                    var slug = DispatchFormat.Slug(collection.Name);
                    var (name, content, filter) = action switch
                    {
                        CollectionAction.ExportPostman => ($"{slug}.postman_collection.json", Postman.Export(collection), new FileFilter("Postman collection", "*.json")),
                        CollectionAction.ExportHttp => ($"{slug}.http", HttpFile.Export(collection), new FileFilter("HTTP file", "*.http")),
                        _ => ($"{slug}.dispatch.json", DispatchFormat.ExportCollection(collection), new FileFilter("Dispatch collection", "*.json"))
                    };
                    if (await Dialogs.SaveFileAsync("Export collection", name, filter) is { } path)
                    {
                        await File.WriteAllTextAsync(path, content);
                        ShowExported($"Exported to {path}", collection);
                    }
                });
                break;
        }
    }

    private void ShowExported(string message, RequestCollection collection)
    {
        var secrets = Application.Lint.CollectionLinter.HardcodedSecrets(collection);
        if (secrets.Count == 0)
            ShowInfo(message);
        else
            ShowInfo($"{message}. Warning: {secrets.Count} literal credential(s) were written in plain text, e.g. {secrets[0].Owner}: {secrets[0].Location}. Use {{{{variables}}}} instead.", 20);
    }

    // ---- Help & onboarding -------------------------------------------------------------------

    /// <summary>Opens the guide at a topic (or the last one viewed); reuses the Help window when it is open.</summary>
    [RelayCommand]
    public void ShowHelp(string? topicId)
    {
        _help ??= new HelpViewModel(this, _services.Tabs.Clipboard, topicId);
        _help.Show(topicId);
        Dialogs.ShowTool(_help);
    }

    [RelayCommand]
    public void ShowWelcome() => IsWelcomeOpen = true;

    [RelayCommand]
    public void ShowAbout() => IsAboutOpen = true;

    // Only enabled while the card is open, so its Escape key binding leaves Escape alone everywhere else.
    [RelayCommand(CanExecute = nameof(IsAboutOpen))]
    private void CloseAbout() => IsAboutOpen = false;

    [RelayCommand]
    private async Task DismissWelcomeAsync()
    {
        IsWelcomeOpen = false;
        await SafeAsync(() => _services.Settings.SetAsync(SettingKeys.WelcomeDismissed, "true"));
    }

    [RelayCommand]
    private async Task WelcomeLoadSamplesAsync()
    {
        await DismissWelcomeAsync();
        await OpenSampleAsync("Simple GET");
    }

    [RelayCommand]
    private async Task WelcomeShowHelpAsync()
    {
        await DismissWelcomeAsync();
        ShowHelp(HelpCatalog.GettingStarted);
    }

    [RelayCommand]
    public Task LoadSamplesAsync() => SafeAsync(async () => await EnsureSamplesAsync());

    public Task OpenSampleAsync(string requestName) => SafeAsync(async () =>
    {
        var node = await EnsureSamplesAsync();
        if (node.Model.Requests.FirstOrDefault(r => r.Name == requestName) is { } request)
            OpenRequest(request.Clone());
    });

    /// <summary>Returns the example collection, adding it to the database the first time.</summary>
    private async Task<CollectionNodeViewModel> EnsureSamplesAsync()
    {
        var node = Collections.Items.FirstOrDefault(c => c.Name == SampleCollection.Name);
        if (node is null)
        {
            await _services.Tabs.Collections.AddAsync(SampleCollection.Create());
            await Collections.LoadAsync();
            node = Collections.Items.First(c => c.Name == SampleCollection.Name);
            ShowInfo($"Added \"{SampleCollection.Name}\" to Collections. Open a request, press Send, then read its Docs tab.", 8);
        }
        node.IsExpanded = true;
        return node;
    }

    // ---- Command palette -----------------------------------------------------------------------

    private IEnumerable<PaletteItem> PaletteItems()
    {
        foreach (var kind in NewRequestKinds)
            yield return new PaletteItem($"New {Converters.EnumLabelConverter.Label(kind)} request", "Create", () => NewRequest(kind));
        yield return new PaletteItem("Import…", "Postman, OpenAPI, HAR, WSDL, .proto, cURL", OpenImport);
        yield return new PaletteItem("Run collection…", "Collection runner", OpenRunner);
        yield return new PaletteItem("Mock server…", "Serve saved examples", OpenMockServer);
        yield return new PaletteItem("Load test…", "Virtual users, latency percentiles", OpenLoadTest);
        yield return new PaletteItem("Monitors…", "Scheduled runs with Slack / webhook / email alerts", OpenMonitors);
        yield return new PaletteItem("Test flows…", "Chain requests with conditions, loops and waits", OpenFlows);
        yield return new PaletteItem("Security scan…", "Passive checks and active probes", OpenSecurityScan);
        yield return new PaletteItem("API laws…", "Mine rules the API always follows, then check them", OpenLaws);
        yield return new PaletteItem("Spec coverage…", "Score the collection against its OpenAPI document", OpenSpecCoverage);
        yield return new PaletteItem("Compare spec versions…", "Breaking-change detector for OpenAPI documents", OpenSpecDiff);
        yield return new PaletteItem("Compare environments…", "Run the collection on two environments and diff every response", OpenCompare);
        yield return new PaletteItem("Collection settings…", "Variables, auth and defaults of the current collection", OpenCollectionSettings);
        yield return new PaletteItem("Lint collection…", "Undefined variables, hard-coded secrets, missing checks, duplicates, stale examples", OpenLint);
        yield return new PaletteItem("Sync with folder…", "Two-way sync with a git-friendly folder", OpenSync);
        yield return new PaletteItem("Cookies", "View and delete stored cookies", OpenCookies);
        yield return new PaletteItem("Capture proxy…", "Record browser / app traffic into a collection", OpenCapture);
        yield return new PaletteItem("Client fuzzing…", "Vary responses to an app through a proxy to find how it breaks", OpenClientFuzz);
        yield return new PaletteItem("TLS inspector…", "Certificate chain, expiry, protocol, cipher and ALPN of a host", OpenTlsInspector);
        yield return new PaletteItem("Webhook receiver…", "Receive, inspect, replay and check callbacks locally", OpenWebhooks);
        foreach (var collection in Collections.Items)
            yield return new PaletteItem($"Generate API docs: {collection.Name}", "HTML reference page",
                () => _ = RunCollectionActionAsync(collection, CollectionAction.DocsHtml));
        foreach (var collection in Collections.Items)
            yield return new PaletteItem($"Generate OpenAPI spec: {collection.Name}", "OpenAPI 3.0 from requests, examples and history",
                () => _ = RunCollectionActionAsync(collection, CollectionAction.GenerateOpenApi));
        yield return new PaletteItem("Toggle theme", "Light / dark", ToggleTheme);
        yield return new PaletteItem("Toggle sidebar", "Show or hide the sidebar (Ctrl+B)", ToggleSidebar);
        yield return new PaletteItem("Toggle layout", "Request and response side by side or stacked", ToggleLayout);
        yield return new PaletteItem("Show collections", "Sidebar", () => ShowSidebar(SidebarSection.Collections));
        yield return new PaletteItem("Show history", "Sidebar", () => ShowSidebar(SidebarSection.History));
        yield return new PaletteItem("Show environments", "Sidebar", () => ShowSidebar(SidebarSection.Environments));
        yield return new PaletteItem("Help", "User guide (F1)", () => ShowHelp(null));
        yield return new PaletteItem("Load example collection", "Ready-made requests that show each feature", () => _ = LoadSamplesAsync());
        yield return new PaletteItem("Show welcome screen", "Getting started", ShowWelcome);
        yield return new PaletteItem("About Dispatch", $"Version {About.Version}", ShowAbout);
        foreach (var topic in HelpCatalog.All)
            yield return new PaletteItem($"Help: {topic.Title}", topic.Summary, () => ShowHelp(topic.Id));
        if (SelectedTab is { } tab)
        {
            yield return new PaletteItem("Generate code for this request", "cURL, Python, C#, Go, JS, grpcurl…", () => tab.ShowCodeCommand.Execute(null));
            yield return new PaletteItem("Save request", "Ctrl+S", () => tab.SaveCommand.Execute(null));
        }
        foreach (var env in Environments.Items)
            yield return new PaletteItem($"Use environment: {env.Name}", "Environment", () => Environments.Active = env);
        foreach (var collection in Collections.Items)
        {
            foreach (var request in collection.Model.Requests)
                yield return new PaletteItem(request.Name,
                    $"{collection.Name}{(request.Folder.Length > 0 ? " / " + request.Folder : "")} · {(request.Kind == RequestKind.Http ? request.Method.ToString().ToUpperInvariant() : request.Kind.ToString())}",
                    () => OpenRequest(request.Clone()));
            yield return new PaletteItem($"Run collection: {collection.Name}", "Collection runner",
                () => _ = RunCollectionActionAsync(collection, CollectionAction.Run));
        }
    }

    // ---- Helpers -------------------------------------------------------------------------------

    private void OpenRequest(ApiRequest request)
    {
        // Saved requests are opened once; clicking again focuses the existing tab.
        var existing = request.CollectionId is null ? null : Tabs.FirstOrDefault(t => t.RequestId == request.Id);
        if (existing is not null)
        {
            SelectedTab = existing;
            return;
        }
        AddTab(request);
    }

    private void AddTab(ApiRequest request)
    {
        var tab = new RequestTabViewModel(request, _services.Tabs, this);
        Tabs.Add(tab);
        SelectedTab = tab;
        OnPropertyChanged(nameof(HasTabs));
    }

    private void OnRequestDeleted(Guid requestId)
    {
        // Keep the tab open (the user may still want it) but mark it as unsaved.
        foreach (var tab in Tabs.Where(t => t.RequestId == requestId))
        {
            tab.CollectionId = null;
            tab.IsDirty = true;
        }
    }

    private async Task SafeAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
    }
}
