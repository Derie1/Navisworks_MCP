// =============================================================================
//  Navisworks MCP Bridge — full implementation (89 routes)
// =============================================================================
//  >>> VERSION MARKER: FULL-V2 <<<
//
//  In-process Navisworks plugin that hosts a tiny HTTP server on
//  http://localhost:8765/. The MCP server (server\NavisMcpServer, a separate
//  .NET program the AI client starts) POSTs JSON to it; we marshal each call onto the Navisworks UI thread, hit the
//  API, and return JSON.
//
//  Routes
//  ──────
//  Health/Document  (4)  /health, /document/{info,statistics,tree}
//  File nodes       (2)  /files/{select,color}  sub-models by name
//  Model files      (9)  /model/{files,open,new,append,remove,update,save,
//                                publish,convert}          ModelHandlers.cs
//  Model transform  (3)  /model/transform/{get,set,reset} TransformHandlers.cs
//  View             (5)  /view/{capture,zoom,section-box,section-clear,
//                               section-get}               ViewHandlers.cs
//  Selection        (6)  /selection/{get,select-all,deselect-all,invert,
//                                   from-set,by-name}
//  Sets            (12)  /sets/{list,info,delete,rename,move,items,
//                              folder/create,selection/{create,update},
//                              search/{create,update,run}} SetHandlers.cs
//  Find             (2)  /elements/{find,find-by-name}     SearchHandlers.cs
//  Properties       (4)  /elements/properties, /properties/{names,values}
//                                                          PropertyHandlers.cs
//                        /properties/export                ExportHandlers.cs
//  Overrides/hide   (8)  /elements/{color,transparency,reset-overrides},
//                        /elements/{hide,hide-unselected,isolate,
//                                   unhide-all,unhide-children}
//                                                          VisibilityHandlers.cs
//  Clash           (11)  /clash/{list,create,set-selections,run,results,
//                                delete}, /clash/group/{create,list,delete,
//                                add-clashes,set-status}   ClashGroupHandlers.cs
//  Clash results    (9)  /clash/{summary,auto-group,report},
//                        /clash/group/ungrouped, /clash/compact,
//                        /clash/result/{status,assign,comment,zoom}
//                                                          ClashResultHandlers.cs
//  Viewpoints      (13)  /viewpoints/{list,save,goto,update,delete,current,
//                                     get,camera,rename,move,folder/create,
//                                     comment/{add,edit}}
//                                                          ViewpointHandlers.cs
//
//  Lifecycle
//  ─────────
//  The bridge starts on demand: Navisworks builds the "AI companion" ribbon
//  tab from en-US\MCPBridge.xaml (icons: Images\) without creating the
//  plugin, so nothing listens until someone clicks its "MCP Bridge" button.
//  That first click runs the static constructor, which starts the listener;
//  every click then shows the status (and restarts the listener if down).
//
//  Threading
//  ─────────
//  HttpListener delivers requests on worker threads, but the Navisworks API
//  is single-threaded (UI). Every handler runs through RunOnUi(), which uses
//  the SynchronizationContext captured at plugin load and Send()s synchronously
//  so the HTTP response naturally serializes the result.
//
//  Logs
//  ────
//  %TEMP%\navisworks_mcp_addin.log
// =============================================================================

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Windows.Forms;

using Autodesk.Navisworks.Api;
using Autodesk.Navisworks.Api.Clash;
using Autodesk.Navisworks.Api.Plugins;

using NwColor = Autodesk.Navisworks.Api.Color;
using NavisApp = Autodesk.Navisworks.Api.Application;

namespace NavisworksMcpAddin
{
    // A CommandHandlerPlugin with its own ribbon tab: an AddInPlugin would land
    // on Navisworks' generic "Tool add-ins 1" tab, whose name can't be changed.
    [Plugin("MCPBridge", "ADSK",
            DisplayName = "MCP Bridge",
            ToolTip = "HTTP bridge for the Model Context Protocol server")]
    [RibbonLayout("MCPBridge.xaml")]
    [RibbonTab(TabId, DisplayName = "AI companion")]
    [Command(ButtonId,
             DisplayName = "MCP Bridge",
             ToolTip = "Start the MCP bridge in this Navisworks window, or show its status",
             Icon = "MCPBridge_16.png",
             LargeIcon = "MCPBridge_32.png")]
    [Command(StopButtonId,
             DisplayName = "Stop Bridge",
             ToolTip = "Stop the MCP bridge and free port 8765, e.g. to start it in another Navisworks window",
             Icon = "MCPBridgeStop_16.png",
             LargeIcon = "MCPBridgeStop_32.png")]
    public class MCPBridgePlugin : CommandHandlerPlugin
    {
        // Ids shared with en-US\MCPBridge.xaml
        private const string TabId = "ID_AICompanionTab";
        private const string ButtonId = "ID_MCPBridgeButton";
        private const string StopButtonId = "ID_MCPBridgeStopButton";

        // ── Configuration ───────────────────────────────────────────────────
        private const int Port = 8765;
        private const string Version = "2.5.3";
        private const int Routes = 89;
        private static readonly string LogPath =
            Path.Combine(Path.GetTempPath(), "navisworks_mcp_addin.log");

        // ── State ───────────────────────────────────────────────────────────
        private static HttpListener _listener;
        private static Thread _listenerThread;
        private static SynchronizationContext _uiContext;
        private static readonly object _startLock = new object();
        private static string _startError;

        // ─────────────────────────────────────────────────────────────────────
        //  Plugin lifecycle
        // ─────────────────────────────────────────────────────────────────────

        // Static ctor runs on the UI thread when Navisworks first creates the
        // plugin — on the first click of one of its ribbon buttons. We capture
        // the SynchronizationContext; the MCP Bridge button starts the listener
        // (so a first click on Stop Bridge does not start it).
        static MCPBridgePlugin()
        {
            try
            {
                Log($"Plugin DLL loaded. Version: FULL-V2 (bridge {Version})");
                _uiContext = SynchronizationContext.Current;
                if (_uiContext == null)
                {
                    Log("WARN: SynchronizationContext.Current was null in static ctor.");
                }
            }
            catch (Exception ex)
            {
                Log("Static ctor failed: " + ex);
            }
        }

        public override CommandState CanExecuteCommand(string commandId)
        {
            return new CommandState(true);
        }

        public override bool CanExecuteRibbonTab(string ribbonTabId)
        {
            return true;
        }

