using System;
using System.Collections.Generic;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using Autodesk.Navisworks.Api;
using Autodesk.Navisworks.Api.Clash;
using Newtonsoft.Json.Linq;
using NavisworksMcp.Core;

namespace NavisworksMcp.AddIn
{
    /// <summary>Module 6: camera, sectioning, saved viewpoints and images.</summary>
    public static class ViewpointHandlers
    {
        public static void Register(Dictionary<string, Func<Document, Args, object>> map)
        {
            map["views.list"] = List;
            map["views.camera"] = Camera;
            map["views.section"] = Section;
            map["views.redline"] = Redline;
            map["views.save"] = Save;
            map["views.open"] = Open;
            map["views.comment"] = Comment;
            map["views.manage"] = (doc, a) => new ViewpointTree(doc).Manage(a);
            map["views.fromClashes"] = FromClashes;
            map["views.image"] = Image;
        }

        private static object Describe(Viewpoint v)
        {
            var r = v.Rotation; var forward = Rotate(r, 0, 0, -1); var up = Rotate(r, 0, 1, 0);
            return new
            {
                position = Items.Point(v.Position), direction = forward, up,
                focalPoint = v.HasFocalDistance ? v.Position == null ? null : new[] { v.Position.X + forward[0] * v.FocalDistance, v.Position.Y + forward[1] * v.FocalDistance, v.Position.Z + forward[2] * v.FocalDistance } : null,
                projection = v.Projection.ToString().ToLowerInvariant(), heightField = v.HeightField
            };
        }

        /// <summary>Rotates a vector by the camera quaternion (A, B, C = vector part, D = scalar).</summary>
        private static double[] Rotate(Rotation3D q, double x, double y, double z)
        {
            double tx = 2 * (q.B * z - q.C * y), ty = 2 * (q.C * x - q.A * z), tz = 2 * (q.A * y - q.B * x);
            return new[] { x + q.D * tx + q.B * tz - q.C * ty, y + q.D * ty + q.C * tx - q.A * tz, z + q.D * tz + q.A * ty - q.B * tx };
        }

        private static object List(Document doc, Args args)
        {
            var items = new ViewpointTree(doc).All().Select(i =>
            {
                var v = i as SavedViewpoint;
                return new
                {
                    path = SavedTree.Path(i), guid = i.Guid, kind = i is FolderItem ? "folder" : v != null ? "viewpoint" : i.GetType().Name,
                    camera = v != null && args.Get("includeCamera", false) ? Describe(v.Viewpoint) : null,
                    savesVisibility = v?.ContainsVisibilityOverrides, savesAppearance = v?.ContainsAppearanceOverrides,
                    comments = i.Comments.Count == 0 ? null : i.Comments.Select(c => new { author = c.Author, text = c.Body, status = c.Status.ToString() }).ToList()
                };
            }).ToList();
            return new { total = items.Count, viewpoints = items, current = Describe(doc.CurrentViewpoint.CreateCopy()), currentSectioning = (bool?)JObject.Parse(doc.ActiveView.GetClippingPlanes())["Enabled"] ?? false };
        }

        private static object Camera(Document doc, Args args)
        {
            Items.RequireModel(doc);
            var v = doc.CurrentViewpoint.CreateCopy();
            if (args.Has("projection"))
            {
                string p = args.Get<string>("projection");
                v.Projection = p == "perspective" ? ViewpointProjection.Perspective : p == "orthographic" ? ViewpointProjection.Orthographic : throw BridgeException.Invalid("projection must be perspective or orthographic.");
            }
            if (args.Has("position")) v.Position = Items.Point(args.Get<double[]>("position"), "position");
            if (args.Has("lookAt"))
            {
                var target = Items.Point(args.Get<double[]>("lookAt"), "lookAt");
                double distance = v.Position.DistanceTo(target);
                if (distance < 1e-9) throw BridgeException.Invalid("lookAt is the same point as the camera position.");
                v.PointAt(target); v.FocalDistance = distance;
            }
            if (args.Has("direction")) { var d = args.Get<double[]>("direction"); Items.Point(d, "direction"); v.AlignDirection(new Vector3D(d[0], d[1], d[2])); }
            if (args.Has("up")) { var u = args.Get<double[]>("up"); Items.Point(u, "up"); v.AlignUp(new Vector3D(u[0], u[1], u[2])); }
            if (args.Has("ids") || args.Has("sets") || args.Get("useSelection", false)) v.ZoomBox(Items.FromArgs(doc, args).BoundingBox());
            doc.CurrentViewpoint.CopyFrom(v);
            return new { camera = Describe(doc.CurrentViewpoint.CreateCopy()) };
        }

