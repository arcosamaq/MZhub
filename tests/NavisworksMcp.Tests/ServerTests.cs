using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using NavisworksMcp.Core;
using Xunit;

namespace NavisworksMcp.Tests;

/// <summary>The real server executable, driven over STDIO like Claude does.</summary>
public sealed class ServerProcess : IAsyncDisposable
{
    public McpClient Client { get; private init; } = null!;
    public static async Task<ServerProcess> Start(int connectTo)
    {
        var client = await McpClient.CreateAsync(new StdioClientTransport(new() { Name = "test", Command = Path.Combine(AppContext.BaseDirectory, "navisworks-mcp.exe") }));
        var server = new ServerProcess { Client = client };
        await server.Ok("connect_navisworks", new { processId = connectTo });
        return server;
    }

    public Task<CallToolResult> Call(string tool, object? args = null) =>
        Client.CallToolAsync(tool, JsonSerializer.SerializeToNode(args ?? new { })!.AsObject().ToDictionary(p => p.Key, p => (object?)p.Value)).AsTask();

    public async Task<JsonElement> Ok(string tool, object? args = null)
    {
        var r = await Call(tool, args);
        Assert.False(r.IsError == true, tool + ": " + Text(r));
        return JsonSerializer.SerializeToElement(r.StructuredContent).GetProperty("data");
    }

    public async Task<string> Fails(string tool, object? args = null) { var r = await Call(tool, args); Assert.True(r.IsError, tool + " should have failed"); return Text(r); }
    private static string Text(CallToolResult r) => string.Join(" ", r.Content.OfType<TextContentBlock>().Select(t => t.Text));
    public ValueTask DisposeAsync() => Client.DisposeAsync();
}

/// <summary>Protocol behaviour, using a stand-in for the add-in.</summary>
public class ProtocolTests
{
    private sealed class FakeAddIn : IDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        public int Pid { get; } = Random.Shared.Next(10_000_000, 99_000_000);
        public List<string> Calls { get; } = [];
        public FakeAddIn(Func<string, JsonNode?, object?> answer) => _ = Task.Run(async () =>
        {
            while (!_stop.IsCancellationRequested)
            {
                using var pipe = new NamedPipeServerStream(BridgeProtocol.PipeNameFor(Pid), PipeDirection.InOut, 4, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                await pipe.WaitForConnectionAsync(_stop.Token);
                var request = JsonNode.Parse((await new StreamReader(pipe).ReadLineAsync())!)!;
                string method = (string)request["method"]!; lock (Calls) Calls.Add(method);
                var reply = method == "doc.info" ? new { ok = true, result = new { loaded = true } } : answer(method, request["params"]);
                if (reply == null) continue; // drops the connection without answering
                await pipe.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(reply)); await pipe.WriteAsync("\n"u8.ToArray());
                pipe.WaitForPipeDrain();
            }
        });
        public void Dispose() => _stop.Cancel();
    }

    private static object Good(object result) => new { ok = true, result };
    private static readonly object NoTests = Good(new { tests = Array.Empty<object>() });
    private static readonly object TwoSets = Good(new { sets = new[] { new { path = "D/A", guid = Guid.NewGuid() }, new { path = "D/B", guid = Guid.NewGuid() } } });

    [Fact]
    public async Task Every_tool_has_a_description_and_schemas()
    {
        using var fake = new FakeAddIn((_, _) => NoTests); await using var server = await ServerProcess.Start(fake.Pid);
        var tools = await server.Client.ListToolsAsync();
        Assert.True(tools.Count >= 45, $"{tools.Count} tools");
        Assert.All(tools, t => { Assert.False(string.IsNullOrWhiteSpace(t.Description)); Assert.NotNull(t.ProtocolTool.OutputSchema); });
        Assert.False(tools.Single(t => t.Name == "search_elements").JsonSchema.GetProperty("properties").TryGetProperty("cancel", out _));
    }

    [Fact]
    public async Task Addin_error_and_lost_connection_are_never_reported_as_success()
    {
        using var fake = new FakeAddIn((m, _) => m == "clash.create" ? new { ok = false, error = new { code = "conflict", message = "exists" } } : null);
        await using var server = await ServerProcess.Start(fake.Pid);
        Assert.Contains("conflict: exists", await server.Fails("create_clash_test", new { spec = new { name = "x", setsA = new[] { "a" }, setsB = new[] { "b" } } }));
        Assert.Contains("outcome is unknown", await server.Fails("flip_clash_test", new { test = "x" }));
    }

    [Fact]
    public async Task Preview_creates_nothing_and_a_plan_works_once()
    {
        using var fake = new FakeAddIn((m, p) => m switch { "sets.list" => TwoSets, "clash.list" => NoTests, "clash.create" => Good(new { guid = Guid.NewGuid() }), _ => null });
        await using var server = await ServerProcess.Start(fake.Pid);
        var plan = await server.Ok("preview_clash_tests", new { disciplines = new[] { new { code = "A", sets = new[] { "D/A" } }, new { code = "B", sets = new[] { "B" } }, new { code = "C", sets = new[] { "Nope" } } } });
        Assert.Equal((1, 2), (plan.GetProperty("ready").GetInt32(), plan.GetProperty("invalid").GetInt32()));
        Assert.DoesNotContain("clash.create", fake.Calls);
        string id = plan.GetProperty("planId").GetString()!;
        Assert.Equal(1, (await server.Ok("create_planned_tests", new { planId = id })).GetProperty("createdCount").GetInt32());
        Assert.Contains("not_found", await server.Fails("create_planned_tests", new { planId = id }));
    }

    [Fact]
    public async Task Long_runs_become_jobs_and_one_failure_does_not_stop_the_rest()
    {
        using var fake = new FakeAddIn((m, p) =>
        {
            if (m == "clash.list") return Good(new { tests = new[] { new { guid = "1", name = "one" }, new { guid = "2", name = "two" }, new { guid = "3", name = "three" } } });
            Thread.Sleep(400);
            return (string)p!["test"]! == "2" ? new { ok = false, error = new { code = "not_verified", message = "cancelled" } } : Good(new { name = p["test"] });
        });
        await using var server = await ServerProcess.Start(fake.Pid);
        var job = await server.Ok("run_clash_tests", new { all = true, waitSeconds = 0 });
        Assert.Equal("running", job.GetProperty("state").GetString());
        var done = await server.Ok("get_clash_run", new { jobId = job.GetProperty("jobId").GetString(), waitSeconds = 20 });
        Assert.Equal("completed_with_failures", done.GetProperty("state").GetString());
        Assert.Equal((2, 1), (done.GetProperty("completed").GetArrayLength(), done.GetProperty("failed").GetArrayLength()));
    }
}

