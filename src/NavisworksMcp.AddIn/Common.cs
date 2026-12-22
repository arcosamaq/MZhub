using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Navisworks.Api;
using Autodesk.Navisworks.Api.Clash;
using Autodesk.Navisworks.Api.DocumentParts;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NavisworksMcp.Core;

namespace NavisworksMcp.AddIn
{
    /// <summary>Typed, validated access to request parameters.</summary>
    public sealed class Args
    {
        private readonly JObject _json;
        public Args(JObject json) { _json = json; }

        public bool Has(string name) => _json[name] != null && _json[name].Type != JTokenType.Null;

        public T Get<T>(string name, T fallback = default(T))
        {
            if (!Has(name)) return fallback;
            try { return _json[name].ToObject<T>(JsonSerializer.Create(Router.Json)); }
            catch (Exception e) when (e is JsonException || e is FormatException || e is ArgumentException || e is OverflowException)
            { throw BridgeException.Invalid("Parameter '" + name + "' has the wrong type."); }
        }

        public string Required(string name)
        {
            var value = Get<string>(name);
            if (string.IsNullOrWhiteSpace(value)) throw BridgeException.Invalid("Parameter '" + name + "' is required.");
            return value;
        }

        public List<string> Strings(string name) => Get<List<string>>(name) ?? new List<string>();
        public int Limit(int fallback, int max) => Math.Max(1, Math.Min(max, Get("limit", fallback)));
        public int Offset => Math.Max(0, Get("offset", 0));
    }

    public static class Items
    {
        public static void RequireModel(Document doc)
        {
            if (doc == null || doc.IsClear || doc.Models.Count == 0)
                throw new BridgeException(ErrorCodes.NoDocument, "No model is loaded in Navisworks.");
        }

        /// <summary>Identifier that stays valid while the same files are loaded in the same order.</summary>
        public static string Id(Document doc, ModelItem item)
        {
            var path = doc.Models.CreatePathId(item);
            return path.ModelIndex + ":" + path.PathId;
        }

        public static ModelItem Resolve(Document doc, string id)
        {
            int colon = (id ?? "").IndexOf(':');
            if (colon < 1 || !int.TryParse(id.Substring(0, colon), out int model))
                throw BridgeException.Invalid("'" + id + "' is not an element id. Use an id returned by another tool.");
            ModelItem item = null;
            try { item = doc.Models.ResolvePathId(new ModelItemPathId { ModelIndex = model, PathId = id.Substring(colon + 1) }); }
            catch (Exception e) when (!(e is BridgeException)) { /* reported as not found below */ }
            return item ?? throw new BridgeException(ErrorCodes.NotFound, "Element '" + id + "' does not exist in the current document.");
        }

        public static ModelItemCollection Resolve(Document doc, IEnumerable<string> ids)
        {
            var items = new ModelItemCollection();
            foreach (var id in ids) items.Add(Resolve(doc, id));
            return items;
        }

        /// <summary>Items named by 'ids', 'sets', or 'useSelection', whichever the request gives.</summary>
        public static ModelItemCollection FromArgs(Document doc, Args args)
        {
            var result = Resolve(doc, args.Strings("ids"));
            foreach (var reference in args.Strings("sets"))
                result.AddRange(((SelectionSet)new SetTree(doc).Resolve<SelectionSet>(reference)).GetSelectedItems(doc));
            if (args.Get("useSelection", false)) result.AddRange(doc.CurrentSelection.SelectedItems);
            if (result.Count == 0) throw BridgeException.Invalid("No elements: give ids, sets, or useSelection with something selected in Navisworks.");
            return result;
        }

        /// <summary>Geometry leaves often have no name, so fall back to the closest named ancestor.</summary>
        public static string Name(ModelItem item)
        {
            for (var i = item; i != null; i = i.Parent) if (!string.IsNullOrEmpty(i.DisplayName)) return i.DisplayName;
            return item.ClassDisplayName;
        }

        public static string SourceFile(ModelItem item)
        {
            string file = null;
            for (var i = item; i != null; i = i.Parent) if (i.HasModel) { file = i.Model.SourceFileName; if (string.IsNullOrEmpty(file)) file = i.Model.FileName; break; }
            return string.IsNullOrEmpty(file) ? null : System.IO.Path.GetFileName(file);
        }

