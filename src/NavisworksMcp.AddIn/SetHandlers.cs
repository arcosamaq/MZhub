using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Navisworks.Api;
using Newtonsoft.Json.Linq;
using NavisworksMcp.Core;

namespace NavisworksMcp.AddIn
{
    /// <summary>Turns a SearchNode expression into a native Navisworks search.</summary>
    public sealed class SearchBuilder
    {
        public Search Search { get; } = new Search();
        public List<string> Warnings { get; } = new List<string>();
        private readonly Document _doc;
        private readonly Dictionary<string, DataProperty> _samples = new Dictionary<string, DataProperty>();

        private SearchBuilder(Document doc) { _doc = doc; }

        public static SearchBuilder Build(Document doc, Args args)
        {
            var node = args.Get<SearchNode>("where") ?? throw BridgeException.Invalid("Parameter 'where' is required.");
            var builder = new SearchBuilder(doc);
            foreach (var group in SearchNormalizer.Normalize(node, args.Get("requirePropertyForNegatives", true)))
                builder.Search.SearchConditions.AddGroup(group.Select(builder.Condition).ToList());
            builder.Search.Locations = SearchLocations.DescendantsAndSelf;
            builder.Search.PruneBelowMatch = args.Get("topmostOnly", false);
            var within = args.Strings("withinSets"); var withinIds = args.Strings("withinIds");
            if (within.Count > 0 && withinIds.Count > 0) throw BridgeException.Invalid("Use withinSets or withinIds, not both.");
            if (within.Count > 0)
            {
                var tree = new SetTree(doc); var sources = new SelectionSourceCollection();
                foreach (var s in within) sources.Add(tree.Source(tree.Resolve<SelectionSet>(s)));
                builder.Search.Selection.CopyFrom(sources);
            }
            else if (withinIds.Count > 0) builder.Search.Selection.CopyFrom(Items.Resolve(doc, withinIds));
            else builder.Search.Selection.SelectAll();
            return builder;
        }

        private SearchCondition Condition(SearchNode n)
        {
            bool negate = n.Op.StartsWith("not_");
            string op = negate ? n.Op.Substring(4) : n.Op;
            SearchCondition c;
            if (op == "has_category")
                c = n.InternalNames ? SearchCondition.HasCategoryByName(n.Category) : SearchCondition.HasCategoryByDisplayName(n.Category);
            else
            {
                c = n.InternalNames ? SearchCondition.HasPropertyByName(n.Category, n.Property) : SearchCondition.HasPropertyByDisplayName(n.Category, n.Property);
                var sample = Sample(n, c);
                switch (op)
                {
                    case "has_property": break;
                    case "contains": c = c.DisplayStringContains(n.Value); break;
                    case "begins_with": c = c.DisplayStringWildcard(n.Value + "*"); break;
                    case "ends_with": c = c.DisplayStringWildcard("*" + n.Value); break;
                    case "wildcard": c = c.DisplayStringWildcard(n.Value); break;
                    case "equals":
                        // Named constants and unparsable values are compared by their displayed text.
                        var exact = sample == null || sample.Value.IsNamedConstant ? null : sample.TryParseCompatibleValue(n.Value);
                        c = exact != null ? c.EqualValue(exact) : c.DisplayStringWildcard(n.Value);
                        break;
                    default: c = c.CompareWith(Numeric(op), Number(n, sample)); break;
                }
                if (!n.CaseSensitive && op != "has_property") c = c.IgnoreStringValueCase();
            }
            return negate ? c.Negate() : c;
        }

        /// <summary>Finds one element that has the property, to learn its data type and catch misspelt names.</summary>
        private DataProperty Sample(SearchNode n, SearchCondition has)
        {
            string key = n.InternalNames + "\n" + n.Category + "\n" + n.Property;
            if (_samples.TryGetValue(key, out var known)) return known;
            var probe = new Search { Locations = SearchLocations.DescendantsAndSelf };
            probe.Selection.SelectAll(); probe.SearchConditions.Add(has);
            var item = probe.FindFirst(_doc, false);
            var property = item == null ? null : n.InternalNames
                ? item.PropertyCategories.FindPropertyByName(n.Category, n.Property)
                : item.PropertyCategories.FindPropertyByDisplayName(n.Category, n.Property);
            if (property == null) Warnings.Add("No element in this model has the property '" + n.Category + " / " + n.Property + "'. Check the names with get_element_properties.");
            return _samples[key] = property;
        }

