using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Server;
using NavisworksMcp.Core;

namespace NavisworksMcp.Server;

[McpServerToolType]
public class ConnectionTools(BridgeClient bridge)
{
    [McpServerTool(Name = "get_connection_status", ReadOnly = true, UseStructuredContent = true), Description("Health check: installed Navisworks versions, whether the add-in is installed for each, running instances, and what they are busy with. Start here, and when another tool reports not_connected.")]
    public Task<ToolResult> Status(CancellationToken cancel) => BridgeClient.Guard(async () =>
    {
        var instances = new List<object>();
        foreach (int pid in bridge.FindInstances())
            try { var hello = await bridge.Call("bridge.hello", null, TimeSpan.FromSeconds(5), cancel, pid); instances.Add(new { processId = pid, connected = true, compatible = hello.GetProperty("info").GetProperty("protocol").GetInt32() == BridgeProtocol.Version, details = hello }); }
            catch (BridgeException e) { instances.Add(new { processId = pid, connected = false, error = e.Message }); }
        var installed = Installations.Find();
        var running = Installations.RunningProcesses();
        return new ToolResult(instances.Count > 0, Json.Element(new
        {
            connected = instances.Count > 0, instances, installed,
            runningWithoutAddIn = running.Except(bridge.FindInstances()),
            advice = instances.Count > 0 ? null : running.Count > 0 ? "Navisworks is running without the add-in. Install it if needed, then restart Navisworks."
                : installed.Count == 0 ? "No supported Navisworks installation was found." : "Start Navisworks."
        }));
    });

    [McpServerTool(Name = "connect_navisworks", UseStructuredContent = true), Description("Choose which running Navisworks to control. Only needed when several are running.")]
    public Task<ToolResult> Connect([Description("Process id from get_connection_status.")] int processId, CancellationToken cancel) => BridgeClient.Guard(async () =>
    {
        bridge.Select(processId);
        return new ToolResult(true, await bridge.Call("doc.info", null, TimeSpan.FromSeconds(30), cancel));
    });
}

[McpServerToolType]
public class DocumentTools(BridgeClient bridge)
{
    [McpServerTool(Name = "get_document_info", ReadOnly = true, UseStructuredContent = true), Description("The open document: file name and path, units, unsaved changes, loaded models, grid systems and levels.")]
    public Task<ToolResult> Info(CancellationToken cancel) => bridge.Tool("doc.info", null, cancel);

    [McpServerTool(Name = "get_model_tree", ReadOnly = true, UseStructuredContent = true), Description("Browse the model hierarchy from the top or from one element.")]
    public Task<ToolResult> Tree([Description("Element id to start from. Default: all models.")] string? id = null, [Description("Levels to return, 1-10.")] int depth = 2, [Description("Maximum nodes, up to 2000.")] int limit = 200, CancellationToken cancel = default) =>
        bridge.Tool("doc.tree", new { id, depth, limit }, cancel);

    [McpServerTool(Name = "get_model_statistics", ReadOnly = true, UseStructuredContent = true), Description("Element, geometry, hidden and primitive counts per model. Reads every element, so it takes time on large models.")]
    public Task<ToolResult> Statistics(CancellationToken cancel) => bridge.Tool("doc.statistics", null, cancel);

    [McpServerTool(Name = "search_elements", UseStructuredContent = true), Description("Find elements by property, with nested all/any/not logic. Example: {\"all\":[{\"category\":\"Item\",\"property\":\"Type\",\"op\":\"contains\",\"value\":\"AHU\"},{\"not\":{\"category\":\"Item\",\"property\":\"Layer\",\"op\":\"equals\",\"value\":\"L01\"}}]}. Check exact names with get_element_properties first.")]
    public Task<ToolResult> Search(SearchNode where, [Description("Only return the highest match in each branch, instead of also its children.")] bool topmostOnly = false,
        [Description("Search only inside these sets.")] string[]? withinSets = null, [Description("Search only below these element ids.")] string[]? withinIds = null,
        [Description("Also select the matches in Navisworks.")] bool select = false, [Description("Negated conditions only match elements that have the property.")] bool requirePropertyForNegatives = true,
        int limit = 50, int offset = 0, CancellationToken cancel = default) =>
        bridge.Tool("items.search", new { where, topmostOnly, withinSets, withinIds, select, requirePropertyForNegatives, limit, offset }, cancel);