        // Manual restart / status check. Capture UI context here too, in case
        // the static ctor missed it.
        public override int ExecuteCommand(string commandId, params string[] parameters)
        {
            try
            {
                if (_uiContext == null)
                {
                    _uiContext = SynchronizationContext.Current
                                 ?? new WindowsFormsSynchronizationContext();
                    Log("Captured UI SynchronizationContext from Execute().");
                }

                if (commandId == StopButtonId)
                {
                    bool wasRunning = StopListener();
                    MessageBox.Show(
                        $"Navisworks MCP Bridge {Version}\r\n\r\n" +
                        (wasRunning
                            ? $"Stopped. Port {Port} is free: the bridge can now be started in another Navisworks window."
                            : "The bridge was not running in this Navisworks window.") +
                        "\r\n\r\nClick MCP Bridge to start it again here.",
                        "Navisworks MCP Bridge",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information);
                    return 0;
                }

                TryStartListener();

                bool listening = _listener != null && _listener.IsListening;
                string status = listening
                    ? $"listening on http://localhost:{Port}/"
                    : "NOT listening" + (_startError != null ? "\r\n\r\n" + _startError : " (see log)");

                MessageBox.Show(
                    $"Navisworks MCP Bridge {Version}\r\n\r\n" +
                    $"Status: {status}\r\n" +
                    $"Routes: {Routes}\r\n" +
                    $"Log:    {LogPath}",
                    "Navisworks MCP Bridge",
                    MessageBoxButtons.OK,
                    listening ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
            }
            catch (Exception ex)
            {
                Log("ExecuteCommand() failed: " + ex);
            }
            return 0;
        }

        // ─────────────────────────────────────────────────────────────────────
        //  HTTP listener
        // ─────────────────────────────────────────────────────────────────────

        private static void TryStartListener()
        {
            lock (_startLock)
            {
                if (_listener != null && _listener.IsListening) return;

                try
                {
                    _listener = new HttpListener();
                    _listener.Prefixes.Add($"http://localhost:{Port}/");
                    _listener.Start();

                    _listenerThread = new Thread(ListenLoop)
                    {
                        IsBackground = true,
                        Name = "MCPBridge-HttpListener"
                    };
                    _listenerThread.Start();

                    Log($"Listener started on http://localhost:{Port}/");
                    _startError = null;
                }
                catch (HttpListenerException ex) when (ex.ErrorCode == 183 || ex.ErrorCode == 32 || ex.ErrorCode == 5)
                {
                    // 183 / 32: the prefix is already registered — another
                    // Navisworks window (or another program) has the port.
                    Log("Listener failed to start: " + ex);
                    _listener = null;
                    _startError = ex.ErrorCode == 5
                        ? $"Access to port {Port} was denied (error 5)."
                        : $"Port {Port} is already in use — the bridge probably runs in another Navisworks window. " +
                          "Click Stop Bridge there (or close that window), then click MCP Bridge here.";
                }
                catch (Exception ex)
                {
                    Log("Listener failed to start: " + ex);
                    _listener = null;
                    _startError = ex.Message;
                }
            }
        }

        // Stops the listener and frees the port. Calls already being handled
        // finish; later ones are refused (connection refused).
        private static bool StopListener()
        {
            lock (_startLock)
            {
                HttpListener l = _listener;
                _listener = null;
                if (l == null) return false;
                bool was = false;
                try { was = l.IsListening; l.Stop(); l.Close(); }
                catch (Exception ex) { Log("Listener stop: " + ex.Message); }
                Log($"Listener stopped (port {Port} freed).");
                return was;
            }
        }

        private static void ListenLoop()
        {
            while (_listener != null && _listener.IsListening)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = _listener.GetContext();
                }
                catch (HttpListenerException) { break; }    // listener stopped
                catch (ObjectDisposedException) { break; }
                catch (Exception ex)
                {
                    Log("GetContext error: " + ex);
                    continue;
                }

                ThreadPool.QueueUserWorkItem(_ => HandleRequest(ctx));
            }
        }

        private static void HandleRequest(HttpListenerContext ctx)
        {
            string path = (ctx.Request.Url?.AbsolutePath ?? "/")
                          .TrimEnd('/')
                          .ToLowerInvariant();
            if (path.Length == 0) path = "/";

            try
            {
                Dictionary<string, object> body = ReadJsonBody(ctx.Request);
                Log($"→ {ctx.Request.HttpMethod} {path}");

                object result = Dispatch(path, body);
                Respond(ctx, 200, result);
            }
            catch (Exception ex)
            {
                Log($"✗ {path}: {ex.GetType().Name}: {ex.Message}");
                try
                {
                    Respond(ctx, 500, new
                    {
                        error = ex.GetType().Name,
                        detail = ex.Message,
                        path
                    });
                }
                catch { /* response already half-written */ }
            }
        }

        // ─────────────────────────────────────────────────────────────────────
        //  Routing
        // ─────────────────────────────────────────────────────────────────────

        private static object Dispatch(string path, Dictionary<string, object> body)
        {
            // Health needs neither UI thread nor active document.
            if (path == "/health")
            {
                // "product" lets the MCP server check that it reached this bridge
                // and not some other program listening on the port. "document"
                // and "pid" tell which Navisworks window answers when several run.
                bool busy = Handlers.ClashRunPending || !RefreshDocumentInfo(1500);
                return new
                {
                    ok = true,
                    product = "Navisworks",
                    version = Version,
                    port = Port,
                    routes = Routes,
                    pid = System.Diagnostics.Process.GetCurrentProcess().Id,
                    document = _docName,
                    documentOpen = _docOpen,
                    uiBusy = busy
                };
            }

            // A run_clash_test without wait is queued on the UI thread; requests
            // that arrive before it ends would run in between (Navisworks pumps
            // messages) and could replace the document under it.
            if (Handlers.ClashRunPending)
            {
                throw new InvalidOperationException(
                    "a clash run started by run_clash_test is still going; wait until health_check shows uiBusy=false");
            }