        /// <summary>Uses the view's JSON clip planes, which 2024 has too; the ClipPlaneSet class is newer.</summary>
        private static object Section(Document doc, Args args)
        {
            Items.RequireModel(doc);
            string mode = args.Required("mode"); var clip = new JObject { ["Type"] = "ClipPlaneSet", ["Version"] = 1 };
            switch (mode)
            {
                case "off": clip["Planes"] = new JArray(); clip["Linked"] = false; break;
                case "box":
                    Point3D min, max;
                    if (args.Has("min") || args.Has("max")) { min = Items.Point(args.Get<double[]>("min"), "min"); max = Items.Point(args.Get<double[]>("max"), "max"); }
                    else
                    {
                        var b = Items.FromArgs(doc, args).BoundingBox(); double m = args.Get("margin", 0.0);
                        min = new Point3D(b.Min.X - m, b.Min.Y - m, b.Min.Z - m); max = new Point3D(b.Max.X + m, b.Max.Y + m, b.Max.Z + m);
                    }
                    if (!(min.X < max.X && min.Y < max.Y && min.Z < max.Z)) throw BridgeException.Invalid("The section box is empty. Each max value must be greater than its min.");
                    clip["OrientedBox"] = new JObject { ["Type"] = "OrientedBox3D", ["Version"] = 1, ["Box"] = new JArray(new JArray(Items.Point(min)), new JArray(Items.Point(max))), ["Rotation"] = new JArray(0, 0, 0) };
                    break;
                case "plane":
                    var raw = args.Get<double[]>("normal"); Items.Point(raw, "normal"); var p = Items.Point(args.Get<double[]>("point"), "point");
                    double length = Math.Sqrt(raw.Sum(x => x * x)); if (length < 1e-9) throw BridgeException.Invalid("normal must not be zero.");
                    var n = raw.Select(x => x / length).ToArray();
                    clip["Planes"] = new JArray(new JObject { ["Type"] = "ClipPlane", ["Version"] = 1, ["Normal"] = new JArray(n), ["Distance"] = n[0] * p.X + n[1] * p.Y + n[2] * p.Z, ["Enabled"] = true });
                    clip["Linked"] = false;
                    break;
                default: throw BridgeException.Invalid("mode must be box, plane or off.");
            }
            clip["Enabled"] = mode != "off";
            if (!doc.ActiveView.TrySetClippingPlanes(clip.ToString())) throw new BridgeException(ErrorCodes.ApiError, "Navisworks rejected the sectioning.");
            var now = JObject.Parse(doc.ActiveView.GetClippingPlanes());
            if (((bool?)now["Enabled"] ?? false) != (mode != "off")) throw new BridgeException(ErrorCodes.NotVerified, "Navisworks did not apply the sectioning.");
            return new { mode, sectioning = now };
        }

        /// <summary>Draws on the current view. Redlines are kept only when the view is saved afterwards.</summary>
        private static object Redline(Document doc, Args args)
        {
            Items.RequireModel(doc);
            var view = doc.ActiveView; var marks = JObject.Parse(view.GetRedlines()); var values = (JArray)marks["Values"];
            if (args.Get("clear", false)) values.Clear();
            // Redlines live on the plane one unit in front of the camera, whose half height is tan(field of view / 2).
            var camera = doc.CurrentViewpoint.Value;
            double scale = camera.Projection == ViewpointProjection.Perspective ? Math.Tan(camera.HeightField / 2) : camera.HeightField / 2;
            foreach (var mark in args.Get<JArray>("marks") ?? new JArray())
            {
                JArray Pair(string key) => mark[key] is JArray a && a.Count == 2 ? new JArray((double)a[0] * scale, (double)a[1] * scale) : throw BridgeException.Invalid("Each mark needs '" + key + "' as [x, y].");
                string kind = (string)mark["kind"], hex = ((string)mark["color"] ?? "#FF0000").TrimStart('#');
                if (hex.Length != 6 || !int.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out int rgb)) throw BridgeException.Invalid("color must be #RRGGBB.");
                var value = new JObject { ["Version"] = 1, ["Color"] = new JArray((rgb >> 16 & 255) / 255.0, (rgb >> 8 & 255) / 255.0, (rgb & 255) / 255.0) };
                if (kind != "text") value["Thickness"] = (int?)mark["thickness"] ?? 3;
                switch (kind)
                {
                    case "text":
                        if (string.IsNullOrWhiteSpace((string)mark["text"])) throw BridgeException.Invalid("A text mark needs text.");
                        value["Type"] = "RedlineText"; value["Origin"] = Pair("from"); value["Text"] = (string)mark["text"]; break;
                    case "line": value["Type"] = "RedlineLine"; value["Start"] = Pair("from"); value["End"] = Pair("to"); break;
                    case "arrow": value["Type"] = "RedlineArrow"; value["Start"] = Pair("from"); value["End"] = Pair("to"); break;
                    case "ellipse":
                        var a = Pair("from"); var b = Pair("to"); value["Type"] = "RedlineEllipse";
                        value["MinPoint"] = new JArray(Math.Min((double)a[0], (double)b[0]), Math.Min((double)a[1], (double)b[1])); value["MaxPoint"] = new JArray(Math.Max((double)a[0], (double)b[0]), Math.Max((double)a[1], (double)b[1])); break;
                    default: throw BridgeException.Invalid("kind must be text, line, arrow or ellipse.");
                }
                values.Add(value);
            }
            if (!view.TrySetRedlines(marks.ToString())) throw new BridgeException(ErrorCodes.ApiError, "Navisworks rejected the redlines.");
            int count = ((JArray)JObject.Parse(view.GetRedlines())["Values"]).Count;
            if (count != values.Count) throw new BridgeException(ErrorCodes.NotVerified, "Navisworks kept " + count + " of " + values.Count + " redlines.");
            return new { redlinesOnView = count, next = "Save the viewpoint to keep them." };
        }

