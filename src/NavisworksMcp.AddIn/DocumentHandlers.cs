using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.Navisworks.Api;
using NavisworksMcp.Core;

namespace NavisworksMcp.AddIn
{
    /// <summary>Module 1: document, model tree, elements, visibility and saving.</summary>
    public static class DocumentHandlers
    {
        public static void Register(Dictionary<string, Func<Document, Args, object>> map)
        {
            map["doc.info"] = Info;
            map["doc.tree"] = Tree;
            map["doc.statistics"] = Statistics;
            map["doc.save"] = Save;
            map["items.search"] = Search;
            map["items.properties"] = Properties;
            map["selection.get"] = (doc, a) => { Items.RequireModel(doc); return Items.Page(doc, doc.CurrentSelection.SelectedItems, a); };
            map["selection.set"] = Select;
            map["view.visibility"] = Visibility;
            map["view.appearance"] = Appearance;
        }

        private static object Info(Document doc, Args args)
        {
            if (doc == null || doc.IsClear) return new { loaded = false };
            return new
            {
                loaded = true, title = doc.Title, fileName = Path.GetFileName(doc.FileName), filePath = doc.FileName,
                units = doc.Units.ToString(), modified = doc.IsModified, boundingBox = Items.Box(doc.GetBoundingBox(false)),
                models = doc.Models.Select((m, i) => new
                {
                    index = i, file = m.FileName, sourceFile = m.SourceFileName, units = m.Units.ToString(), creator = m.Creator, rootId = Items.Id(doc, m.RootItem)
                }).ToList(),
                gridSystems = doc.Grids.Systems.Select(s => new { name = s.DisplayName, levels = s.Levels.Select(l => new { name = l.DisplayName, elevation = l.Elevation }).ToList() }).ToList()
            };
        }

        private static object Tree(Document doc, Args args)
        {
            Items.RequireModel(doc);
            int depth = Math.Max(1, Math.Min(10, args.Get("depth", 2))), left = args.Limit(200, 2000);
            bool truncated = false;
            object Node(ModelItem item, int level)
            {
                left--;
                List<object> children = null; int count = 0;
                foreach (var child in item.Children)
                {
                    count++;
                    if (level >= depth) continue;
                    if (left <= 0) { truncated = true; continue; }
                    (children = children ?? new List<object>()).Add(Node(child, level + 1));
                }
                return new { id = Items.Id(doc, item), name = item.DisplayName, type = item.ClassDisplayName, childCount = count, children };
            }
            var roots = args.Has("id") ? new List<ModelItem> { Items.Resolve(doc, args.Get<string>("id")) } : doc.Models.Select(m => m.RootItem).ToList();
            var nodes = roots.Select(r => Node(r, 1)).ToList();
            return new { nodes, truncated };
        }

        private static object Statistics(Document doc, Args args)
        {
            Items.RequireModel(doc);
            var perModel = new List<object>(); long total = 0, geometry = 0, hidden = 0, triangles = 0;
            foreach (var model in doc.Models)
            {
                long items = 0, withGeometry = 0, composites = 0;
                foreach (var item in model.RootItem.DescendantsAndSelf)
                {
                    items++;
                    if (item.IsHidden) hidden++;
                    if (item.IsComposite) composites++;
                    if (item.HasGeometry) { withGeometry++; triangles += item.Geometry.PrimitiveCount; }
                }
                total += items; geometry += withGeometry;
                perModel.Add(new { file = Path.GetFileName(model.FileName), items, geometryItems = withGeometry, compositeObjects = composites });
            }
            return new { totalItems = total, geometryItems = geometry, hiddenItems = hidden, primitives = triangles, models = perModel };
        }

        private static object Search(Document doc, Args args)
        {
            Items.RequireModel(doc);
            var built = SearchBuilder.Build(doc, args);
            var found = built.Search.FindAll(doc, false);
            if (args.Get("select", false)) doc.CurrentSelection.CopyFrom(found);
            return new { results = Items.Page(doc, found, args), warnings = built.Warnings };
        }

        private static object Properties(Document doc, Args args)
        {
            Items.RequireModel(doc);
            var items = Items.FromArgs(doc, args);
            int limit = args.Limit(10, 100);
            var categories = args.Strings("categories");
            var result = items.Take(limit).Select(item => new
            {
                element = Items.Brief(doc, item), instanceGuid = item.InstanceGuid == Guid.Empty ? null : item.InstanceGuid.ToString(),
                boundingBox = Items.Box(item.BoundingBox()),
                categories = item.PropertyCategories
                    .Where(c => categories.Count == 0 || categories.Contains(c.DisplayName, StringComparer.OrdinalIgnoreCase))
                    .Select(c => new
                    {
                        name = c.DisplayName, internalName = c.Name,
                        properties = c.Properties.Select(p => new { name = p.DisplayName, internalName = p.Name, value = Items.Value(p.Value), dataType = p.Value.DataType.ToString() }).ToList()
                    }).ToList()
            }).ToList();
            return new { total = items.Count, returned = result.Count, elements = result };
        }

        private static object Select(Document doc, Args args)
        {
            Items.RequireModel(doc);
            if (args.Get("clear", false)) doc.CurrentSelection.Clear();
            else doc.CurrentSelection.CopyFrom(Items.FromArgs(doc, args));
            return new { selected = doc.CurrentSelection.SelectedItems.Count };
        }

