using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Autodesk.Navisworks.Api;
using Autodesk.Navisworks.Api.Plugins;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using NavisworksMcp.Core;
using NwApplication = Autodesk.Navisworks.Api.Application;

namespace NavisworksMcp.AddIn
{
    /// <summary>Starts the bridge with Navisworks and stops it on exit.</summary>
    [Plugin("NavisworksMcp.Bridge", "NMCP", DisplayName = "Navisworks MCP bridge")]
    public class BridgePlugin : EventWatcherPlugin
    {
        public override void OnLoaded() => BridgeHost.Start();
        public override void OnUnloading() => BridgeHost.Stop();
    }

    /// <summary>Ribbon button that reports the bridge state. Starting is idempotent.</summary>
    [Plugin("NavisworksMcp.Status", "NMCP", DisplayName = "MCP status", ToolTip = "Show the state of the Navisworks MCP bridge")]
    [AddInPlugin(AddInLocation.AddIn)]
    public class StatusPlugin : AddInPlugin
    {
        public override int Execute(params string[] parameters)
        {
            BridgeHost.Start();
            if (!NwApplication.IsAutomated)
                MessageBox.Show("Bridge listening on pipe " + BridgeHost.PipeName + ".", "Navisworks MCP");
            return 0;
        }
    }

    public static class BridgeHost
    {
        private static UiDispatcher _ui;
        private static PipeListener _listener;
        public static string PipeName => BridgeProtocol.PipeNameFor(Process.GetCurrentProcess().Id);

        public static void Start()
        {
            if (_listener != null) return;
            _ui = new UiDispatcher();
            _listener = new PipeListener(PipeName, new Router(_ui));
        }

        public static void Stop()
        {
            _listener?.Dispose(); _listener = null;
            _ui?.Dispose(); _ui = null;
        }
    }

    /// <summary>
    /// Runs work on the Navisworks main thread, one item per message-loop turn, so the UI can breathe between
    /// requests. Nothing starts while Navisworks is showing a modal dialog or running its own operation.
    /// </summary>
    public sealed class UiDispatcher : IDisposable
    {
        private const int MaxBlockedMs = 20000;

        private sealed class Work
        {
            public string Name; public Func<object> Run; public Func<bool> Wanted;
            public Stopwatch Waiting = Stopwatch.StartNew();
            public TaskCompletionSource<object> Done = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private readonly Control _control = new Control();
        private readonly System.Windows.Forms.Timer _retry = new System.Windows.Forms.Timer { Interval = 150 };
        private readonly Queue<Work> _queue = new Queue<Work>();
        private int _progressDepth;
        private bool _executing;
        private volatile string _current;

        public UiDispatcher()
        {
            _ = _control.Handle; // binds the control to the main thread
            _retry.Tick += (s, e) => { _retry.Stop(); Pump(); };
            NwApplication.ProgressBeginning += OnProgressBegin;
            NwApplication.ProgressEnded += OnProgressEnd;
        }

        /// <summary>Name of the request now running on the main thread, or null. Safe from any thread.</summary>
        public string Current => _current;
        public int Queued { get { lock (_queue) return _queue.Count; } }

        private void OnProgressBegin(object s, ProgressBeginningEventArgs e) => _progressDepth++;
        private void OnProgressEnd(object s, ProgressEndedEventArgs e) => _progressDepth = Math.Max(0, _progressDepth - 1);

        public Task<object> Run(string name, Func<object> run, Func<bool> stillWanted)
        {
            var work = new Work { Name = name, Run = run, Wanted = stillWanted };
            lock (_queue) _queue.Enqueue(work);
            _control.BeginInvoke((Action)Pump);
            return work.Done.Task;
        }

        private string BlockedBy()
        {
            if (_progressDepth > 0) return "Navisworks is running another operation";
            var window = NwApplication.Gui?.MainWindow;
            if (window != null && window.Handle != IntPtr.Zero && !IsWindowEnabled(window.Handle)) return "a dialog is open in Navisworks";
            return null;
        }

        private void Pump()
        {
            if (_executing) return; // Navisworks pumps messages during long calls; the running item re-pumps when done
            Work work;
            lock (_queue)
            {
                if (_queue.Count == 0) return;
                work = _queue.Peek();
                string blocked = BlockedBy();
                if (blocked != null && work.Waiting.ElapsedMilliseconds < MaxBlockedMs) { _retry.Start(); return; }
                _queue.Dequeue();
                if (blocked != null)
                {
                    work.Done.SetException(new BridgeException(ErrorCodes.Busy, "Not started: " + blocked + ". Finish or close it, then try again."));
                    work = null;
                }
            }
            if (work != null) Execute(work);
            if (Queued > 0) _control.BeginInvoke((Action)Pump);
        }

        private void Execute(Work work)
        {
            if (!work.Wanted()) { work.Done.SetCanceled(); return; }
            _executing = true; _current = work.Name;
            try { work.Done.SetResult(work.Run()); }
            catch (Exception e) { work.Done.SetException(e); }
            finally { _executing = false; _current = null; }
        }

