using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Autodesk.Navisworks.Api;
using Autodesk.Navisworks.Api.Clash;
using NavisworksMcp.Core;

namespace NavisworksMcp.AddIn
{
    /// <summary>Module 3: creating, editing, flipping and running clash tests.</summary>
    public static class ClashTestHandlers
    {
        public static void Register(Dictionary<string, Func<Document, Args, object>> map)
        {
            map["clash.list"] = List;
            map["clash.create"] = Create;
            map["clash.edit"] = Edit;
            map["clash.flip"] = Flip;
            map["clash.run"] = Run;
            map["clash.manage"] = (doc, a) => new ClashTree(doc).Manage(a);
        }

        private static string TypeName(ClashTestType t)
        {
            switch (t)
            {
                case ClashTestType.Hard: return "hard";
                case ClashTestType.HardConservative: return "hard_conservative";
                case ClashTestType.Clearance: return "clearance";
                case ClashTestType.Duplicate: return "duplicate";
                default: return "custom";
            }
        }

        private static ClashTestType TypeOf(string t)
        {
            switch (t)
            {
                case "hard": return ClashTestType.Hard;
                case "hard_conservative": return ClashTestType.HardConservative;
                case "clearance": return ClashTestType.Clearance;
                case "duplicate": return ClashTestType.Duplicate;
                default: throw BridgeException.Invalid("Unknown clash type '" + t + "'.");
            }
        }

        private static PrimitiveTypes GeometryOf(IEnumerable<string> names)
        {
            var result = PrimitiveTypes.None;
            foreach (var n in names)
                result |= n == "surfaces" ? PrimitiveTypes.Triangles : n == "lines" ? PrimitiveTypes.Lines : n == "points" ? PrimitiveTypes.Points
                    : throw BridgeException.Invalid("Unknown geometry type '" + n + "'.");
            return result == PrimitiveTypes.None ? PrimitiveTypes.Triangles : result;
        }

        private static List<string> GeometryNames(PrimitiveTypes p)
        {
            var names = new List<string>();
            if (p.HasFlag(PrimitiveTypes.Triangles)) names.Add("surfaces");
            if (p.HasFlag(PrimitiveTypes.Lines)) names.Add("lines");
            if (p.HasFlag(PrimitiveTypes.Points)) names.Add("points");
            return names;
        }

        private static object Side(Document doc, SetTree sets, ClashSelection s)
        {
            var references = new List<object>();
            foreach (var source in s.Selection.SelectionSources)
            {
                var item = sets.FromSource(source);
                references.Add(item != null ? (object)new { path = SavedTree.Path(item), guid = item.Guid } : new { path = "(not a selection set)", guid = Guid.Empty });
            }
            return new
            {
                sets = references, explicitElements = s.Selection.HasExplicitSelection ? s.Selection.ExplicitSelection.Count : 0,
                geometry = GeometryNames(s.PrimitiveTypes), selfIntersect = s.SelfIntersect
            };
        }

        public static object Describe(Document doc, ClashTest t)
        {
            var results = ClashResultHandlers.Flatten(t).ToList();
            var sets = new SetTree(doc);
            return new
            {
                name = t.DisplayName, guid = t.Guid, type = TypeName(t.TestType),
                tolerance = t.Tolerance, toleranceUnits = doc.Units.ToString(), mergeComposites = t.MergeComposites,
                // "Old" means the model or the settings changed since the last run.
                runState = t.Status.ToString().ToLowerInvariant(), lastRun = Items.Date(t.LastRun),
                selectionA = Side(doc, sets, t.SelectionA), selectionB = Side(doc, sets, t.SelectionB), rules = t.IgnoreRules.Where(r => r.IsEnabled).Select(r => r.DisplayName).ToList(),
                results = Counts(results), groups = t.Children.OfType<ClashResultGroup>().Count()
            };
        }

        public static object Counts(ICollection<ClashResult> r) => new
        {
            total = r.Count, @new = r.Count(x => x.Status == ClashResultStatus.New), active = r.Count(x => x.Status == ClashResultStatus.Active),
            reviewed = r.Count(x => x.Status == ClashResultStatus.Reviewed), approved = r.Count(x => x.Status == ClashResultStatus.Approved),
            resolved = r.Count(x => x.Status == ClashResultStatus.Resolved)
        };

        private static object List(Document doc, Args args)
        {
            var tree = new ClashTree(doc);
            if (args.Has("test")) return Describe(doc, tree.Resolve<ClashTest>(args.Get<string>("test")));
            return new
            {
                tests = tree.Tests().Select(t => Describe(doc, t)).ToList()
            };
        }

