using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Navisworks.Api;
using Autodesk.Navisworks.Api.Clash;
using NavisworksMcp.Core;

namespace NavisworksMcp.AddIn
{
    /// <summary>Module 5: clash results, their review state, and native clash groups.</summary>
    public static class ClashResultHandlers
    {
        public static void Register(Dictionary<string, Func<Document, Args, object>> map)
        {
            map["results.list"] = List;
            map["results.update"] = Update;
            map["results.group"] = Group;
            map["results.ungroup"] = Ungroup;
        }

        public static IEnumerable<ClashResult> Flatten(GroupItem parent)
        {
            foreach (SavedItem child in parent.Children)
                if (child is ClashResult r) yield return r;
                else if (child is ClashResultGroup g) foreach (var nested in Flatten(g)) yield return nested;
        }

        private static ModelItem ItemA(ClashResult r) => r.CompositeItem1 ?? r.Item1;
        private static ModelItem ItemB(ClashResult r) => r.CompositeItem2 ?? r.Item2;

        /// <summary>The grid level at or just below a point, which is how people name the storey a clash is on.</summary>
        private static string Level(Document doc, Point3D p)
        {
            var system = doc.Grids.ActiveSystem;
            if (system == null || p == null || system.Levels.Count == 0) return null;
            var up = system.UpDirection; double height = (p.X - system.Origin.X) * up.X + (p.Y - system.Origin.Y) * up.Y + (p.Z - system.Origin.Z) * up.Z;
            return (system.Levels.Where(l => l.Elevation <= height).OrderByDescending(l => l.Elevation).FirstOrDefault() ?? system.Levels.OrderBy(l => l.Elevation).First()).DisplayName;
        }

        /// <summary>Without a grid system, use the level layer that Revit and similar exporters put elements in.</summary>
        private static string Level(Document doc, ClashResult r) =>
            Level(doc, r.Center) ?? LayerOf(ItemA(r)) ?? LayerOf(ItemB(r));
        private static string LayerOf(ModelItem item) => item?.AncestorsAndSelf.FirstOrDefault(i => i.IsLayer)?.DisplayName;

        private static string Grid(Document doc, Point3D p)
        {
            var hit = p == null ? null : doc.Grids.ActiveSystem?.ClosestIntersection(p);
            return hit?.Line1 == null || hit.Line2 == null ? null : hit.Line1.DisplayName + "-" + hit.Line2.DisplayName;
        }

        private static ClashResultStatus Status(string text) =>
            Enum.TryParse(text, true, out ClashResultStatus s) && Enum.IsDefined(typeof(ClashResultStatus), s) ? s
                : throw BridgeException.Invalid("Unknown status '" + text + "'. Use new, active, reviewed, approved or resolved.");

        private static HashSet<ModelItem> SetItems(Document doc, string set) => new HashSet<ModelItem>(new SetTree(doc).Resolve<SelectionSet>(set).GetSelectedItems(doc));

        // Sets may hold an object, its parent or its geometry, so check the clashing item's whole ancestry.
        private static bool Inside(ModelItem item, HashSet<ModelItem> set) => item != null && item.AncestorsAndSelf.Any(set.Contains);
        private static bool Involves(ClashResult r, HashSet<ModelItem> set) => Inside(r.Item1, set) || Inside(r.Item2, set) || Inside(r.CompositeItem1, set) || Inside(r.CompositeItem2, set);

        private static List<ClashResult> Filter(Document doc, ClashTest test, Args args)
        {
            IEnumerable<ClashResult> results = Flatten(test);
            var statuses = args.Strings("statuses").Select(Status).ToList();
            if (statuses.Count > 0) results = results.Where(r => statuses.Contains(r.Status));
            var guids = new HashSet<Guid>(args.Strings("results").Select(g => Guid.TryParse(g, out var id) ? id : throw BridgeException.Invalid("'" + g + "' is not a result GUID.")));
            if (guids.Count > 0) results = results.Where(r => guids.Contains(r.Guid));
            if (args.Has("minDistance")) { double d = args.Get<double>("minDistance"); results = results.Where(r => r.Distance >= d); }
            if (args.Has("maxDistance")) { double d = args.Get<double>("maxDistance"); results = results.Where(r => r.Distance <= d); }
            if (args.Has("level")) { string l = args.Get<string>("level"); results = results.Where(r => string.Equals(Level(doc, r), l, StringComparison.OrdinalIgnoreCase)); }
            if (args.Has("group")) { string g = args.Get<string>("group"); results = results.Where(r => r.Parent is ClashResultGroup p && (p.Guid.ToString() == g || string.Equals(p.DisplayName, g, StringComparison.OrdinalIgnoreCase))); }
            foreach (var name in args.Strings("involvingSets")) { var set = SetItems(doc, name); results = results.Where(r => Involves(r, set)); }
            var list = results.ToList();
            if (guids.Count > 0 && list.Count < guids.Count && statuses.Count == 0) throw new BridgeException(ErrorCodes.NotFound, (guids.Count - list.Count) + " of the given result GUIDs are not in '" + test.DisplayName + "'.");
            return list;
        }