    [McpServerTool(Name = "get_element_properties", ReadOnly = true, UseStructuredContent = true), Description("Property categories and values of elements given by id, by set, or the current selection.")]
    public Task<ToolResult> Properties(string[]? ids = null, string[]? sets = null, bool useSelection = false, [Description("Only these categories, by display name.")] string[]? categories = null, [Description("Maximum elements, up to 100.")] int limit = 10, CancellationToken cancel = default) =>
        bridge.Tool("items.properties", new { ids, sets, useSelection, categories, limit }, cancel);

    [McpServerTool(Name = "get_selection", ReadOnly = true, UseStructuredContent = true), Description("Elements currently selected in Navisworks.")]
    public Task<ToolResult> Selection(int limit = 50, int offset = 0, CancellationToken cancel = default) => bridge.Tool("selection.get", new { limit, offset }, cancel);

    [McpServerTool(Name = "select_elements", Idempotent = true, UseStructuredContent = true), Description("Select elements by id or by set, or clear the selection.")]
    public Task<ToolResult> Select(string[]? ids = null, string[]? sets = null, bool clear = false, CancellationToken cancel = default) => bridge.Tool("selection.set", new { ids, sets, clear }, cancel);

    [McpServerTool(Name = "set_visibility", Idempotent = true, UseStructuredContent = true), Description("Hide, unhide or isolate elements, or reset so everything is visible.")]
    public Task<ToolResult> Visibility([Description("hide, unhide, isolate or reset.")] string action, string[]? ids = null, string[]? sets = null, bool useSelection = false, CancellationToken cancel = default) =>
        bridge.Tool("view.visibility", new { action, ids, sets, useSelection }, cancel);

    [McpServerTool(Name = "set_appearance", Idempotent = true, UseStructuredContent = true), Description("Override colour or transparency, or reset it. Temporary by default; permanent overrides are saved with the file.")]
    public Task<ToolResult> Appearance(string[]? ids = null, string[]? sets = null, bool useSelection = false, [Description("#RRGGBB")] string? color = null, [Description("0 opaque to 1 invisible.")] double? transparency = null,
        bool permanent = false, bool reset = false, bool resetAll = false, CancellationToken cancel = default) =>
        bridge.Tool("view.appearance", new { ids, sets, useSelection, color, transparency, permanent, reset, resetAll }, cancel);

    [McpServerTool(Name = "save_document", Destructive = true, UseStructuredContent = true), Description("Save the open document, or Save As to a new .nwf or .nwd path. Only save when the user asks. An existing file is never replaced without overwrite=true.")]
    public Task<ToolResult> Save([Description("Absolute path for Save As. Omit to save in place.")] string? path = null, bool overwrite = false, CancellationToken cancel = default) =>
        bridge.Tool("doc.save", new { path, overwrite }, cancel, TimeSpan.FromMinutes(30));
}

[McpServerToolType]
public class SetTools(BridgeClient bridge)
{
    [McpServerTool(Name = "list_sets", ReadOnly = true, UseStructuredContent = true), Description("All selection sets, search sets and folders, with paths and GUIDs.")]
    public Task<ToolResult> List([Description("Also count elements in every set; slower.")] bool includeCounts = false, CancellationToken cancel = default) => bridge.Tool("sets.list", new { includeCounts }, cancel);

    [McpServerTool(Name = "get_set", ReadOnly = true, UseStructuredContent = true), Description("One set's details: its search conditions and the elements in it.")]
    public Task<ToolResult> Get([Description("GUID, 'Folder/Set' path, or unique name.")] string set, int limit = 50, int offset = 0, CancellationToken cancel = default) => bridge.Tool("sets.get", new { set, limit, offset }, cancel);

    [McpServerTool(Name = "create_search_set", UseStructuredContent = true), Description("Save a search as a search set that updates with the model. Uses the same conditions as search_elements and reports how many elements match.")]
    public Task<ToolResult> CreateSearch(string name, SearchNode where, [Description("Folder path; created if missing.")] string? folder = null, bool topmostOnly = false, string[]? withinSets = null, bool requirePropertyForNegatives = true, CancellationToken cancel = default) =>
        bridge.Tool("sets.create", new { name, where, folder, topmostOnly, withinSets, requirePropertyForNegatives }, cancel);

    [McpServerTool(Name = "create_selection_set", UseStructuredContent = true), Description("Save a fixed set of elements, from ids, the current selection, or by combining sets.")]
    public Task<ToolResult> CreateSelection(string name, string[]? ids = null, bool useSelection = false, [Description("Two or more sets to combine.")] string[]? combine = null, [Description("union, intersect or subtract.")] string combineMode = "union", string? folder = null, CancellationToken cancel = default) =>
        bridge.Tool("sets.create", new { name, ids, useSelection, combine, combineMode, folder }, cancel);