        private static void Fill(Document doc, ClashSelection side, IEnumerable<string> sets)
        {
            var tree = new SetTree(doc); var sources = new SelectionSourceCollection();
            // Linking to the set, not its elements, keeps the test current when the set changes.
            foreach (var s in sets) sources.Add(tree.Source(tree.Resolve<SavedItem>(s)));
            side.Selection.CopyFrom(sources);
        }

        private static double ToDocumentUnits(Document doc, double value, string units) =>
            units == null ? value : value * UnitConversion.ScaleFactor(Items.Unit(units), doc.Units);

        private static object Create(Document doc, Args args)
        {
            Items.RequireModel(doc);
            var spec = args.Get<ClashTestSpec>("spec") ?? throw BridgeException.Invalid("Parameter 'spec' is required.");
            if (string.IsNullOrWhiteSpace(spec.Name)) throw BridgeException.Invalid("The test needs a name.");
            var errors = spec.Validate();
            if (errors.Count > 0) throw BridgeException.Invalid(string.Join(" ", errors));
            var tree = new ClashTree(doc);
            if (tree.Tests().Any(t => string.Equals(t.DisplayName, spec.Name, StringComparison.OrdinalIgnoreCase)))
                throw new BridgeException(ErrorCodes.Conflict, "A clash test named '" + spec.Name + "' already exists.");
            var test = new ClashTest
            {
                DisplayName = spec.Name, CustomTestName = spec.Name, TestType = TypeOf(spec.Type),
                Tolerance = ToDocumentUnits(doc, spec.Tolerance, spec.ToleranceUnits), MergeComposites = spec.MergeComposites
            };
            Fill(doc, test.SelectionA, spec.SetsA); Fill(doc, test.SelectionB, spec.SetsB);
            test.SelectionA.PrimitiveTypes = GeometryOf(spec.GeometryA ?? new List<string>()); test.SelectionB.PrimitiveTypes = GeometryOf(spec.GeometryB ?? new List<string>());
            test.SelectionA.SelfIntersect = spec.SelfIntersectA; test.SelectionB.SelfIntersect = spec.SelfIntersectB;
            var added = (ClashTest)tree.Add(tree.Root, test);
            return Describe(doc, added);
        }

        /// <summary>
        /// Applies a settings change while protecting existing results. The API has no rollback, so a full copy is
        /// taken first and put back if any result goes missing.
        /// </summary>
        private static ClashTest ApplyEdit(ClashTree tree, ClashTest test, Action<ClashTest> change, Func<ClashTest, bool> confirmed)
        {
            var guid = test.Guid; var parent = test.Parent ?? tree.Root; int index = parent.Children.IndexOf(test);
            var before = Statuses(test);
            var backup = (ClashTest)test.CreateCopy();
            var edited = (ClashTest)test.CreateCopyWithoutChildren();
            change(edited);
            tree.Part.TestsEditTestFromCopy(test, edited);
            var after = (ClashTest)parent.Children[index];
            if (Same(before, Statuses(after)))
                return confirmed(after) ? after : throw new BridgeException(ErrorCodes.NotVerified, "Navisworks did not apply the change to '" + after.DisplayName + "'.");
            tree.Part.TestsReplaceWithCopy(parent, index, backup);
            bool restored = Same(before, Statuses((ClashTest)parent.Children[index]));
            throw new BridgeException(ErrorCodes.Unsupported, "Navisworks would discard existing clash results for this change, so "
                + (restored ? "the test was restored unchanged." : "a restore was attempted but could NOT be verified; check the test before saving.")
                + " Duplicate the test and change the copy instead.");
        }

        private static Dictionary<Guid, ClashResultStatus> Statuses(ClashTest t) => ClashResultHandlers.Flatten(t).ToDictionary(r => r.Guid, r => r.Status);
        private static bool Same(Dictionary<Guid, ClashResultStatus> a, Dictionary<Guid, ClashResultStatus> b) =>
            a.Count == b.Count && a.All(p => b.TryGetValue(p.Key, out var s) && s == p.Value);