        private static object Visibility(Document doc, Args args)
        {
            Items.RequireModel(doc);
            string action = args.Required("action");
            if (action == "reset") { doc.Models.ResetAllHidden(); return new { action, done = true }; }
            var items = Items.FromArgs(doc, args);
            switch (action)
            {
                case "hide": doc.Models.SetHidden(items, true); break;
                case "unhide": doc.Models.SetHidden(items.SelectMany(i => i.AncestorsAndSelf).Distinct().ToList(), false); break;
                case "isolate": Isolate(doc, items); break;
                default: throw BridgeException.Invalid("Unknown action '" + action + "'. Use hide, unhide, isolate or reset.");
            }
            bool expected = action == "hide";
            int wrong = items.Count(i => i.IsHidden != expected);
            if (wrong > 0) throw new BridgeException(ErrorCodes.NotVerified, wrong + " of " + items.Count + " elements did not change visibility.");
            return new { action, elements = items.Count };
        }

        /// <summary>Hides everything that is neither one of the items nor one of their ancestors or descendants.</summary>
        public static void Isolate(Document doc, IEnumerable<ModelItem> items)
        {
            doc.Models.ResetAllHidden();
            var targets = new HashSet<ModelItem>(items);
            var keep = new HashSet<ModelItem>(targets.SelectMany(i => i.AncestorsAndSelf));
            var hide = doc.Models.Select(m => m.RootItem).Where(r => !keep.Contains(r)).ToList();
            foreach (var ancestor in keep.Where(i => !targets.Contains(i)))
                // Below a target everything stays visible, even when a deeper element was listed as well.
                if (!ancestor.Ancestors.Any(targets.Contains)) hide.AddRange(ancestor.Children.Where(c => !keep.Contains(c)));
            doc.Models.SetHidden(hide, true);
        }

        private static object Appearance(Document doc, Args args)
        {
            Items.RequireModel(doc);
            bool permanent = args.Get("permanent", false);
            if (args.Get("resetAll", false))
            {
                if (permanent) doc.Models.ResetAllPermanentMaterials(); else doc.Models.ResetAllTemporaryMaterials();
                return new { reset = "all", permanent };
            }
            var items = Items.FromArgs(doc, args);
            if (args.Get("reset", false))
            {
                if (permanent) doc.Models.ResetPermanentMaterials(items); else doc.Models.ResetTemporaryMaterials(items);
                return new { reset = items.Count, permanent };
            }
            var hex = args.Get<string>("color"); var transparency = args.Get<double?>("transparency");
            if (hex == null && transparency == null) throw BridgeException.Invalid("Give color, transparency or reset.");
            if (transparency < 0 || transparency > 1) throw BridgeException.Invalid("transparency must be between 0 (opaque) and 1 (invisible).");
            if (hex != null)
            {
                var digits = hex.TrimStart('#');
                if (digits.Length != 6 || !int.TryParse(digits, System.Globalization.NumberStyles.HexNumber, null, out int rgb)) throw BridgeException.Invalid("color must be #RRGGBB.");
                var color = Color.FromByteRGB((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
                if (permanent) doc.Models.OverridePermanentColor(items, color); else doc.Models.OverrideTemporaryColor(items, color);
            }
            if (transparency != null)
            {
                if (permanent) doc.Models.OverridePermanentTransparency(items, transparency.Value); else doc.Models.OverrideTemporaryTransparency(items, transparency.Value);
            }
            return new { elements = items.Count, color = hex, transparency, permanent };
        }

        private static object Save(Document doc, Args args)
        {
            Items.RequireModel(doc);
            string target = args.Get<string>("path"); bool saveAs = !string.IsNullOrWhiteSpace(target);
            if (!saveAs) target = doc.FileName;
            if (string.IsNullOrEmpty(target)) throw BridgeException.Invalid("This document has never been saved. Give a path ending in .nwf or .nwd.");
            if (!Path.IsPathRooted(target)) throw BridgeException.Invalid("The path must be absolute.");
            target = Path.GetFullPath(target);
            string ext = Path.GetExtension(target).ToLowerInvariant();
            if (ext != ".nwf" && ext != ".nwd")
                throw BridgeException.Invalid("Navisworks saves .nwf or .nwd files, not '" + ext + "'. Give a path with one of those extensions.");
            if (!Directory.Exists(Path.GetDirectoryName(target))) throw new BridgeException(ErrorCodes.NotFound, "The folder '" + Path.GetDirectoryName(target) + "' does not exist.");
            bool samePath = string.Equals(target, doc.FileName, StringComparison.OrdinalIgnoreCase);
            if (!samePath && doc.Models.Any(m => string.Equals(m.FileName, target, StringComparison.OrdinalIgnoreCase)))
                throw new BridgeException(ErrorCodes.Conflict, "That file is one of the models loaded in this document, so it was not overwritten.");
            bool exists = File.Exists(target);
            if (exists && saveAs && !samePath && !args.Get("overwrite", false))
                throw new BridgeException(ErrorCodes.Conflict, "'" + target + "' already exists. Ask the user before repeating with overwrite=true.");
            if (exists && File.GetAttributes(target).HasFlag(FileAttributes.ReadOnly)) throw new BridgeException(ErrorCodes.Conflict, "'" + target + "' is read-only.");
            var before = exists ? File.GetLastWriteTimeUtc(target) : DateTime.MinValue;
            if (!doc.TrySaveFile(target)) throw new BridgeException(ErrorCodes.ApiError, "Navisworks could not save '" + target + "'.");
            var file = new FileInfo(target);
            if (!file.Exists || file.LastWriteTimeUtc <= before) throw new BridgeException(ErrorCodes.NotVerified, "Navisworks reported success, but the file on disk did not change.");
            return new { saved = target, bytes = file.Length, replacedExisting = exists };
        }
    }
}