    [McpServerTool(Name = "update_set", Destructive = true, UseStructuredContent = true), Description("Replace a set's search or elements. Its GUID is kept, so clash tests that use it stay linked.")]
    public Task<ToolResult> Update(string set, SearchNode? where = null, string[]? ids = null, bool useSelection = false, string[]? combine = null, string combineMode = "union", bool topmostOnly = false, string[]? withinSets = null, CancellationToken cancel = default) =>
        bridge.Tool("sets.update", new { set, where, ids, useSelection, combine, combineMode, topmostOnly, withinSets }, cancel);

    [McpServerTool(Name = "manage_set", Destructive = true, UseStructuredContent = true), Description("Rename, duplicate, move or delete a set or folder, or create a folder. Delete first reports what would go; repeat with confirm=true after the user agrees.")]
    public Task<ToolResult> Manage([Description("rename, duplicate, move, delete or create_folder.")] string action, [Description("The set or folder.")] string? item = null, [Description("New name.")] string? name = null, [Description("Target folder path. Empty means the top level.")] string? folder = null, bool confirm = false, CancellationToken cancel = default) =>
        bridge.Tool("sets.manage", new { action, item, name, folder, confirm }, cancel);

    [McpServerTool(Name = "export_sets", UseStructuredContent = true), Description("Write sets to a JSON file for reuse. Search sets work in other projects; fixed selection sets only fit the same loaded models.")]
    public Task<ToolResult> Export([Description("Absolute path ending in .json.")] string path, string[]? sets = null, bool searchSetsOnly = false, bool overwrite = false, CancellationToken cancel = default) => BridgeClient.Guard(async () =>
    {
        if (!Path.IsPathRooted(path) || !path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) throw BridgeException.Invalid("path must be absolute and end in .json.");
        if (File.Exists(path) && !overwrite) throw new BridgeException(ErrorCodes.Conflict, $"'{path}' already exists. Ask the user before repeating with overwrite=true.");
        var data = await bridge.Call("sets.export", new { sets, searchSetsOnly }, null, cancel);
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(data, new JsonSerializerOptions(Json.Options) { WriteIndented = true }), cancel);
        return new ToolResult(true, Json.Element(new { saved = path, exported = data.GetProperty("sets").GetArrayLength(), skipped = data.GetProperty("skipped") }));
    });

    [McpServerTool(Name = "import_sets", UseStructuredContent = true), Description("Create sets from a file written by export_sets. Existing sets are not replaced.")]
    public Task<ToolResult> Import([Description("Absolute path of the .json file.")] string path, CancellationToken cancel = default) => BridgeClient.Guard(async () =>
    {
        JsonElement root;
        try { root = JsonSerializer.Deserialize<JsonElement>(await File.ReadAllTextAsync(path, cancel)); }
        catch (JsonException e) { throw BridgeException.Invalid("The file is not valid JSON: " + e.Message); }
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("format", out var f) || f.GetString() != "navisworks-mcp-sets") throw BridgeException.Invalid("The file was not written by export_sets.");
        return new ToolResult(true, await bridge.Call("sets.import", new { sets = root.GetProperty("sets") }, null, cancel));
    });
}

[McpServerToolType]
public class ClashTools(BridgeClient bridge, JobStore jobs, PlanStore plans)
{
    [McpServerTool(Name = "list_clash_tests", ReadOnly = true, UseStructuredContent = true), Description("Clash tests with settings, selections, run state and result counts. Reads stored results; it does not run anything. runState 'old' means the results are out of date.")]
    public Task<ToolResult> List([Description("Only this test.")] string? test = null, CancellationToken cancel = default) => bridge.Tool("clash.list", new { test }, cancel);

    [McpServerTool(Name = "create_clash_test", UseStructuredContent = true), Description("Create one clash test between selection or search sets. It is not run. For several tests use preview_clash_tests.")]
    public Task<ToolResult> Create(ClashTestSpec spec, CancellationToken cancel) => bridge.Tool("clash.create", new { spec }, cancel);