        private static object Edit(Document doc, Args args)
        {
            var tree = new ClashTree(doc);
            var test = tree.Resolve<ClashTest>(args.Required("test"));
            double? tolerance = args.Has("tolerance") ? ToDocumentUnits(doc, args.Get<double>("tolerance"), args.Get<string>("toleranceUnits")) : (double?)null;
            var type = args.Has("type") ? TypeOf(args.Get<string>("type")) : test.TestType;
            double final = tolerance ?? test.Tolerance;
            if (final < 0 || double.IsNaN(final)) throw BridgeException.Invalid("Tolerance must be zero or more.");
            if (type == ClashTestType.Clearance && final == 0) throw BridgeException.Invalid("A clearance test needs a tolerance greater than zero.");
            var after = ApplyEdit(tree, test, t =>
            {
                t.TestType = type; t.Tolerance = final;
                if (args.Has("mergeComposites")) t.MergeComposites = args.Get<bool>("mergeComposites");
                if (args.Has("setsA")) Fill(doc, t.SelectionA, args.Strings("setsA"));
                if (args.Has("setsB")) Fill(doc, t.SelectionB, args.Strings("setsB"));
                if (args.Has("geometryA")) t.SelectionA.PrimitiveTypes = GeometryOf(args.Strings("geometryA"));
                if (args.Has("geometryB")) t.SelectionB.PrimitiveTypes = GeometryOf(args.Strings("geometryB"));
                if (args.Has("selfIntersectA")) t.SelectionA.SelfIntersect = args.Get<bool>("selfIntersectA");
                if (args.Has("selfIntersectB")) t.SelectionB.SelfIntersect = args.Get<bool>("selfIntersectB");
            }, t => t.TestType == type && Math.Abs(t.Tolerance - final) < 1e-9);
            return Describe(doc, after);
        }

        private static string Fingerprint(ClashSelection s) =>
            s.PrimitiveTypes + "|" + s.SelfIntersect + "|" + string.Join(",", s.Selection.SelectionSources.Select(x => x.ToString() + x.GetRoot()))
            + "|" + (s.Selection.HasExplicitSelection ? string.Join(",", s.Selection.ExplicitSelection.Select(i => i.InstanceHashCode)) : "");

        private static object Flip(Document doc, Args args)
        {
            var tree = new ClashTree(doc);
            var test = tree.Resolve<ClashTest>(args.Required("test"));
            string a = Fingerprint(test.SelectionA), b = Fingerprint(test.SelectionB);
            var after = ApplyEdit(tree, test, t =>
            {
                t.SelectionA.CopyFrom(test.SelectionB);
                t.SelectionB.CopyFrom(test.SelectionA);
            }, t => Fingerprint(t.SelectionA) == b && Fingerprint(t.SelectionB) == a);
            if (args.Has("newName")) after = (ClashTest)tree.Rename(after, args.Required("newName"));
            return new
            {
                flipped = true, historyPreserved = true, test = Describe(doc, after),
                note = "Existing results still list their elements in the original A/B order until the test is run again."
            };
        }

        /// <summary>Runs one test and reports what changed. Callers loop, so Navisworks stays responsive between tests.</summary>
        private static object Run(Document doc, Args args)
        {
            Items.RequireModel(doc);
            var tree = new ClashTree(doc);
            var test = tree.Resolve<ClashTest>(args.Required("test"));
            var guid = test.Guid; var parent = test.Parent ?? tree.Root; int index = parent.Children.IndexOf(test);
            var before = Statuses(test); bool first = Items.Date(test.LastRun) == null;
            var clock = Stopwatch.StartNew();
            tree.Part.TestsRunTest(test);
            clock.Stop();
            var after = (ClashTest)parent.Children[index];
            if (after.Status != ClashTestStatus.Complete || Items.Date(after.LastRun) == null)
                throw new BridgeException(ErrorCodes.NotVerified, "Navisworks did not complete the run of '" + after.DisplayName + "' (state: " + after.Status + "). It may have been cancelled.");
            var results = ClashResultHandlers.Flatten(after).ToList();
            var now = results.ToDictionary(r => r.Guid, r => r);
            var introduced = results.Where(r => !before.ContainsKey(r.Guid)).ToList();
            var resolved = results.Where(r => r.Status == ClashResultStatus.Resolved && before.TryGetValue(r.Guid, out var s) && s != ClashResultStatus.Resolved).ToList();
            var changed = results.Where(r => r.Status != ClashResultStatus.Resolved && before.TryGetValue(r.Guid, out var s) && s != r.Status).ToList();
            int limit = args.Limit(20, 200);
            object Short(ClashResult r) => new { name = r.DisplayName, guid = r.Guid };
            return new
            {
                name = after.DisplayName, guid = after.Guid, ran = true, seconds = Math.Round(clock.Elapsed.TotalSeconds, 2), lastRun = after.LastRun, counts = Counts(results),
                comparison = first ? null : new
                {
                    introducedCount = introduced.Count, introduced = introduced.Take(limit).Select(Short).ToList(),
                    resolvedCount = resolved.Count, resolved = resolved.Take(limit).Select(Short).ToList(),
                    statusChangedCount = changed.Count,
                    statusChanged = changed.Take(limit).Select(r => new { name = r.DisplayName, guid = r.Guid, from = before[r.Guid].ToString().ToLowerInvariant(), to = r.Status.ToString().ToLowerInvariant() }).ToList(),
                    noLongerListed = before.Keys.Count(k => !now.ContainsKey(k))
                }
            };
        }
    }
}