            // Everything else marshals onto the Navisworks UI thread.
            return RunOnUi(() =>
            {
                switch (path)
                {
                    // Document
                    case "/document/info": return Handlers.DocumentInfo();
                    case "/document/statistics": return Handlers.DocumentStatistics(body);
                    case "/document/tree": return Handlers.DocumentTree(body);

                    // File nodes
                    case "/files/select": return Handlers.FilesSelect(body);
                    case "/files/color": return Handlers.FilesColor(body);

                    // Model files
                    case "/model/files": return Handlers.ModelFiles();
                    case "/model/open": return Handlers.ModelOpen(body);
                    case "/model/new": return Handlers.ModelNew(body);
                    case "/model/append": return Handlers.ModelAppend(body);
                    case "/model/remove": return Handlers.ModelRemove(body);
                    case "/model/update": return Handlers.ModelUpdate();
                    case "/model/save": return Handlers.ModelSave(body);
                    case "/model/publish": return Handlers.ModelPublish(body);
                    case "/model/convert": return Handlers.ModelConvert(body);
                    case "/model/transform/get": return Handlers.ModelTransformGet(body);
                    case "/model/transform/set": return Handlers.ModelTransformSet(body);
                    case "/model/transform/reset": return Handlers.ModelTransformReset(body);

                    // View
                    case "/view/capture": return Handlers.ViewCapture(body);
                    case "/view/zoom": return Handlers.ViewZoom(body);
                    case "/view/section-box": return Handlers.ViewSectionBox(body);
                    case "/view/section-clear": return Handlers.ViewSectionClear();
                    case "/view/section-get": return Handlers.ViewSectionGet();

                    // Selection
                    case "/selection/get": return Handlers.SelectionGet();
                    case "/selection/select-all": return Handlers.SelectionSelectAll();
                    case "/selection/deselect-all": return Handlers.SelectionDeselectAll();
                    case "/selection/invert": return Handlers.SelectionInvert();
                    case "/selection/from-set": return Handlers.SelectionFromSet(body);
                    case "/selection/by-name": return Handlers.SelectionByName(body);

                    // Sets
                    case "/sets/list": return Handlers.SetsList();
                    case "/sets/selection/create": return Handlers.SelectionSetCreate(body);
                    case "/sets/search/create": return Handlers.SearchSetCreate(body);
                    case "/sets/delete": return Handlers.SetDelete(body);
                    case "/sets/folder/create": return Handlers.SetFolderCreate(body);
                    case "/sets/rename": return Handlers.SetRename(body);
                    case "/sets/move": return Handlers.SetMove(body);
                    case "/sets/selection/update": return Handlers.SelectionSetUpdate(body);
                    case "/sets/search/update": return Handlers.SearchSetUpdate(body);
                    case "/sets/info": return Handlers.SetInfo(body);
                    case "/sets/items": return Handlers.SetItems(body);
                    case "/sets/search/run": return Handlers.SearchSetRun(body);

                    // Find / properties
                    case "/elements/find": return Handlers.ElementsFind(body);
                    case "/elements/find-by-name": return Handlers.ElementsFindByName(body);
                    case "/elements/properties": return Handlers.ElementsProperties(body);
                    case "/properties/names": return Handlers.PropertyNames(body);
                    case "/properties/values": return Handlers.PropertyValues(body);
                    case "/properties/export": return Handlers.PropertiesExport(body);

                    // Overrides
                    case "/elements/color": return Handlers.ElementsColor(body);
                    case "/elements/transparency": return Handlers.ElementsTransparency(body);
                    case "/elements/hide": return Handlers.ElementsHide(body);
                    case "/elements/hide-unselected": return Handlers.ElementsHideUnselected(body);
                    case "/elements/isolate": return Handlers.ElementsHideUnselected(body);
                    case "/elements/unhide-all": return Handlers.ElementsUnhideAll();
                    case "/elements/unhide-children": return Handlers.ElementsUnhideChildren(body);
                    case "/elements/reset-overrides": return Handlers.ElementsResetOverrides();

                    // Clash
                    case "/clash/list": return Handlers.ClashList();
                    case "/clash/create": return Handlers.ClashCreate(body);
                    case "/clash/set-selections": return Handlers.ClashSetSelections(body);
                    case "/clash/run": return Handlers.ClashRun(body);
                    case "/clash/results": return Handlers.ClashResults(body);
                    case "/clash/rename": return Handlers.ClashRename(body);
                    case "/clash/delete": return Handlers.ClashDelete(body);
                    case "/clash/group/create": return Handlers.ClashGroupCreate(body);
                    case "/clash/group/list": return Handlers.ClashGroupList(body);
                    case "/clash/group/delete": return Handlers.ClashGroupDelete(body);
                    case "/clash/group/add-clashes": return Handlers.ClashGroupAddClashes(body);
                    case "/clash/group/set-status": return Handlers.ClashGroupSetStatus(body);
                    case "/clash/summary": return Handlers.ClashSummary(body);
                    case "/clash/result/status": return Handlers.ClashResultStatusSet(body);
                    case "/clash/result/assign": return Handlers.ClashResultAssign(body);
                    case "/clash/result/comment": return Handlers.ClashResultComment(body);
                    case "/clash/result/zoom": return Handlers.ClashResultZoom(body);
                    case "/clash/auto-group": return Handlers.ClashAutoGroup(body);
                    case "/clash/group/ungrouped": return Handlers.ClashGroupUngrouped(body);
                    case "/clash/compact": return Handlers.ClashCompact(body);
                    case "/clash/report": return Handlers.ClashReport(body);

                    // Viewpoints
                    case "/viewpoints/list": return Handlers.ViewpointsList();
                    case "/viewpoints/save": return Handlers.ViewpointSave(body);
                    case "/viewpoints/goto": return Handlers.ViewpointGoto(body);
                    case "/viewpoints/delete": return Handlers.ViewpointDelete(body);
                    case "/viewpoints/current": return Handlers.ViewpointCurrent();
                    case "/viewpoints/update": return Handlers.ViewpointUpdate(body);
                    case "/viewpoints/get": return Handlers.ViewpointGet(body);
                    case "/viewpoints/camera": return Handlers.ViewpointCamera(body);
                    case "/viewpoints/folder/create": return Handlers.ViewpointFolderCreate(body);
                    case "/viewpoints/rename": return Handlers.ViewpointRename(body);
                    case "/viewpoints/move": return Handlers.ViewpointMove(body);
                    case "/viewpoints/comment/add": return Handlers.ViewpointCommentAdd(body);
                    case "/viewpoints/comment/edit": return Handlers.ViewpointCommentEdit(body);

                    default:
                        throw new InvalidOperationException($"unknown route: {path}");
                }
            });
        }

        // ─────────────────────────────────────────────────────────────────────
        //  UI-thread marshaling
        // ─────────────────────────────────────────────────────────────────────

        // The open document, read on the UI thread without blocking /health:
        // Post() and wait a little. False = the UI thread is busy (a long
        // call or a dialog); _docName then keeps the last known value.
        private static volatile string _docName;
        private static volatile bool _docOpen;

        private static bool RefreshDocumentInfo(int waitMs)
        {
            if (_uiContext == null) return false;
            var done = new ManualResetEventSlim(false);
            _uiContext.Post(_ =>
            {
                try
                {
                    var d = NavisApp.ActiveDocument;
                    bool open = d != null && !d.IsClear;
                    _docOpen = open;
                    _docName = open ? (string.IsNullOrEmpty(d.FileName) ? "(unsaved)" : d.FileName) : null;
                }
                catch { }
                finally { done.Set(); }
            }, null);
            return done.Wait(waitMs);
        }

        private static T RunOnUi<T>(Func<T> func)
        {
            if (_uiContext == null)
            {
                throw new InvalidOperationException(
                    "UI SynchronizationContext not captured. " +
                    "Click the 'MCP Bridge' ribbon button once to initialize.");
            }

            T result = default;
            Exception captured = null;

            _uiContext.Send(_ =>
            {
                try { result = func(); }
                catch (Exception ex) { captured = ex; }
            }, null);

            if (captured != null)
            {
                throw new Exception(captured.Message, captured);
            }
            return result;
        }

        // ─────────────────────────────────────────────────────────────────────
        //  HTTP I/O helpers
        // ─────────────────────────────────────────────────────────────────────

        private static Dictionary<string, object> ReadJsonBody(HttpListenerRequest req)
        {
            if (!req.HasEntityBody) return new Dictionary<string, object>();

            using (var sr = new StreamReader(req.InputStream, req.ContentEncoding ?? Encoding.UTF8))
            {
                string text = sr.ReadToEnd();
                if (string.IsNullOrWhiteSpace(text)) return new Dictionary<string, object>();
                return Json.ParseObject(text);
            }
        }

        private static void Respond(HttpListenerContext ctx, int statusCode, object payload)
        {
            byte[] data = Encoding.UTF8.GetBytes(Json.Serialize(payload));
            ctx.Response.StatusCode = statusCode;
            ctx.Response.ContentType = "application/json; charset=utf-8";
            ctx.Response.ContentLength64 = data.Length;
            ctx.Response.OutputStream.Write(data, 0, data.Length);
            ctx.Response.OutputStream.Close();
        }