        private static object Person(Assignee a) => a != null && a.Assigned ? a.DisplayName : null;

        private static object Describe(Document doc, ClashResult r) => new
        {
            guid = r.Guid, name = r.DisplayName, status = r.Status.ToString().ToLowerInvariant(), distance = r.Distance, description = r.Description,
            center = Items.Point(r.Center), level = Level(doc, r), grid = Grid(doc, r.Center), group = (r.Parent as ClashResultGroup)?.DisplayName,
            created = Items.Date(r.CreatedTime), approved = Items.Date(r.ApprovedTime), approvedBy = Person(r.ApprovedBy), assignedTo = Person(r.AssignedTo), resolved = Items.Date(r.ResolvedTime),
            comments = r.Comments.Count == 0 ? null : r.Comments.Select(c => new { author = c.Author, text = c.Body, status = c.Status.ToString(), date = c.CreationDate }).ToList(),
            elementA = Items.Brief(doc, ItemA(r)), elementB = Items.Brief(doc, ItemB(r))
        };

        private static object List(Document doc, Args args)
        {
            var tree = new ClashTree(doc);
            var tests = args.Has("test") ? new List<ClashTest> { tree.Resolve<ClashTest>(args.Get<string>("test")) } : tree.Tests().ToList();
            var all = tests.SelectMany(t => Filter(doc, t, args).Select(r => new { Test = t, Result = r })).ToList();
            int limit = args.Limit(50, 500);
            return new
            {
                total = all.Count, offset = args.Offset, units = doc.Units.ToString(), counts = ClashTestHandlers.Counts(all.Select(x => x.Result).ToList()),
                neverRun = tests.Where(t => Items.Date(t.LastRun) == null).Select(t => t.DisplayName).ToList(),
                results = all.Skip(args.Offset).Take(limit).Select(x => new { test = x.Test.DisplayName, result = Describe(doc, x.Result) }).ToList()
            };
        }

        private static object Update(Document doc, Args args)
        {
            var tree = new ClashTree(doc); var test = tree.Resolve<ClashTest>(args.Required("test"));
            if (args.Strings("results").Count == 0) throw BridgeException.Invalid("List the result GUIDs to update.");
            var ids = Filter(doc, test, args).Select(r => r.Guid).ToList();
            string user = args.Get<string>("user") ?? Environment.UserName;
            var status = args.Has("status") ? Status(args.Get<string>("status")) : (ClashResultStatus?)null;
            string assign = args.Get<string>("assignTo"), comment = args.Get<string>("comment"), description = args.Get<string>("description");
            if (status == null && assign == null && comment == null && description == null) throw BridgeException.Invalid("Give status, assignTo, comment or description.");
            foreach (var id in ids)
            {
                IClashResult Live() => (IClashResult)tree.Find(id) ?? throw new BridgeException(ErrorCodes.NotVerified, "Result " + id + " disappeared during the update.");
                if (status != null)
                {
                    tree.Part.TestsEditResultStatus(Live(), status.Value, new Assignee(user));
                    if (Live().Status != status) throw new BridgeException(ErrorCodes.NotVerified, "Navisworks did not change the status of " + Live().DisplayName + ".");
                }
                if (assign != null) tree.Part.TestsEditResultAssignedTo(Live(), assign == "" ? new Assignee() : new Assignee(assign));
                if (description != null) tree.Part.TestsEditResultDescription(Live(), description);
                if (comment != null)
                {
                    var comments = new CommentCollection(Live().Comments); int before = comments.Count;
                    comments.Add(doc.CreateCommentWithUniqueId(comment, CommentStatus.New, user));
                    tree.Part.TestsEditResultComments(Live(), comments);
                    if (Live().Comments.Count != before + 1) throw new BridgeException(ErrorCodes.NotVerified, "Navisworks did not store the comment on " + Live().DisplayName + ".");
                }
            }
            return new { updated = ids.Count, status = status?.ToString().ToLowerInvariant(), assignedTo = assign, commentAdded = comment != null };
        }