        public void Dispose()
        {
            NwApplication.ProgressBeginning -= OnProgressBegin;
            NwApplication.ProgressEnded -= OnProgressEnd;
            _retry.Dispose();
            _control.Dispose();
        }

        [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr window);
    }

    /// <summary>Named-pipe endpoint that only the current Windows user can open.</summary>
    public sealed class PipeListener : IDisposable
    {
        private const int Instances = 4;
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();
        private readonly string _name;
        private readonly Router _router;

        public PipeListener(string name, Router router)
        {
            _name = name; _router = router;
            for (int i = 0; i < Instances; i++) Task.Run(Listen);
        }

        private NamedPipeServerStream Create()
        {
            var security = new PipeSecurity();
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
            security.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User, PipeAccessRights.FullControl, AccessControlType.Allow));
            return new NamedPipeServerStream(_name, PipeDirection.InOut, Instances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 65536, 65536, security);
        }

        private async Task Listen()
        {
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    using (var pipe = Create())
                    {
                        await pipe.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false);
                        var utf8 = new UTF8Encoding(false);
                        var reader = new StreamReader(pipe, utf8, false, 65536, true);
                        var writer = new StreamWriter(pipe, utf8, 65536, true) { AutoFlush = false };
                        string line = await reader.ReadLineAsync().ConfigureAwait(false);
                        if (line == null) continue;
                        string reply = await _router.Handle(line, () => IsOpen(pipe)).ConfigureAwait(false);
                        await writer.WriteAsync(reply + "\n").ConfigureAwait(false);
                        await writer.FlushAsync().ConfigureAwait(false);
                        pipe.WaitForPipeDrain();
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception e)
                {
                    // A client that went away must not take the listener down.
                    Trace.TraceWarning("navisworks-mcp pipe: " + e.Message);
                    await Task.Delay(200).ConfigureAwait(false);
                }
            }
        }

        private static bool IsOpen(NamedPipeServerStream pipe)
        {
            try { return PeekNamedPipe(pipe.SafePipeHandle, IntPtr.Zero, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero); }
            catch (ObjectDisposedException) { return false; }
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool PeekNamedPipe(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, IntPtr buffer, int size, IntPtr read, IntPtr available, IntPtr left);

        public void Dispose() => _stop.Cancel();
    }

    /// <summary>Maps method names to handlers and turns every outcome into a response line.</summary>
    public sealed class Router
    {
        public static readonly JsonSerializerSettings Json = new JsonSerializerSettings
        {
            ContractResolver = new DefaultContractResolver { NamingStrategy = new CamelCaseNamingStrategy(false, false) },
            NullValueHandling = NullValueHandling.Ignore,
            DateTimeZoneHandling = DateTimeZoneHandling.Local
        };

        private readonly UiDispatcher _ui;
        private readonly object _hello;
        private readonly Dictionary<string, Func<Document, Args, object>> _handlers = new Dictionary<string, Func<Document, Args, object>>();

        public Router(UiDispatcher ui)
        {
            _ui = ui;
            var v = NwApplication.Version;
            _hello = new
            {
                protocol = BridgeProtocol.Version,
                processId = Process.GetCurrentProcess().Id,
                product = v.RuntimeProductName,
                release = BridgeProtocol.ReleaseYear(v.ApiMajor),
                runtime = v.Runtime,
                apiVersion = v.ApiMajor + "." + v.ApiMinor,
                addInVersion = typeof(Router).Assembly.GetName().Version.ToString(3)
            };
            DocumentHandlers.Register(_handlers);
            SetHandlers.Register(_handlers);
            ClashTestHandlers.Register(_handlers);
            ClashResultHandlers.Register(_handlers);
            ViewpointHandlers.Register(_handlers);
        }

        public async Task<string> Handle(string line, Func<bool> clientConnected)
        {
            JToken id = null;
            try
            {
                var request = JObject.Parse(line);
                id = request["id"];
                string method = (string)request["method"] ?? "";
                object result;
                if (method == "bridge.hello")
                    // Answered off the main thread, so it works while Navisworks is busy.
                    result = new { info = _hello, running = _ui.Current, queued = _ui.Queued, methods = _handlers.Keys.OrderBy(k => k) };
                else if (_handlers.TryGetValue(method, out var handler))
                {
                    var args = new Args((JObject)request["params"] ?? new JObject());
                    // Serialise on the main thread too: results may still reference live API objects.
                    result = await _ui.Run(method, () => JToken.FromObject(handler(NwApplication.ActiveDocument, args) ?? new { }, JsonSerializer.Create(Json)), clientConnected).ConfigureAwait(false);
                }
                else throw new BridgeException(ErrorCodes.Unsupported, "This add-in has no method '" + method + "'. The add-in and MCP server versions may differ.");
                return JsonConvert.SerializeObject(new { id, ok = true, result }, Json);
            }
            catch (Exception e)
            {
                var known = e as BridgeException;
                return JsonConvert.SerializeObject(new
                {
                    id, ok = false,
                    error = new { code = known?.Code ?? (e is JsonException ? ErrorCodes.InvalidArgument : ErrorCodes.ApiError), message = known?.Message ?? e.GetType().Name + ": " + e.Message }
                }, Json);
            }
        }
    }
}
