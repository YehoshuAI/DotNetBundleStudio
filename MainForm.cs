using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Web.WebView2.Core;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace DotNetBundleStudio;

public partial class MainForm : Form
{
    private readonly WebView2 web = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(25,25,27) };
    private BorderlessResize? borderlessResize;
    private YehoshuAIGuardian? guardian;
    private const string Origin = "https://studio.invalid/";
    public MainForm()
    {
        InitializeComponent();
        Text = "DotNet Bundle Studio";
        Size = new Size(1200, 800);
        MinimumSize = new Size(850, 600);
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.None;
        BackColor = Color.FromArgb(25, 25, 27);
        Padding = new Padding(6);
        Controls.Add(web);
        borderlessResize = new BorderlessResize(this, 6);
        Resize += (_, _) => Padding = WindowState == FormWindowState.Maximized ? new Padding(0) : new Padding(6);
        guardian = new YehoshuAIGuardian(this,
            () => typeof(MainForm).Assembly.GetManifestResourceStream("DotNetBundleStudio.UI.guardian.manifestation.yai")
                ?? throw new InvalidDataException("Missing Guardian asset."),
            (active, magic) => Send(new { type = "guardianState", active, magic }), Diagnostics.Write);
        Shown += InitializeWebAsync;
    }
    private async void InitializeWebAsync(object? sender, EventArgs e)
    {
        try
        {
            // Prefer desktop headroom at first launch without changing requested window size.
            // On smaller monitors preserve the normal location and let the overlay hide as needed.
            if (preferences.ShowGuardian && WindowState == FormWindowState.Normal)
            {
                var area = Screen.FromRectangle(Bounds).WorkingArea;
                int wanted = area.Top + (int)Math.Round(202 * DeviceDpi / 96.0);
                int available = area.Bottom - Height - 8;
                if (available > Top) Top = Math.Max(Top, Math.Min(wanted, available));
            }
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DotNetBundleStudio", "WebView2");
            var env = await CoreWebView2Environment.CreateAsync(null, folder);
            await web.EnsureCoreWebView2Async(env);
            var core = web.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreHostObjectsAllowed = false;
            core.NavigationStarting += (_, a) => { if (a.Uri != Origin + "index.html") a.Cancel = true; };
            core.NewWindowRequested += (_, a) => a.Handled = true;
            core.PermissionRequested += (_, a) => a.State = CoreWebView2PermissionState.Deny;
            core.DownloadStarting += (_, a) => a.Cancel = true;
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += (_, a) =>
            {
                var resource = a.Request.Uri switch
                {
                    Origin + "index.html" => ("UI.index.html", "text/html; charset=utf-8"),
                    Origin + "css/main.css" => ("UI.css.main.css", "text/css; charset=utf-8"),
                    Origin + "js/monaco-view.js" => ("UI.js.monaco-view.js", "text/javascript; charset=utf-8"),
                    Origin + "js/guardian.js" => ("UI.js.guardian.js", "text/javascript; charset=utf-8"),
                    Origin + "js/app.js" => ("UI.js.app.js", "text/javascript; charset=utf-8"),
                    _ => ("", "text/plain")
                };
                if (resource.Item1.Length == 0 && a.Request.Uri.StartsWith(Origin + "monaco/vs/", StringComparison.Ordinal))
                {
                    var relative = a.Request.Uri[Origin.Length..];
                    if (System.Text.RegularExpressions.Regex.IsMatch(relative, @"\Amonaco/vs/(?:[A-Za-z0-9_-]+/)*[A-Za-z0-9_.-]+\.(?:js|css|ttf)\z"))
                    {
                        var mime = Path.GetExtension(relative) switch { ".js" => "text/javascript; charset=utf-8", ".css" => "text/css; charset=utf-8", _ => "font/ttf" };
                        resource = ("UI/" + relative, mime);
                    }
                }
                var stream = resource.Item1.Length == 0 ? null : typeof(MainForm).Assembly.GetManifestResourceStream(resource.Item1.StartsWith("UI/", StringComparison.Ordinal) ? resource.Item1 : "DotNetBundleStudio." + resource.Item1);
                a.Response = env.CreateWebResourceResponse(stream ?? new MemoryStream(), stream is null ? 404 : 200, stream is null ? "Not Found" : "OK", "Content-Type: " + resource.Item2 + "\r\nX-Content-Type-Options: nosniff");
            };
            core.ProcessFailed += (_, a) => Diagnostics.Write("WebView2 ProcessFailed: " + a.ProcessFailedKind + "; reason=" + a.Reason + "; exit=" + a.ExitCode);
            core.WebMessageReceived += OnMessage;
            core.Navigate(Origin + "index.html");
        }
        catch (Exception ex) { Diagnostics.Write(ex.ToString()); MessageBox.Show(this, ex.Message, "WebView2 initialization failed", MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }
    private void Send(object data)
    {
        if (IsDisposed || Disposing) return;
        try { web.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(data)); }
        catch (Exception ex) { Diagnostics.Write("Send: " + ex); }
    }
    private ApplicationPreferences preferences = ApplicationPreferences.Load();
    private void SendPreferences(string? error = null) => Send(new { type = "preferences", skipConfirmationDialogs = preferences.SkipConfirmationDialogs, hideCompletionReports = preferences.HideCompletionReports, createBackup = preferences.CreateBackup, repackAfterSave = preferences.RepackAfterSave, language = preferences.Language, showGuardian = preferences.ShowGuardian, guardianSmoke = preferences.GuardianSmoke, error });
    private bool analyzing;
    private readonly DecompilerService decompilerService = new();
    private string? lastCode;
    private bool lastCodeIl;
    private CodeExportSelection? lastCodeSelection;
    private readonly Dictionary<string, (string Path, string Hash)> resourceSources = new();
    private CancellationTokenSource? operation;
    private ReadOperationCancellation? readOperation;
    private byte[]? patchedImage;
    private string? patchedPath, patchedHash, patchedAssemblyId;
    private bool patchedStructural;
    private void DiscardPatch() { patchedImage = null; patchedPath = patchedHash = patchedAssemblyId = null; patchedStructural = false; }
    private TaskCompletionSource<bool>? confirmation;
    private TaskCompletionSource<(string Template, string Entry)?>? hostCompletion;
    private string? hostWorkspace, hostSource;
    private HostSelection.Result? hostChoices;
    private bool hostBusy;
    private readonly List<HostSelection.Candidate> externalHosts = new();
    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        guardian?.Dispose();
        guardian = null;
        hostCompletion?.TrySetResult(null);
        confirmation?.TrySetResult(false);
        operation?.Cancel();
        base.OnFormClosed(e);
    }
    private async Task HandleHostAction(JsonElement data, string action)
    {
        if (hostCompletion is null || hostCompletion.Task.IsCompleted || hostBusy) return;
        if (action == "hostCancel") { hostCompletion.TrySetResult(null); return; }
        if (hostChoices is null || hostSource is null || hostWorkspace is null) return;
        var entry = data.TryGetProperty("entry", out var en) ? en.GetString() : null;
        if (action == "hostContinue")
        {
            var path = data.GetProperty("path").GetString();
            if (entry != null && hostChoices.Entries.Contains(entry) && hostChoices.Templates.Concat(externalHosts).Any(c => c.Compatible && c.Path == path))
                hostCompletion.TrySetResult((path!, entry));
            else Send(new { type = "hostError", message = "Select a compatible template and an existing entry assembly." });
            return;
        }
        hostBusy = true;
        Send(new { type = "hostBusy", busy = true });
        try
        {
            if (action == "hostRefresh")
            {
                var workspace = hostWorkspace; var source = hostSource;
                hostChoices = await Task.Run(() => HostSelection.Discover(workspace, source, true));
                Send(new { type = "hostData", choices = hostChoices });
            }
            else if (action == "hostBrowse")
            {
                if (entry == null || !hostChoices.Entries.Contains(entry)) throw new InvalidDataException("Select an entry assembly first.");
                using var picker = new OpenFileDialog { Filter = "Applications (*.exe)|*.exe", CheckFileExists = true };
                if (ShowTracked(picker, "custom AppHost") != DialogResult.OK) return;
                var source = hostSource; var path = picker.FileName;
                var candidate = await Task.Run(() => { using var input = File.OpenRead(source); BundleAnalyzer.Analyze(input, out var list); if (list is null || list.Count == 0) throw new InvalidDataException("Invalid bundle."); return HostSelection.Check(input, list.Min(e => e.offset), path, entry, Path.GetFileName(path)); });
                externalHosts.RemoveAll(c => c.Path == candidate.Path); externalHosts.Add(candidate);
                Send(new { type = "hostExternal", candidate });
            }
        }
        catch (Exception ex) { Diagnostics.Write(ex.ToString()); Send(new { type = "hostError", message = ex.Message }); }
        finally { hostBusy = false; Send(new { type = "hostBusy", busy = false }); }
    }
    private async Task<(string Template, string Entry)?> SelectHostAsync(string workspace, string source, string mode, string? reason = null)
    {
        hostWorkspace = workspace; hostSource = source; externalHosts.Clear();
        hostCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            hostChoices = await Task.Run(() => HostSelection.Discover(workspace, source, mode == "official"));
            if (IsDisposed || Disposing) return null;
            Send(new { type = "hostOpen", choices = hostChoices, mode, reason });
            return await hostCompletion.Task;
        }
        finally { hostCompletion = null; hostChoices = null; hostWorkspace = hostSource = null; externalHosts.Clear(); Send(new { type = "hostClose" }); }
    }
    private string? selectedSource;
    private string? lastWorkspace;
    private void OnMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (e.Source != Origin + "index.html" || IsDisposed || Disposing) return;
        try
        {
            string payload = e.WebMessageAsJson;
            BeginInvoke(new Action(() => HandleMessage(payload)));
        }
        catch (Exception ex) { Diagnostics.Write("Dispatch: " + ex); }
    }
    private List<MethodAnalysis.Source> ReadAnalysisSources(JsonElement data)
    {
        var requestedIds = data.GetProperty("assemblyIds");
        if (requestedIds.ValueKind != JsonValueKind.Array || requestedIds.GetArrayLength() is < 1 or > 8)
            throw new InvalidDataException("Select up to eight open managed assemblies.");
        var inputs = new List<MethodAnalysis.Source>();
        foreach (var item in requestedIds.EnumerateArray())
        {
            var id = item.GetString() ?? "";
            if (!resourceSources.TryGetValue(id, out var source)) throw new InvalidDataException("Reopen the assembly.");
            inputs.Add(new(id, source.Path, source.Hash));
        }
        return inputs;
    }
    private async void HandleMessage(string payload)
    {
        if (IsDisposed || Disposing) return;
        bool ownsAnalysis = false;
        try
        {
            using var json = JsonDocument.Parse(payload);
            if (!json.RootElement.TryGetProperty("action", out var action) || action.ValueKind != JsonValueKind.String) return;
            if (action.GetString() is "hostCancel" or "hostContinue" or "hostRefresh" or "hostBrowse") { await HandleHostAction(json.RootElement, action.GetString()!); return; }
            if (action.GetString() == "cancelReadOperation") { readOperation?.TryCancel(json.RootElement); return; }
            if (action.GetString() == "closeAssembly")
            {
                if (json.RootElement.TryGetProperty("id", out var closed) && closed.ValueKind == JsonValueKind.String && closed.GetString() is { } closedId)
                {
                    resourceSources.Remove(closedId);
                    decompilerService.RemoveAssembly(closedId);
                    if (patchedAssemblyId == closedId) DiscardPatch();
                    if (lastCodeSelection?.Id == closedId) { lastCode = null; lastCodeSelection = null; }
                }
                return;
            }
            if (action.GetString() == "cancelOperation") { operation?.Cancel(); hostCompletion?.TrySetResult(null); confirmation?.TrySetResult(false); return; }
            if (action.GetString() == "confirmResult") { confirmation?.TrySetResult(json.RootElement.GetProperty("accepted").GetBoolean()); return; }
            if (action.GetString() == "getPreferences") { SendPreferences(); guardian?.Configure(preferences.ShowGuardian, preferences.GuardianSmoke); guardian?.Sync(); return; }
            if (action.GetString() == "savePreferences")
            {
                try
                {
                    var next = new ApplicationPreferences(json.RootElement.GetProperty("skipConfirmationDialogs").GetBoolean(), json.RootElement.GetProperty("hideCompletionReports").GetBoolean(), json.RootElement.GetProperty("createBackup").GetBoolean(), json.RootElement.GetProperty("repackAfterSave").GetString() ?? "manual", json.RootElement.TryGetProperty("language", out var languagePref) ? languagePref.GetString() ?? "en" : preferences.Language, json.RootElement.TryGetProperty("showGuardian", out var showGuardian) ? showGuardian.GetBoolean() : preferences.ShowGuardian, json.RootElement.TryGetProperty("guardianSmoke", out var guardianSmoke) ? guardianSmoke.GetBoolean() : preferences.GuardianSmoke);
                    if (next.RepackAfterSave is not ("manual" or "ask" or "auto")) throw new InvalidDataException("Invalid repack preference.");
                    next.Save();
                    preferences = next;
                    SendPreferences();
                    guardian?.Configure(preferences.ShowGuardian, preferences.GuardianSmoke);
                    guardian?.Sync();
                }
                catch (Exception ex) { Diagnostics.Write("Settings save: " + ex); SendPreferences("Could not save preferences: " + ex.Message); }
                return;
            }
            if (analyzing)
            {
                switch (action.GetString())
                {
                    case "patchMethod": Send(new { type = "patchError", message = "Another operation is running." }); break;
                    case "patchSave": case "patchSaveAs":
                        Send(new { type = "patchNotice", message = "Another operation is running. Retry when ready.", canSave = patchedImage != null }); break;
                    case "navigateToken": Send(new { type = "tokenNavigationError", request = json.RootElement.GetProperty("request").GetInt32(), message = "Another operation is running. Retry when ready." }); break;
                    case "auditDependencies": Send(new { type = "dependencyAuditError", request = json.RootElement.GetProperty("request").GetInt32(), message = "Another operation is running. Retry when ready." }); break;
                    case "globalSearch": Send(new { type = "globalSearchError", request = json.RootElement.GetProperty("request").GetInt32(), message = "Another operation is running. Retry when ready." }); break;
                    case "analyzeMethod": Send(new { type = "methodAnalysisError", request = json.RootElement.GetProperty("request").GetInt32(), message = "Another operation is running. Retry when ready." }); break;
                    case "exportCode": Send(new { type = "codeNotice", message = "Another operation is running. Retry when ready." }); break;
                    case "decompile": Send(new { type = "codeError", request = json.RootElement.GetProperty("request").GetInt32(), message = "Another operation is running. Retry when ready." }); break;
                    case "resourcePreview": case "resourceExport": case "resourceExportAll":
                        Send(new { type = "resourceNotice", message = "Another operation is running. Retry when ready." });
                        Send(new { type = "resourceReady" }); break;
                }
                return;
            }
            switch (action.GetString())
            {
                case "patchMethod":
                    analyzing = ownsAnalysis = true; DiscardPatch();
                    using (var patchCancel = new CancellationTokenSource())
                    {
                        operation = patchCancel;
                        try {
                            var request = json.RootElement;
                            var patchId=request.GetProperty("id").GetString()!;
                            if (!resourceSources.TryGetValue(patchId, out var patchSource)) throw new InvalidDataException("Reopen assembly.");
                            var patchLanguage=request.TryGetProperty("language",out var patchLang)?patchLang.GetString():"C#";
                            if(patchLanguage is not ("C#" or "IL" or "Structure" or "Class"))throw new InvalidDataException("Unsupported method editing language.");
                            var patchToken=request.GetProperty("token").GetInt32();
                            var patchText=request.GetProperty("source").GetString()??"";
                            var operationName=patchLanguage=="Structure"?request.GetProperty("operation").GetString()??"":"";
                            var patchResult = await Task.Run(() => patchLanguage switch {
                                "IL"=>IlBodyEditor.Patch(patchSource.Path,patchSource.Hash,patchToken,patchText,patchCancel.Token),
                                "Structure"=>StructuralEditor.Patch(patchSource.Path,patchSource.Hash,patchToken,operationName,patchText.Trim(),patchCancel.Token),
                                "Class"=>ClassBodyEditor.Patch(patchSource.Path,patchSource.Hash,patchToken,patchText,patchCancel.Token),
                                _=>MethodEditor.Patch(patchSource.Path,patchSource.Hash,patchToken,patchText,patchCancel.Token)
                            });
                            ReadScopeGuard.EnsureCurrent(resourceSources,patchId,patchSource,patchCancel.Token);
                            patchedImage = patchResult.Image; patchedPath = patchSource.Path; patchedHash = patchSource.Hash; patchedAssemblyId=patchId; patchedStructural=patchLanguage=="Structure";
                            Send(new { type = "patchDone", success = patchedImage != null, diagnostics = patchResult.Diagnostics });
                        } catch (OperationCanceledException) { Send(new { type = "patchError", message = "Compilation cancelled." }); }
                        catch (Exception ex) { Send(new { type = "patchError", message = ex.Message }); }
                        finally { operation = null; }
                    }
                    return;
                case "patchSave":
                case "patchSaveAs":
                {
                    if (patchedImage == null || patchedPath == null || patchedHash == null || patchedAssemblyId == null)
                    { Send(new { type = "patchNotice", message = "Compile the method again before saving.", canSave = false }); return; }
                    var saveImage=patchedImage;
                    var saveSource=(Path:patchedPath,Hash:patchedHash);
                    var saveId=patchedAssemblyId;
                    analyzing = ownsAnalysis = true;
                    using var saveCancel = new CancellationTokenSource();
                    operation = saveCancel;
                    try {
                        var destination = saveSource.Path;
                        if (action.GetString() == "patchSaveAs") {
                            using var picker = new SaveFileDialog { FileName = Path.GetFileNameWithoutExtension(saveSource.Path) + ".modified" + Path.GetExtension(saveSource.Path), Filter = "Managed assembly|*.dll;*.exe", OverwritePrompt = false };
                            if (ShowTracked(picker, "modified assembly") != DialogResult.OK) { Send(new { type = "patchNotice", message = "Save cancelled.", canSave = true }); return; }
                            destination = picker.FileName;
                        }
                        var same = action.GetString() == "patchSave";
                        if (!same && string.Equals(Path.GetFullPath(destination), Path.GetFullPath(saveSource.Path), StringComparison.OrdinalIgnoreCase))
                        { Send(new { type = "patchNotice", message = "Save Module As requires a different, new filename. Use Save Module to update the original.", canSave = true }); return; }
                        ReadScopeGuard.EnsureCurrent(resourceSources,saveId,saveSource,saveCancel.Token);
                        var saved = await Task.Run(() => ModuleSave.Write(saveSource.Path, saveSource.Hash, destination, saveImage, same, preferences.CreateBackup, saveCancel.Token));
                        if (same) {
                            decompilerService.Clear(); lastCode = null; lastCodeSelection = null;
                            foreach (var id in resourceSources.Where(x => string.Equals(Path.GetFullPath(x.Value.Path), Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase)).Select(x => x.Key).ToArray()) {
                                resourceSources[id] = (destination, saved.Hash);
                                Send(new { type = "moduleUpdated", id, result = saved.Inspection, structural = patchedStructural });
                            }
                            DiscardPatch();
                        }
                        Send(new { type = "patchSaved", same, canSave = !same && patchedImage != null, message = "Module saved." + (saved.Backup == null ? "" : " Backup: " + saved.Backup) });
                        if (same && preferences.RepackAfterSave != "manual") {
                            try {
                                saveCancel.Token.ThrowIfCancellationRequested();
                                var detected = await Task.Run(() => DetectWorkspace(destination));
                                saveCancel.Token.ThrowIfCancellationRequested();
                                if (detected is { } found && (preferences.RepackAfterSave == "auto" || await ConfirmChanges("Module saved. Rebuild " + Path.GetFileName(found.Source) + " now?", "Repack after saving", true)))
                                {
                                    saveCancel.Token.ThrowIfCancellationRequested();
                                    await RepackAsync(json.RootElement.GetProperty("repack"), found);
                                }
                            } catch (Exception ex) { Diagnostics.Write(ex.ToString()); Send(new { type = "repackError", message = "Module saved; repack not completed: " + ex.Message }); }
                        }

                    } catch (OperationCanceledException) { Send(new { type = "patchNotice", message = "Save cancelled before commit.", canSave = patchedImage != null }); }
                    catch (InvalidDataException ex) { DiscardPatch(); Send(new { type = "patchNotice", message = ex.Message, canSave = false }); }
                    catch (Exception ex) { Send(new { type = "patchNotice", message = ex.Message, canSave = patchedImage != null }); }
                    finally { operation = null; Send(new { type = "moduleSaveFinished" }); }
                    return;
                }
                case "patchDiscard": DiscardPatch(); return;

                case "minimize": WindowState = FormWindowState.Minimized; return;
                case "maximize": ToggleMaximize(); return;
                case "close": Close(); return;
                case "drag": ReleaseCapture(); SendMessage(Handle, 0xA1, (IntPtr)2, IntPtr.Zero); return;
                case "inspectAssembly":
                    if(resourceSources.Count>=8){Send(new {type="inspectError",message="Close an assembly before opening another (maximum eight)."});return;}
                    analyzing = ownsAnalysis = true;
                    using (var picker = new OpenFileDialog { Filter = "PE files (*.dll;*.exe;*.netmodule)|*.dll;*.exe;*.netmodule|All files (*.*)|*.*", CheckFileExists = true })
                    {
                        if (ShowTracked(picker, "assembly inspection") != DialogResult.OK) { Send(new { type = "inspectCancelled" }); return; }
                        Send(new { type = "inspectStart", name = Path.GetFileName(picker.FileName) });
                        try
                        {
                            var inspected = await Task.Run(() => { using var guard = File.OpenRead(picker.FileName); return (Result: AssemblyInspector.Inspect(picker.FileName), Hash: ResourceInspector.Fingerprint(picker.FileName)); });
                            var inspectionResult = inspected.Result;
                            var resourceId = Guid.NewGuid().ToString("N");
                            if (resourceSources.Count >= 8) throw new InvalidDataException("Close an assembly before opening another (maximum eight).");
                            resourceSources[resourceId] = (picker.FileName, inspected.Hash);
                            Send(new { type = "inspectDone", result = inspectionResult, resourceId });
                        }
                        catch (Exception ex) { Diagnostics.Write("Assembly inspection: " + ex); Send(new { type = "inspectError", message = ex.Message }); }
                    }
                    return;
                case "navigateToken":
                {
                    analyzing = ownsAnalysis = true;
                    var tokenRequest = json.RootElement.GetProperty("request").GetInt32();
                    using var cancelToken = new CancellationTokenSource();
                    operation = cancelToken;
                    readOperation = new("navigateToken", tokenRequest, cancelToken);
                    try
                    {
                        var tokenId = json.RootElement.GetProperty("id").GetString()!;
                        var requestedToken = json.RootElement.GetProperty("token").GetInt32();
                        int? offset = json.RootElement.TryGetProperty("offset", out var offsetValue) && offsetValue.ValueKind != JsonValueKind.Null ? offsetValue.GetInt32() : null;
                        if (!resourceSources.TryGetValue(tokenId, out var tokenSource)) throw new InvalidDataException("Reopen the assembly.");
                        var destination = await Task.Run(() => TokenNavigation.Find(tokenSource.Path, tokenSource.Hash, requestedToken, offset, cancelToken.Token));
                        ReadScopeGuard.EnsureCurrent(resourceSources,tokenId,tokenSource,cancelToken.Token);
                        Send(new { type = "tokenNavigationDone", request = tokenRequest, id = tokenId, result = destination });
                    }
                    catch (OperationCanceledException) { Send(new { type = "tokenNavigationError", request = tokenRequest, message = "Navigation cancelled." }); }
                    catch (Exception ex) { Diagnostics.Write("Token navigation: " + ex); Send(new { type = "tokenNavigationError", request = tokenRequest, message = ex.Message }); }
                    finally { readOperation = null; operation = null; }
                    return;
                }
                case "auditDependencies":
                {
                    analyzing = ownsAnalysis = true;
                    var auditRequest = json.RootElement.GetProperty("request").GetInt32();
                    using var cancelAudit = new CancellationTokenSource();
                    operation = cancelAudit;
                    readOperation = new("auditDependencies", auditRequest, cancelAudit);
                    try
                    {
                        var inputs = ReadAnalysisSources(json.RootElement);
                        var dependencyAuditResult = await Task.Run(() => AssemblyDependencies.Analyze(inputs, cancelAudit.Token));
                        ReadScopeGuard.EnsureCurrent(resourceSources,inputs,cancelAudit.Token);
                        Send(new { type = "dependencyAuditDone", request = auditRequest, result = dependencyAuditResult });
                    }
                    catch (OperationCanceledException) { Send(new { type = "dependencyAuditError", request = auditRequest, message = "Dependency audit cancelled." }); }
                    catch (Exception ex) { Diagnostics.Write("Dependency audit: " + ex); Send(new { type = "dependencyAuditError", request = auditRequest, message = ex.Message }); }
                    finally { readOperation = null; operation = null; }
                    return;
                }
                case "globalSearch":
                {
                    analyzing = ownsAnalysis = true;
                    var searchRequest = json.RootElement.GetProperty("request").GetInt32();
                    using var cancelSearch = new CancellationTokenSource();
                    operation = cancelSearch;
                    readOperation = new("globalSearch", searchRequest, cancelSearch);
                    try
                    {
                        var searchInputs = ReadAnalysisSources(json.RootElement);
                        var searchQuery = json.RootElement.GetProperty("query").GetString() ?? "";
                        var searchKind = json.RootElement.GetProperty("kind").GetString() ?? "";
                        var searchCase = json.RootElement.GetProperty("matchCase").GetBoolean();
                        var searchExact = json.RootElement.GetProperty("exact").GetBoolean();
                        var searchResult = await Task.Run(() => AssemblySearch.Search(searchInputs, searchQuery, searchKind, searchCase, searchExact, cancelSearch.Token));
                        ReadScopeGuard.EnsureCurrent(resourceSources,searchInputs,cancelSearch.Token);
                        Send(new { type = "globalSearchDone", request = searchRequest, result = searchResult });
                    }
                    catch (OperationCanceledException) { Send(new { type = "globalSearchError", request = searchRequest, message = "Search cancelled." }); }
                    catch (Exception ex) { Diagnostics.Write("Global search: " + ex); Send(new { type = "globalSearchError", request = searchRequest, message = ex.Message }); }
                    finally { readOperation = null; operation = null; }
                    return;
                }
                case "analyzeMethod":
                {
                    analyzing = ownsAnalysis = true;
                    var analysisRequest = json.RootElement.GetProperty("request").GetInt32();
                    using var cancelAnalysis = new CancellationTokenSource();
                    operation = cancelAnalysis;
                    readOperation = new("analyzeMethod", analysisRequest, cancelAnalysis);
                    try
                    {
                        var analysisId = json.RootElement.GetProperty("id").GetString()!;
                        var methodToken = json.RootElement.GetProperty("token").GetInt32();
                        if (!resourceSources.TryGetValue(analysisId, out _)) throw new InvalidDataException("Reopen the assembly.");
                        var analysisInputs = ReadAnalysisSources(json.RootElement);
                        var references = await Task.Run(() => MethodAnalysis.Analyze(analysisInputs, analysisId, methodToken, cancelAnalysis.Token));
                        ReadScopeGuard.EnsureCurrent(resourceSources,analysisInputs,cancelAnalysis.Token);
                        Send(new { type = "methodAnalysisDone", request = analysisRequest, result = references });
                    }
                    catch (OperationCanceledException) { Send(new { type = "methodAnalysisError", request = analysisRequest, message = "Analysis cancelled." }); }
                    catch (Exception ex) { Diagnostics.Write("Method analysis: " + ex); Send(new { type = "methodAnalysisError", request = analysisRequest, message = ex.Message }); }
                    finally { readOperation = null; operation = null; }
                    return;
                }
                case "decompile":
                    analyzing = ownsAnalysis = true;
                    lastCode = null; lastCodeSelection = null;
                    var codeRequest = json.RootElement.GetProperty("request").GetInt32();
                    using (var cancelCode = new CancellationTokenSource())
                    {
                        operation = cancelCode;
                        readOperation = new("decompile", codeRequest, cancelCode);
                        try
                        {
                            var codeId = json.RootElement.GetProperty("id").GetString()!;
                            var codeToken = json.RootElement.GetProperty("token").GetInt32();
                            var il = json.RootElement.TryGetProperty("language", out var language) && language.GetString() == "IL";
                            if (!resourceSources.TryGetValue(codeId, out var codeSource)) throw new InvalidDataException("Reopen the assembly.");
                            var decompiled = await Task.Run(() => decompilerService.Run(codeId, codeSource.Path, codeSource.Hash, codeToken, il, cancelCode.Token));
                            if(!resourceSources.TryGetValue(codeId,out var currentCodeSource)||currentCodeSource!=codeSource)
                                decompilerService.RemoveAssembly(codeId);
                            ReadScopeGuard.EnsureCurrent(resourceSources,codeId,codeSource,cancelCode.Token);
                            lastCode = decompiled;
                            lastCodeIl = il; lastCodeSelection = new(codeRequest, codeId, codeToken, il);
                            Send(new { type = "codeDone", request = codeRequest, id = codeId, token = codeToken, language = il ? "IL" : "C#", code = lastCode });
                        }
                        catch (OperationCanceledException) { Send(new { type = "codeError", request = codeRequest, message = "Decompilation cancelled." }); }
                        catch (Exception ex) { Diagnostics.Write("Decompile: " + ex); Send(new { type = "codeError", request = codeRequest, message = ex.Message }); }
                        finally { readOperation = null; operation = null; }
                    }
                    return;
                case "exportCode":
                    if (lastCode is null || lastCodeSelection?.Matches(json.RootElement) != true)
                    { Send(new { type = "codeNotice", message = "Code selection changed. Retry decompilation before exporting." }); return; }
                    analyzing = ownsAnalysis = true;
                    try
                    {
                        using var codeSave = new SaveFileDialog { Filter = lastCodeIl ? "IL source (*.il)|*.il" : "C# source (*.cs)|*.cs", FileName = lastCodeIl ? "Disassembled.il" : "Decompiled.cs" };
                        if (ShowTracked(codeSave, "code export") == DialogResult.OK)
                        {
                            using var outputCode = new FileStream(codeSave.FileName, FileMode.CreateNew, FileAccess.Write);
                            using var writerCode = new StreamWriter(outputCode);
                            writerCode.Write(lastCode);
                            Send(new { type = "codeNotice", message = "Code exported." });
                        }
                    }
                    catch (Exception ex) { Send(new { type = "codeNotice", message = ex.Message }); }
                    return;
                case "resourcePreview":
                case "resourceExport":
                case "resourceExportAll":
                    analyzing = ownsAnalysis = true;
                    try
                    {
                        var id = json.RootElement.GetProperty("id").GetString()!;
                        if (!resourceSources.TryGetValue(id, out var source)) throw new InvalidDataException("Reopen the assembly.");
                        using var input = new FileStream(source.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
                        if (await Task.Run(() => ResourceInspector.Fingerprint(source.Path)) != source.Hash) throw new InvalidDataException("Assembly changed. Reopen it.");
                        using var cancelResource = new CancellationTokenSource(); operation = cancelResource;
                        var record = json.RootElement.TryGetProperty("record", out var recordValue) && recordValue.ValueKind == JsonValueKind.String ? recordValue.GetString() : null;
                        using var pe = new PEReader(input);
                        var md = pe.GetMetadataReader();
                        if (action.GetString() == "resourceExportAll")
                        {
                            using var folder = new FolderBrowserDialog { Description = "Choose resource export destination" };
                            if (ShowTracked(folder, "resource export") != DialogResult.OK) return;
                            var target = Path.Combine(folder.SelectedPath, "Resources-" + Guid.NewGuid().ToString("N"));
                            Directory.CreateDirectory(target);
                            int count; try { count = await Task.Run(() => { int n = 0; long total = 0; foreach (var h in md.ManifestResources.Take(1000)) { cancelResource.Token.ThrowIfCancellationRequested(); var r = md.GetManifestResource(h); if (!r.Implementation.IsNil) continue; int size = ResourceInspector.Data(pe,r).Length; total += size; if (total > 512L*1024*1024) throw new InvalidDataException("Export exceeds 512 MiB; partial files remain in " + target); ResourceInspector.Export(pe,r,Path.Combine(target,ResourceInspector.SafeName(md.GetString(r.Name),MetadataTokens.GetToken(h))),cancelResource.Token); n++; } return n; }); } catch (Exception ex) { throw new IOException("Resource export incomplete. Partial files remain in " + target + " | " + ex.Message, ex); }
                            Send(new { type = "resourceNotice", message = $"Exported {count} resources to {target}" });
                        }
                        else
                        {
                            int token = json.RootElement.GetProperty("token").GetInt32();
                            if ((token >> 24) != 0x28 || (token & 0xffffff) == 0 || (token & 0xffffff) > md.ManifestResources.Count) throw new InvalidDataException("Invalid resource token.");
                            var r = md.GetManifestResource(MetadataTokens.ManifestResourceHandle(token & 0xffffff));
                            if (action.GetString() == "resourcePreview") { var preview = await Task.Run(() => ResourceInspector.Preview(pe,r,record)); Send(new { type = "resourcePreview", id, token, preview }); }
                            else { using var saveResource = new SaveFileDialog { Title = "Export resource", FileName = ResourceInspector.SafeName(record ?? md.GetString(r.Name),token), Filter = "Binary files (*.bin)|*.bin|All files (*.*)|*.*", OverwritePrompt = true }; if (ShowTracked(saveResource,"resource export") != DialogResult.OK) return; await Task.Run(() => ResourceInspector.Export(pe,r,saveResource.FileName,cancelResource.Token,record)); Send(new { type = "resourceNotice", message = "Resource exported: " + saveResource.FileName }); }
                        }
                    }
                    catch (Exception ex) { Send(new { type = "resourceNotice", message = ex.Message }); }
                    finally { operation = null; Send(new { type = "resourceReady" }); }
                    return;
                case "extract":
                    if (analyzing || selectedSource is null) return;
                    analyzing = ownsAnalysis = true;
                    using (var destination = new FolderBrowserDialog { Description = "Choose extraction destination", UseDescriptionForTitle = true })
                    {
                        if (ShowTracked(destination, "extraction destination") != DialogResult.OK) return;
                        var source = selectedSource;
                        using var cancel = new CancellationTokenSource(); operation = cancel;
                        Send(new { type = "extractStart" });
                        try
                        {
                            var progress = new Progress<string>(message => { if (!IsDisposed && !Disposing) Send(new { type = "extractProgress", message }); });
                            var output = await Task.Run(() => BundleExtractor.Extract(source, destination.SelectedPath, progress, cancel.Token));
                            lastWorkspace = output;
                            if (!IsDisposed && !Disposing) Send(new { type = "extractDone", output });
                        }
                        catch (OperationCanceledException) { Send(new { type = "extractError", message = "Cancelled; partial workspace retained without metadata." }); }
                        catch (Exception ex) { Diagnostics.Write(ex.ToString()); if (!IsDisposed && !Disposing) Send(new { type = "extractError", message = ex.Message }); }
                        finally { operation = null; }
                    }
                    return;
                case "repack":
                    if (analyzing) { if (action.GetString() == "decompile") Send(new { type = "codeError", request = json.RootElement.GetProperty("request").GetInt32(), message = "Another operation is running. Retry when ready." }); return; }
                    analyzing = ownsAnalysis = true;
                    await RepackAsync(json.RootElement);
                    return;
                case "browse": break;
                default: return;
            }
            if (analyzing) { if (action.GetString() == "decompile") Send(new { type = "codeError", request = json.RootElement.GetProperty("request").GetInt32(), message = "Another operation is running. Retry when ready." }); return; }
            analyzing = ownsAnalysis = true;
            using var dialog = new OpenFileDialog { Filter = "Applications (*.exe;*.dll)|*.exe;*.dll|All files (*.*)|*.*", CheckFileExists = true, Multiselect = false };
            if (ShowTracked(dialog, "browse bundle") != DialogResult.OK) return;
            selectedSource = null;
            var info = new FileInfo(dialog.FileName);
            Send(new { type = "selected", name = info.Name, path = info.FullName, size = info.Length });
            var bundleAnalysisResult = await Task.Run(() => BundleAnalyzer.Analyze(info.FullName));
            if (JsonSerializer.SerializeToElement(bundleAnalysisResult).GetProperty("status").GetString() == "Bundle detected") selectedSource = info.FullName;
            if (!IsDisposed && !Disposing) Send(new { type = "analysis", result = bundleAnalysisResult });
        }
        catch (Exception ex) { Diagnostics.Write(ex.ToString()); if (!IsDisposed && !Disposing) { Send(new { type = "error", message = ex.Message }); MessageBox.Show(this, ex.Message, "Operation failed", MessageBoxButtons.OK, MessageBoxIcon.Error); } }
        finally { if (ownsAnalysis) analyzing = false; }
    }
    private async Task RepackAsync(JsonElement request, (string Workspace, string Source)? detected = null)
    {
                    using (var workspace = new FolderBrowserDialog { Description = "Select extracted workspace (contains workspace.json)", UseDescriptionForTitle = true })
                    {
                        string workspacePath, sourcePath, outputPath;
                        if (detected is { } found) workspacePath = found.Workspace;
                        else
                        {
                            if (lastWorkspace != null && Directory.Exists(lastWorkspace)) workspace.SelectedPath = lastWorkspace;
                            if (ShowTracked(workspace, "workspace") != DialogResult.OK) return;
                            workspacePath = workspace.SelectedPath;
                        }
                        var metadata = await Task.Run(() => RepackWorkspace.Read(workspacePath));
                        workspacePath = metadata.Root;
                        // A known source is taken from the workspace, never the last analyzed executable.
                        var resolvedSource = await Task.Run(() => metadata.ResolveSource());
                        if (resolvedSource is null)
                        {
                            // Exceptional recovery only: original was moved/deleted and no verified nearby copy exists.
                            using var original = new OpenFileDialog { Title = "Original bundle unavailable — locate the original", Filter = "Applications (*.exe)|*.exe|All files (*.*)|*.*", CheckFileExists = true, FileName = Path.GetFileName(metadata.RecordedSource) };
                            if (ShowTracked(original, "missing original bundle") != DialogResult.OK) return;
                            resolvedSource = original.FileName;
                        }
                        sourcePath = resolvedSource;
                        BundleRepacker.CheckPath(sourcePath);
                        outputPath = metadata.NextOutput(sourcePath);
                        bool stripSignature = Authenticode.Present(sourcePath);
                        if (stripSignature && !await ConfirmChanges("The output will be unsigned. The original executable and its signature will remain intact. Continue?", "Remove Authenticode from output", true)) return;
                        var mode = request.GetProperty("mode").GetString() ?? "original";
                        var reuse = request.GetProperty("reuse").GetBoolean();
                        var fallback = request.GetProperty("fallback").GetBoolean();
                        var allowChanges = request.TryGetProperty("allowChanges", out var changes) && changes.GetBoolean();
                        if (allowChanges && await ConfirmChanges( "Include new files and exclude missing optional entries? Removing or renaming assemblies and native libraries may prevent the application from running. Renames are treated as removal + addition.", "Confirm workspace changes") == false) return;
                        var hostMode = request.TryGetProperty("hostMode", out var hm) ? hm.GetString() ?? "auto" : "auto";
                        var manualEntry = request.TryGetProperty("manualEntry", out var me) ? me.GetString() : null;
                        string? templatePath = null;
                        if (hostMode is "official" or "custom")
                        {
                            Send(new { type = "repackProgress", message = "Discovering local AppHost templates and workspace assemblies…" });
                            var selection = await SelectHostAsync(workspacePath, sourcePath, hostMode);
                            if (selection is null || IsDisposed || Disposing) return;
                            templatePath = selection.Value.Template;
                            manualEntry = selection.Value.Entry;
                            if (await ConfirmChanges("The alternative host may not preserve original icons, resources or native configuration. Compatibility checks cannot guarantee execution. Continue?", "Confirm alternative AppHost") == false) return;
                        }
                        using var cancel = new CancellationTokenSource(); operation = cancel;
                        Send(new { type = "repackStart" });
                        Send(new { type = "repackProgress", message = "Original bundle: " + sourcePath });
                        Send(new { type = "repackProgress", message = "Automatic output: " + outputPath });
                        try {
                            IProgress<string> progress = new Progress<string>(message => { if (!IsDisposed && !Disposing) Send(new { type = "repackProgress", message }); });
                            string output;
                            try
                            {
                                output = await Task.Run(() => BundleRepacker.Build(workspacePath, sourcePath, outputPath, mode, reuse, fallback, allowChanges, progress, hostMode, templatePath, manualEntry, cancel.Token, stripSignature));
                            }
                            catch (AppHostFallbackRequiredException ex) when (hostMode is "original" or "auto")
                            {
                                cancel.Token.ThrowIfCancellationRequested();
                                progress.Report("AppHost fallback: " + ex.Message);
                                var selection = await SelectHostAsync(workspacePath, sourcePath, "official", ex.Message);
                                if (selection is null) throw new OperationCanceledException("AppHost fallback declined.");
                                cancel.Token.ThrowIfCancellationRequested();
                                if (!await ConfirmChanges("Replace the original AppHost with the selected compatible template? Original icons, resources or native configuration may not be preserved. Execution is not guaranteed.", "Confirm AppHost fallback", true))
                                    throw new OperationCanceledException("AppHost fallback declined.");
                                cancel.Token.ThrowIfCancellationRequested();
                                progress.Report("AppHost fallback selected: " + selection.Value.Template + " | " + selection.Value.Entry);
                                Send(new { type = "repackStart" });
                                output = await Task.Run(() => BundleRepacker.Build(workspacePath, sourcePath, outputPath, mode, reuse, fallback, allowChanges, progress, "custom", selection.Value.Template, selection.Value.Entry, cancel.Token, stripSignature));
                            }
                            if (!IsDisposed && !Disposing) Send(new { type = "repackDone", output, hideReport = preferences.HideCompletionReports });
                        } catch (OperationCanceledException) { Send(new { type = "repackError", message = "Cancelled; no output committed." }); }
                        catch (Exception ex) { Diagnostics.Write(ex.ToString()); if (!IsDisposed && !Disposing) Send(new { type = "repackError", message = ex.Message }); }
                        finally { operation = null; }
                    }
    }
    private static (string Workspace, string Source)? DetectWorkspace(string module)
    {
        var dir = new DirectoryInfo(Path.GetDirectoryName(Path.GetFullPath(module))!);
        for (; dir != null; dir = dir.Parent)
        {
            if ((dir.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Reparse point in module path.");
            if (!string.Equals(dir.Name, "files", StringComparison.OrdinalIgnoreCase) || dir.Parent is null) continue;
            var root = dir.Parent.FullName;
            var metadata = Path.Combine(root, "workspace.json");
            if (!File.Exists(metadata)) continue;
            var workspace = RepackWorkspace.Read(root);
            var source = workspace.ResolveSource();
            if (source is null) throw new InvalidDataException("Original bundle unavailable; use manual Repack to locate it.");
            return (workspace.Root, source);
        }
        return null;
    }
    private async Task<bool> ConfirmChanges(string message, string title, bool mandatory = false)
    {
        if (!mandatory && preferences.SkipConfirmationDialogs)
        {
            Send(new { type = "repackProgress", message = "Optional confirmation skipped: " + title + " — " + message });
            return true;
        }
        confirmation = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Send(new { type = "confirmOpen", message, title });
        try { return await confirmation.Task; }
        finally { confirmation = null; Send(new { type = "confirmClose" }); }
    }
    private DialogResult ShowTracked(CommonDialog dialog, string name)
    {
        Diagnostics.Write("Dialog opened: " + name);
        try
        {
            var result = dialog.ShowDialog(this);
            Diagnostics.Write("Dialog closed: " + name + " / " + result);
            return result;
        }
        catch (Exception ex) { Diagnostics.Write("Dialog failure: " + name + " / " + ex); throw; }
    }
    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
    private void ToggleMaximize()
    {
        MaximizedBounds = Screen.FromControl(this).WorkingArea;
        WindowState = WindowState == FormWindowState.Maximized ? FormWindowState.Normal : FormWindowState.Maximized;
    }
    protected override CreateParams CreateParams
    {
        get { return BorderlessChrome.RemoveFrame(base.CreateParams); }
    }
    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        BorderlessChrome.Apply(Handle);
    }
    protected override void OnPaintBackground(PaintEventArgs e)
    {
        // The exposed client-area resize strip is the same graphite as the UI.
        e.Graphics.Clear(BackColor);
    }
}