    [McpServerTool(Name = "edit_clash_test", Destructive = true, UseStructuredContent = true), Description("Change a test's settings and keep its results. Only the values you give change. Run the test again afterwards.")]
    public Task<ToolResult> Edit(string test, [Description("hard, hard_conservative, clearance or duplicate.")] string? type = null, double? tolerance = null, [Description("m, cm, mm, ft or in. Default: document units.")] string? toleranceUnits = null, string[]? setsA = null, string[]? setsB = null,
        bool? mergeComposites = null, [Description("surfaces, lines, points.")] string[]? geometryA = null, string[]? geometryB = null, bool? selfIntersectA = null, bool? selfIntersectB = null, CancellationToken cancel = default) =>
        bridge.Tool("clash.edit", new { test, type, tolerance, toleranceUnits, setsA, setsB, mergeComposites, geometryA, geometryB, selfIntersectA, selfIntersectB }, cancel);

    [McpServerTool(Name = "flip_clash_test", UseStructuredContent = true), Description("Swap selection A and B, keeping settings, results, statuses and groups. If history could not be kept, the test is restored and an error returned.")]
    public Task<ToolResult> Flip(string test, [Description("Optional new name, e.g. MEP vs ARC.")] string? newName = null, CancellationToken cancel = default) => bridge.Tool("clash.flip", new { test, newName }, cancel);

    [McpServerTool(Name = "manage_clash_test", Destructive = true, UseStructuredContent = true), Description("Rename, duplicate or delete a clash test. Delete also removes its results, so it first reports; repeat with confirm=true after the user agrees. Test folders are not supported by the Navisworks API.")]
    public Task<ToolResult> Manage([Description("rename, duplicate or delete.")] string action, [Description("The clash test.")] string item, string? name = null, bool confirm = false, CancellationToken cancel = default) => BridgeClient.Guard(async () =>
        action is "rename" or "duplicate" or "delete" ? new ToolResult(true, await bridge.Call("clash.manage", new { action, item, name, confirm }, null, cancel)) : throw BridgeException.Invalid("action must be rename, duplicate or delete."));

    [McpServerTool(Name = "run_clash_tests", UseStructuredContent = true), Description("Run some or all clash tests and compare with the previous run: introduced, resolved and changed clashes. Long runs return a jobId; follow with get_clash_run.")]
    public Task<ToolResult> Run([Description("Tests to run.")] string[]? tests = null, [Description("Run every test.")] bool all = false, [Description("Seconds to wait before returning, 0-50.")] int waitSeconds = 30, CancellationToken cancel = default) => BridgeClient.Guard(async () =>
    {
        if (all == (tests is { Length: > 0 })) throw BridgeException.Invalid("Give tests, or all=true, but not both.");
        int pid = bridge.Target(); var chosen = new List<(string, string)>();
        static (string, string) Entry(JsonElement t) => (t.GetProperty("guid").GetString()!, t.GetProperty("name").GetString()!);
        if (all) chosen.AddRange((await bridge.Call("clash.list", null, null, cancel, pid)).GetProperty("tests").EnumerateArray().Select(Entry));
        else foreach (var t in tests!.Distinct()) chosen.Add(Entry(await bridge.Call("clash.list", new { test = t }, null, cancel, pid)));
        if (chosen.Count == 0) throw new BridgeException(ErrorCodes.NotFound, "The document has no clash tests.");
        return new ToolResult(true, Json.Element(await JobStore.Wait(jobs.Start(chosen, pid), waitSeconds, cancel)));
    });

    [McpServerTool(Name = "get_clash_run", ReadOnly = true, UseStructuredContent = true), Description("Progress and results of a clash run started by run_clash_tests.")]
    public Task<ToolResult> GetRun(string jobId, int waitSeconds = 30, CancellationToken cancel = default) => BridgeClient.Guard(async () => new ToolResult(true, Json.Element(await JobStore.Wait(jobs.Find(jobId), waitSeconds, cancel))));

    [McpServerTool(Name = "cancel_clash_run", UseStructuredContent = true), Description("Stop a clash run after the test now running. That test can only be interrupted in Navisworks itself.")]
    public Task<ToolResult> CancelRun(string jobId, CancellationToken cancel = default) => BridgeClient.Guard(async () => { var job = jobs.Find(jobId); job.Cancel.Cancel(); return new ToolResult(true, Json.Element(await JobStore.Wait(job, 2, cancel))); });