        public static object Brief(Document doc, ModelItem item) => item == null ? null : new
        {
            id = Id(doc, item), name = Name(item), type = item.ClassDisplayName, model = SourceFile(item), hidden = item.IsHidden ? true : (bool?)null
        };

        public static object Page(Document doc, ICollection<ModelItem> items, Args args, int fallback = 50)
        {
            int limit = args.Limit(fallback, 1000);
            var page = items.Skip(args.Offset).Take(limit).Select(i => Brief(doc, i)).ToList();
            return new { total = items.Count, offset = args.Offset, returned = page.Count, items = page };
        }

        public static object Value(VariantData v)
        {
            switch (v.DataType)
            {
                case VariantDataType.None: return null;
                case VariantDataType.Boolean: return v.ToBoolean();
                case VariantDataType.Int32: return v.ToInt32();
                case VariantDataType.Int64: return v.ToInt64();
                case VariantDataType.Nat32: return v.ToNat32();
                case VariantDataType.Nat64: return v.ToNat64();
                case VariantDataType.DisplayString: return v.ToDisplayString();
                case VariantDataType.IdentifierString: return v.ToIdentifierString();
                case VariantDataType.DateTime: return v.ToDateTime();
                case VariantDataType.NamedConstant: return v.ToNamedConstant().DisplayName;
                case VariantDataType.Point3D: return Point(v.ToPoint3D());
                default: return v.IsAnyDouble ? v.ToAnyDouble() : (object)v.ToString();
            }
        }

        public static double[] Point(Point3D p) => p == null ? null : new[] { p.X, p.Y, p.Z };
        /// <summary>Navisworks reports dates that were never set as 1 January 1970.</summary>
        public static DateTime? Date(DateTime? d) => d == null || d.Value.ToUniversalTime().Year <= 1970 ? null : d;
        public static object Box(BoundingBox3D b) => b == null || b.IsEmpty ? null : new { min = Point(b.Min), max = Point(b.Max) };

        public static Point3D Point(double[] p, string name)
        {
            if (p == null || p.Length != 3) throw BridgeException.Invalid("'" + name + "' must be [x, y, z] in document units.");
            return new Point3D(p[0], p[1], p[2]);
        }

        public static Units Unit(string name)
        {
            switch (name)
            {
                case "m": return Units.Meters; case "cm": return Units.Centimeters; case "mm": return Units.Millimeters;
                case "ft": return Units.Feet; case "in": return Units.Inches;
                default: throw BridgeException.Invalid("Unknown units '" + name + "'.");
            }
        }
    }

    /// <summary>
    /// Selection sets, saved viewpoints and clash tests are all trees of saved items with near-identical edit
    /// methods on different classes. This gives them one set of verified operations.
    /// </summary>
    public abstract class SavedTree
    {
        protected abstract string Noun { get; }
        public abstract GroupItem Root { get; }
        protected abstract SavedItem ByGuid(Guid guid);
        protected abstract void AddCopy(GroupItem parent, SavedItem item);
        protected abstract void RemoveCore(GroupItem parent, SavedItem item);
        protected abstract void MoveCore(GroupItem from, int fromIndex, GroupItem to, int toIndex);
        protected abstract void RenameCore(SavedItem item, string name);
        protected abstract SavedItem NewFolder(string name);

        public IEnumerable<SavedItem> All() => Walk(Root);
        private static IEnumerable<SavedItem> Walk(GroupItem parent)
        {
            foreach (SavedItem child in parent.Children)
            {
                yield return child;
                if (child is FolderItem folder) foreach (var nested in Walk(folder)) yield return nested;
            }
        }

        public static string Path(SavedItem item)
        {
            var parts = new List<string>();
            // A ClashTestFolder is only ever the hidden root of the clash tests, so it is not part of the path.
            for (SavedItem i = item; i != null && i.Parent != null && !(i is ClashTestFolder); i = i.Parent) parts.Insert(0, i.DisplayName);
            return string.Join("/", parts);
        }

