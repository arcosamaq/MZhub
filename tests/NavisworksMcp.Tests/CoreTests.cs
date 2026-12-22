using ClosedXML.Excel;
using NavisworksMcp.Core;
using NavisworksMcp.Server;
using Xunit;

namespace NavisworksMcp.Tests;

public class SearchTests
{
    private static SearchNode L(string p, string op = "equals", string? v = "1") => new() { Category = "C", Property = p, Op = op, Value = v };
    private static SearchNode All(params SearchNode[] n) => new() { All = [.. n] };
    private static SearchNode Any(params SearchNode[] n) => new() { Any = [.. n] };
    private static SearchNode Not(SearchNode n) => new() { Not = n };
    private static string Show(SearchNode n, bool require = false) => string.Join(" | ", SearchNormalizer.Normalize(n, require).Select(g => string.Join(" & ", g.Select(x => x.Property + ":" + x.Op))));

    [Fact] public void Or_inside_and_is_distributed() => Assert.Equal("a:equals & b:equals | a:equals & c:equals", Show(All(L("a"), Any(L("b"), L("c")))));
    [Fact] public void Negated_and_becomes_or() => Assert.Equal("a:not_equals | b:less_or_equal", Show(Not(All(L("a"), L("b", "greater_than")))));
    [Fact] public void Double_negation_cancels() => Assert.Equal("a:equals", Show(Not(Not(L("a")))));
    [Fact] public void Negatives_also_require_the_property() => Assert.Equal("a:has_property & a:not_contains", Show(L("a", "not_contains"), true));
    [Fact] public void Missing_property_test_is_left_alone() => Assert.Equal("a:not_has_property", Show(L("a", "not_has_property", null), true));

    /// <summary>The flattened form must accept exactly the same items as the original expression.</summary>
    [Fact]
    public void Normal_form_is_equivalent_for_random_expressions()
    {
        var random = new Random(7); string[] names = ["a", "b", "c", "d"];
        SearchNode Make(int depth) => depth == 0 || random.Next(4) == 0 ? L(names[random.Next(4)]) : random.Next(3) switch
        { 0 => Not(Make(depth - 1)), 1 => All(Make(depth - 1), Make(depth - 1)), _ => Any(Make(depth - 1), Make(depth - 1)) };
        bool Eval(SearchNode n, HashSet<string> t) => n.Not != null ? !Eval(n.Not, t) : n.All != null ? n.All.All(c => Eval(c, t)) : n.Any != null ? n.Any.Any(c => Eval(c, t)) : t.Contains(n.Property!) == (n.Op == "equals");
        for (int i = 0; i < 300; i++)
        {
            var node = Make(4); var groups = SearchNormalizer.Normalize(node, false);
            for (int bits = 0; bits < 16; bits++)
            {
                var truth = names.Where((_, k) => (bits >> k & 1) == 1).ToHashSet();
                Assert.Equal(Eval(node, truth), groups.Any(g => g.All(l => Eval(l, truth))));
            }
        }
    }

    [Theory]
    [InlineData("bogus", "1")]
    [InlineData("equals", null)]
    [InlineData("begins_with", "a*")]
    public void Bad_conditions_are_rejected(string op, string? value) => Assert.Throws<BridgeException>(() => SearchNormalizer.Normalize(L("a", op, value)));

    [Fact]
    public void Explosive_expressions_are_rejected() =>
        Assert.Throws<BridgeException>(() => SearchNormalizer.Normalize(All([.. Enumerable.Range(0, 12).Select(i => Any(L("a" + i), L("b" + i), L("c" + i)))])));
}

public class PlanningTests
{
    private static Dictionary<string, string> T(params string[] kv) => kv.Chunk(2).ToDictionary(p => p[0], p => p[1]);
    private static readonly Discipline[] Three = [.. new[] { "ARC", "STR", "MEP" }.Select(c => new Discipline { Code = c, Sets = [c] })];
    private static List<PlannedTest> Plan(IEnumerable<ClashTestSpec> s, string template = NamingTemplate.Default, params string[] existing) =>
        ClashPlanner.Plan(s.Select(x => new PlannedTest { Spec = x }), new NamingTemplate(template), existing, set => set == "missing" ? "no such set" : null);