    [McpServerTool(Name = "preview_clash_tests", ReadOnly = true, UseStructuredContent = true), Description("Plan clash tests in bulk without creating them: every pair of disciplines, minus exclusions, and/or listed specs. Applies the naming template and reports missing sets, duplicates and name conflicts. Show the user the plan, then call create_planned_tests.")]
    public Task<ToolResult> Preview([Description("Disciplines to combine.")] Discipline[]? disciplines = null, [Description("Pairs to leave out, e.g. 'ARC:STR'.")] string[]? exclude = null, [Description("Also test each discipline against itself.")] bool includeSelf = false,
        [Description("Settings for all combinations. Its sets and name are ignored.")] ClashTestSpec? common = null, [Description("Individually specified tests.")] ClashTestSpec[]? specs = null,
        [Description("Naming template. Tokens: {TYPE}, {SEQ:000}, {DISCIPLINE_A}, {DISCIPLINE_B} and any you supply; [..] is optional text.")] string template = NamingTemplate.Default,
        [Description("First number for {SEQ}.")] int firstSequence = 1, CancellationToken cancel = default) => BridgeClient.Guard(async () =>
    {
        var proposed = ClashPlanner.Combine(disciplines ?? [], exclude, includeSelf, common ?? new ClashTestSpec()).Concat(specs ?? []).Select(s => new PlannedTest { Spec = s }).ToList();
        if (proposed.Count == 0) throw BridgeException.Invalid("Nothing to plan: give at least two disciplines, or specs.");
        return new ToolResult(false, Json.Element(await Plan(bridge, plans, proposed, template, firstSequence, cancel)));
    });

    internal static async Task<Dictionary<string, object?>> Plan(BridgeClient bridge, PlanStore plans, List<PlannedTest> proposed, string template, int firstSequence, CancellationToken cancel)
    {
        var sets = await SetIndex.Load(bridge, cancel);
        var existing = (await bridge.Call("clash.list", null, null, cancel)).GetProperty("tests").EnumerateArray().Select(t => t.GetProperty("name").GetString()!);
        var plan = ClashPlanner.Plan(proposed, new NamingTemplate(template), existing, sets.Problem, firstSequence);
        int ready = plan.Count(p => p.Status == "ready");
        return new()
        {
            ["planId"] = ready > 0 ? plans.Add(plan) : null, ["ready"] = ready, ["invalid"] = plan.Count - ready, ["nothingCreatedYet"] = true,
            ["tests"] = plan.Select(p => new { p.Status, p.Spec.Name, p.Spec.SetsA, p.Spec.SetsB, p.Spec.Type, p.Spec.Tolerance, p.Spec.ToleranceUnits, p.Source, problems = p.Problems.Count > 0 ? p.Problems : null })
        };
    }

    [McpServerTool(Name = "create_planned_tests", UseStructuredContent = true), Description("Create the valid tests from a preview, after the user has approved it. Tests are not run. A plan can be used once.")]
    public Task<ToolResult> CreatePlanned([Description("planId from a preview.")] string planId, CancellationToken cancel) => BridgeClient.Guard(async () =>
    {
        int pid = bridge.Target(); var created = new List<object>(); var failed = new List<object>(); var plan = plans.Take(planId);
        foreach (var item in plan.Where(p => p.Status == "ready"))
            try { var t = await bridge.Call("clash.create", new { spec = item.Spec }, null, cancel, pid); created.Add(new { name = item.Spec.Name, guid = t.GetProperty("guid").GetString() }); }
            catch (BridgeException e) { failed.Add(new { name = item.Spec.Name, reason = $"{e.Code}: {e.Message}" }); if (e.Code is ErrorCodes.NotConnected or ErrorCodes.Timeout) break; }
        return new ToolResult(true, Json.Element(new { createdCount = created.Count, failedCount = failed.Count, skippedInvalid = plan.Count(p => p.Status != "ready"), notAttempted = plan.Count(p => p.Status == "ready") - created.Count - failed.Count, created, failed }));
    });

    [McpServerTool(Name = "check_test_names", ReadOnly = true, UseStructuredContent = true), Description("Check existing clash test names against a naming template and list duplicates.")]
    public Task<ToolResult> CheckNames([Description("Template, e.g. CL-{DISCIPLINE_A}-{DISCIPLINE_B}[-{LEVEL}]-{TYPE}.")] string template, CancellationToken cancel) => BridgeClient.Guard(async () =>
    {
        var pattern = new NamingTemplate(template).ToRegex();
        var names = (await bridge.Call("clash.list", null, null, cancel)).GetProperty("tests").EnumerateArray().Select(t => t.GetProperty("name").GetString()!).ToList();
        return new ToolResult(true, Json.Element(new
        {
            total = names.Count, matching = names.Count(n => pattern.IsMatch(n)), notMatching = names.Where(n => !pattern.IsMatch(n)),
            duplicates = names.GroupBy(n => n, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => new { name = g.Key, count = g.Count() })
        }));
    });
}