        private static string PropertyOf(ModelItem item, string category, string property)
        {
            for (var i = item; i != null; i = i.Parent)
            {
                var p = i.PropertyCategories.FindPropertyByDisplayName(category, property);
                if (p != null) return Items.Value(p.Value)?.ToString();
            }
            return null;
        }

        /// <summary>
        /// Puts clashes that share every rule's value into real Clash Detective groups. 'proximity' then splits
        /// each of those by distance between clash points.
        /// </summary>
        private static object Group(Document doc, Args args)
        {
            var tree = new ClashTree(doc); var test = tree.Resolve<ClashTest>(args.Required("test"));
            var rules = args.Strings("by"); if (rules.Count == 0) throw BridgeException.Invalid("Parameter 'by' needs at least one rule.");
            string category = args.Get<string>("category"), property = args.Get<string>("property");
            var sets = rules.Contains("set") ? args.Strings("disciplineSets").Select(s => new { Name = s, Items = SetItems(doc, s) }).ToList() : null;
            if (sets != null && sets.Count == 0) throw BridgeException.Invalid("Rule 'set' needs disciplineSets.");
            if (rules.Any(r => r.StartsWith("property_")) && (category == null || property == null)) throw BridgeException.Invalid("Property rules need category and property.");

            string SetOf(ModelItem i) => sets.FirstOrDefault(s => Inside(i, s.Items))?.Name;
            // First value identifies the group, second is what people read.
            (string Key, string Label) Element(ModelItem i) => i == null ? ("?", "unknown") : (Items.Id(doc, i), Items.Name(i));
            (string Key, string Label) Evaluate(string rule, ClashResult r)
            {
                (string, string) Text(string s) => (s ?? "", string.IsNullOrEmpty(s) ? "none" : s);
                switch (rule)
                {
                    case "level": return Text(Level(doc, r));
                    case "grid": return Text(Grid(doc, r.Center));
                    case "status": return Text(r.Status.ToString());
                    case "element_a": return Element(ItemA(r));
                    case "element_b": return Element(ItemB(r));
                    case "element_pair": var a = Element(ItemA(r)); var b = Element(ItemB(r)); return (a.Key + "|" + b.Key, a.Label + " x " + b.Label);
                    case "model_a": return Text(ItemA(r) == null ? null : Items.SourceFile(ItemA(r)));
                    case "model_b": return Text(ItemB(r) == null ? null : Items.SourceFile(ItemB(r)));
                    case "type_a": return Text(ItemA(r)?.ClassDisplayName);
                    case "type_b": return Text(ItemB(r)?.ClassDisplayName);
                    case "property_a": return Text(PropertyOf(ItemA(r), category, property));
                    case "property_b": return Text(PropertyOf(ItemB(r), category, property));
                    case "set": return Text((SetOf(ItemA(r)) ?? "other") + " x " + (SetOf(ItemB(r)) ?? "other"));
                    default: throw BridgeException.Invalid("Unknown grouping rule '" + rule + "'.");
                }
            }

            var keyRules = rules.Where(r => r != "proximity").ToList();
            bool regroup = args.Get("includeGrouped", false);
            var candidates = Filter(doc, test, args).Where(r => regroup || !(r.Parent is ClashResultGroup)).ToList();
            var buckets = candidates
                .Select(r => { var v = keyRules.Select(k => Evaluate(k, r)).ToList(); return new { Result = r, Key = string.Join("\n", v.Select(x => x.Key)), Label = string.Join(" | ", v.Select(x => x.Label)) }; })
                .GroupBy(x => x.Key).Select(g => (Label: g.First().Label, Results: g.Select(x => x.Result).ToList())).ToList();
            if (rules.Contains("proximity"))
            {
                double tolerance = args.Get<double>("proximityTolerance") * (args.Has("proximityUnits") ? UnitConversion.ScaleFactor(Items.Unit(args.Get<string>("proximityUnits")), doc.Units) : 1);
                buckets = buckets.SelectMany(b =>
                {
                    var cluster = Proximity.Cluster(b.Results.Select(r => Items.Point(r.Center)).ToList(), tolerance);
                    return b.Results.Select((r, i) => (r, i)).GroupBy(x => cluster[x.i])
                        .Select(g => (Label: (b.Label == "" ? "" : b.Label + " | ") + "Cluster " + (g.Key + 1).ToString("000"), Results: g.Select(x => x.r).ToList()));
                }).ToList();
            }
            int minimum = Math.Max(1, args.Get("minGroupSize", 2));
            var plan = buckets.Where(b => b.Results.Count >= minimum).OrderByDescending(b => b.Results.Count).ToList();

