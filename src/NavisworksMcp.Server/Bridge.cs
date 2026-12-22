using System.Collections.Concurrent;
using System.ComponentModel;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using ModelContextProtocol;
using NavisworksMcp.Core;

namespace NavisworksMcp.Server;

public static class Json
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    public static JsonElement Element(object value) => JsonSerializer.SerializeToElement(value, Options);
}

/// <summary>Structured output shared by every tool.</summary>
public record ToolResult(
    [property: Description("True when Navisworks itself confirmed this outcome. False for local results such as previews and files.")] bool ConfirmedByNavisworks,
    [property: Description("The tool's data.")] JsonElement Data);

/// <summary>Talks to the add-in inside a running Navisworks over a per-user named pipe.</summary>
public class BridgeClient
{
    private int? _selected;

    public virtual IReadOnlyList<int> FindInstances() =>
        Directory.GetFiles(@"\\.\pipe\").Select(Path.GetFileName)
            .Select(n => BridgeProtocol.TryParsePipeName(n!, out int pid) ? pid : 0).Where(p => p != 0).Distinct().Order().ToList();

    public void Select(int processId)
    {
        if (!FindInstances().Contains(processId))
            throw new BridgeException(ErrorCodes.NotFound, $"No Navisworks with the add-in is running as process {processId}.");
        _selected = processId;
    }

    public int Target()
    {
        var found = FindInstances();
        if (_selected is { } chosen && found.Contains(chosen)) return chosen;
        if (_selected != null && found.Count > 0)
        {
            int lost = _selected.Value; _selected = null;
            throw new BridgeException(ErrorCodes.NotConnected, $"The Navisworks process {lost} has closed. Choose another with connect_navisworks: {string.Join(", ", found)}.");
        }
        return found.Count switch
        {
            1 => found[0],
            0 => throw new BridgeException(ErrorCodes.NotConnected, "No running Navisworks has the navisworks-mcp add-in loaded. Start Navisworks, or restart it if the add-in was just installed. get_connection_status gives details."),
            _ => throw new BridgeException(ErrorCodes.Ambiguous, $"Several Navisworks instances are running ({string.Join(", ", found)}). Ask the user which to use, then call connect_navisworks.")
        };
    }

    public virtual async Task<JsonElement> Call(string method, object? parameters = null, TimeSpan? timeout = null, CancellationToken cancel = default, int? processId = null)
    {
        int pid = processId ?? Target();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        var allowed = timeout ?? TimeSpan.FromMinutes(5);
        limit.CancelAfter(allowed);
        bool sent = false;
        string? line;
        try
        {
            await using var pipe = new NamedPipeClientStream(".", BridgeProtocol.PipeNameFor(pid), PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(5000, limit.Token);
            var request = JsonSerializer.SerializeToUtf8Bytes(new { id = Guid.NewGuid().ToString("N"), method, @params = parameters ?? new { } }, Json.Options);
            sent = true;
            await pipe.WriteAsync(request, limit.Token);
            await pipe.WriteAsync("\n"u8.ToArray(), limit.Token);
            await pipe.FlushAsync(limit.Token);
            using var reader = new StreamReader(pipe, new UTF8Encoding(false));
            line = await reader.ReadLineAsync(limit.Token);
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            throw new BridgeException(ErrorCodes.Timeout, $"Navisworks did not answer '{method}' within {allowed.TotalSeconds:0} seconds. It may still be working, so the outcome is unknown. Check the model before repeating.");
        }
        catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException)
        {
            throw new BridgeException(sent ? ErrorCodes.Timeout : ErrorCodes.NotConnected, sent
                ? $"The connection to Navisworks was lost during '{method}'. The outcome is unknown; check the model before repeating."
                : $"Could not connect to Navisworks process {pid}: {e.Message}", e);
        }
        if (line == null) throw new BridgeException(ErrorCodes.Timeout, $"Navisworks closed the connection during '{method}'. The outcome is unknown; check the model before repeating.");
        using var reply = JsonDocument.Parse(line);
        if (reply.RootElement.GetProperty("ok").GetBoolean()) return reply.RootElement.GetProperty("result").Clone();
        var error = reply.RootElement.GetProperty("error");
        throw new BridgeException(error.GetProperty("code").GetString()!, error.GetProperty("message").GetString()!);
    }

    /// <summary>Calls the add-in and shapes the reply, or the failure, for the MCP client.</summary>
    public Task<ToolResult> Tool(string method, object? parameters, CancellationToken cancel, TimeSpan? timeout = null) =>
        Guard(async () => new ToolResult(true, await Call(method, parameters, timeout, cancel)));

    /// <summary>MCP clients only see the text of McpException, so expected failures are converted to it.</summary>
    public static async Task<ToolResult> Guard(Func<Task<ToolResult>> run)
    {
        try { return await run(); }
        catch (BridgeException e) { throw new McpException($"{e.Code}: {e.Message}"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new McpException($"file_error: {e.Message}"); }
    }
}

/// <summary>Clash runs that outlive one tool call. Each test is its own request, so Navisworks stays usable in between.</summary>
public class JobStore(BridgeClient bridge)
{
    public class Job
    {
        public string Id { get; } = Guid.NewGuid().ToString("N")[..8];
        public string State { get; internal set; } = "running";
        public required IReadOnlyList<string> Tests { get; init; }
        public string? Current { get; internal set; }
        public ConcurrentQueue<JsonElement> Completed { get; } = new();
        public ConcurrentQueue<object> Failed { get; } = new();
        internal CancellationTokenSource Cancel { get; } = new();
        internal Task Work = Task.CompletedTask;
    }

    private readonly ConcurrentDictionary<string, Job> _jobs = new();

    public Job Start(IReadOnlyList<(string Guid, string Name)> tests, int processId)
    {
        var job = new Job { Tests = tests.Select(t => t.Name).ToList() };
        _jobs[job.Id] = job;
        job.Work = Task.Run(async () =>
        {
            foreach (var test in tests)
            {
                if (job.Cancel.IsCancellationRequested) break;
                job.Current = test.Name;
                try { job.Completed.Enqueue(await bridge.Call("clash.run", new { test = test.Guid }, TimeSpan.FromHours(2), CancellationToken.None, processId)); }
                catch (BridgeException e)
                {
                    job.Failed.Enqueue(new { test = test.Name, code = e.Code, message = e.Message });
                    if (e.Code is ErrorCodes.NotConnected or ErrorCodes.Timeout) break; // the rest would fail the same way
                }
                catch (Exception e) { job.Failed.Enqueue(new { test = test.Name, code = "internal_error", message = e.Message }); }
            }
            job.Current = null;
            job.State = job.Cancel.IsCancellationRequested ? "cancelled" : job.Failed.IsEmpty ? "completed" : "completed_with_failures";
        });
        return job;
    }

    public Job Find(string id) => _jobs.TryGetValue(id, out var job) ? job : throw new BridgeException(ErrorCodes.NotFound, $"No job '{id}'. Jobs are kept only while this MCP server runs.");

    public static async Task<object> Wait(Job job, int seconds, CancellationToken cancel)
    {
        await Task.WhenAny(job.Work, Task.Delay(TimeSpan.FromSeconds(Math.Clamp(seconds, 0, 50)), cancel));
        cancel.ThrowIfCancellationRequested();
        int done = job.Completed.Count + job.Failed.Count;
        return new
        {
            jobId = job.Id, state = job.State, testsTotal = job.Tests.Count, testsFinished = done, running = job.Current,
            completed = job.Completed.ToArray(), failed = job.Failed.ToArray(),
            notRun = job.State == "running" ? null : job.Tests.Skip(done).ToArray(),
            next = job.State == "running" ? "Still running. Call get_clash_run with this jobId." : null
        };
    }
}

/// <summary>Holds previewed plans so that exactly what the user approved is what gets created.</summary>
public class PlanStore
{
    private readonly ConcurrentDictionary<string, List<PlannedTest>> _plans = new();
    public string Add(List<PlannedTest> plan) { string id = Guid.NewGuid().ToString("N")[..8]; _plans[id] = plan; return id; }
    public List<PlannedTest> Take(string id) => _plans.TryRemove(id, out var p) ? p : throw new BridgeException(ErrorCodes.NotFound, $"No open plan '{id}'. It may already have been used; make a new preview.");
}

/// <summary>Checks set references against the open document using the same rules as the add-in.</summary>
public class SetIndex
{
    private readonly List<(string Path, string Name, string Guid)> _sets;
    public SetIndex(IEnumerable<(string Path, string Guid)> sets) => _sets = sets.Select(s => (s.Path, s.Path[(s.Path.LastIndexOf('/') + 1)..], s.Guid)).ToList();

    public static async Task<SetIndex> Load(BridgeClient bridge, CancellationToken cancel)
    {
        var list = await bridge.Call("sets.list", null, null, cancel);
        return new SetIndex(list.GetProperty("sets").EnumerateArray().Select(s => (s.GetProperty("path").GetString()!, s.GetProperty("guid").GetString()!)));
    }

    public string? Problem(string reference)
    {
        bool Same(string a) => string.Equals(a, reference, StringComparison.OrdinalIgnoreCase);
        if (_sets.Any(s => Same(s.Guid) || Same(s.Path))) return null;
        return _sets.Count(s => Same(s.Name)) switch
        {
            1 => null,
            0 => $"There is no selection or search set '{reference}'.",
            _ => $"Several sets are named '{reference}'. Use the full folder path."
        };
    }
}