        /// <summary>Finds an item by GUID, then by full path, then by name if only one item has it.</summary>
        public T Resolve<T>(string reference) where T : SavedItem
        {
            if (string.IsNullOrWhiteSpace(reference)) throw BridgeException.Invalid("A " + Noun + " reference is required.");
            SavedItem found = null;
            if (Guid.TryParse(reference, out var guid) && guid != Guid.Empty) found = ByGuid(guid);
            if (found == null)
            {
                var all = All().Where(i => i is T).ToList();
                var matches = all.Where(i => string.Equals(Path(i), reference, StringComparison.OrdinalIgnoreCase)).ToList();
                if (matches.Count == 0) matches = all.Where(i => string.Equals(i.DisplayName, reference, StringComparison.OrdinalIgnoreCase)).ToList();
                if (matches.Count > 1)
                    throw new BridgeException(ErrorCodes.Ambiguous, matches.Count + " items match " + Noun + " '" + reference + "'. Use a GUID: "
                        + string.Join("; ", matches.Take(10).Select(m => Path(m) + " = " + m.Guid)));
                found = matches.SingleOrDefault();
            }
            return found as T ?? throw new BridgeException(ErrorCodes.NotFound, "No " + Noun + " matches '" + reference + "'.");
        }

        public GroupItem Folder(string path, bool create)
        {
            if (string.IsNullOrWhiteSpace(path)) return Root;
            if (Guid.TryParse(path, out _)) return Resolve<FolderItem>(path);
            GroupItem parent = Root;
            foreach (var name in path.Split('/').Select(p => p.Trim()).Where(p => p.Length > 0))
            {
                var next = parent.Children.OfType<FolderItem>().FirstOrDefault(f => string.Equals(f.DisplayName, name, StringComparison.OrdinalIgnoreCase));
                if (next == null)
                {
                    if (!create) throw new BridgeException(ErrorCodes.NotFound, "Folder '" + path + "' does not exist.");
                    next = (FolderItem)Add(parent, NewFolder(name));
                }
                parent = next;
            }
            return parent;
        }

        /// <summary>Adds a copy and returns the item as it now exists in the document.</summary>
        public SavedItem Add(GroupItem parent, SavedItem item)
        {
            item.Guid = Guid.NewGuid();
            var guid = item.Guid; string name = item.DisplayName; int before = parent.Children.Count;
            var parentPath = parent;
            AddCopy(parentPath, item);
            var added = ByGuid(guid);
            if (added == null && parent.Children.Count == before + 1 && parent.Children[before].DisplayName == name) added = parent.Children[before];
            return added ?? throw new BridgeException(ErrorCodes.NotVerified, "Navisworks did not confirm that '" + name + "' was created.");
        }

        public SavedItem Rename(SavedItem item, string name)
        {
            if (string.IsNullOrWhiteSpace(name)) throw BridgeException.Invalid("The new name is empty.");
            var guid = item.Guid;
            RenameCore(item, name);
            var after = guid == Guid.Empty ? item : ByGuid(guid);
            if (after == null || after.DisplayName != name) throw new BridgeException(ErrorCodes.NotVerified, "Navisworks did not confirm the rename.");
            return after;
        }

        public void Remove(SavedItem item)
        {
            var parent = item.Parent ?? Root; int before = parent.Children.Count;
            RemoveCore(parent, item);
            if (parent.Children.Count != before - 1) throw new BridgeException(ErrorCodes.NotVerified, "Navisworks did not confirm the deletion.");
        }

        public SavedItem Duplicate(SavedItem item, string name)
        {
            var copy = item.CreateUniqueCopy();
            copy.DisplayName = string.IsNullOrWhiteSpace(name) ? item.DisplayName + " (copy)" : name;
            return Add(item.Parent ?? Root, copy);
        }

        public SavedItem Move(SavedItem item, GroupItem target)
        {
            for (SavedItem p = target; p != null; p = p.Parent)
                if (p.Guid != Guid.Empty && p.Guid == item.Guid) throw BridgeException.Invalid("A folder cannot be moved into itself.");
            var parent = item.Parent ?? Root; var guid = item.Guid;
            MoveCore(parent, parent.Children.IndexOf(item), target, target.Children.Count);
            return guid == Guid.Empty ? target.Children[target.Children.Count - 1] : ByGuid(guid);
        }