    [Fact] public void Formats_full_name() => Assert.Equal("CL-ARC-STR-L01-HARD-Z01", new NamingTemplate("CL-{DISCIPLINE_A}-{DISCIPLINE_B}-{LEVEL}-{TYPE}-{ZONE}").Format(T("discipline_a", "ARC", "DISCIPLINE_B", "STR", "LEVEL", "L01", "TYPE", "HARD", "ZONE", "Z01"), 1));
    [Fact] public void Optional_text_disappears() => Assert.Equal("CL-HARD_007", new NamingTemplate("CL[-{LEVEL}]-{TYPE}_{SEQ:000}").Format(T("TYPE", "HARD"), 7));
    [Fact] public void Missing_token_is_an_error() => Assert.Contains("LEVEL", Assert.Throws<BridgeException>(() => new NamingTemplate("{LEVEL}").Format(T(), 1)).Message);
    [Fact] public void Unbalanced_template_is_an_error() => Assert.Throws<BridgeException>(() => new NamingTemplate("CL-{TYPE"));

    [Fact]
    public void Template_regex_matches_its_own_names()
    {
        var r = new NamingTemplate("CL.{A}[-{LEVEL}]-{SEQ:00}").ToRegex();
        Assert.Matches(r, "CL.ARC-L1-07"); Assert.Matches(r, "CL.ARC-07"); Assert.DoesNotMatch(r, "CLxARC-07"); Assert.DoesNotMatch(r, "CL.ARC-7");
    }

    [Fact] public void Combines_pairs_once() => Assert.Equal(3, ClashPlanner.Combine(Three, null, false, new()).Count);
    [Fact] public void Exclusion_works_in_either_order() => Assert.Equal(2, ClashPlanner.Combine(Three, ["STR:ARC"], false, new()).Count);
    [Fact] public void Unknown_exclusion_is_an_error() => Assert.Throws<BridgeException>(() => ClashPlanner.Combine(Three, ["ARC:XYZ"], false, new()));

    [Fact]
    public void Plan_reports_missing_sets_name_conflicts_and_swapped_duplicates()
    {
        ClashTestSpec S(string n, string a, string b) => new() { Name = n, SetsA = [a], SetsB = [b] };
        var plan = Plan([S("ok", "x", "y"), S("taken", "x", "z"), S("swapped", "y", "x"), S("nosuch", "x", "missing")], existing: "TAKEN");
        Assert.Equal(["ready", "invalid", "invalid", "invalid"], plan.Select(p => p.Status));
        Assert.Contains("already exists", plan[1].Problems[0]); Assert.Contains("Same selections", plan[2].Problems[0]); Assert.Equal("no such set", plan[3].Problems[0]);
    }

    [Fact]
    public void Sequence_skips_names_in_use() =>
        Assert.Equal(["T-02", "T-04", "T-05"], Plan(ClashPlanner.Combine(Three, null, false, new()), "T-{SEQ:00}", "T-01", "T-03").Select(p => p.Spec.Name));

    [Fact] public void Clearance_needs_a_tolerance() => Assert.NotEmpty(new ClashTestSpec { SetsA = ["a"], SetsB = ["b"], Type = "clearance" }.Validate());

    [Fact]
    public void Proximity_chains_neighbours_across_cells()
    {
        double[][] p = [[0, 0, 0], [0.9, 0, 0], [1.8, 0, 0], [5, 5, 5], [-0.5, 0, 0], [5, 5, 6.01]];
        Assert.Equal([0, 0, 0, 1, 0, 2], Proximity.Cluster(p, 1));
        Assert.Throws<BridgeException>(() => Proximity.Cluster(p, 0));
    }

    [Fact] public void Release_years_follow_the_api_version() { Assert.Equal(2024, BridgeProtocol.ReleaseYear(21)); Assert.Equal(2026, BridgeProtocol.ReleaseYear(23)); }
}