[McpServerToolType]
public class ExcelTools(BridgeClient bridge, PlanStore plans)
{
    [McpServerTool(Name = "preview_clash_matrix_from_excel", ReadOnly = true, UseStructuredContent = true), Description("Read a clash matrix or test list from Excel, check it against the open document, and return a plan with every problem and its cell. Nothing is created. Show the user the plan, then call create_planned_tests.")]
    public Task<ToolResult> Preview([Description("Absolute path of the .xlsx or .xlsm file.")] string path, [Description("How to read your workbook. Usually not needed.")] ExcelLayout? layout = null, [Description("Settings for anything the workbook leaves out.")] ClashTestSpec? defaults = null,
        [Description("Naming template for rows without a name.")] string template = NamingTemplate.Default, int firstSequence = 1, CancellationToken cancel = default) => BridgeClient.Guard(async () =>
    {
        var read = ExcelMatrix.Read(path, layout ?? new(), defaults ?? new());
        if (read.Tests.Count == 0) throw BridgeException.Invalid($"Sheet '{read.Sheet}' was read as a {read.Layout} but contains no tests.");
        var plan = await ClashTools.Plan(bridge, plans, read.Tests, template, firstSequence, cancel);
        plan["sheet"] = read.Sheet; plan["layout"] = read.Layout; plan["notes"] = read.Notes;
        return new ToolResult(false, Json.Element(plan));
    });

    [McpServerTool(Name = "create_excel_template", UseStructuredContent = true), Description("Write an example workbook with a clash matrix, a discipline-to-set map and a test list.")]
    public Task<ToolResult> Template([Description("Absolute path ending in .xlsx.")] string path, bool overwrite = false) => BridgeClient.Guard(() =>
    {
        ExcelMatrix.WriteTemplate(ExcelMatrix.CheckOutput(path, overwrite));
        return Task.FromResult(new ToolResult(false, Json.Element(new { saved = path })));
    });

    [McpServerTool(Name = "export_clash_tests_to_excel", UseStructuredContent = true), Description("Write the existing clash tests, their settings and counts to Excel, with a matrix of unresolved clashes. The list can be imported again.")]
    public Task<ToolResult> ExportTests([Description("Absolute path ending in .xlsx.")] string path, bool overwrite = false, CancellationToken cancel = default) => BridgeClient.Guard(async () =>
    {
        ExcelMatrix.CheckOutput(path, overwrite);
        int count = ExcelMatrix.WriteTests(path, (await bridge.Call("clash.list", null, null, cancel)).GetProperty("tests"));
        return new ToolResult(true, Json.Element(new { saved = path, tests = count }));
    });

    [McpServerTool(Name = "export_clash_results_to_excel", UseStructuredContent = true), Description("Write a coordination report to Excel: one row per clash with status, location, elements, assignee and comments.")]
    public Task<ToolResult> ExportResults([Description("Absolute path ending in .xlsx.")] string path, [Description("Only this test. Default: all.")] string? test = null, [Description("Only these statuses.")] string[]? statuses = null, bool overwrite = false, CancellationToken cancel = default) => BridgeClient.Guard(async () =>
    {
        ExcelMatrix.CheckOutput(path, overwrite);
        int pid = bridge.Target(); var all = new List<JsonElement>(); int total;
        do
        {
            var page = await bridge.Call("results.list", new { test, statuses, limit = 500, offset = all.Count }, null, cancel, pid);
            total = page.GetProperty("total").GetInt32(); int before = all.Count;
            all.AddRange(page.GetProperty("results").EnumerateArray());
            if (all.Count == before) break;
        } while (all.Count < total);
        if (all.Count != total) throw new BridgeException(ErrorCodes.NotVerified, $"The clash results changed during the export ({all.Count} of {total} read). Nothing was written; try again.");
        ExcelMatrix.WriteResults(path, all);
        return new ToolResult(true, Json.Element(new { saved = path, clashes = all.Count }));
    });
}

[McpServerToolType]
public class ResultTools(BridgeClient bridge)
{
    [McpServerTool(Name = "get_clash_results", ReadOnly = true, UseStructuredContent = true), Description("Stored clash results with both elements, status, distance, location, group, assignee and comments. Does not run tests.")]
    public Task<ToolResult> List([Description("One test. Default: all tests.")] string? test = null, [Description("new, active, reviewed, approved, resolved.")] string[]? statuses = null, [Description("Document units. Penetrations are negative.")] double? minDistance = null, double? maxDistance = null,
        [Description("Level name.")] string? level = null, [Description("Clash group name or GUID.")] string? group = null, [Description("Each set must contain one of the clashing elements. Give two sets for one discipline against another.")] string[]? involvingSets = null, int limit = 50, int offset = 0, CancellationToken cancel = default) =>
        bridge.Tool("results.list", new { test, statuses, minDistance, maxDistance, level, group, involvingSets, limit, offset }, cancel);

