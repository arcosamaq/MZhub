using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using ClosedXML.Excel;
using NavisworksMcp.Core;

namespace NavisworksMcp.Server;

public class ExcelLayout
{
    [Description("auto, list (one test per row) or matrix (disciplines across and down). Default auto.")]
    public string Layout { get; set; } = "auto";
    [Description("Worksheet name. Default: the first sheet that fits the layout.")]
    public string? Sheet { get; set; }
    [Description("List layout: your column headings for the known fields, e.g. {\"setsA\":\"Left Selection\"}. Fields: name, setsA, setsB, disciplineA, disciplineB, type, tolerance, toleranceUnits, level, zone, include.")]
    public Dictionary<string, string>? Columns { get; set; }
    [Description("Row that holds the headings. Default: detected in the first 20 rows.")]
    public int? HeaderRow { get; set; }
    [Description("Sheet that maps discipline codes (first column) to sets (second column). Default 'Disciplines' if present.")]
    public string? DisciplineSheet { get; set; }
    [Description("How to find a discipline's set when it is not mapped, e.g. 'Disciplines/{CODE}'. Default '{CODE}'.")]
    public string SetTemplate { get; set; } = "{CODE}";
    [Description("Separates several sets in one cell. Default ';'.")]
    public string SetSeparator { get; set; } = ";";
}

public static class ExcelMatrix
{
    // Spellings recognised without configuration. Compared with letters and digits only.
    private static readonly Dictionary<string, string[]> Aliases = new()
    {
        ["name"] = ["testname", "clashtest", "clashtestname", "name", "test"],
        ["setsA"] = ["selectiona", "seta", "setsa", "searchseta", "left", "leftselection"],
        ["setsB"] = ["selectionb", "setb", "setsb", "searchsetb", "right", "rightselection"],
        ["disciplineA"] = ["disciplinea", "discipline1", "tradea"],
        ["disciplineB"] = ["disciplineb", "discipline2", "tradeb"],
        ["type"] = ["type", "clashtype", "testtype"],
        ["tolerance"] = ["tolerance", "tolerancemm", "clearance", "distance"],
        ["toleranceUnits"] = ["units", "unit", "toleranceunits", "toleranceunit"],
        ["level"] = ["level", "floor", "storey", "story"],
        ["zone"] = ["zone", "area"],
        ["include"] = ["include", "create", "run", "enabled", "active"]
    };

    private static string Key(string s) => Regex.Replace(s.ToLowerInvariant(), "[^a-z0-9]", "");
    private static string Text(IXLCell c) => c.GetFormattedString(CultureInfo.InvariantCulture).Trim();

    public record ReadResult(string Sheet, string Layout, List<PlannedTest> Tests, List<string> Notes);

    public static ReadResult Read(string path, ExcelLayout layout, ClashTestSpec defaults)
    {
        if (!Path.IsPathRooted(path)) throw BridgeException.Invalid("The workbook path must be absolute.");
        if (!File.Exists(path)) throw new BridgeException(ErrorCodes.NotFound, $"The workbook '{path}' does not exist.");
        if (Path.GetExtension(path).ToLowerInvariant() is not (".xlsx" or ".xlsm")) throw BridgeException.Invalid("Only .xlsx and .xlsm workbooks can be read.");
        if (layout.Layout is not ("auto" or "list" or "matrix")) throw BridgeException.Invalid("layout must be auto, list or matrix.");
        foreach (var field in layout.Columns?.Keys.Where(k => !Aliases.ContainsKey(k)) ?? [])
            throw BridgeException.Invalid($"Unknown column field '{field}'. Use: {string.Join(", ", Aliases.Keys)}.");

        // Shared read, so the workbook can stay open in Excel.
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var book = new XLWorkbook(stream);
        string mapName = layout.DisciplineSheet ?? "Disciplines";
        var map = Disciplines(book, mapName, layout);
        IEnumerable<IXLWorksheet> sheets = layout.Sheet == null
            ? book.Worksheets.Where(w => !string.Equals(w.Name, mapName, StringComparison.OrdinalIgnoreCase))
            : [book.Worksheets.FirstOrDefault(w => string.Equals(w.Name, layout.Sheet, StringComparison.OrdinalIgnoreCase))
               ?? throw new BridgeException(ErrorCodes.NotFound, $"There is no sheet '{layout.Sheet}'. Sheets: {string.Join(", ", book.Worksheets.Select(w => w.Name))}.")];

        foreach (var sheet in sheets)
        {
            if (layout.Layout != "matrix" && FindHeader(sheet, layout) is { } header) return ReadList(sheet, header.Row, header.Columns, map, layout, defaults);
            if (layout.Layout != "list" && FindMatrix(sheet) is { } corner) return ReadMatrix(sheet, corner, map, layout, defaults);
        }
        throw BridgeException.Invalid("No clash list or matrix was recognised. A list needs headings for selections (or disciplines) A and B; a matrix needs matching codes across and down. Set 'columns' to match your headings.");
    }