        private static SearchConditionComparison Numeric(string op)
        {
            switch (op)
            {
                case "greater_than": return SearchConditionComparison.NumericGreaterThan;
                case "greater_or_equal": return SearchConditionComparison.NumericGreaterThanOrEqual;
                case "less_than": return SearchConditionComparison.NumericLessThan;
                case "less_or_equal": return SearchConditionComparison.NumericLessThanOrEqual;
                default: throw BridgeException.Invalid("Unknown op '" + op + "'.");
            }
        }

        private VariantData Number(SearchNode n, DataProperty sample)
        {
            string name = n.Category + " / " + n.Property;
            if (sample != null && (sample.Value.IsDisplayString || sample.Value.IsNamedConstant || sample.Value.IsIdentifierString))
                throw BridgeException.Invalid("'" + name + "' holds text in this model, so Navisworks cannot compare it numerically.");
            // Plain numbers are taken as raw stored values, matching what get_element_properties returns.
            if (double.TryParse(n.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double number))
            {
                if (sample == null) return VariantData.FromDouble(number);
                if (sample.Value.IsAnyDouble) return new VariantData(number, sample.Value.DataType);
            }
            return sample?.TryParseCompatibleValue(n.Value) ?? throw BridgeException.Invalid("'" + n.Value + "' is not a valid number for '" + name + "'.");
        }
    }

    /// <summary>Module 2: selection sets, search sets and their folders.</summary>
    public static class SetHandlers
    {
        public static void Register(Dictionary<string, Func<Document, Args, object>> map)
        {
            map["sets.list"] = List;
            map["sets.get"] = Get;
            map["sets.create"] = Create;
            map["sets.update"] = Update;
            map["sets.manage"] = (doc, a) => new SetTree(doc).Manage(a);
            map["sets.export"] = Export;
            map["sets.import"] = Import;
        }

        private static string Kind(SavedItem i) => i is FolderItem ? "folder" : i is SelectionSet s ? (s.HasSearch ? "search_set" : "selection_set") : i.GetType().Name;

        private static object List(Document doc, Args args)
        {
            bool counts = args.Get("includeCounts", false);
            var items = new SetTree(doc).All().Select(i => new
            {
                path = SavedTree.Path(i), kind = Kind(i), guid = i.Guid,
                elements = counts && i is SelectionSet s ? s.GetSelectedItems(doc).Count : (int?)null
            }).ToList();
            return new { total = items.Count, sets = items };
        }

        private static object Get(Document doc, Args args)
        {
            var set = new SetTree(doc).Resolve<SelectionSet>(args.Required("set"));
            return new
            {
                path = SavedTree.Path(set), kind = Kind(set), guid = set.Guid,
                comments = set.Comments.Select(c => new { author = c.Author, text = c.Body, date = c.CreationDate }).ToList(),
                search = set.HasSearch ? Describe(doc, set.Search) : null,
                elements = Items.Page(doc, set.GetSelectedItems(doc), args)
            };
        }