    [McpServerTool(Name = "update_clash_results", UseStructuredContent = true), Description("Set status, assignee or description, or add a comment, on given clash results.")]
    public Task<ToolResult> Update(string test, [Description("Result GUIDs.")] string[] results, [Description("new, active, reviewed, approved or resolved.")] string? status = null, [Description("Name to assign to; empty text unassigns.")] string? assignTo = null, string? comment = null, string? description = null,
        [Description("Name recorded for approvals and comments. Default: the Windows user.")] string? user = null, CancellationToken cancel = default) =>
        bridge.Tool("results.update", new { test, results, status, assignTo, comment, description, user }, cancel);

    [McpServerTool(Name = "group_clash_results", UseStructuredContent = true), Description("Put clashes into real Clash Detective groups. Clashes that share the value of every rule go together. Returns a preview unless apply=true. Example: by=['element_pair'] for the same pipe and beam; by=['level','proximity'] for nearby clashes on a level.")]
    public Task<ToolResult> Group(string test, [Description("One or more of: level, grid, status, element_a, element_b, element_pair, type_a, type_b, model_a, model_b, property_a, property_b, set, proximity.")] string[] by, [Description("For property rules: category name.")] string? category = null, [Description("For property rules: property name, e.g. System Name.")] string? property = null,
        [Description("For rule set: the discipline sets.")] string[]? disciplineSets = null, [Description("For proximity: largest gap between neighbouring clash points.")] double? proximityTolerance = null, [Description("m, cm, mm, ft or in. Default: document units.")] string? proximityUnits = null,
        [Description("Only group these statuses.")] string[]? statuses = null, [Description("Only group clashes on this level.")] string? level = null, int minGroupSize = 2, string? namePrefix = null, [Description("Also move clashes that are already grouped.")] bool includeGrouped = false, bool apply = false, int limit = 50, CancellationToken cancel = default) =>
        bridge.Tool("results.group", new { test, by, category, property, disciplineSets, proximityTolerance, proximityUnits, statuses, level, minGroupSize, namePrefix, includeGrouped, apply, limit }, cancel, TimeSpan.FromMinutes(30));

    [McpServerTool(Name = "ungroup_clash_results", Destructive = true, UseStructuredContent = true), Description("Dissolve clash groups and keep their clashes.")]
    public Task<ToolResult> Ungroup(string test, [Description("Group names or GUIDs. Default: all groups in the test.")] string[]? groups = null, CancellationToken cancel = default) => bridge.Tool("results.ungroup", new { test, groups }, cancel, TimeSpan.FromMinutes(30));
}

public class RedlineMark
{
    [Description("text, line, arrow or ellipse.")] public string Kind { get; set; } = "text";
    [Description("Start point, text position, or first corner: [x, y]. [0,0] is the view centre and y runs from -1 (bottom) to 1 (top); x uses the same scale.")] public double[] From { get; set; } = [];
    [Description("End point or opposite corner. Not used for text.")] public double[]? To { get; set; }
    public string? Text { get; set; }
    [Description("#RRGGBB. Default red.")] public string? Color { get; set; }
    public int? Thickness { get; set; }
}

[McpServerToolType]
public class ViewpointTools(BridgeClient bridge)
{
    [McpServerTool(Name = "list_viewpoints", ReadOnly = true, UseStructuredContent = true), Description("Saved viewpoints and folders, plus the current camera.")]
    public Task<ToolResult> List(bool includeCamera = false, CancellationToken cancel = default) => bridge.Tool("views.list", new { includeCamera }, cancel);

    [McpServerTool(Name = "set_camera", UseStructuredContent = true), Description("Move the current camera, point it, change projection, or zoom to elements. Coordinates are in document units.")]
    public Task<ToolResult> Camera([Description("[x, y, z]")] double[]? position = null, [Description("Focal point [x, y, z].")] double[]? lookAt = null, [Description("View direction [x, y, z].")] double[]? direction = null, [Description("Up vector [x, y, z].")] double[]? up = null,
        [Description("perspective or orthographic.")] string? projection = null, [Description("Zoom to these elements.")] string[]? ids = null, [Description("Zoom to these sets.")] string[]? sets = null, bool useSelection = false, CancellationToken cancel = default) =>
        bridge.Tool("views.camera", new { position, lookAt, direction, up, projection, ids, sets, useSelection }, cancel);

