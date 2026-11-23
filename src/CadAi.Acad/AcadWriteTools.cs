using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CadAi.Acad
{
    /// <summary>
    /// 写入类工具：变换、绘制、删除、撤销、缩放。
    /// 每个工具只做一个动作，全部包在一个 Transaction 里批量提交。
    /// </summary>
    internal sealed partial class AcadToolHost
    {
        // ---------- 变换 ----------

        private JObject Transform(Transaction tr, Document doc, JObject a)
        {
            var handlesArr = a["handles"] as JArray;
            if (handlesArr == null || handlesArr.Count == 0)
                return ErrObj("ARGS_REQUIRED", "handles 不能为空",
                    "从 find_entities / get_selected_entities 取 handle 数组；批量删除建议走 apply_ops 一次提交。");

            var op = (a["op"] ?? "").ToString().ToLowerInvariant();
            var db = doc.Database;

            int ok = 0, failed = 0;
            var newHandles = new JArray();
            var errors = new JArray();

            foreach (var token in handlesArr)
            {
                var h = token.ToString();
                var id = Dxf.HandleToId(db, h);
                if (id.IsNull) { failed++; errors.Add(h + ": handle 不存在"); continue; }

                try
                {
                    var ent = tr.GetObject(id, OpenMode.ForWrite, false) as Entity;
                    if (ent == null) { failed++; errors.Add(h + ": 不是实体"); continue; }

                    switch (op)
                    {
                        case "move":
                        {
                            var b = PointArg(a, "base_point");
                            var t = PointArg(a, "target_point");
                            ent.TransformBy(Matrix3d.Displacement(t - b));
                            break;
                        }
                        case "copy":
                        {
                            var b = PointArg(a, "base_point");
                            var t = PointArg(a, "target_point");
                            var clone = ent.Clone() as Entity;
                            if (clone == null) throw new Exception("克隆失败");
                            clone.TransformBy(Matrix3d.Displacement(t - b));

                            var cs = (BlockTableRecord)tr.GetObject(db.CurrentSpaceId, OpenMode.ForWrite);
                            cs.AppendEntity(clone);
                            tr.AddNewlyCreatedDBObject(clone, true);
                            newHandles.Add(clone.Handle.ToString());
                            break;
                        }
                        case "rotate":
                        {
                            var c = PointArg(a, "base_point");
                            double deg = a["angle_deg"] != null ? a["angle_deg"].Value<double>() : 0;
                            ent.TransformBy(Matrix3d.Rotation(deg * Math.PI / 180.0, Vector3d.ZAxis, c));
                            break;
                        }
                        case "scale":
                        {
                            var c = PointArg(a, "base_point");
                            double f = a["scale_factor"] != null ? a["scale_factor"].Value<double>() : 1;
                            if (f <= 0) throw new Exception("scale_factor 必须大于 0");
                            ent.TransformBy(Matrix3d.Scaling(f, c));
                            break;
                        }
                        case "set_layer":
                        {
                            var layer = (a["layer"] ?? "").ToString().Trim();
                            if (layer.Length == 0) throw new Exception("缺少 layer 参数");
                            EnsureLayer(tr, db, layer);
                            ent.Layer = layer;
                            break;
                        }
                        case "set_color":
                        {
                            int ci = a["color"] != null ? a["color"].Value<int>() : 256;
                            if (ci < 0 || ci > 256) throw new Exception("color 需在 0-256 之间");
                            ent.ColorIndex = ci;
                            break;
                        }
                        case "set_linetype":
                        {
                            var ltRaw = (a["linetype"] ?? "").ToString().Trim();
                            if (ltRaw.Length == 0) throw new Exception("缺少 linetype 参数（如 虚线 / 点划线 / DASHED / ByLayer）");

                            string ltName, ltErr;
                            if (!TryResolveLinetype(tr, db, ltRaw, out ltName, out ltErr))
                                throw new Exception(ltErr);
                            ent.Linetype = ltName;

                            if (a["linetype_scale"] != null && a["linetype_scale"].Type != JTokenType.Null)
                            {
                                double sc = a["linetype_scale"].Value<double>();
                                if (sc <= 0) throw new Exception("linetype_scale 必须大于 0");
                                ent.LinetypeScale = sc;
                            }
                            break;
                        }
                        default:
                            throw new Exception("不支持的 op：" + op);
                    }

                    ok++;
                }
                catch (Exception ex)
                {
                    failed++;
                    errors.Add(h + ": " + ex.Message);
                }
            }

            var result = new JObject
            {
                ["op"] = op,
                ["succeeded"] = ok,
                ["failed"] = failed,
                ["errors"] = errors
            };
            if (newHandles.Count > 0) result["new_handles"] = newHandles;
            return result;
        }

        // ---------- 绘制 ----------

        private JObject Draw(Transaction tr, Document doc, JObject a)
        {
            var db = doc.Database;
            var ms = (BlockTableRecord)tr.GetObject(db.CurrentSpaceId, OpenMode.ForWrite);

            var layer = (a["layer"] ?? "0").ToString().Trim();
            if (layer.Length == 0) layer = "0";
            EnsureLayer(tr, db, layer);

            // 工具级默认线型；单个实体给 linetype 时以实体为准。空 = 不动（实体默认 ByLayer）
            var defaultLinetype = (a["linetype"] ?? "").ToString().Trim();

            var specs = a["entities"] as JArray;
            if (specs == null || specs.Count == 0) return ErrObj("entities 不能为空");

            int ok = 0, failed = 0;
            var created = new JArray();
            var errors = new JArray();
            var notes = new JArray();

            foreach (var spec in specs)
            {
                try
                {
                    var s = spec as JObject;
                    if (s == null) throw new Exception("实体定义不是对象");

                    var kind = (s["kind"] ?? "").ToString().ToLowerInvariant();
                    Entity ent = Build(kind, s, db);
                    if (ent == null) throw new Exception("未知 kind：" + kind);

                    ent.Layer = layer;
                    if (s["color"] != null) ent.ColorIndex = s["color"].Value<int>();

                    var ltRaw = s["linetype"] != null
                        ? (s["linetype"] ?? "").ToString().Trim()
                        : defaultLinetype;
                    if (ltRaw.Length > 0)
                    {
                        ApplyLinetype(tr, db, ent, ltRaw, s["linetype_scale"], notes);
                    }
                    else if (s["linetype_scale"] != null)
                    {
                        double sc = s["linetype_scale"].Value<double>();
                        if (sc <= 0) throw new Exception("linetype_scale 必须大于 0");
                        ent.LinetypeScale = sc;
                    }

                    ms.AppendEntity(ent);
                    tr.AddNewlyCreatedDBObject(ent, true);
                    created.Add(ent.Handle.ToString());
                    ok++;
                }
                catch (Exception ex)
                {
                    failed++;
                    errors.Add(ex.Message);
                }
            }

            var res = new JObject
            {
                ["created"] = ok,
                ["failed"] = failed,
                ["handles"] = created,
                ["errors"] = errors
            };
            if (notes.Count > 0) res["notes"] = notes;
            return res;
        }

        private Entity Build(string kind, JObject s, Database db)
        {
            switch (kind)
            {
                case "line":
                {
                    var pts = Points(s);
                    if (pts.Count < 2) throw new Exception("line 需要两个点");
                    return new Line(pts[0], pts[1]);
                }
                case "polyline":
                {
                    var pts = Points(s);
                    if (pts.Count < 2) throw new Exception("polyline 至少需要两个点");
                    var pl = new Polyline();
                    for (int i = 0; i < pts.Count; i++)
                        pl.AddVertexAt(i, new Point2d(pts[i].X, pts[i].Y), 0, 0, 0);
                    if (s["closed"] != null) pl.Closed = s["closed"].Value<bool>();
                    return pl;
                }
                case "circle":
                {
                    var c = FirstPoint(s);
                    double r = s["radius"] != null ? s["radius"].Value<double>() : 1.0;
                    if (r <= 0) throw new Exception("radius 必须大于 0");
                    return new Circle(c, Vector3d.ZAxis, r);
                }
                case "arc":
                {
                    var c = FirstPoint(s);
                    double r = s["radius"] != null ? s["radius"].Value<double>() : 1.0;
                    if (r <= 0) throw new Exception("radius 必须大于 0");
                    double a1 = (s["start_angle_deg"] != null ? s["start_angle_deg"].Value<double>() : 0) * Math.PI / 180.0;
                    double a2 = (s["end_angle_deg"] != null ? s["end_angle_deg"].Value<double>() : 180) * Math.PI / 180.0;
                    return new Arc(c, r, a1, a2);
                }
                case "text":
                {
                    double h = s["height"] != null ? s["height"].Value<double>() : 0;
                    if (h <= 0) h = SafeTextSize(db);
                    var t = new DBText
                    {
                        TextString = (s["text"] ?? "").ToString(),
                        Height = h,
                        Position = TextPoint(s),
                        Rotation = (s["rotation_deg"] != null ? s["rotation_deg"].Value<double>() : 0) * Math.PI / 180.0
                    };
                    return t;
                }
                case "mtext":
                {
                    double h = s["height"] != null ? s["height"].Value<double>() : 0;
                    if (h <= 0) h = SafeTextSize(db);
                    return new MText
                    {
                        Contents = (s["text"] ?? "").ToString(),
                        TextHeight = h,
                        Location = TextPoint(s),
                        Rotation = (s["rotation_deg"] != null ? s["rotation_deg"].Value<double>() : 0) * Math.PI / 180.0
                    };
                }
                case "point":
                {
                    var pts = Points(s);
                    if (pts.Count < 1) throw new Exception("point 缺少坐标");
                    return new DBPoint(pts[0]);
                }
                case "table":
                    return BuildTable(s, db);
                default:
                    return null;
            }
        }

        private Entity BuildTable(JObject s, Database db)
        {
            var rows = s["rows"] as JArray;
            if (rows == null || rows.Count == 0) throw new Exception("table 缺少 rows");

            int rc = rows.Count;
            int cc = rows[0].Count();
            if (cc == 0) throw new Exception("table 列数为 0");

            var tb = new Table();
            try { if (!db.Tablestyle.IsNull) tb.TableStyle = db.Tablestyle; } catch { }

            tb.SetSize(rc, cc);

            double rowH = s["row_height"] != null ? s["row_height"].Value<double>() : 8.0;
            if (rowH <= 0) rowH = 8.0;
            tb.SetRowHeight(rowH);

            var widths = s["column_widths"] as JArray;
            for (int c = 0; c < cc; c++)
            {
                double w = widths != null && c < widths.Count ? widths[c].Value<double>() : 30.0;
                if (w <= 0) w = 30.0;
                tb.Columns[c].Width = w;
            }

            for (int r = 0; r < rc; r++)
            {
                var row = rows[r] as JArray;
                for (int c = 0; c < cc; c++)
                {
                    tb.Cells[r, c].TextString = row != null && c < row.Count && row[c] != null
                        ? row[c].ToString()
                        : "";
                }
            }

            // 表格位置：优先 position，其次 points[0]
            if (s["position"] != null) tb.Position = TextPoint(s);
            else if (s["points"] != null) tb.Position = FirstPoint(s);

            return tb;
        }

        // ---------- 删除 ----------

        private JObject Delete(Transaction tr, Document doc, JObject a)
        {
            bool confirm = a["confirm"] != null && a["confirm"].Value<bool>();
            if (!confirm)
                return ErrObj("CONFIRM_REQUIRED",
                    "拒绝删除：这是破坏性操作。",
                    "先向用户说明要删除哪些对象（handle + 类型 + 图层），用户明确同意后再以 confirm=true 调用。");

            var handlesArr = a["handles"] as JArray;
            if (handlesArr == null || handlesArr.Count == 0) return ErrObj("handles 不能为空");

            int ok = 0, failed = 0;
            var errors = new JArray();

            foreach (var token in handlesArr)
            {
                var h = token.ToString();
                var id = Dxf.HandleToId(doc.Database, h);
                if (id.IsNull) { failed++; errors.Add(h + ": 不存在"); continue; }

                try
                {
                    var ent = tr.GetObject(id, OpenMode.ForWrite, false) as Entity;
                    if (ent == null) { failed++; errors.Add(h + ": 不是实体"); continue; }
                    ent.Erase();
                    ok++;
                }
                catch (Exception ex)
                {
                    failed++;
                    errors.Add(h + ": " + ex.Message);
                }
            }

            return new JObject { ["deleted"] = ok, ["failed"] = failed, ["errors"] = errors };
        }

        // ---------- 撤销 / 缩放 ----------

        private JObject DoUndo(Document doc, JObject a)
        {
            int steps = a["steps"] != null ? a["steps"].Value<int>() : 1;
            if (steps < 1) steps = 1;
            if (steps > 50) steps = 50;

            // 用命令串而不是 Editor.Command：从 Idle 上下文发起的调用里，
            // Editor.Command 容易碰上"没有活动命令上下文"。
            doc.SendStringToExecute("_.UNDO " + steps + " ", true, false, false);

            return new JObject
            {
                ["undo_steps"] = steps,
                ["note"] = "UNDO 已提交给 AutoCAD，异步执行，稍后视图会回退"
            };
        }

        private JObject DoZoom(Document doc, JObject a)
        {
            var ed = doc.Editor;
            var handle = (a["handle"] ?? "").ToString();

            try
            {
                if (handle.Length > 0)
                {
                    using (var tr = doc.Database.TransactionManager.StartTransaction())
                    {
                        var id = Dxf.HandleToId(doc.Database, handle);
                        if (id.IsNull) return ErrObj("handle 不存在：" + handle);
                        var ent = tr.GetObject(id, OpenMode.ForRead, false) as Entity;
                        var ex = ent == null ? (Extents3d?)null : Dxf.ExtentsOf(ent);
                        tr.Commit();

                        if (!ex.HasValue) return ErrObj("该实体没有有效范围，无法缩放");
                        ZoomToBox(ed, ex.Value);
                        return new JObject { ["zoomed"] = "entity", ["handle"] = handle };
                    }
                }

                if (a["extents"] != null)
                {
                    var min = a["extents"]["min"] as JArray;
                    var max = a["extents"]["max"] as JArray;
                    if (min == null || max == null) return ErrObj("extents 需要 min/max");
                    ZoomToBox(ed, new Extents3d(ToPoint(min), ToPoint(max)));
                    return new JObject { ["zoomed"] = "extents" };
                }

                if (a["center"] != null)
                {
                    var c = a["center"] as JArray;
                    double h = a["height"] != null ? a["height"].Value<double>() : 0;
                    if (c == null || c.Count < 2) return ErrObj("center 需要 [x,y]");
                    if (h <= 0) return ErrObj("center 模式需要正的 height");

                    var cur = ed.GetCurrentView();
                    using (var vtr = new ViewTableRecord())
                    {
                        vtr.CenterPoint = new Point2d(c[0].Value<double>(), c[1].Value<double>());
                        vtr.Height = h;
                        vtr.Width = h * (cur.Height > 1e-9 ? cur.Width / cur.Height : 1.5);
                        ed.SetCurrentView(vtr);
                    }
                    return new JObject { ["zoomed"] = "center" };
                }

                var dbEx = SafeDbExtents(doc.Database);
                if (!dbEx.HasValue) return ErrObj("图纸为空，没有可缩放的范围");
                ZoomToBox(ed, dbEx.Value);
                return new JObject { ["zoomed"] = "extents_all" };
            }
            catch (Exception ex)
            {
                return ErrObj("缩放失败：" + ex.Message);
            }
        }

        /// <summary>
        /// 用 ViewTableRecord 设置视图。
        /// 不用 Editor.ZoomWindow / ZoomExtents —— 这两个 API 在 AutoCAD .NET 里不存在；
        /// 也不往命令行塞坐标串，避免受 UCS / DIMZIN 等系统变量影响。
        /// </summary>
        private static void ZoomToBox(Editor ed, Extents3d ex)
        {
            double w = Math.Abs(ex.MaxPoint.X - ex.MinPoint.X);
            double h = Math.Abs(ex.MaxPoint.Y - ex.MinPoint.Y);
            if (w < 1e-9) w = 1;
            if (h < 1e-9) h = 1;

            var center = new Point2d((ex.MinPoint.X + ex.MaxPoint.X) / 2.0, (ex.MinPoint.Y + ex.MaxPoint.Y) / 2.0);
            var cur = ed.GetCurrentView();
            double aspect = cur.Height > 1e-9 ? cur.Width / cur.Height : 1.5;

            if (w / h > aspect) h = w / aspect;
            else w = h * aspect;

            w *= 1.06;
            h *= 1.06;

            using (var vtr = new ViewTableRecord())
            {
                vtr.CenterPoint = center;
                vtr.Width = w;
                vtr.Height = h;
                ed.SetCurrentView(vtr);
            }
        }

        // ---------- 小工具 ----------

        private static void EnsureLayer(Transaction tr, Database db, string name)
        {
            var lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
            if (lt.Has(name)) return;

            lt.UpgradeOpen();
            var ltr = new LayerTableRecord { Name = name };
            lt.Add(ltr);
            tr.AddNewlyCreatedDBObject(ltr, true);
        }

        private static Point3d PointArg(JObject a, string key)
        {
            var arr = a[key] as JArray;
            if (arr == null || arr.Count < 2) throw new Exception("缺少坐标参数 " + key);
            double x = arr[0].Value<double>();
            double y = arr[1].Value<double>();
            double z = arr.Count > 2 ? arr[2].Value<double>() : 0;
            return new Point3d(x, y, z);
        }

        private static List<Point3d> Points(JObject s)
        {
            var list = new List<Point3d>();
            var arr = s["points"] as JArray;
            if (arr == null) return list;
            foreach (var t in arr)
            {
                var p = t as JArray;
                if (p == null || p.Count < 2) continue;
                double z = p.Count > 2 ? p[2].Value<double>() : 0;
                list.Add(new Point3d(p[0].Value<double>(), p[1].Value<double>(), z));
            }
            return list;
        }

        private static Point3d FirstPoint(JObject s)
        {
            var pts = Points(s);
            if (pts.Count == 0) throw new Exception("缺少 points");
            return pts[0];
        }

        private static Point3d TextPoint(JObject s)
        {
            if (s["position"] != null)
            {
                var p = s["position"] as JArray;
                if (p != null && p.Count >= 2)
                {
                    double z = p.Count > 2 ? p[2].Value<double>() : 0;
                    return new Point3d(p[0].Value<double>(), p[1].Value<double>(), z);
                }
            }
            return FirstPoint(s);
        }

        private static Point3d ToPoint(JArray arr)
        {
            double z = arr.Count > 2 ? arr[2].Value<double>() : 0;
            return new Point3d(arr[0].Value<double>(), arr[1].Value<double>(), z);
        }

        private static double SafeTextSize(Database db)
        {
            try
            {
                double h = db.Textsize;
                return h > 1e-9 ? h : 2.5;
            }
            catch { return 2.5; }
        }
    }
}