        private static object Save(Document doc, Args args)
        {
            Items.RequireModel(doc);
            var tree = new ViewpointTree(doc); SavedViewpoint view; bool update = args.Has("update");
            if (update) view = tree.Resolve<SavedViewpoint>(args.Get<string>("update"));
            else
            {
                // The captured item carries hidden items and colours but no camera; the replace below adds the rest.
                var shell = args.Get("captureOverrides", true) ? doc.SavedViewpoints.CaptureRuntimeOverrides() : new SavedViewpoint(doc.CurrentViewpoint.CreateCopy());
                shell.DisplayName = args.Required("name");
                view = (SavedViewpoint)tree.Add(tree.Folder(args.Get<string>("folder"), true), shell);
            }
            string path = SavedTree.Path(view);
            doc.SavedViewpoints.ReplaceFromCurrentView(view);
            var now = tree.Resolve<SavedViewpoint>(view.Guid == Guid.Empty ? path : view.Guid.ToString());
            if (now.Viewpoint.Position.DistanceTo(doc.CurrentViewpoint.Value.Position) > 1e-3) throw new BridgeException(ErrorCodes.NotVerified, "The saved viewpoint does not match the current camera.");
            return new { action = update ? "updated" : "created", path = SavedTree.Path(now), guid = now.Guid, savesVisibility = now.ContainsVisibilityOverrides, savesAppearance = now.ContainsAppearanceOverrides };
        }
        /// <summary>Saves the current view with its camera, sectioning, hidden items and colours.</summary>
        private static SavedViewpoint Capture(Document doc, ViewpointTree tree, GroupItem folder, string name)
        {
            var shell = doc.SavedViewpoints.CaptureRuntimeOverrides(); shell.DisplayName = name;
            var added = (SavedViewpoint)tree.Add(folder, shell); var guid = added.Guid;
            doc.SavedViewpoints.ReplaceFromCurrentView(added);
            return tree.Resolve<SavedViewpoint>(guid.ToString());
        }

        private static object Open(Document doc, Args args)
        {
            var v = new ViewpointTree(doc).Resolve<SavedViewpoint>(args.Required("viewpoint"));
            doc.SavedViewpoints.CurrentSavedViewpoint = v;
            return new { opened = SavedTree.Path(v), camera = Describe(doc.CurrentViewpoint.CreateCopy()) };
        }

        private static object Comment(Document doc, Args args)
        {
            var tree = new ViewpointTree(doc); var v = tree.Resolve<SavedItem>(args.Required("viewpoint")); string path = SavedTree.Path(v); int before = v.Comments.Count;
            doc.SavedViewpoints.AddComment(v, doc.CreateCommentWithUniqueId(args.Required("text"), CommentStatus.New, args.Get<string>("user") ?? Environment.UserName));
            int after = tree.Resolve<SavedItem>(path).Comments.Count;
            if (after != before + 1) throw new BridgeException(ErrorCodes.NotVerified, "Navisworks did not store the comment.");
            return new { viewpoint = path, comments = after };
        }