        /// <summary>Conditions exactly as stored. Groups are ORed; conditions inside a group are ANDed.</summary>
        private static JObject Describe(Document doc, Search search)
        {
            var groups = new JArray();
            foreach (var c in search.SearchConditions)
            {
                if (groups.Count == 0 || c.Options.HasFlag(SearchConditionOptions.StartGroup)) groups.Add(new JArray());
                ((JArray)groups.Last).Add(new JObject
                {
                    ["category"] = c.CategoryCombinedName?.DisplayName, ["categoryInternal"] = c.CategoryCombinedName?.BaseName,
                    ["property"] = c.PropertyCombinedName?.DisplayName, ["propertyInternal"] = c.PropertyCombinedName?.BaseName,
                    ["comparison"] = c.Comparison.ToString(), ["options"] = (int)c.Options,
                    ["negated"] = c.Options.HasFlag(SearchConditionOptions.NegateCondition),
                    ["dataType"] = c.Value?.DataType.ToString(), ["value"] = c.Value == null || c.Value.IsNone ? null : JToken.FromObject(Items.Value(c.Value) ?? "")
                });
            }
            var scope = search.Selection.GetSelectedItems(doc);
            // SelectAll is stored as a source of its own, so only sources that resolve to a set narrow the search.
            bool whole = !search.Selection.SelectionSources.Any(x => doc.SelectionSets.ResolveSelectionSource(x) != null) && doc.Models.All(m => scope.IsSelected(m.RootItem));
            return new JObject { ["anyOf"] = groups, ["topmostOnly"] = search.PruneBelowMatch, ["wholeModel"] = whole };
        }

        private static SelectionSet Content(Document doc, Args args, List<string> warnings)
        {
            if (args.Has("where"))
            {
                var built = SearchBuilder.Build(doc, args);
                warnings.AddRange(built.Warnings);
                return new SelectionSet(built.Search);
            }
            if (args.Has("combine"))
            {
                var tree = new SetTree(doc);
                var parts = args.Strings("combine").Select(r => new HashSet<ModelItem>(tree.Resolve<SelectionSet>(r).GetSelectedItems(doc))).ToList();
                if (parts.Count < 2) throw BridgeException.Invalid("combine needs at least two sets.");
                string mode = args.Get("combineMode", "union");
                foreach (var part in parts.Skip(1))
                    switch (mode)
                    {
                        case "union": parts[0].UnionWith(part); break;
                        case "intersect": parts[0].IntersectWith(part); break;
                        case "subtract": parts[0].ExceptWith(part); break;
                        default: throw BridgeException.Invalid("combineMode must be union, intersect or subtract.");
                    }
                if (parts[0].Count == 0) throw BridgeException.Invalid("The combination contains no elements, so no set was saved.");
                warnings.Add("Combined sets are saved as fixed selection sets and do not update when their source sets change.");
                var combined = new ModelItemCollection(); combined.AddRange(parts[0]);
                return new SelectionSet(combined);
            }
            return new SelectionSet(Items.FromArgs(doc, args));
        }

        private static object Create(Document doc, Args args)
        {
            Items.RequireModel(doc);
            string name = args.Required("name"); var warnings = new List<string>();
            var tree = new SetTree(doc);
            var content = Content(doc, args, warnings);
            var folder = tree.Folder(args.Get<string>("folder"), true);
            if (folder.Children.Any(c => string.Equals(c.DisplayName, name, StringComparison.OrdinalIgnoreCase)))
                throw new BridgeException(ErrorCodes.Conflict, "'" + name + "' already exists in that folder. Update it or choose another name.");
            content.DisplayName = name;
            return Created(doc, (SelectionSet)tree.Add(folder, content), warnings);
        }

        private static object Created(Document doc, SelectionSet set, List<string> warnings)
        {
            int count = set.GetSelectedItems(doc).Count;
            if (count == 0) warnings.Add("The set currently matches no elements.");
            return new { path = SavedTree.Path(set), guid = set.Guid, kind = Kind(set), elements = count, warnings };
        }

        private static object Update(Document doc, Args args)
        {
            Items.RequireModel(doc);
            var tree = new SetTree(doc); var warnings = new List<string>();
            var old = tree.Resolve<SelectionSet>(args.Required("set"));
            string path = SavedTree.Path(old); int before = old.GetSelectedItems(doc).Count;
            tree.Replace(old, Content(doc, args, warnings));
            var now = tree.Resolve<SelectionSet>(path);
            return new { before, result = Created(doc, now, warnings) };
        }