            // Different elements can share a name, so number repeated labels.
            var used = new HashSet<string>(test.Children.OfType<ClashResultGroup>().Select(g => g.DisplayName), StringComparer.OrdinalIgnoreCase);
            string prefix = args.Get("namePrefix", "");
            var named = plan.Select(b =>
            {
                string name = prefix + b.Label; int n = 2;
                while (!used.Add(name)) name = prefix + b.Label + " (" + n++ + ")";
                return new { Name = name, Ids = b.Results.Select(r => r.Guid).ToList() };
            }).ToList();
            int limit = args.Limit(50, 500); int grouped = named.Sum(g => g.Ids.Count);
            var summary = named.Take(limit).Select(g => new { name = g.Name, clashes = g.Ids.Count }).ToList();
            if (!args.Get("apply", false))
                return new { applied = false, candidates = candidates.Count, groups = named.Count, clashesGrouped = grouped, leftUngrouped = candidates.Count - grouped, preview = summary };

            int total = Flatten(test).Count(); var testGuid = test.Guid;
            ClashTest Live() => (ClashTest)tree.Find(testGuid);
            foreach (var g in named)
            {
                var shell = new ClashResultGroup { DisplayName = g.Name, Guid = Guid.NewGuid() }; var id = shell.Guid;
                tree.Part.TestsInsertCopy(Live(), 0, shell);
                foreach (var result in g.Ids)
                {
                    var target = tree.Find(id) as ClashResultGroup ?? throw new BridgeException(ErrorCodes.NotVerified, "Navisworks did not create the group '" + g.Name + "'.");
                    var item = tree.Find(result);
                    tree.Part.TestsMove(item.Parent, item.Parent.Children.IndexOf(item), target, target.Children.Count);
                }
                if (((ClashResultGroup)tree.Find(id)).Children.Count != g.Ids.Count) throw new BridgeException(ErrorCodes.NotVerified, "Group '" + g.Name + "' does not hold all of its clashes.");
            }
            if (regroup) RemoveEmptyGroups(tree, Live());
            if (Flatten(Live()).Count() != total) throw new BridgeException(ErrorCodes.NotVerified, "The number of clashes changed while grouping. Undo in Navisworks and check the test.");
            return new { applied = true, native = true, groups = named.Count, clashesGrouped = grouped, leftUngrouped = candidates.Count - grouped, created = summary };
        }

        private static int RemoveEmptyGroups(ClashTree tree, ClashTest test)
        {
            var empty = test.Children.OfType<ClashResultGroup>().Where(g => g.Children.Count == 0).Select(g => g.Guid).ToList();
            foreach (var id in empty) { var g = tree.Find(id); tree.Part.TestsRemove(g.Parent, g); }
            return empty.Count;
        }

        private static object Ungroup(Document doc, Args args)
        {
            var tree = new ClashTree(doc); var test = tree.Resolve<ClashTest>(args.Required("test"));
            var testGuid = test.Guid; int total = Flatten(test).Count(); var names = args.Strings("groups");
            var groups = test.Children.OfType<ClashResultGroup>()
                .Where(g => names.Count == 0 || names.Contains(g.DisplayName, StringComparer.OrdinalIgnoreCase) || names.Contains(g.Guid.ToString())).Select(g => g.Guid).ToList();
            if (groups.Count == 0) throw new BridgeException(ErrorCodes.NotFound, "No matching clash groups in '" + test.DisplayName + "'.");
            foreach (var id in groups)
                while (tree.Find(id) is ClashResultGroup g && g.Children.Count > 0)
                {
                    var parent = (ClashTest)tree.Find(testGuid);
                    tree.Part.TestsMove(g, 0, parent, parent.Children.Count);
                }
            var after = (ClashTest)tree.Find(testGuid);
            RemoveEmptyGroups(tree, after);
            if (Flatten((ClashTest)tree.Find(testGuid)).Count() != total) throw new BridgeException(ErrorCodes.NotVerified, "The number of clashes changed while ungrouping. Undo in Navisworks and check the test.");
            return new { removedGroups = groups.Count, clashes = total };
        }
    }
}