    [McpServerTool(Name = "set_section", UseStructuredContent = true), Description("Section the current view with a box (given corners, or fitted around elements) or a plane, or turn sectioning off.")]
    public Task<ToolResult> Section([Description("box, plane or off.")] string mode, double[]? min = null, double[]? max = null, [Description("Extra space around the elements, in document units.")] double margin = 0, string[]? ids = null, string[]? sets = null, bool useSelection = false,
        [Description("Plane: a point on it.")] double[]? point = null, [Description("Plane: direction of the side to keep. [0,0,-1] keeps everything below.")] double[]? normal = null, CancellationToken cancel = default) =>
        bridge.Tool("views.section", new { mode, min, max, margin, ids, sets, useSelection, point, normal }, cancel);

    [McpServerTool(Name = "add_redlines", UseStructuredContent = true), Description("Draw text, lines, arrows or ellipses on the current view. Save the viewpoint afterwards to keep them.")]
    public Task<ToolResult> Redlines(RedlineMark[] marks, [Description("Remove existing redlines first.")] bool clear = false, CancellationToken cancel = default) => bridge.Tool("views.redline", new { marks, clear }, cancel);

    [McpServerTool(Name = "save_viewpoint", UseStructuredContent = true), Description("Save the current view, with camera, sectioning, redlines, hidden elements and colours, as a new viewpoint, or update an existing one.")]
    public Task<ToolResult> Save([Description("Name for a new viewpoint.")] string? name = null, string? folder = null, [Description("Existing viewpoint to replace instead.")] string? update = null, [Description("Store hidden elements and colours too.")] bool captureOverrides = true, CancellationToken cancel = default) =>
        bridge.Tool("views.save", new { name, folder, update, captureOverrides }, cancel);

    [McpServerTool(Name = "open_viewpoint", UseStructuredContent = true), Description("Go to a saved viewpoint.")]
    public Task<ToolResult> Open(string viewpoint, CancellationToken cancel = default) => bridge.Tool("views.open", new { viewpoint }, cancel);

    [McpServerTool(Name = "comment_on_viewpoint", UseStructuredContent = true), Description("Add a comment to a saved viewpoint.")]
    public Task<ToolResult> Comment(string viewpoint, string text, string? user = null, CancellationToken cancel = default) => bridge.Tool("views.comment", new { viewpoint, text, user }, cancel);

    [McpServerTool(Name = "manage_viewpoint", Destructive = true, UseStructuredContent = true), Description("Rename, duplicate, move or delete a viewpoint or folder, or create a folder. Delete first reports; repeat with confirm=true after the user agrees.")]
    public Task<ToolResult> Manage([Description("rename, duplicate, move, delete or create_folder.")] string action, string? item = null, string? name = null, string? folder = null, bool confirm = false, CancellationToken cancel = default) =>
        bridge.Tool("views.manage", new { action, item, name, folder, confirm }, cancel);

    [McpServerTool(Name = "create_clash_viewpoints", UseStructuredContent = true), Description("Save a viewpoint for each given clash or clash group, or for every group and ungrouped unresolved clash in a test. The view on screen is restored afterwards.")]
    public Task<ToolResult> FromClashes(string test, [Description("Result or group GUIDs.")] string[]? results = null, [Description("Default: Clashes/<test name>.")] string? folder = null, [Description("Colour the element from selection A red and from selection B green.")] bool highlight = true, [Description("Hide everything except the clashing elements.")] bool isolate = false, [Description("Most viewpoints to create, up to 500.")] int limit = 50, CancellationToken cancel = default) =>
        bridge.Tool("views.fromClashes", new { test, results, folder, highlight, isolate, limit }, cancel, TimeSpan.FromMinutes(30));

    [McpServerTool(Name = "save_view_image", UseStructuredContent = true), Description("Render the current view, or one clash, to a PNG file.")]
    public Task<ToolResult> Image([Description("Absolute path ending in .png.")] string path, [Description("Clash result or group GUID.")] string? clashResult = null, int width = 1280, int height = 720, bool overwrite = false, CancellationToken cancel = default) =>
        bridge.Tool("views.image", new { path, clashResult, width, height, overwrite }, cancel);
}