        /// <summary>Rename, delete, duplicate, move and create_folder, shared by all three trees.</summary>
        public object Manage(Args args)
        {
            string action = args.Required("action");
            if (action == "create_folder")
            {
                var folder = Folder(args.Required("folder"), true);
                return new { created = Path(folder), guid = folder.Guid };
            }
            var item = Resolve<SavedItem>(args.Required("item"));
            string path = Path(item);
            switch (action)
            {
                case "rename": var renamed = Rename(item, args.Required("name")); return new { from = path, to = Path(renamed), guid = renamed.Guid };
                case "duplicate": var copy = Duplicate(item, args.Get<string>("name")); return new { source = path, created = Path(copy), guid = copy.Guid };
                case "move": var moved = Move(item, Folder(args.Get<string>("folder"), true)); return new { from = path, to = Path(moved), guid = moved.Guid };
                case "delete":
                    int inside = item is FolderItem f ? Walk(f).Count() : 0;
                    if (!args.Get("confirm", false)) return new { deleted = false, wouldDelete = path, itemsInside = inside, next = "Ask the user, then repeat with confirm=true." };
                    Remove(item);
                    return new { deleted = true, path, itemsInside = inside };
                default: throw BridgeException.Invalid("Unknown action '" + action + "'.");
            }
        }
    }

    public sealed class SetTree : SavedTree
    {
        private readonly DocumentSelectionSets _part;
        public SetTree(Document doc) { _part = doc.SelectionSets; }
        protected override string Noun => "selection set";
        public override GroupItem Root => _part.RootItem;
        protected override SavedItem ByGuid(Guid guid) => _part.ResolveGuid(guid);
        protected override void AddCopy(GroupItem parent, SavedItem item) => _part.AddCopy(parent, item);
        protected override void RemoveCore(GroupItem parent, SavedItem item) => _part.Remove(parent, item);
        protected override void MoveCore(GroupItem from, int i, GroupItem to, int j) => _part.Move(from, i, to, j);
        protected override void RenameCore(SavedItem item, string name) => _part.EditDisplayName(item, name);
        protected override SavedItem NewFolder(string name) => new FolderItem { DisplayName = name };
        public SelectionSource Source(SavedItem set) => _part.CreateSelectionSource(set);
        public SavedItem FromSource(SelectionSource source) => _part.ResolveSelectionSource(source);
        /// <summary>Swaps content in place, keeping the GUID so clash tests that use the set stay linked.</summary>
        public void Replace(SelectionSet old, SelectionSet content)
        {
            content.DisplayName = old.DisplayName; content.Guid = old.Guid;
            var parent = old.Parent ?? Root;
            _part.ReplaceWithCopy(parent, parent.Children.IndexOf(old), content);
        }
    }

    public sealed class ViewpointTree : SavedTree
    {
        private readonly DocumentSavedViewpoints _part;
        public ViewpointTree(Document doc) { _part = doc.SavedViewpoints; }
        protected override string Noun => "viewpoint";
        public override GroupItem Root => _part.RootItem;
        protected override SavedItem ByGuid(Guid guid) => _part.ResolveGuid(guid);
        protected override void AddCopy(GroupItem parent, SavedItem item) => _part.AddCopy(parent, item);
        protected override void RemoveCore(GroupItem parent, SavedItem item) => _part.Remove(parent, item);
        protected override void MoveCore(GroupItem from, int i, GroupItem to, int j) => _part.Move(from, i, to, j);
        protected override void RenameCore(SavedItem item, string name) => _part.EditDisplayName(item, name);
        protected override SavedItem NewFolder(string name) => new FolderItem { DisplayName = name };
    }

    public sealed class ClashTree : SavedTree
    {
        public DocumentClashTests Part { get; }
        public ClashTree(Document doc)
        {
            Part = doc.GetClash()?.TestsData ?? throw new BridgeException(ErrorCodes.Unsupported, "Clash Detective is not available. It requires Navisworks Manage.");
        }
        protected override string Noun => "clash test";
        public override GroupItem Root => Part.Value.TestsRoot;
        protected override SavedItem ByGuid(Guid guid) => Part.ResolveGuid(guid);
        protected override void AddCopy(GroupItem parent, SavedItem item) => Part.TestsAddCopy(parent, item);
        protected override void RemoveCore(GroupItem parent, SavedItem item) => Part.TestsRemove(parent, item);
        protected override void MoveCore(GroupItem from, int i, GroupItem to, int j) => Part.TestsMove(from, i, to, j);
        protected override void RenameCore(SavedItem item, string name) => Part.TestsEditDisplayName(item, name);
        // Verified on Navisworks 2026: every API route rejects a folder of clash tests.
        protected override SavedItem NewFolder(string name) => throw new BridgeException(ErrorCodes.Unsupported,
            "The Navisworks API does not allow folders of clash tests. Use a naming convention to organise them.");
        public IEnumerable<ClashTest> Tests() => All().OfType<ClashTest>();
        public SavedItem Find(Guid guid) => Part.ResolveGuid(guid);
    }
}