/// <summary>
/// End to end against a private Navisworks and Autodesk's sample models.
/// Runs only when NAVISWORKS_LIVE is set to the release year, e.g. 2026.
/// </summary>
[Trait("Category", "Live")]
public class LiveTests
{
    private sealed class LiveFact : FactAttribute { public LiveFact() { if (Year == null) Skip = "Set NAVISWORKS_LIVE to a release year to run."; } }
    private static string? Year => Environment.GetEnvironmentVariable("NAVISWORKS_LIVE");

    private static string Repo() { var d = new DirectoryInfo(AppContext.BaseDirectory); while (!Directory.Exists(Path.Combine(d!.FullName, "src"))) d = d.Parent; return d.FullName; }
    private static string Newest(string folder, string file) => new DirectoryInfo(Path.Combine(Repo(), folder)).GetFiles(file, SearchOption.AllDirectories).MaxBy(f => f.LastWriteTimeUtc)!.FullName;

    [LiveFact]
    public async Task Coordination_workflow()
    {
        string install = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Autodesk", "Navisworks Manage " + Year);
        string work = Directory.CreateTempSubdirectory("nwmcp-live-").FullName, stop = Path.Combine(work, "stop");
        // Copies, so the installed samples are never touched.
        var models = new[] { "Architecture", "Structure", "MEP" }.Select(n => { var to = Path.Combine(work, n + ".nwc"); File.Copy(Path.Combine(install, "Samples", "Getting Started", n + ".nwc"), to); File.SetAttributes(to, FileAttributes.Normal); return to; }).ToArray();
        using var host = Process.Start(new ProcessStartInfo(Newest(@"tests\NavisworksMcp.LiveHost\bin", "NavisworksMcp.LiveHost.exe"), [install, Newest(@"src\NavisworksMcp.AddIn\bin", "NavisworksMcp.AddIn.dll"), stop, .. models]) { RedirectStandardOutput = true })!;
        try
        {
            string first = await host.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromMinutes(3)) ?? "";
            Assert.StartsWith("READY ", first);
            await using var s = await ServerProcess.Start(int.Parse(first[6..]));
            await Workflow(s, work);
        }
        finally
        {
            File.WriteAllText(stop, "");
            await host.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(1));
            Directory.Delete(work, true);
        }
    }

    private static int Int(JsonElement e, params string[] path) { foreach (var p in path) e = e.GetProperty(p); return e.GetInt32(); }

    private static async Task Workflow(ServerProcess s, string work)
    {
        Assert.Equal(3, (await s.Ok("get_document_info")).GetProperty("models").GetArrayLength());

        // Sets, including nested logic checked against its parts.
        object C(string p, string op, string v) => new { category = "Element", property = p, op, value = v };
        async Task<int> Count(object where) => Int(await s.Ok("search_elements", new { where, limit = 1 }), "results", "total");
        int ducts = await Count(C("Category", "equals", "Ducts")), pipes = await Count(C("Category", "equals", "Pipes")), has = await Count(new { category = "Element", property = "Category", op = "has_property" });
        Assert.True(ducts > 0);
        Assert.Equal(ducts + pipes, await Count(new { any = new[] { C("Category", "equals", "ducts"), C("Category", "equals", "pipes") } }));
        Assert.Equal(has - ducts, await Count(new { not = C("Category", "equals", "Ducts") }));
        Assert.Equal(0, await Count(new { category = "Element", property = "Category", op = "equals", value = "ducts", caseSensitive = true }));
        foreach (var d in new[] { "Architecture", "Structure", "MEP" })
            await s.Ok("create_search_set", new { name = d, folder = "Disciplines", topmostOnly = true, where = new { category = "Item", property = "Source File", op = "contains", value = d } });
        await s.Ok("create_search_set", new { name = "Ducts", where = C("Category", "equals", "Ducts") });
        string json = Path.Combine(work, "sets.json");
        Assert.Equal(4, Int(await s.Ok("export_sets", new { path = json, searchSetsOnly = true }), "exported"));
        await s.Ok("manage_set", new { action = "delete", item = "Ducts", confirm = true });
        var import = await s.Ok("import_sets", new { path = json });
        Assert.Equal(ducts, Int(Assert.Single(import.GetProperty("created").EnumerateArray()), "elements"));

        // Excel matrix to clash tests.
        string xlsx = Path.Combine(work, "matrix.xlsx");
        using (var book = new ClosedXML.Excel.XLWorkbook())
        {
            var m = book.AddWorksheet("Matrix"); string[] codes = ["Architecture", "Structure", "MEP"];
            for (int i = 0; i < 3; i++) { m.Cell(1, i + 2).Value = codes[i]; m.Cell(i + 2, 1).Value = codes[i]; }
            m.Cell(2, 4).Value = "H 10mm"; m.Cell(3, 4).Value = "C 100mm"; book.SaveAs(xlsx);
        }
        var plan = await s.Ok("preview_clash_matrix_from_excel", new { path = xlsx, template = "{DISCIPLINE_A} vs {DISCIPLINE_B}" });
        Assert.Equal(2, Int(plan, "ready"));
        Assert.Empty((await s.Ok("list_clash_tests")).GetProperty("tests").EnumerateArray());
        Assert.Equal(2, Int(await s.Ok("create_planned_tests", new { planId = plan.GetProperty("planId").GetString() }), "createdCount"));
        const string test = "Structure vs MEP";

        // Run, and check that tolerance units are right.
        var run = await s.Ok("run_clash_tests", new { all = true, waitSeconds = 50 });
        Assert.Equal("completed", run.GetProperty("state").GetString());
        var clear = await s.Ok("get_clash_results", new { test, minDistance = 0.00001, limit = 500 });
        double furthest = clear.GetProperty("results").EnumerateArray().Max(r => r.GetProperty("result").GetProperty("distance").GetDouble());
        Assert.InRange(furthest, 0.2, 0.1 / 0.3048);
        int total = Int(await s.Ok("list_clash_tests", new { test }), "results", "total");

        // Review state, grouping and flip must all keep every clash.
        string guid = clear.GetProperty("results")[0].GetProperty("result").GetProperty("guid").GetString()!;
        await s.Ok("update_clash_results", new { test, results = new[] { guid }, status = "approved", comment = "ok", assignTo = "MEP Lead" });
        var levels = await s.Ok("group_clash_results", new { test, by = new[] { "level" } });
        Assert.True(Int(levels, "groups") > 1); Assert.DoesNotContain(levels.GetProperty("preview").EnumerateArray(), g => g.GetProperty("name").GetString() == "none");
        var grouped = await s.Ok("group_clash_results", new { test, by = new[] { "element_b" }, apply = true });
        var flipped = (await s.Ok("flip_clash_test", new { test, newName = "MEP vs Structure" })).GetProperty("test");
        Assert.Equal((total, 1, Int(grouped, "groups")), (Int(flipped, "results", "total"), Int(flipped, "results", "approved"), Int(flipped, "groups")));
        Assert.Equal("Disciplines/MEP", flipped.GetProperty("selectionA").GetProperty("sets")[0].GetProperty("path").GetString());
        await s.Ok("run_clash_tests", new { tests = new[] { "MEP vs Structure" }, waitSeconds = 50 });
        var after = await s.Ok("list_clash_tests", new { test = "MEP vs Structure" });
        Assert.Equal((total, 1), (Int(after, "results", "total"), Int(after, "results", "approved")));
        await s.Ok("ungroup_clash_results", new { test = "MEP vs Structure" });

        // Viewpoints keep camera, hidden items, sectioning and redlines.
        await s.Ok("set_visibility", new { action = "isolate", sets = new[] { "Ducts" } });
        await s.Ok("set_camera", new { sets = new[] { "Ducts" } });
        await s.Ok("set_section", new { mode = "box", sets = new[] { "Ducts" }, margin = 1 });
        await s.Ok("add_redlines", new { marks = new object[] { new { kind = "text", from = new[] { -0.5, 0.5 }, text = "Ducts" }, new { kind = "arrow", from = new[] { 0, 0 }, to = new[] { 0.3, 0.3 } }, new { kind = "ellipse", from = new[] { -0.2, 0.2 }, to = new[] { 0.2, -0.2 } } } });
        var saved = await s.Ok("save_viewpoint", new { name = "Ducts", folder = "MCP" });
        Assert.True(saved.GetProperty("savesVisibility").GetBoolean());
        await s.Ok("set_visibility", new { action = "reset" }); await s.Ok("set_section", new { mode = "off" });
        await s.Ok("open_viewpoint", new { viewpoint = "MCP/Ducts" });
        Assert.True((await s.Ok("list_viewpoints")).GetProperty("currentSectioning").GetBoolean());
        Assert.True(Int(await s.Ok("get_model_statistics"), "hiddenItems") > 0);
        Assert.Equal(3, Int(await s.Ok("add_redlines", new { marks = Array.Empty<object>() }), "redlinesOnView"));
        string png = Environment.GetEnvironmentVariable("NAVISWORKS_LIVE_IMAGE") ?? Path.Combine(work, "view.png");
        await s.Ok("save_view_image", new { path = png, width = 900, height = 600, overwrite = true });

        // Clash viewpoints show only the clashing pair, and leave the user's view exactly as it was.
        async Task<(int, string, bool, int)> State() { var v = await s.Ok("list_viewpoints"); return (Int(await s.Ok("get_model_statistics"), "hiddenItems"), v.GetProperty("current").GetProperty("position").ToString(), v.GetProperty("currentSectioning").GetBoolean(), Int(await s.Ok("add_redlines", new { marks = Array.Empty<object>() }), "redlinesOnView")); }
        var before = await State(); int viewsBefore = Int(await s.Ok("list_viewpoints"), "total");
        var clashViews = await s.Ok("create_clash_viewpoints", new { test = "MEP vs Structure", limit = 2, isolate = true });
        Assert.Equal(2, Int(clashViews, "created"));
        Assert.Equal(before, await State());
        Assert.Equal(viewsBefore + 4, Int(await s.Ok("list_viewpoints"), "total")); // two folders and two viewpoints, no leftovers
        await s.Ok("open_viewpoint", new { viewpoint = clashViews.GetProperty("viewpoints")[0].GetProperty("guid").GetString() });
        Assert.True(Int(await s.Ok("get_model_statistics"), "hiddenItems") > 0); Assert.NotEqual(before.Item2, (await State()).Item2);
        await s.Ok("save_view_image", new { path = png + ".clash.png", width = 900, height = 600, overwrite = true });

        // Reports and saving.
        Assert.Equal(total, Int(await s.Ok("export_clash_results_to_excel", new { path = Path.Combine(work, "report.xlsx"), test = "MEP vs Structure" }), "clashes"));
        Assert.Equal(2, Int(await s.Ok("export_clash_tests_to_excel", new { path = Path.Combine(work, "tests.xlsx") }), "tests"));
        Assert.Contains("invalid_argument", await s.Fails("save_document", new { path = Path.Combine(work, "x.nwc") }));
        Assert.Contains("conflict", await s.Fails("create_search_set", new { name = "Ducts", where = C("Category", "equals", "Ducts") }));
        await s.Ok("save_document", new { path = Path.Combine(work, "out.nwf") });
    }
}