public class ExcelTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"nwmcp-{Guid.NewGuid():N}.xlsx");
    public void Dispose() => File.Delete(_path);
    private void Book(Action<XLWorkbook> fill) { using var b = new XLWorkbook(); fill(b); b.SaveAs(_path); }
    private static void Rows(IXLWorksheet s, params object[][] rows) { for (int r = 0; r < rows.Length; r++) for (int c = 0; c < rows[r].Length; c++) s.Cell(r + 1, c + 1).Value = XLCellValue.FromObject(rows[r][c]); }

    [Fact]
    public void Template_reads_back_in_both_layouts()
    {
        ExcelMatrix.WriteTemplate(_path);
        var matrix = ExcelMatrix.Read(_path, new(), new());
        Assert.Equal(("matrix", 10), (matrix.Layout, matrix.Tests.Count));
        Assert.All(matrix.Tests, t => Assert.Empty(t.Problems));
        var arcStr = matrix.Tests[0].Spec;
        Assert.Equal(("hard", 25d, "mm", "Disciplines/ARC", "Disciplines/STR"), (arcStr.Type, arcStr.Tolerance, arcStr.ToleranceUnits, arcStr.SetsA[0], arcStr.SetsB[0]));
        Assert.Equal(3, matrix.Tests.Count(t => t.Spec.Type == "clearance"));
        var list = ExcelMatrix.Read(_path, new() { Sheet = "Test list" }, new());
        Assert.Equal("L01", Assert.Single(list.Tests).Spec.Tokens!["LEVEL"]);
    }

    [Fact]
    public void Full_matrix_is_read_once_and_differences_are_reported()
    {
        Book(b => Rows(b.AddWorksheet("M"), ["", "A", "B", "C"], ["A", "", "X", "H 10mm"], ["B", "X", "", "??"], ["C", "H 20mm", "", ""]));
        var read = ExcelMatrix.Read(_path, new(), new() { Type = "clearance", Tolerance = 5 });
        Assert.Equal(3, read.Tests.Count);
        Assert.Equal(("clearance", 5d), (read.Tests[0].Spec.Type, read.Tests[0].Spec.Tolerance));
        Assert.Contains("not understood", read.Tests[2].Problems[0]);
        Assert.Contains(read.Notes, n => n.Contains("check which is right"));
    }

    [Fact]
    public void List_with_custom_headings_offsets_and_units()
    {
        Book(b => { var s = b.AddWorksheet("Coord"); s.Cell(1, 1).Value = "Project X"; string[] h = ["ID", "Left Side", "Right Side", "Kind", "Tolerance (mm)", "Include"];
            for (int i = 0; i < h.Length; i++) s.Cell(4, i + 2).Value = h[i];
            object[][] rows = [["T1", "a; b", "c", "Clearance", 12.5, "yes"], ["T2", "a", "c", "hard", "abc", ""], ["T3", "a", "c", "hard", 1, "No"]];
            for (int r = 0; r < 3; r++) for (int c = 0; c < 6; c++) s.Cell(r + 5, c + 2).Value = XLCellValue.FromObject(rows[r][c]); });
        var read = ExcelMatrix.Read(_path, new() { Columns = new() { ["name"] = "ID", ["setsA"] = "Left Side", ["setsB"] = "Right Side", ["type"] = "Kind" } }, new());
        Assert.Equal(2, read.Tests.Count); var t = read.Tests[0].Spec;
        Assert.Equal(["a", "b"], t.SetsA); Assert.Equal(("T1", "clearance", 12.5, "mm"), (t.Name, t.Type, t.Tolerance, t.ToleranceUnits));
        Assert.Equal("Coord!row 6", read.Tests[1].Source); Assert.Contains("not a number", read.Tests[1].Problems[0]); Assert.Single(read.Notes);
    }

    [Fact] public void Unrecognised_workbook_is_an_error() { Book(b => Rows(b.AddWorksheet("S"), ["hello", "world"])); Assert.Throws<BridgeException>(() => ExcelMatrix.Read(_path, new(), new())); }
    [Fact] public void Existing_file_is_not_overwritten() { ExcelMatrix.WriteTemplate(_path); Assert.Throws<BridgeException>(() => ExcelMatrix.CheckOutput(_path, false)); }
}
