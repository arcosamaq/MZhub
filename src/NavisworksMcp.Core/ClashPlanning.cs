#nullable enable
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace NavisworksMcp.Core
{
    /// <summary>Everything needed to create one clash test.</summary>
    public class ClashTestSpec
    {
        [Description("Test name. In bulk creation, leave empty to apply the naming template.")]
        public string? Name { get; set; }
        [Description("Selection A: selection/search sets given as GUID, 'Folder/Set' path, or unique name.")]
        public List<string> SetsA { get; set; } = new List<string>();
        [Description("Selection B: selection/search sets given as GUID, 'Folder/Set' path, or unique name.")]
        public List<string> SetsB { get; set; } = new List<string>();
        [Description("hard, hard_conservative, clearance or duplicate. Default hard.")]
        public string Type { get; set; } = "hard";
        [Description("Tolerance, in toleranceUnits.")]
        public double Tolerance { get; set; }
        [Description("Units of the tolerance: m, cm, mm, ft, in. Default: the document's units.")]
        public string? ToleranceUnits { get; set; }
        [Description("Treat composite objects as one item (merge composites). Default true.")]
        public bool MergeComposites { get; set; } = true;
        [Description("Geometry for A: any of surfaces, lines, points. Default surfaces.")]
        public List<string>? GeometryA { get; set; }
        [Description("Geometry for B: any of surfaces, lines, points. Default surfaces.")]
        public List<string>? GeometryB { get; set; }
        [Description("Also test selection A against itself.")]
        public bool SelfIntersectA { get; set; }
        [Description("Also test selection B against itself.")]
        public bool SelfIntersectB { get; set; }
        [Description("Values for naming-template tokens, e.g. DISCIPLINE_A, LEVEL, ZONE.")]
        public Dictionary<string, string>? Tokens { get; set; }

        public static readonly string[] Types = { "hard", "hard_conservative", "clearance", "duplicate" };
        public static readonly string[] Geometry = { "surfaces", "lines", "points" };
        public static readonly string[] UnitNames = { "m", "cm", "mm", "ft", "in" };

        public List<string> Validate()
        {
            var errors = new List<string>();
            if (SetsA.Count == 0) errors.Add("Selection A is empty.");
            if (SetsB.Count == 0) errors.Add("Selection B is empty.");
            if (!Types.Contains(Type)) errors.Add("Unknown clash type '" + Type + "'. Use " + string.Join(", ", Types) + ".");
            if (double.IsNaN(Tolerance) || double.IsInfinity(Tolerance) || Tolerance < 0) errors.Add("Tolerance must be zero or more.");
            if (Type == "clearance" && Tolerance == 0) errors.Add("A clearance test needs a tolerance greater than zero.");
            if (ToleranceUnits != null && !UnitNames.Contains(ToleranceUnits)) errors.Add("Unknown tolerance units '" + ToleranceUnits + "'. Use " + string.Join(", ", UnitNames) + ".");
            foreach (var g in (GeometryA ?? new List<string>()).Concat(GeometryB ?? new List<string>()))
                if (!Geometry.Contains(g)) errors.Add("Unknown geometry type '" + g + "'. Use " + string.Join(", ", Geometry) + ".");
            return errors;
        }

        /// <summary>Accepts the spellings people use in spreadsheets.</summary>
        public static string NormalizeType(string? text)
        {
            var key = Regex.Replace((text ?? "").Trim().ToLowerInvariant(), "[^a-z]", "");
            switch (key)
            {
                case "": case "h": case "hard": return "hard";
                case "hc": case "hardconservative": case "conservative": return "hard_conservative";
                case "c": case "clearance": case "soft": return "clearance";
                case "d": case "duplicate": case "duplicates": return "duplicate";
                default: return (text ?? "").Trim();
            }
        }
    }

    /// <summary>
    /// A user-defined name pattern such as CL-{DISCIPLINE_A}-{DISCIPLINE_B}-{LEVEL}-{TYPE}-{SEQ:000}.
    /// Text in square brackets is dropped when a token inside it has no value: CL-{TYPE}[-{ZONE}].
    /// </summary>
    public class NamingTemplate
    {
        private static readonly Regex Token = new Regex(@"\{([A-Za-z][A-Za-z0-9_]*)(?::(0+))?\}");
        private static readonly Regex Optional = new Regex(@"\[([^\[\]]*)\]");
        public const string Default = "CL-{DISCIPLINE_A}-{DISCIPLINE_B}[-{LEVEL}]-{TYPE}[-{ZONE}]";
        public string Pattern { get; }

        public NamingTemplate(string pattern)
        {
            if (string.IsNullOrWhiteSpace(pattern)) throw BridgeException.Invalid("The naming template is empty.");
            var rest = Token.Replace(Optional.Replace(pattern, "$1"), "");
            if (rest.IndexOfAny(new[] { '{', '}', '[', ']' }) >= 0)
                throw BridgeException.Invalid("The naming template '" + pattern + "' has unbalanced or invalid braces or brackets.");
            Pattern = pattern;
        }

        public bool UsesSequence => Token.Matches(Pattern).Cast<Match>().Any(IsSequence);
        private static bool IsSequence(Match m) => m.Groups[1].Value.Equals("SEQ", StringComparison.OrdinalIgnoreCase);

        public string Format(IDictionary<string, string> tokens, int sequence)
        {
            var values = new Dictionary<string, string>(tokens, StringComparer.OrdinalIgnoreCase);
            string? Lookup(Match m)
            {
                if (IsSequence(m)) return sequence.ToString(new string('0', Math.Max(1, m.Groups[2].Length)), CultureInfo.InvariantCulture);
                return values.TryGetValue(m.Groups[1].Value, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;
            }
            string text = Optional.Replace(Pattern, o => Token.Matches(o.Value).Cast<Match>().All(m => Lookup(m) != null) ? o.Groups[1].Value : "");
            var missing = Token.Matches(text).Cast<Match>().Where(m => Lookup(m) == null).Select(m => m.Groups[1].Value).Distinct().ToList();
            if (missing.Count > 0)
                throw BridgeException.Invalid("No value for naming token(s): " + string.Join(", ", missing) + ".");
            return Token.Replace(text, m => Lookup(m)!);
        }

        /// <summary>Matches names this template could have produced.</summary>
        public Regex ToRegex()
        {
            var sb = new System.Text.StringBuilder("^");
            int i = 0;
            while (i < Pattern.Length)
            {
                var m = Token.Match(Pattern, i);
                if (m.Success && m.Index == i) { sb.Append(IsSequence(m) ? @"\d{" + Math.Max(1, m.Groups[2].Length) + ",}" : ".+?"); i += m.Length; continue; }
                char c = Pattern[i++];
                sb.Append(c == '[' ? "(?:" : c == ']' ? ")?" : Regex.Escape(c.ToString()));
            }
            return new Regex(sb.Append('$').ToString());
        }
    }

    public class PlannedTest
    {
        public ClashTestSpec Spec { get; set; } = new ClashTestSpec();
        public string Status { get; set; } = "ready";
        public List<string> Problems { get; set; } = new List<string>();
        [Description("Where the entry came from, e.g. an Excel cell.")]
        public string? Source { get; set; }
    }

    public class Discipline
    {
        [Description("Short code used in names, e.g. ARC.")]
        public string Code { get; set; } = "";
        [Description("Sets that make up this discipline: GUID, 'Folder/Set' path, or unique name.")]
        public List<string> Sets { get; set; } = new List<string>();
    }

    public static class ClashPlanner
    {
        /// <summary>Every unordered pair, skipping exclusions such as "ARC:STR" in either order.</summary>
        public static List<ClashTestSpec> Combine(IList<Discipline> disciplines, IEnumerable<string>? exclude, bool includeSelf, ClashTestSpec common)
        {
            var duplicate = disciplines.GroupBy(d => d.Code, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
            if (duplicate != null) throw BridgeException.Invalid("Discipline code '" + duplicate.Key + "' is listed more than once.");
            var known = new HashSet<string>(disciplines.Select(d => d.Code), StringComparer.OrdinalIgnoreCase);
            var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in exclude ?? Enumerable.Empty<string>())
            {
                var p = pair.Split(':');
                if (p.Length != 2 || !known.Contains(p[0].Trim()) || !known.Contains(p[1].Trim()))
                    throw BridgeException.Invalid("Exclusion '" + pair + "' must be 'CODE:CODE' using the listed discipline codes.");
                skip.Add(PairKey(p[0].Trim(), p[1].Trim()));
            }
            var specs = new List<ClashTestSpec>();
            for (int i = 0; i < disciplines.Count; i++)
                for (int j = includeSelf ? i : i + 1; j < disciplines.Count; j++)
                {
                    var a = disciplines[i]; var b = disciplines[j];
                    if (skip.Contains(PairKey(a.Code, b.Code))) continue;
                    var tokens = new Dictionary<string, string>(common.Tokens ?? new Dictionary<string, string>())
                    { ["DISCIPLINE_A"] = a.Code, ["DISCIPLINE_B"] = b.Code };
                    specs.Add(new ClashTestSpec
                    {
                        SetsA = a.Sets.ToList(), SetsB = b.Sets.ToList(), Type = common.Type, Tolerance = common.Tolerance,
                        ToleranceUnits = common.ToleranceUnits, MergeComposites = common.MergeComposites,
                        GeometryA = common.GeometryA, GeometryB = common.GeometryB,
                        SelfIntersectA = common.SelfIntersectA, SelfIntersectB = common.SelfIntersectB,
                        Tokens = tokens
                    });
                }
            return specs;
        }

        private static string PairKey(string a, string b) =>
            string.Compare(a, b, StringComparison.OrdinalIgnoreCase) <= 0 ? a + "\n" + b : b + "\n" + a;

        /// <summary>
        /// Names, validates and de-duplicates the proposed tests. Nothing is created here.
        /// </summary>
        /// <param name="resolveSet">Returns null when the set reference is valid, otherwise the problem.</param>
        public static List<PlannedTest> Plan(IEnumerable<PlannedTest> proposed, NamingTemplate template,
            IEnumerable<string> existingNames, Func<string, string?> resolveSet, int firstSequence = 1)
        {
            var taken = new HashSet<string>(existingNames, StringComparer.OrdinalIgnoreCase);
            var planned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var result = new List<PlannedTest>();
            int seq = firstSequence;
            foreach (var item in proposed)
            {
                var spec = item.Spec;
                item.Problems.AddRange(spec.Validate());
                foreach (var set in spec.SetsA.Concat(spec.SetsB).Distinct())
                {
                    var problem = resolveSet(set);
                    if (problem != null) item.Problems.Add(problem);
                }
                bool generated = string.IsNullOrWhiteSpace(spec.Name);
                if (generated)
                {
                    try
                    {
                        var tokens = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["TYPE"] = spec.Type.ToUpperInvariant() };
                        foreach (var t in spec.Tokens ?? new Dictionary<string, string>()) tokens[t.Key] = t.Value;
                        string name = template.Format(tokens, seq);
                        // Only a sequence token can make a taken name free; otherwise the clash is reported below.
                        while (template.UsesSequence && (taken.Contains(name) || planned.Contains(name))) name = template.Format(tokens, ++seq);
                        if (template.UsesSequence) seq++;
                        spec.Name = name;
                    }
                    catch (BridgeException e) { item.Problems.Add(e.Message); }
                }
                if (!string.IsNullOrWhiteSpace(spec.Name))
                {
                    if (taken.Contains(spec.Name!)) item.Problems.Add("A test named '" + spec.Name + "' already exists.");
                    else if (!planned.Add(spec.Name!)) item.Problems.Add("The name '" + spec.Name + "' is used more than once in this plan.");
                }
                string signature = Signature(spec);
                if (seen.TryGetValue(signature, out var other)) item.Problems.Add("Same selections, type and tolerance as '" + other + "'.");
                else seen[signature] = spec.Name ?? item.Source ?? "another entry";
                item.Status = item.Problems.Count == 0 ? "ready" : "invalid";
                result.Add(item);
            }
            return result;
        }

        private static string Signature(ClashTestSpec s)
        {
            string a = string.Join("|", s.SetsA.OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
            string b = string.Join("|", s.SetsB.OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
            return PairKey(a, b) + "\n" + s.Type + "\n" + s.Tolerance.ToString("R", CultureInfo.InvariantCulture) + s.ToleranceUnits;
        }
    }

    public static class Proximity
    {
        /// <summary>
        /// Single-linkage clustering: points closer than the tolerance share a cluster, directly or through a chain.
        /// Returns one cluster number per point, numbered in order of first appearance.
        /// </summary>
        public static int[] Cluster(IList<double[]> points, double tolerance)
        {
            if (!(tolerance > 0)) throw BridgeException.Invalid("The proximity tolerance must be greater than zero.");
            var parent = Enumerable.Range(0, points.Count).ToArray();
            int Find(int i) { while (parent[i] != i) i = parent[i] = parent[parent[i]]; return i; }
            var cells = new Dictionary<(long, long, long), List<int>>();
            for (int i = 0; i < points.Count; i++)
            {
                var p = points[i];
                long cx = (long)Math.Floor(p[0] / tolerance), cy = (long)Math.Floor(p[1] / tolerance), cz = (long)Math.Floor(p[2] / tolerance);
                for (long x = cx - 1; x <= cx + 1; x++) for (long y = cy - 1; y <= cy + 1; y++) for (long z = cz - 1; z <= cz + 1; z++)
                    if (cells.TryGetValue((x, y, z), out var near))
                        foreach (int j in near)
                        {
                            double dx = p[0] - points[j][0], dy = p[1] - points[j][1], dz = p[2] - points[j][2];
                            if (dx * dx + dy * dy + dz * dz <= tolerance * tolerance) parent[Find(i)] = Find(j);
                        }
                if (!cells.TryGetValue((cx, cy, cz), out var cell)) cells[(cx, cy, cz)] = cell = new List<int>();
                cell.Add(i);
            }
            var numbers = new Dictionary<int, int>();
            var result = new int[points.Count];
            for (int i = 0; i < points.Count; i++)
            {
                int root = Find(i);
                if (!numbers.TryGetValue(root, out int n)) numbers[root] = n = numbers.Count;
                result[i] = n;
            }
            return result;
        }
    }
}