    private static Dictionary<string, List<string>> Disciplines(XLWorkbook book, string name, ExcelLayout layout)
    {
        var map = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var sheet = book.Worksheets.FirstOrDefault(w => string.Equals(w.Name, name, StringComparison.OrdinalIgnoreCase));
        if (sheet == null && layout.DisciplineSheet != null) throw new BridgeException(ErrorCodes.NotFound, $"There is no sheet '{name}'.");
        foreach (var row in sheet?.RowsUsed().Skip(1) ?? [])
            if (Text(row.Cell(1)) is { Length: > 0 } code && Text(row.Cell(2)) is { Length: > 0 } sets) map[code] = Split(sets, layout);
        return map;
    }

    private static List<string> Split(string text, ExcelLayout layout) =>
        text.Split(layout.SetSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    private static List<string> SetsFor(string code, Dictionary<string, List<string>> map, ExcelLayout layout) =>
        code == "" ? [] : map.TryGetValue(code, out var sets) ? sets.ToList() : [layout.SetTemplate.Replace("{CODE}", code)];

    private static (int Row, Dictionary<string, int> Columns)? FindHeader(IXLWorksheet sheet, ExcelLayout layout)
    {
        int last = Math.Min(sheet.LastRowUsed()?.RowNumber() ?? 0, 20);
        for (int r = layout.HeaderRow ?? 1; r <= (layout.HeaderRow ?? last); r++)
        {
            var found = new Dictionary<string, int>();
            var cells = sheet.Row(r).CellsUsed().Select(c => (Key: Key(Text(c)), Column: c.Address.ColumnNumber)).ToList();
            foreach (var (field, aliases) in Aliases)
            {
                string[] accepted = layout.Columns?.GetValueOrDefault(field) is { } custom ? [Key(custom)] : aliases;
                var hit = cells.FirstOrDefault(c => accepted.Contains(c.Key));
                if (hit.Column > 0) found[field] = hit.Column;
                else if (layout.Columns?.ContainsKey(field) == true && layout.HeaderRow != null) throw BridgeException.Invalid($"Row {r} has no column '{layout.Columns[field]}'.");
            }
            if ((found.ContainsKey("setsA") && found.ContainsKey("setsB")) || (found.ContainsKey("disciplineA") && found.ContainsKey("disciplineB"))) return (r, found);
        }
        return null;
    }

    private static ReadResult ReadList(IXLWorksheet sheet, int header, Dictionary<string, int> cols, Dictionary<string, List<string>> map, ExcelLayout layout, ClashTestSpec defaults)
    {
        var tests = new List<PlannedTest>(); int skipped = 0;
        // A heading such as "Tolerance (mm)" states the units for the whole column.
        string? headingUnits = cols.TryGetValue("tolerance", out int tc) && Regex.Match(Text(sheet.Cell(header, tc)), @"\b(mm|cm|m|ft|in)\b", RegexOptions.IgnoreCase) is { Success: true } m ? m.Value.ToLowerInvariant() : null;
        foreach (var row in sheet.RowsUsed().Where(r => r.RowNumber() > header))
        {
            string Get(string f) => cols.TryGetValue(f, out int c) ? Text(row.Cell(c)) : "";
            if (cols.Values.All(c => row.Cell(c).IsEmpty())) continue;
            if (Get("include").ToLowerInvariant() is "no" or "n" or "false" or "0") { skipped++; continue; }
            var item = new PlannedTest { Source = $"{sheet.Name}!row {row.RowNumber()}" };
            string a = Get("disciplineA"), b = Get("disciplineB");
            var spec = Copy(defaults); item.Spec = spec;
            spec.Name = Get("name") is { Length: > 0 } n ? n : null;
            spec.SetsA = Get("setsA") is { Length: > 0 } sa ? Split(sa, layout) : SetsFor(a, map, layout);
            spec.SetsB = Get("setsB") is { Length: > 0 } sb ? Split(sb, layout) : SetsFor(b, map, layout);
            if (Get("type") is { Length: > 0 } type) spec.Type = ClashTestSpec.NormalizeType(type);
            if (Get("toleranceUnits") is { Length: > 0 } u) spec.ToleranceUnits = u.ToLowerInvariant(); else if (headingUnits != null) spec.ToleranceUnits = headingUnits;
            if (Get("tolerance") is { Length: > 0 } t) ApplyTolerance(spec, t, item.Problems);
            foreach (var (token, value) in new[] { ("DISCIPLINE_A", a), ("DISCIPLINE_B", b), ("LEVEL", Get("level")), ("ZONE", Get("zone")) }) if (value != "") spec.Tokens![token] = value;
            tests.Add(item);
        }
        return new(sheet.Name, "list", tests, skipped > 0 ? [$"{skipped} row(s) are marked as not included."] : []);
    }

    private static void ApplyTolerance(ClashTestSpec spec, string text, List<string> problems)
    {
        var m = Regex.Match(text, @"^\s*([\d.,]+)\s*(mm|cm|m|ft|in)?\s*$", RegexOptions.IgnoreCase);
        // A comma is a decimal separator here; thousands separators are not accepted because they are ambiguous.
        if (m.Success && double.TryParse(m.Groups[1].Value.Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double v))
        {
            spec.Tolerance = v;
            if (m.Groups[2].Success) spec.ToleranceUnits = m.Groups[2].Value.ToLowerInvariant();
        }
        else problems.Add($"Tolerance '{text}' is not a number.");
    }

    /// <summary>The corner cell of a grid whose row and column headings share at least two codes.</summary>
    private static (int Row, int Column)? FindMatrix(IXLWorksheet sheet)
    {
        int lastRow = sheet.LastRowUsed()?.RowNumber() ?? 0, lastCol = sheet.LastColumnUsed()?.ColumnNumber() ?? 0;
        for (int r = 1; r <= Math.Min(lastRow, 20); r++)
            for (int c = 1; c <= Math.Min(lastCol, 10); c++)
            {
                var across = Across(sheet, r, c).Select(x => x.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (across.Count >= 2 && Down(sheet, r, c).Count(x => across.Contains(x.Code)) >= 2) return (r, c);
            }
        return null;
    }

    private static List<(string Code, int Index)> Across(IXLWorksheet s, int row, int col)
    {
        var list = new List<(string, int)>();
        for (int c = col + 1; Text(s.Cell(row, c)) is { Length: > 0 } t; c++) list.Add((t, c));
        return list;
    }

    private static List<(string Code, int Index)> Down(IXLWorksheet s, int row, int col)
    {
        var list = new List<(string, int)>();
        for (int r = row + 1; Text(s.Cell(r, col)) is { Length: > 0 } t; r++) list.Add((t, r));
        return list;
    }

    private static readonly Regex CellPattern = new(@"^(?<type>[a-z][a-z _-]*?)?\s*(?<tol>\d+(?:[.,]\d+)?\s*(?:mm|cm|m|ft|in)?)?$", RegexOptions.IgnoreCase);

    private static ReadResult ReadMatrix(IXLWorksheet sheet, (int Row, int Column) corner, Dictionary<string, List<string>> map, ExcelLayout layout, ClashTestSpec defaults)
    {
        var tests = new List<PlannedTest>(); var notes = new List<string>(); var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (a, r) in Down(sheet, corner.Row, corner.Column))
            foreach (var (b, c) in Across(sheet, corner.Row, corner.Column))
            {
                string text = Text(sheet.Cell(r, c));
                if (text.ToLowerInvariant() is "" or "-" or "no" or "n" or "n/a" or "na" or "0") continue;
                string address = sheet.Cell(r, c).Address.ToString()!;
                string pair = string.Join("|", new[] { a.ToUpperInvariant(), b.ToUpperInvariant() }.Order());
                // A full matrix states each pair twice; matching halves are one test, differing halves are a question.
                if (seen.TryGetValue(pair, out var earlier))
                {
                    notes.Add(earlier == text ? $"{address} repeats {a}/{b} from the other half of the matrix and was skipped." : $"{address} says '{text}' for {a}/{b} but the other half says '{earlier}'. The first was used; check which is right.");
                    continue;
                }
                seen[pair] = text;
                var item = new PlannedTest { Source = $"{sheet.Name}!{address}" };
                var spec = Copy(defaults); item.Spec = spec;
                spec.SetsA = SetsFor(a, map, layout); spec.SetsB = SetsFor(b, map, layout);
                spec.Tokens!["DISCIPLINE_A"] = a; spec.Tokens["DISCIPLINE_B"] = b;
                if (text.ToLowerInvariant() is not ("x" or "yes" or "y" or "1" or "✓"))
                {
                    var m = CellPattern.Match(text);
                    if (!m.Success) item.Problems.Add($"'{text}' is not understood. Use X, a type (H, HC, C, D), a tolerance, or both, e.g. 'C 50mm'.");
                    else
                    {
                        if (m.Groups["type"].Success) spec.Type = ClashTestSpec.NormalizeType(m.Groups["type"].Value);
                        if (m.Groups["tol"].Success) ApplyTolerance(spec, m.Groups["tol"].Value, item.Problems);
                    }
                }
                tests.Add(item);
            }
        return new(sheet.Name, "matrix", tests, notes);
    }

    private static ClashTestSpec Copy(ClashTestSpec d) => new()
    {
        Type = d.Type, Tolerance = d.Tolerance, ToleranceUnits = d.ToleranceUnits, MergeComposites = d.MergeComposites, GeometryA = d.GeometryA, GeometryB = d.GeometryB,
        SelfIntersectA = d.SelfIntersectA, SelfIntersectB = d.SelfIntersectB, Tokens = new Dictionary<string, string>(d.Tokens ?? [], StringComparer.OrdinalIgnoreCase)
    };

    // ---- writing ----

    public static string CheckOutput(string path, bool overwrite)
    {
        if (!Path.IsPathRooted(path) || Path.GetExtension(path).ToLowerInvariant() != ".xlsx") throw BridgeException.Invalid("The output path must be absolute and end in .xlsx.");
        if (!Directory.Exists(Path.GetDirectoryName(path))) throw new BridgeException(ErrorCodes.NotFound, "The output folder does not exist.");
        if (File.Exists(path) && !overwrite) throw new BridgeException(ErrorCodes.Conflict, $"'{path}' already exists. Ask the user before repeating with overwrite=true.");
        return path;
    }

    private static readonly string[] ListHeadings = ["Test Name", "Discipline A", "Selection A", "Discipline B", "Selection B", "Type", "Tolerance", "Units", "Level", "Zone", "Include"];

    private static void Table(IXLWorksheet sheet, int row, IReadOnlyList<string> headings)
    {
        for (int i = 0; i < headings.Count; i++) sheet.Cell(row, i + 1).Value = headings[i];
        var range = sheet.Range(row, 1, row, headings.Count);
        range.Style.Font.Bold = true; range.Style.Fill.BackgroundColor = XLColor.FromHtml("#1F3A4D"); range.Style.Font.FontColor = XLColor.White;
        sheet.SheetView.FreezeRows(row);
    }

    public static void WriteTemplate(string path)
    {
        using var book = new XLWorkbook();
        var matrix = book.AddWorksheet("Matrix"); string[] codes = ["ARC", "STR", "MECH", "ELEC", "PLUMB"];
        matrix.Cell(1, 1).Value = "Clash matrix";
        for (int i = 0; i < codes.Length; i++) { matrix.Cell(1, i + 2).Value = codes[i]; matrix.Cell(i + 2, 1).Value = codes[i]; }
        string[,] cells = { { "", "H 25mm", "H 25mm", "H 25mm", "H 25mm" }, { "", "", "H 10mm", "H 10mm", "H 10mm" }, { "", "", "", "C 50mm", "C 50mm" }, { "", "", "", "", "C 50mm" }, { "", "", "", "", "" } };
        for (int r = 0; r < 5; r++) for (int c = 0; c < 5; c++) matrix.Cell(r + 2, c + 2).Value = cells[r, c];
        matrix.Row(1).Style.Font.Bold = true; matrix.Column(1).Style.Font.Bold = true;
        matrix.Cell(9, 1).Value = "Cells: H hard, HC hard conservative, C clearance, D duplicate, X default settings, blank none. Add a tolerance if needed, e.g. C 50mm.";
        var map = book.AddWorksheet("Disciplines"); Table(map, 1, ["Code", "Sets (separate several with ;)"]);
        for (int i = 0; i < codes.Length; i++) { map.Cell(i + 2, 1).Value = codes[i]; map.Cell(i + 2, 2).Value = "Disciplines/" + codes[i]; }
        var list = book.AddWorksheet("Test list"); Table(list, 1, ListHeadings);
        string[] example = ["", "ARC", "", "STR", "", "Hard", "25", "mm", "L01", "Z01", "Yes"];
        for (int i = 0; i < example.Length; i++) list.Cell(2, i + 1).Value = example[i];
        foreach (var s in book.Worksheets) s.Columns().AdjustToContents(1, 8);
        book.SaveAs(path);
    }

    /// <summary>Writes existing tests in the list layout that Read accepts, plus a matrix of clash counts.</summary>
    public static int WriteTests(string path, JsonElement tests)
    {
        using var book = new XLWorkbook(); var list = book.AddWorksheet("Test list");
        Table(list, 1, [.. ListHeadings, "Last Run", "New", "Active", "Reviewed", "Approved", "Resolved", "Total"]);
        int row = 2; var pairs = new Dictionary<(string, string), int>(); var names = new List<string>();
        string Sets(JsonElement t, string side) => string.Join("; ", t.GetProperty(side).GetProperty("sets").EnumerateArray().Select(s => s.GetProperty("path").GetString()));
        foreach (var t in tests.EnumerateArray())
        {
            string a = Sets(t, "selectionA"), b = Sets(t, "selectionB"); var counts = t.GetProperty("results");
            string units = t.GetProperty("toleranceUnits").GetString() switch { "Meters" => "m", "Centimeters" => "cm", "Millimeters" => "mm", "Feet" => "ft", "Inches" => "in", var other => other! };
            list.Cell(row, 1).Value = t.GetProperty("name").GetString(); list.Cell(row, 3).Value = a; list.Cell(row, 5).Value = b;
            list.Cell(row, 6).Value = t.GetProperty("type").GetString(); list.Cell(row, 7).Value = t.GetProperty("tolerance").GetDouble(); list.Cell(row, 8).Value = units; list.Cell(row, 11).Value = "Yes";
            if (t.TryGetProperty("lastRun", out var run) && run.TryGetDateTime(out var when)) list.Cell(row, 12).Value = when;
            string[] states = ["new", "active", "reviewed", "approved", "resolved", "total"];
            for (int i = 0; i < states.Length; i++) list.Cell(row, 13 + i).Value = counts.GetProperty(states[i]).GetInt32();
            foreach (var n in new[] { a, b }) if (!names.Contains(n)) names.Add(n);
            pairs[(a, b)] = pairs.GetValueOrDefault((a, b)) + counts.GetProperty("total").GetInt32() - counts.GetProperty("resolved").GetInt32();
            row++;
        }
        list.Columns().AdjustToContents();
        var matrix = book.AddWorksheet("Open clashes"); matrix.Cell(1, 1).Value = "Unresolved clashes";
        for (int i = 0; i < names.Count; i++) { matrix.Cell(1, i + 2).Value = names[i]; matrix.Cell(i + 2, 1).Value = names[i]; }
        foreach (var ((a, b), n) in pairs) matrix.Cell(names.IndexOf(a) + 2, names.IndexOf(b) + 2).Value = n;
        matrix.Row(1).Style.Font.Bold = true; matrix.Column(1).Style.Font.Bold = true; matrix.Columns().AdjustToContents();
        book.SaveAs(path);
        return row - 2;
    }

    public static void WriteResults(string path, IReadOnlyList<JsonElement> results)
    {
        using var book = new XLWorkbook(); var sheet = book.AddWorksheet("Clashes");
        Table(sheet, 1, ["Test", "Group", "Clash", "Status", "Distance", "Level", "Grid", "Element A", "Model A", "Element B", "Model B", "Assigned To", "Approved By", "Created", "X", "Y", "Z", "Comments", "GUID"]);
        int row = 2;
        foreach (var entry in results)
        {
            var r = entry.GetProperty("result");
            string Get(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
            string Side(string side, string n) => r.TryGetProperty(side, out var e) ? Get(e, n) : "";
            string[] text = [entry.GetProperty("test").GetString()!, Get(r, "group"), Get(r, "name"), Get(r, "status"), "", Get(r, "level"), Get(r, "grid"), Side("elementA", "name"), Side("elementA", "model"), Side("elementB", "name"), Side("elementB", "model"), Get(r, "assignedTo"), Get(r, "approvedBy")];
            for (int i = 0; i < text.Length; i++) if (text[i] != "") sheet.Cell(row, i + 1).SetValue(text[i]);
            sheet.Cell(row, 5).Value = r.GetProperty("distance").GetDouble();
            if (r.TryGetProperty("created", out var created) && created.TryGetDateTime(out var when)) sheet.Cell(row, 14).Value = when;
            if (r.TryGetProperty("center", out var p)) for (int i = 0; i < 3; i++) sheet.Cell(row, 15 + i).Value = p[i].GetDouble();
            if (r.TryGetProperty("comments", out var comments)) sheet.Cell(row, 18).SetValue(string.Join("\n", comments.EnumerateArray().Select(c => $"{Get(c, "author")}: {Get(c, "text")}")));
            sheet.Cell(row, 19).SetValue(Get(r, "guid"));
            row++;
        }
        if (row > 2) sheet.Range(1, 1, row - 1, 19).SetAutoFilter();
        sheet.Columns().AdjustToContents(1, Math.Min(row, 200));
        book.SaveAs(path);
    }
}