        // ─────────────────────────────────────────────────────────────────────
        //  Logging
        // ─────────────────────────────────────────────────────────────────────

        internal static void Log(string message)
        {
            try
            {
                File.AppendAllText(LogPath, $"[{DateTime.Now:O}] {message}\r\n");
            }
            catch { /* never let a logging error kill the plugin */ }
        }
    }

    // =========================================================================
    //  Route handlers
    // =========================================================================
    //  Each method is invoked on the Navisworks UI thread and may freely call
    //  the Navisworks API. Throw on bad input or missing document; the
    //  dispatcher converts the exception into a 500 JSON response.
    // =========================================================================
    internal static partial class Handlers
    {
        // ════════════════════════════════════════════════════════════════════
        //  DOCUMENT
        // ════════════════════════════════════════════════════════════════════

        public static object DocumentInfo()
        {
            var doc = RequireDocument();

            var models = new List<object>();
            foreach (Model m in doc.Models)
            {
                models.Add(new
                {
                    name = m.RootItem?.DisplayName ?? "",
                    fileName = m.FileName ?? "",
                    sourceFile = m.SourceFileName ?? ""
                });
            }

            return new
            {
                title = doc.Title,
                fileName = doc.FileName,
                units = doc.Units.ToString(),
                isClear = doc.IsClear,
                modelCount = doc.Models.Count,
                models
            };
        }

        // Tree of sub-model files (.nwd/.nwc/.ifc/...). Recurses only into
        // file nodes, never into the geometry beneath them, so it stays fast
        // on large federated models. Returned flat in pre-order with a depth.
        public static object DocumentTree(Dictionary<string, object> body)
        {
            var doc = RequireDocument();
            int maxDepth = GetInt(body, "max_depth", 50);

            var nodes = new List<object>();
            foreach (Model m in doc.Models)
            {
                if (m.RootItem != null) CollectFileNodes(m.RootItem, 0, maxDepth, nodes);
            }

            return new { count = nodes.Count, nodes };
        }

        private static readonly string[] ModelFileExtensions =
        {
            ".nwd", ".nwc", ".nwf", ".ifc", ".rvt", ".dwg", ".dgn", ".fbx"
        };

        private static bool IsFileNode(ModelItem mi)
        {
            if (mi.HasModel) return true;
            if (string.Equals(mi.ClassDisplayName, "File", StringComparison.OrdinalIgnoreCase)) return true;
            string n = mi.DisplayName ?? "";
            return ModelFileExtensions.Any(ext => n.EndsWith(ext, StringComparison.OrdinalIgnoreCase));
        }

        private static void CollectFileNodes(ModelItem item, int depth, int maxDepth, List<object> output)
        {
            int otherChildren = 0;
            var fileChildren = new List<ModelItem>();
            foreach (ModelItem child in item.Children)
            {
                if (IsFileNode(child)) fileChildren.Add(child); else otherChildren++;
            }

            output.Add(new
            {
                depth,
                displayName = item.DisplayName ?? "",
                className = item.ClassDisplayName ?? "",
                sourceFile = item.HasModel ? (item.Model.SourceFileName ?? "") : "",
                fileChildren = fileChildren.Count,
                otherChildren
            });

            if (depth >= maxDepth) return;
            foreach (ModelItem child in fileChildren) CollectFileNodes(child, depth + 1, maxDepth, output);
        }

        // ════════════════════════════════════════════════════════════════════
        //  FILE NODES (sub-models picked by name, without touching geometry)
        // ════════════════════════════════════════════════════════════════════

        public static object FilesSelect(Dictionary<string, object> body)
        {
            var doc = RequireDocument();
            var match = MatchFileNodes(doc, body);

            var selection = new ModelItemCollection();
            if (GetBool(body, "add_to_selection", false)) selection.AddRange(doc.CurrentSelection.SelectedItems);
            selection.AddRange(match.Items);
            doc.CurrentSelection.CopyFrom(selection);

            return new { selected = match.Items.Count, matches = match.Report, notFound = match.NotFound };
        }

        public static object FilesColor(Dictionary<string, object> body)
        {
            var doc = RequireDocument();
            var match = MatchFileNodes(doc, body);

            int r = GetInt(body, "r", 255);
            int g = GetInt(body, "g", 0);
            int b = GetInt(body, "b", 0);
            var color = new NwColor(Clamp01(r / 255.0), Clamp01(g / 255.0), Clamp01(b / 255.0));

            // An override on a file node reaches all of its geometry.
            doc.Models.OverridePermanentColor(match.Items, color);

            return new { colored = match.Items.Count, r, g, b, matches = match.Report, notFound = match.NotFound };
        }

        private sealed class FileNodeMatch
        {
            public ModelItemCollection Items = new ModelItemCollection();
            public List<object> Report = new List<object>();
            public List<string> NotFound = new List<string>();
        }

        // File nodes whose name equals one of `names` (with or without the
        // extension), or contains it when `contains` is true. Walks only the
        // sub-model file tree, like DocumentTree. Fails when nothing matches.
        private static FileNodeMatch MatchFileNodes(Document doc, Dictionary<string, object> body)
        {
            List<string> names = GetStringList(body, "names");
            if (names.Count == 0) throw new ArgumentException("names is required (array of sub-model file names)");
            bool contains = GetBool(body, "contains", false);

            var nodes = new List<KeyValuePair<ModelItem, string>>();
            foreach (Model m in doc.Models)
            {
                if (m.RootItem != null) CollectFileNodePaths(m.RootItem, "", nodes);
            }

            var result = new FileNodeMatch();
            foreach (string name in names)
            {
                int hits = 0;
                foreach (var node in nodes)
                {
                    string n = node.Key.DisplayName ?? "";
                    bool ok = contains
                        ? n.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0
                        : string.Equals(n, name, StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(Path.GetFileNameWithoutExtension(n), name, StringComparison.OrdinalIgnoreCase);
                    if (!ok) continue;
                    hits++;
                    if (!result.Items.Contains(node.Key)) result.Items.Add(node.Key);
                    result.Report.Add(new { name, path = node.Value });
                }
                if (hits == 0) result.NotFound.Add(name);
            }

            if (result.Items.Count == 0)
            {
                throw new InvalidOperationException(
                    "no sub-model file matches: " + string.Join("; ", names) + " (see get_model_tree)");
            }
            return result;
        }

        private static void CollectFileNodePaths(ModelItem item, string parentPath,
                                                 List<KeyValuePair<ModelItem, string>> output)
        {
            string path = parentPath.Length == 0 ? (item.DisplayName ?? "") : parentPath + " / " + item.DisplayName;
            output.Add(new KeyValuePair<ModelItem, string>(item, path));
            foreach (ModelItem child in item.Children)
            {
                if (IsFileNode(child)) CollectFileNodePaths(child, path, output);
            }
        }

        // ════════════════════════════════════════════════════════════════════
        //  SELECTION
        // ════════════════════════════════════════════════════════════════════

        public static object SelectionGet()
        {
            var doc = RequireDocument();
            int limit = 100;

            var selected = doc.CurrentSelection.SelectedItems;
            var sample = selected.Take(limit).Select(it => new
            {
                displayName = it.DisplayName,
                className = it.ClassDisplayName,
                hidden = it.IsHidden
            }).ToList();

            return new
            {
                count = selected.Count,
                sampled = sample.Count,
                items = sample
            };
        }

        // Navisworks' Select All: selects the model roots (which covers
        // everything) instead of collecting every item of the tree.
        public static object SelectionSelectAll()
        {
            var doc = RequireDocument();
            doc.CurrentSelection.SelectAll();
            return new { selected = doc.CurrentSelection.SelectedItems.Count, selectedAre = "model roots" };
        }

        public static object SelectionDeselectAll()
        {
            var doc = RequireDocument();
            doc.CurrentSelection.Clear();
            return new { ok = true };
        }

        public static object SelectionInvert()
        {
            var doc = RequireDocument();

            // Navisworks' own inversion: the smallest set of branches that
            // covers everything not selected, no walk over the whole tree.
            var inverted = new ModelItemCollection(doc.CurrentSelection.SelectedItems);
            inverted.Invert(doc);
            doc.CurrentSelection.CopyFrom(inverted);

            return new { selected = inverted.Count };
        }

        public static object SelectionFromSet(Dictionary<string, object> body)
        {
            var doc = RequireDocument();
            string name = GetString(body, "name", null)
                ?? throw new ArgumentException("name is required");

            ModelItemCollection items = ResolveNamedSet(doc, name);
            doc.CurrentSelection.CopyFrom(items);

            return new { name, selected = items.Count };
        }


        public static object SetItems(Dictionary<string, object> body)
        {
            var doc = RequireDocument();
            string name = GetString(body, "name", null)
                ?? throw new ArgumentException("name is required");

            ModelItemCollection items = ResolveNamedSet(doc, name);

            int limit = GetInt(body, "limit", 100);
            var sample = items.Take(limit).Select(it => new
            {
                displayName = it.DisplayName,
                className = it.ClassDisplayName
            }).ToList();

            return new
            {
                name,
                count = items.Count,
                sampled = sample.Count,
                items = sample
            };
        }

        public static object SearchSetRun(Dictionary<string, object> body)
        {
            var doc = RequireDocument();
            string name = GetString(body, "name", null)
                ?? throw new ArgumentException("name is required");

            SavedItem found = FindSetByName(doc.SelectionSets.RootItem, name)
                ?? throw new InvalidOperationException($"set '{name}' not found");

            if (!(found is SelectionSet ss))
            {
                throw new InvalidOperationException($"'{name}' is not a selection set");
            }
            if (!ss.HasSearch)
            {
                throw new InvalidOperationException(
                    $"'{name}' is an explicit selection set, not a search set");
            }

            ModelItemCollection items = ss.Search.FindAll(doc, false);
            return new { name, matches = items.Count };
        }

        // ════════════════════════════════════════════════════════════════════
        //  FIND / PROPERTIES
        // ════════════════════════════════════════════════════════════════════

        public static object ElementsProperties(Dictionary<string, object> body)
        {
            var doc = RequireDocument();

            // Source: by name (search), or first selected item.
            ModelItem target = null;
            string name = GetString(body, "name", null);
            if (!string.IsNullOrEmpty(name))
            {
                target = FindItemByName(doc, name);
                if (target == null)
                {
                    throw new InvalidOperationException($"item '{name}' not found");
                }
            }
            else
            {
                var sel = doc.CurrentSelection.SelectedItems;
                if (sel.Count == 0)
                {
                    throw new InvalidOperationException(
                        "no item selected and no name provided");
                }
                target = sel.First();
            }

            var categories = new List<object>();
            foreach (PropertyCategory cat in target.PropertyCategories)
            {
                var props = new List<object>();
                foreach (DataProperty p in cat.Properties)
                {
                    props.Add(new { name = p.DisplayName, value = FormatVariant(p.Value) });
                }
                categories.Add(new { name = cat.DisplayName, properties = props });
            }

            return new
            {
                displayName = target.DisplayName,
                className = target.ClassDisplayName,
                categories
            };
        }

        // ════════════════════════════════════════════════════════════════════
        //  OVERRIDES
        // ════════════════════════════════════════════════════════════════════

        public static object ElementsColor(Dictionary<string, object> body)
        {
            var doc = RequireDocument();
            var items = doc.CurrentSelection.SelectedItems;
            if (items.Count == 0)
            {
                throw new InvalidOperationException("nothing is currently selected");
            }

            int r = GetInt(body, "r", 255);
            int g = GetInt(body, "g", 0);
            int b = GetInt(body, "b", 0);

            // Navisworks Color components are 0..1 floats.
            var color = new NwColor(
                Clamp01(r / 255.0),
                Clamp01(g / 255.0),
                Clamp01(b / 255.0));

            doc.Models.OverridePermanentColor(items, color);

            return new { colored = items.Count, r, g, b };
        }

        public static object ElementsTransparency(Dictionary<string, object> body)
        {
            var doc = RequireDocument();
            var items = doc.CurrentSelection.SelectedItems;
            if (items.Count == 0)
            {
                throw new InvalidOperationException("nothing is currently selected");
            }

            double t = Clamp01(GetDouble(body, "transparency", 0.5));
            doc.Models.OverridePermanentTransparency(items, t);

            return new { applied = items.Count, transparency = t };
        }

        // Hide / unhide / isolate: VisibilityHandlers.cs.

        public static object ElementsResetOverrides()
        {
            var doc = RequireDocument();
            doc.Models.ResetAllPermanentMaterials();

            // Also unhide everything for a clean slate.
            doc.Models.ResetAllHidden();

            return new { reset = true };
        }

        // ════════════════════════════════════════════════════════════════════
        //  CLASH
        // ════════════════════════════════════════════════════════════════════

        public static object ClashList()
        {
            var doc = RequireDocument();
            var dc = doc.GetClash();

            var tests = new List<object>();
            foreach (ClashTest t in EnumerateClashTests(dc.TestsData.Value.TestsRoot))
            {
                int resultCount = 0;
                CountClashResults(t, ref resultCount);

                tests.Add(new
                {
                    name = t.DisplayName,
                    type = t.TestType.ToString(),
                    tolerance = t.Tolerance,
                    status = t.Status.ToString(),
                    results = resultCount
                });
            }

            return new { count = tests.Count, tests };
        }

        public static object ClashCreate(Dictionary<string, object> body)
        {
            var doc = RequireDocument();

            string name = GetString(body, "name", "Test " + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            string typeStr = GetString(body, "type", "Hard");
            double tolerance = GetDouble(body, "tolerance", 0.001);
            string setA = GetString(body, "selectionA", null);
            string setB = GetString(body, "selectionB", null);

            DocumentClash dc = doc.GetClash();

            var test = new ClashTest
            {
                DisplayName = name,
                TestType = ParseClashType(typeStr),
                Tolerance = tolerance
            };

            int itemsA = 0, itemsB = 0;
            if (!string.IsNullOrEmpty(setA))
            {
                var items = ResolveNamedSet(doc, setA);
                // Selection has CopyFrom(ModelItemCollection) — confirmed via reflection.
                test.SelectionA.Selection.CopyFrom(items);
                itemsA = items.Count;
            }
            if (!string.IsNullOrEmpty(setB))
            {
                var items = ResolveNamedSet(doc, setB);
                test.SelectionB.Selection.CopyFrom(items);
                itemsB = items.Count;
            }

            // TestsAddCopy needs the root ClashTestFolder (a GroupItem).
            dc.TestsData.TestsAddCopy(dc.TestsData.Value.TestsRoot, test);

            return new
            {
                name = test.DisplayName,
                type = test.TestType.ToString(),
                tolerance = test.Tolerance,
                selectionA = setA,
                selectionB = setB,
                itemsA,
                itemsB
            };
        }

        // Update the A/B selections on an EXISTING clash test by name. Lets you
        // attach sets to tests that were created without them, without having
        // to delete and recreate the test (which loses any results history).
        public static object ClashSetSelections(Dictionary<string, object> body)
        {
            var doc = RequireDocument();

            string name = GetString(body, "name", null)
                ?? throw new ArgumentException("name is required");
            string setA = GetString(body, "selectionA", null);
            string setB = GetString(body, "selectionB", null);

            if (setA == null && setB == null)
            {
                throw new ArgumentException("at least one of selectionA / selectionB is required");
            }

            DocumentClash dc = doc.GetClash();

            // Resolve sets BEFORE the foreach so we don't risk doing API calls
            // that could invalidate the iteration.
            ModelItemCollection itemsA = setA != null ? ResolveNamedSet(doc, setA) : null;
            ModelItemCollection itemsB = setB != null ? ResolveNamedSet(doc, setB) : null;

            // Capture a stable reference; resolve fresh before mutating.
            SavedItemReference targetRef = null;
            foreach (SavedItem si in dc.TestsData.Value.TestsRoot.Children)
            {
                if (si is ClashTest t &&
                    string.Equals(t.DisplayName, name, StringComparison.OrdinalIgnoreCase))
                {
                    targetRef = dc.TestsData.CreateReference(t);
                    break;
                }
            }
            if (targetRef == null)
            {
                throw new InvalidOperationException($"clash test '{name}' not found");
            }

            var fresh = (ClashTest)dc.TestsData.ResolveReference(targetRef);
            if (itemsA != null) fresh.SelectionA.Selection.CopyFrom(itemsA);
            if (itemsB != null) fresh.SelectionB.Selection.CopyFrom(itemsB);

            return new
            {
                name,
                selectionA = setA,
                selectionB = setB,
                itemsA = itemsA?.Count ?? 0,
                itemsB = itemsB?.Count ?? 0
            };
        }

        // Runs (updates) one test, a list of tests, or all tests. Tests are found
        // at any depth (folders too). wait=false (default) queues the run on the
        // UI thread and answers at once: a long run would otherwise outlive the
        // MCP client's request timeout. Follow it with health_check (uiBusy) and
        // get_clash_summary (lastRun).
        // True from a no-wait run_clash_test until that run ends: Dispatch then
        // refuses every route but /health.
        internal static volatile bool ClashRunPending;

        public static object ClashRun(Dictionary<string, object> body)
        {
            var doc = RequireDocument();
            DocumentClash dc = doc.GetClash();
            var names = GetStringList(body, "names");
            string one = GetString(body, "name", null);
            if (!string.IsNullOrEmpty(one)) names.Insert(0, one);
            bool wait = GetBool(body, "wait", false);

            bool all = names.Count == 0;
            var refs = new List<SavedItemReference>();
            var found = new List<string>();
            if (!all)
            {
                var missing = new List<string>();
                foreach (string n in names.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    ClashTest t = FindClashTest(dc, n);
                    if (t == null) { missing.Add(n); continue; }
                    refs.Add(dc.TestsData.CreateReference(t));
                    found.Add(t.DisplayName);
                }
                if (missing.Count > 0)
                {
                    throw new InvalidOperationException("clash test(s) not found: " + string.Join(", ", missing));
                }
            }
            else
            {
                found.AddRange(EnumerateClashTests(dc.TestsData.Value.TestsRoot).Select(t => t.DisplayName));
            }

            // Re-resolve every test just before running it: ClashTest handles
            // taken from Children go stale after the iteration.
            Action run = () =>
            {
                var d = RequireDocument().GetClash();
                if (all) { d.TestsData.TestsRunAllTests(); return; }
                foreach (SavedItemReference r in refs)
                {
                    d.TestsData.TestsRunTest((ClashTest)d.TestsData.ResolveReference(r));
                }
            };

            // This handler already runs on the UI thread, so its current
            // SynchronizationContext queues the run behind this request.
            var ui = SynchronizationContext.Current;
            if (wait || ui == null)
            {
                run();
                return new { ran = found, finished = true };
            }
            ClashRunPending = true;
            ui.Post(_ =>
            {
                try { run(); MCPBridgePlugin.Log($"clash run finished: {found.Count} test(s)"); }
                catch (Exception ex) { MCPBridgePlugin.Log($"✗ clash run: {ex.GetType().Name}: {ex.Message}"); }
                finally { ClashRunPending = false; }
            }, null);
            return new
            {
                ran = found,
                finished = false,
                note = "running in Navisworks; health_check shows uiBusy=false when done, get_clash_summary shows lastRun"
            };
        }

        public static object ClashResults(Dictionary<string, object> body)
        {
            var doc = RequireDocument();
            string name = GetString(body, "name", null)
                ?? throw new ArgumentException("name is required");
            int limit = GetInt(body, "limit", 100);

            DocumentClash dc = doc.GetClash();

            SavedItemReference targetRef = null;
            foreach (SavedItem si in dc.TestsData.Value.TestsRoot.Children)
            {
                if (si is ClashTest t &&
                    string.Equals(t.DisplayName, name, StringComparison.OrdinalIgnoreCase))
                {
                    targetRef = dc.TestsData.CreateReference(t);
                    break;
                }
            }
            if (targetRef == null)
            {
                throw new InvalidOperationException($"clash test '{name}' not found");
            }

            var fresh = (ClashTest)dc.TestsData.ResolveReference(targetRef);
            string status = fresh.Status.ToString();
            var results = new List<object>();
            CollectClashResults(fresh, results);

            return new
            {
                name,
                status,
                count = results.Count,
                sampled = Math.Min(results.Count, limit),
                results = results.Take(limit).ToList()
            };
        }

        public static object ClashDelete(Dictionary<string, object> body)
        {
            var doc = RequireDocument();
            string name = GetString(body, "name", null)
                ?? throw new ArgumentException("name is required");

            DocumentClash dc = doc.GetClash();
            ClashTestFolder root = dc.TestsData.Value.TestsRoot;

            // Find the index, then remove. We deliberately don't recurse into
            // sub-groups here — top-level only — because sub-group deletion
            // needs the actual parent group ref and gets into the same WeakRef
            // territory we're trying to avoid.
            int index = 0;
            foreach (SavedItem si in root.Children)
            {
                if (si is ClashTest t &&
                    string.Equals(t.DisplayName, name, StringComparison.OrdinalIgnoreCase))
                {
                    dc.TestsData.TestsRemoveAt(root, index);
                    return new { name, deleted = true };
                }
                index++;
            }
            throw new InvalidOperationException($"clash test '{name}' not found");
        }

        // ════════════════════════════════════════════════════════════════════
        //  VIEWPOINTS
        // ════════════════════════════════════════════════════════════════════

        // Viewpoints: ViewpointHandlers.cs.

        // ════════════════════════════════════════════════════════════════════
        //  Internal helpers
        // ════════════════════════════════════════════════════════════════════

        private static Document RequireDocument()
        {
            var doc = NavisApp.ActiveDocument;
            if (doc == null || doc.IsClear)
            {
                throw new InvalidOperationException("no active document");
            }
            return doc;
        }

        // Resolve a SelectionSet (explicit or search-based) by name to its current items.
        private static ModelItemCollection ResolveNamedSet(Document doc, string name)
        {
            SavedItem hit = FindSetByName(doc.SelectionSets.RootItem, name);
            if (hit == null)
            {
                throw new InvalidOperationException($"set '{name}' not found");
            }
            if (hit is SelectionSet set)
            {
                if (!set.HasSearch)
                {
                    // Explicit set: items are stored directly.
                    return new ModelItemCollection(set.ExplicitModelItems);
                }
                // Search set: re-evaluate the search.
                return set.Search.FindAll(doc, false);
            }
            throw new InvalidOperationException($"'{name}' is not a selection or search set");
        }

        // A set or folder by its path ("ОВ/Трубы/DN100") or, anywhere in the
        // tree, by its name alone (first match).
        private static SavedItem FindSetByName(GroupItem root, string name)
        {
            if (root == null || string.IsNullOrWhiteSpace(name)) return null;
            if (name.Contains("/"))
            {
                SavedItem byPath = FindSavedItemByPath(root, name);
                if (byPath != null) return byPath;
            }
            return FindSavedItemByDisplayName(root, name.Trim());
        }

        private static SavedItem FindSavedItemByDisplayName(GroupItem root, string name)
        {
            foreach (SavedItem si in root.Children)
            {
                if (string.Equals(si.DisplayName, name, StringComparison.OrdinalIgnoreCase))
                {
                    return si;
                }
                if (si is GroupItem g)
                {
                    SavedItem hit = FindSavedItemByDisplayName(g, name);
                    if (hit != null) return hit;
                }
            }
            return null;
        }

        // ── Clash helpers ───────────────────────────────────────────────────

        // Walk every ClashTest under a group recursively (groups can nest
        // in modern Navisworks Clash Detective).
        private static IEnumerable<ClashTest> EnumerateClashTests(GroupItem root)
        {
            if (root == null) yield break;
            foreach (SavedItem si in root.Children)
            {
                if (si is ClashTest t) yield return t;
                else if (si is GroupItem g)
                {
                    foreach (ClashTest nested in EnumerateClashTests(g))
                        yield return nested;
                }
            }
        }

        private static ClashTest FindClashTest(DocumentClash dc, string name)
        {
            foreach (ClashTest t in EnumerateClashTests(dc.TestsData.Value.TestsRoot))
            {
                if (string.Equals(t.DisplayName, name, StringComparison.OrdinalIgnoreCase))
                    return t;
            }
            return null;
        }

        // Find a test plus its immediate parent + index within that parent.
        // Needed for TestsRemoveAt(GroupItem parent, int index) in 2027.
        private static bool TryFindClashTestLocation(
            GroupItem parent, string name,
            out GroupItem foundParent, out int foundIndex)
        {
            int i = 0;
            foreach (SavedItem si in parent.Children)
            {
                if (si is ClashTest t &&
                    string.Equals(t.DisplayName, name, StringComparison.OrdinalIgnoreCase))
                {
                    foundParent = parent;
                    foundIndex = i;
                    return true;
                }
                if (si is GroupItem g &&
                    TryFindClashTestLocation(g, name, out foundParent, out foundIndex))
                {
                    return true;
                }
                i++;
            }
            foundParent = null;
            foundIndex = -1;
            return false;
        }

        private static void CountClashResults(SavedItem item, ref int count)
        {
            if (item is ClashResult) count++;
            else if (item is GroupItem g)
            {
                foreach (SavedItem c in g.Children) CountClashResults(c, ref count);
            }
        }

        private static void CollectClashResults(SavedItem item, List<object> output)
        {
            if (item is ClashResult r) output.Add(DescribeClashResult(r, null));
            else if (item is GroupItem g) WalkResults(g, null, (cr, grp) => output.Add(DescribeClashResult(cr, grp)));
        }

        private static ClashTestType ParseClashType(string s)
        {
            if (string.IsNullOrEmpty(s)) return ClashTestType.Hard;
            switch (s.Trim().ToLowerInvariant())
            {
                case "hard": return ClashTestType.Hard;
                case "clearance": return ClashTestType.Clearance;
                case "duplicate": return ClashTestType.Duplicate;
                default:
                    throw new ArgumentException(
                        $"unknown clash type '{s}'. Use Hard, Clearance, or Duplicate.");
            }
        }

        // ── JSON convenience accessors ──────────────────────────────────────
        //  Body comes from the hand-rolled JSON parser as Dictionary<string, object>
        //  with values being string, double, bool, null, List<object>, or nested dict.

        private static string GetString(Dictionary<string, object> body, string key, string @default)
        {
            if (body == null || !body.TryGetValue(key, out object v) || v == null) return @default;
            return v.ToString();
        }

        private static int GetInt(Dictionary<string, object> body, string key, int @default)
        {
            if (body == null || !body.TryGetValue(key, out object v) || v == null) return @default;
            if (v is double d) return (int)d;
            if (v is long l) return (int)l;
            if (v is int i) return i;
            if (int.TryParse(v.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int j)) return j;
            return @default;
        }

        private static double GetDouble(Dictionary<string, object> body, string key, double @default)
        {
            if (body == null || !body.TryGetValue(key, out object v) || v == null) return @default;
            if (v is double d) return d;
            if (v is long l) return (double)l;
            if (v is int i) return (double)i;
            if (double.TryParse(v.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double e)) return e;
            return @default;
        }

        private static bool GetBool(Dictionary<string, object> body, string key, bool @default)
        {
            if (body == null || !body.TryGetValue(key, out object v) || v == null) return @default;
            if (v is bool b) return b;
            if (bool.TryParse(v.ToString(), out bool r)) return r;
            return @default;
        }

        private static double Clamp01(double x)
        {
            if (x < 0) return 0;
            if (x > 1) return 1;
            return x;
        }
    }

    // =========================================================================
    //  Json — hand-rolled serialization / parsing
    // =========================================================================
    //  We deliberately avoid System.Text.Json (and Newtonsoft) so the plugin
    //  has zero NuGet dependencies. Anything Navisworks happens to load in-
    //  process therefore can't conflict with us. The parser handles top-level
    //  objects with string/number/bool/null/array/object values — enough for
    //  the request bodies our routes accept. The serializer reflects over
    //  anonymous types (which is what every handler returns) plus handles
    //  primitives, dictionaries, and any IEnumerable.
    // =========================================================================
    internal static class Json
    {
        // ── Serialize ───────────────────────────────────────────────────────

        public static string Serialize(object value)
        {
            var sb = new StringBuilder();
            WriteValue(sb, value);
            return sb.ToString();
        }

        private static void WriteValue(StringBuilder sb, object v)
        {
            if (v == null) { sb.Append("null"); return; }

            switch (v)
            {
                case string s: WriteString(sb, s); return;
                case bool b: sb.Append(b ? "true" : "false"); return;
                case int i: sb.Append(i.ToString(CultureInfo.InvariantCulture)); return;
                case long l: sb.Append(l.ToString(CultureInfo.InvariantCulture)); return;
                case double d: sb.Append(FormatDouble(d)); return;
                case float f: sb.Append(FormatDouble(f)); return;
                case decimal m: sb.Append(m.ToString(CultureInfo.InvariantCulture)); return;
                case Enum e: WriteString(sb, e.ToString()); return;
            }

            // Generic dictionary (e.g. Dictionary<string, object>)
            if (v is System.Collections.IDictionary dict)
            {
                WriteDict(sb, dict);
                return;
            }
            // Any IEnumerable (List<>, arrays, IEnumerable<>, etc.)
            if (v is System.Collections.IEnumerable seq)
            {
                WriteSeq(sb, seq);
                return;
            }
            // Anonymous types and POCOs: reflect over public properties.
            WriteObject(sb, v);
        }

        private static string FormatDouble(double d)
        {
            // R round-trips, but emits "Infinity"/"NaN" which aren't valid JSON.
            // Replace those with null-ish values to keep responses parseable.
            if (double.IsNaN(d) || double.IsInfinity(d)) return "null";
            string s = d.ToString("R", CultureInfo.InvariantCulture);
            // ensure decimal point so 1 vs 1.0 distinction is preserved... actually
            // JSON doesn't care, leave as-is.
            return s;
        }

        private static void WriteString(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.AppendFormat(CultureInfo.InvariantCulture, "\\u{0:x4}", (int)c);
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }

        private static void WriteDict(StringBuilder sb, System.Collections.IDictionary dict)
        {
            sb.Append('{');
            bool first = true;
            foreach (System.Collections.DictionaryEntry kv in dict)
            {
                if (kv.Value == null) continue;       // mimic ignore-null behavior
                if (!first) sb.Append(',');
                first = false;
                WriteString(sb, kv.Key?.ToString() ?? "");
                sb.Append(':');
                WriteValue(sb, kv.Value);
            }
            sb.Append('}');
        }

        private static void WriteSeq(StringBuilder sb, System.Collections.IEnumerable seq)
        {
            sb.Append('[');
            bool first = true;
            foreach (object item in seq)
            {
                if (!first) sb.Append(',');
                first = false;
                WriteValue(sb, item);
            }
            sb.Append(']');
        }

        private static void WriteObject(StringBuilder sb, object obj)
        {
            sb.Append('{');
            bool first = true;
            var props = obj.GetType().GetProperties(
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
            foreach (var p in props)
            {
                object val;
                try { val = p.GetValue(obj); }
                catch { continue; }
                if (val == null) continue;            // mimic ignore-null behavior

                if (!first) sb.Append(',');
                first = false;
                WriteString(sb, p.Name);
                sb.Append(':');
                WriteValue(sb, val);
            }
            sb.Append('}');
        }

        // ── Parse ───────────────────────────────────────────────────────────

        public static Dictionary<string, object> ParseObject(string text)
        {
            int i = 0;
            object root = ReadValue(text, ref i);
            return root as Dictionary<string, object> ?? new Dictionary<string, object>();
        }

        private static object ReadValue(string s, ref int i)
        {
            SkipWs(s, ref i);
            if (i >= s.Length) return null;

            char c = s[i];
            if (c == '{') return ReadObj(s, ref i);
            if (c == '[') return ReadArr(s, ref i);
            if (c == '"') return ReadStr(s, ref i);
            if (c == 't' || c == 'f') return ReadBool(s, ref i);
            if (c == 'n') { i = Math.Min(i + 4, s.Length); return null; }
            return ReadNum(s, ref i);
        }

        private static Dictionary<string, object> ReadObj(string s, ref int i)
        {
            var d = new Dictionary<string, object>();
            i++; // skip '{'
            SkipWs(s, ref i);
            if (i < s.Length && s[i] == '}') { i++; return d; }

            while (i < s.Length)
            {
                SkipWs(s, ref i);
                if (i >= s.Length || s[i] != '"') break;
                string key = ReadStr(s, ref i);
                SkipWs(s, ref i);
                if (i < s.Length && s[i] == ':') i++;
                object val = ReadValue(s, ref i);
                d[key] = val;
                SkipWs(s, ref i);
                if (i < s.Length && s[i] == ',') { i++; continue; }
                if (i < s.Length && s[i] == '}') { i++; break; }
                break;
            }
            return d;
        }

        private static List<object> ReadArr(string s, ref int i)
        {
            var list = new List<object>();
            i++; // skip '['
            SkipWs(s, ref i);
            if (i < s.Length && s[i] == ']') { i++; return list; }

            while (i < s.Length)
            {
                list.Add(ReadValue(s, ref i));
                SkipWs(s, ref i);
                if (i < s.Length && s[i] == ',') { i++; continue; }
                if (i < s.Length && s[i] == ']') { i++; break; }
                break;
            }
            return list;
        }

        private static string ReadStr(string s, ref int i)
        {
            var sb = new StringBuilder();
            i++; // opening "
            while (i < s.Length && s[i] != '"')
            {
                if (s[i] == '\\' && i + 1 < s.Length)
                {
                    char esc = s[i + 1];
                    switch (esc)
                    {
                        case '"': sb.Append('"'); i += 2; break;
                        case '\\': sb.Append('\\'); i += 2; break;
                        case '/': sb.Append('/'); i += 2; break;
                        case 'b': sb.Append('\b'); i += 2; break;
                        case 'f': sb.Append('\f'); i += 2; break;
                        case 'n': sb.Append('\n'); i += 2; break;
                        case 'r': sb.Append('\r'); i += 2; break;
                        case 't': sb.Append('\t'); i += 2; break;
                        case 'u':
                            if (i + 5 < s.Length)
                            {
                                int code = Convert.ToInt32(s.Substring(i + 2, 4), 16);
                                sb.Append((char)code);
                                i += 6;
                            }
                            else { i += 2; }
                            break;
                        default: sb.Append(esc); i += 2; break;
                    }
                }
                else
                {
                    sb.Append(s[i++]);
                }
            }
            if (i < s.Length) i++; // closing "
            return sb.ToString();
        }

        private static bool ReadBool(string s, ref int i)
        {
            if (s[i] == 't') { i = Math.Min(i + 4, s.Length); return true; }
            i = Math.Min(i + 5, s.Length); return false;
        }

        private static object ReadNum(string s, ref int i)
        {
            int start = i;
            while (i < s.Length && (char.IsDigit(s[i]) || "+-.eE".IndexOf(s[i]) >= 0)) i++;
            string token = s.Substring(start, i - start);
            if (double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
                return d;
            return 0.0;
        }

        private static void SkipWs(string s, ref int i)
        {
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        }
    }
}