        private static object Export(Document doc, Args args)
        {
            var tree = new SetTree(doc); var wanted = args.Strings("sets");
            var sets = wanted.Count > 0 ? wanted.Select(tree.Resolve<SelectionSet>) : tree.All().OfType<SelectionSet>();
            var output = new JArray(); var skipped = new List<string>();
            foreach (var set in sets)
            {
                string path = SavedTree.Path(set); int slash = path.LastIndexOf('/');
                var entry = new JObject { ["name"] = set.DisplayName, ["folder"] = slash > 0 ? path.Substring(0, slash) : null };
                if (set.HasSearch)
                {
                    var search = Describe(doc, set.Search);
                    if (!(bool)search["wholeModel"]) { skipped.Add(path + ": its search is limited to part of this model"); continue; }
                    entry["search"] = search;
                }
                else if (args.Get("searchSetsOnly", false)) continue;
                else entry["ids"] = new JArray(set.ExplicitModelItems.Select(i => Items.Id(doc, i)));
                output.Add(entry);
            }
            return new { format = "navisworks-mcp-sets", version = 1, sets = output, skipped };
        }

        private static object Import(Document doc, Args args)
        {
            Items.RequireModel(doc);
            var entries = args.Get<JArray>("sets") ?? throw BridgeException.Invalid("Parameter 'sets' is required.");
            var tree = new SetTree(doc); var created = new List<object>(); var failed = new List<object>();
            foreach (JObject entry in entries)
            {
                string name = (string)entry["name"];
                try
                {
                    var content = entry["search"] is JObject search ? new SelectionSet(Restore(search)) : new SelectionSet(Items.Resolve(doc, entry["ids"].ToObject<List<string>>()));
                    content.DisplayName = name;
                    var folder = tree.Folder((string)entry["folder"], true);
                    if (folder.Children.Any(c => string.Equals(c.DisplayName, name, StringComparison.OrdinalIgnoreCase)))
                        throw new BridgeException(ErrorCodes.Conflict, "already exists");
                    created.Add(Created(doc, (SelectionSet)tree.Add(folder, content), new List<string>()));
                }
                catch (Exception e) { failed.Add(new { name, reason = e.Message }); }
            }
            return new { created, failed };
        }

        private static Search Restore(JObject json)
        {
            var search = new Search { Locations = SearchLocations.DescendantsAndSelf, PruneBelowMatch = (bool?)json["topmostOnly"] ?? false };
            search.Selection.SelectAll();
            foreach (JArray group in (JArray)json["anyOf"])
                foreach (JObject c in group)
                    search.SearchConditions.Add(new SearchCondition(Constant(c, "category"), Constant(c, "property"),
                        (SearchConditionOptions)(int)c["options"], (SearchConditionComparison)Enum.Parse(typeof(SearchConditionComparison), (string)c["comparison"]), Variant(c)));
            return search;
        }

        private static NamedConstant Constant(JObject c, string key) => new NamedConstant((string)c[key + "Internal"] ?? "", (string)c[key] ?? "");

        private static VariantData Variant(JObject c)
        {
            var value = c["value"];
            if (!Enum.TryParse((string)c["dataType"] ?? "None", out VariantDataType type) || type == VariantDataType.None) return new VariantData();
            switch (type)
            {
                case VariantDataType.Boolean: return VariantData.FromBoolean((bool)value);
                case VariantDataType.Int32: return VariantData.FromInt32((int)value);
                case VariantDataType.Int64: return VariantData.FromInt64((long)value);
                case VariantDataType.DisplayString: return VariantData.FromDisplayString((string)value);
                case VariantDataType.IdentifierString: return VariantData.FromIdentifierString((string)value);
                case VariantDataType.DateTime: return VariantData.FromDateTime((DateTime)value);
                case VariantDataType.Double: case VariantDataType.DoubleLength: case VariantDataType.DoubleArea: case VariantDataType.DoubleVolume: case VariantDataType.DoubleAngle:
                    return new VariantData((double)value, type);
                default: throw new BridgeException(ErrorCodes.Unsupported, "conditions on " + type + " values cannot be imported");
            }
        }
    }
}