        private static List<SavedItem> ClashItems(ClashTree clash, Args args)
        {
            var test = clash.Resolve<ClashTest>(args.Required("test")); var wanted = args.Strings("results");
            if (wanted.Count > 0) return wanted.Select(g => (Guid.TryParse(g, out var id) ? clash.Find(id) : null) is IClashResult r ? (SavedItem)r : throw new BridgeException(ErrorCodes.NotFound, "No clash result or group has the GUID '" + g + "'.")).ToList();
            return test.Children.Where(c => c is ClashResultGroup || c is ClashResult r && r.Status != ClashResultStatus.Resolved).ToList();
        }

        private static object FromClashes(Document doc, Args args)
        {
            Items.RequireModel(doc);
            var clash = new ClashTree(doc); var tree = new ViewpointTree(doc);
            var items = ClashItems(clash, args); int limit = args.Limit(50, 500);
            var folder = SavedTree.Path(tree.Folder(args.Get<string>("folder") ?? "Clashes/" + clash.Resolve<ClashTest>(args.Required("test")).DisplayName.Replace('/', '-'), true));
            var created = new List<object>();
            bool highlight = args.Get("highlight", true), isolate = args.Get("isolate", false);
            // Building each view changes what is on screen, so the user's own view is kept aside and put back.
            var original = Capture(doc, tree, tree.Root, "(navisworks-mcp temporary)").Guid;
            string redlines = doc.ActiveView.GetRedlines();
            try
            {
                foreach (var guid in items.Take(limit).Select(i => i.Guid).ToList())
                {
                    var item = clash.Find(guid); var result = (IClashResult)item;
                    var a = new ModelItemCollection(result.CompositeItemSelection1.Count > 0 ? result.CompositeItemSelection1 : result.Selection1);
                    var b = new ModelItemCollection(result.CompositeItemSelection2.Count > 0 ? result.CompositeItemSelection2 : result.Selection2);
                    doc.CurrentViewpoint.CopyFrom(clash.Part.TestsViewpointForResult(result));
                    doc.ActiveView.TrySetRedlines("{\"Type\":\"RedlineCollection\",\"Version\":1,\"Values\":[]}");
                    doc.Models.ResetAllTemporaryMaterials();
                    if (isolate) DocumentHandlers.Isolate(doc, a.Concat(b)); else doc.Models.ResetAllHidden();
                    if (highlight) { doc.Models.OverrideTemporaryColor(a, Color.Red); doc.Models.OverrideTemporaryColor(b, Color.Green); }
                    var added = Capture(doc, tree, tree.Folder(folder, true), item.DisplayName);
                    created.Add(new { clash = item.DisplayName, viewpoint = SavedTree.Path(added), guid = added.Guid });
                }
            }
            finally
            {
                doc.Models.ResetAllHidden(); doc.Models.ResetAllTemporaryMaterials();
                var saved = tree.Resolve<SavedViewpoint>(original.ToString());
                doc.SavedViewpoints.CurrentSavedViewpoint = saved;
                tree.Remove(tree.Resolve<SavedViewpoint>(original.ToString()));
                doc.ActiveView.TrySetRedlines(redlines);
            }
            return new { created = created.Count, notCreated = Math.Max(0, items.Count - limit), viewpoints = created };
        }

        private static object Image(Document doc, Args args)
        {
            Items.RequireModel(doc);
            string path = args.Required("path");
            if (!Path.IsPathRooted(path) || !path.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) throw BridgeException.Invalid("path must be absolute and end in .png.");
            if (!Directory.Exists(Path.GetDirectoryName(path))) throw new BridgeException(ErrorCodes.NotFound, "The folder does not exist.");
            if (File.Exists(path) && !args.Get("overwrite", false)) throw new BridgeException(ErrorCodes.Conflict, "'" + path + "' already exists. Ask the user before repeating with overwrite=true.");
            int w = Math.Max(64, Math.Min(4096, args.Get("width", 1280))), h = Math.Max(64, Math.Min(4096, args.Get("height", 720)));
            System.Drawing.Bitmap bitmap;
            if (args.Has("clashResult"))
            {
                var clash = new ClashTree(doc);
                var r = (Guid.TryParse(args.Get<string>("clashResult"), out var id) ? clash.Find(id) : null) as IClashResult ?? throw new BridgeException(ErrorCodes.NotFound, "No clash result has that GUID.");
                bitmap = clash.Part.TestsImageForResult(r, ImageGenerationStyle.ScenePlusOverlay, w, h);
            }
            else bitmap = doc.GenerateImage(ImageGenerationStyle.ScenePlusOverlay, w, h, false);
            if (bitmap == null) throw new BridgeException(ErrorCodes.ApiError, "Navisworks did not produce an image.");
            using (bitmap) bitmap.Save(path, ImageFormat.Png);
            return new { saved = path, width = w, height = h, bytes = new FileInfo(path).Length };
        }
    }
}
