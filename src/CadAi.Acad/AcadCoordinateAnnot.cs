using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Newtonsoft.Json.Linq;

namespace CadAi.Acad
{
    /// <summary>
    /// 坐标标注：由模型说"标哪里"，坐标由这里算，精度由这里保证。
    ///
    /// 为什么不靠交互式命令：ZB 这类命令，要先在图上点一个点它才动，
    /// SendStringToExecute 只送得出字符串、送不出鼠标点，所以 ZB 必然卡在"指定点"
    /// 那一步。但坐标标注的本质不是"点"，是"哪个位置的坐标值是多少"——
    /// 位置可以由 handle / 图层 / 轴网交点算出来，坐标值是现成的几何数据，
    /// 全都用不着人来点。所以这条路自己走，反而比调 ZB 更准、能批量。
    ///
    /// 三种输入源，优先级从高到低：
    ///   points   直接给坐标（模型已经算好的）
    ///   handles  给对象 + point_kinds，从几何里取关键点（端点/中点/圆心/顶点/包围盒）
    ///   grid_a + grid_b  两个图层（或两组 handle）里的线段两两求交 —— 轴网交点
    ///
    /// 建筑坐标与测量坐标的差别只在 XY 是否互换：测量坐标 X 指东、Y 指北；
    /// 建筑坐标 X 指北、Y 指东。style=survey 原样输出，style=building 互换。
    /// </summary>
    internal sealed partial class AcadToolHost
    {
        private const double CoordEps = 1e-6;

        private JObject AnnotateCoordinate(Transaction tr, Document doc, JObject a)
        {
            var db = doc.Database;
            var ms = (BlockTableRecord)tr.GetObject(db.CurrentSpaceId, OpenMode.ForWrite);

            var layer = (a["layer"] ?? "坐标标注").ToString().Trim();
            if (layer.Length == 0) layer = "坐标标注";
            EnsureLayer(tr, db, layer);

            var style = (a["style"] ?? "survey").ToString().Trim().ToLowerInvariant();
            if (style != "survey" && style != "building" && style != "single" && style != "label")
                return ErrObj("BAD_STYLE", "style 只能是 survey / building / single / label，收到：" + style,
                    "survey=测量坐标(X东Y北)，building=建筑坐标(X北Y东，与测量互换)，"
                    + "single=一行 (x, y)，label=只画编号。");

            var prec = a["precision"] != null ? a["precision"].Value<int>() : 3;
            if (prec < 0) prec = 0;
            if (prec > 6) prec = 6;

            var height = a["height"] != null ? a["height"].Value<double>() : 2.5;
            if (height <= 0) height = 2.5;

            double offX = 0.0, offY = 0.0;
            var offArr = a["offset"] as JArray;
            if (offArr != null && offArr.Count >= 2)
            {
                offX = offArr[0].Value<double>();
                offY = offArr[1].Value<double>();
            }
            else
            {
                offX = height * 0.2;
                offY = height * 0.6;
            }

            var leader = a["leader"] == null || a["leader"].Value<bool>();
            var dot = a["dot"] == null || a["dot"].Value<bool>();
            var prefix = (a["prefix"] ?? "").ToString();
            var sort = (a["sort"] ?? "y").ToString().Trim().ToLowerInvariant();
            var max = a["max"] != null ? a["max"].Value<int>() : 300;
            if (max < 1) max = 1;
            if (max > 2000) max = 2000;

            // ---------- 1. 收集点 ----------
            var pts = new List<Point3d>();
            string source = null;

            var rawPts = a["points"] as JArray;
            if (rawPts != null && rawPts.Count > 0)
            {
                source = "points";
                foreach (var it in rawPts)
                {
                    var p = ParsePoint(it);
                    if (p.HasValue) pts.Add(p.Value);
                    else return ErrObj("BAD_POINT", "points 里有无法解析的项：" + it.ToString(Newtonsoft.Json.Formatting.None),
                        "每项要么是 [x, y]，要么是 {\"x\":..,\"y\":..}。");
                }
            }

            var handles = a["handles"] as JArray;
            if (source == null && handles != null && handles.Count > 0)
            {
                source = "handles";
                var kinds = new List<string>();
                var kindArr = a["point_kinds"] as JArray;
                if (kindArr != null)
                    foreach (var k in kindArr) kinds.Add(k.ToString().ToLowerInvariant());
                if (kinds.Count == 0) kinds.Add("bbox_center");

                var bad = new JArray();
                foreach (var h in handles)
                {
                    var hs = h.ToString();
                    var id = Dxf.HandleToId(db, hs);
                    if (id.IsNull) { bad.Add(hs); continue; }
                    var ent = tr.GetObject(id, OpenMode.ForRead, false) as Entity;
                    if (ent == null) { bad.Add(hs); continue; }
                    foreach (var k in kinds)
                    {
                        var got = PointsOf(ent, k);
                        if (got.Count == 0 && bad.IndexOf(hs) < 0 && kinds.Count > 0)
                        {
                            // 该实体不支持这个 kind，静默跳过；全靠 kind 都不匹配时才算错
                        }
                        pts.AddRange(got);
                    }
                }
                if (bad.Count > 0 && pts.Count == 0)
                    return ErrObj("HANDLE_NOT_FOUND", "这些 handle 取不到实体：" + bad.ToString(Newtonsoft.Json.Formatting.None),
                        "handle 必须来自 find_entities / get_selected_entities；撤销后旧 handle 会失效。");
                if (pts.Count == 0)
                    return ErrObj("NO_POINT", "给了 handle 但按 point_kinds 一个点都没取到",
                        "point_kinds 可选 start / end / mid / center / vertex / insert / bbox_center / bbox_corner，"
                        + "不同实体支持的 kind 不同：线只有 start/end/mid，圆只有 center，块只有 insert/bbox_center。");
            }

            var ga = a["grid_a"] as JObject;
            var gb = a["grid_b"] as JObject;
            if (source == null && ga != null && gb != null)
            {
                source = "grid";
                var segA = CollectSegments(tr, db, ga, out var errA);
                if (errA != null) return errA;
                var segB = CollectSegments(tr, db, gb, out var errB);
                if (errB != null) return errB;
                if (segA.Count == 0)
                    return ErrObj("NO_SEGMENT", "grid_a 里一条线段都没找到",
                        "grid_a/grid_b 支持 {\"layer\":\"图层名\"} 或 {\"handles\":[\"A1\",...]}；"
                        + "图层名要和图里完全一致（含 DOTE、AXIS 这类英文名）。");
                if (segB.Count == 0)
                    return ErrObj("NO_SEGMENT", "grid_b 里一条线段都没找到", "同上。");

                var seen = new List<Point3d>();
                foreach (var s1 in segA)
                {
                    foreach (var s2 in segB)
                    {
                        var ip = SegIntersect(s1[0], s1[1], s2[0], s2[1]);
                        if (!ip.HasValue) continue;
                        var cand = ip.Value;
                        bool dup = false;
                        foreach (var e in seen)
                        {
                            if (Math.Abs(e.X - cand.X) < CoordEps && Math.Abs(e.Y - cand.Y) < CoordEps) { dup = true; break; }
                        }
                        if (!dup) seen.Add(cand);
                    }
                }
                pts.AddRange(seen);
                if (pts.Count == 0)
                    return ErrObj("NO_INTERSECTION", "两组的 " + segA.Count + " 段 × " + segB.Count + " 段没有交点",
                        "可能两条线不相交、或其中一组不是直线段（多段线弧段、圆不在求交范围内）。");
            }

            if (source == null)
                return ErrObj("NO_SOURCE", "没有给坐标来源",
                    "三选一：points（坐标数组）／handles+point_kinds（从对象几何取点）／"
                    + "grid_a+grid_b（两组线求交，例如轴网交点）。");

            // ---------- 2. 排序 ----------
            pts = OrderPoints(pts, sort);
            bool truncated = false;
            if (pts.Count > max) { pts = pts.Take(max).ToList(); truncated = true; }

            // ---------- 3. 逐点出图 ----------
            // ---------- 3. 先把标注文字全算出来（纯计算，不建对象）----------
            // 算不出来的点一次报全；全通过才真正出图，避免图上一半有标注一半没有。
            var labelList = new List<string>();
            var items = new List<BatchWrite.Item>();

            int idx = 0;
            foreach (var p in pts)
            {
                idx++;
                try
                {
                    string label = prefix.Length > 0
                        ? prefix + idx + " " + FormatCoord(p, style, prec)
                        : FormatCoord(p, style, prec);

                    if (string.IsNullOrEmpty(label))
                    {
                        labelList.Add(null);
                        items.Add(BatchWrite.Item.Skip("#" + idx, "坐标格式化成空串，跳过该点"));
                        continue;
                    }

                    labelList.Add(label);
                    items.Add(BatchWrite.Item.Ok("#" + idx));
                }
                catch (Exception ex)
                {
                    labelList.Add(null);
                    items.Add(BatchWrite.Item.Fail("#" + idx, ex.Message));
                }
            }

            if (BatchWrite.AnyFailed(items))
            {
                BatchWrite.MarkRestSkipped(items, "未执行：同批有其他点算不出标注，整批不标");
                var bad = BatchWrite.Result("annotate_coordinate", items, true,
                    "有点算不出标注文字，一处都没标。按 items 里 status=failed 的 error 修正后重试。");
                bad["created"] = 0;
                bad["source"] = source;
                return bad;
            }

            // ---------- 4. 逐点出图 ----------
            // 不再逐条吞异常：任何一点失败都上抛，由外层事务回滚整批。
            var created = new JArray();
            var labels = new JArray();

            for (int i = 0; i < pts.Count; i++)
            {
                var label = labelList[i];
                if (label == null) continue;   // 上面标了 skipped 的点

                var p = pts[i];
                var textPt = new Point3d(p.X + offX, p.Y + offY, 0);

                var mt = new MText();
                mt.SetDatabaseDefaults(db);
                mt.Location = textPt;
                mt.TextHeight = height;
                mt.Attachment = AttachmentPoint.MiddleLeft;
                mt.Contents = label;
                mt.Layer = layer;
                ms.AppendEntity(mt);
                tr.AddNewlyCreatedDBObject(mt, true);
                created.Add(mt.Handle.ToString());

                if (leader)
                {
                    var ln = new Line(p, textPt);
                    ln.Layer = layer;
                    ms.AppendEntity(ln);
                    tr.AddNewlyCreatedDBObject(ln, true);
                    created.Add(ln.Handle.ToString());
                }

                if (dot)
                {
                    var r = Math.Abs(height) * 0.12;
                    if (r > 0)
                    {
                        var c = new Circle(p, Vector3d.ZAxis, r);
                        c.Layer = layer;
                        ms.AppendEntity(c);
                        tr.AddNewlyCreatedDBObject(c, true);
                        created.Add(c.Handle.ToString());
                    }
                }

                labels.Add(label);
            }

            var res = BatchWrite.Result("annotate_coordinate", items, false,
                "已标注 " + labels.Count + " 个点。");
            res["created"] = labels.Count;   // 向后兼容：一个点一条标注
            res["failed"] = 0;
            res["source"] = source;
            res["style"] = style;
            res["precision"] = prec;
            res["layer"] = layer;
            res["handles"] = created;
            if (labels.Count > 0 && labels.Count <= 40) res["labels"] = labels;
            if (truncated) res["truncated"] = true;
            return res;
        }

        // ================= 坐标格式 =================

        private static string FormatCoord(Point3d p, string style, int prec)
        {
            var f = "F" + prec.ToString(CultureInfo.InvariantCulture);
            var x = p.X.ToString(f, CultureInfo.InvariantCulture);
            var y = p.Y.ToString(f, CultureInfo.InvariantCulture);

            switch (style)
            {
                case "survey":
                    // 测量坐标：X 指东、Y 指北
                    return "X=" + x + "\\PY=" + y;
                case "building":
                    // 建筑坐标：X 指北（=测量 Y）、Y 指东（=测量 X）
                    return "X=" + y + "\\PY=" + x;
                case "single":
                    return "(" + x + ", " + y + ")";
                case "label":
                    return "";
                default:
                    return "X=" + x + "\\PY=" + y;
            }
        }

        private static List<Point3d> OrderPoints(List<Point3d> pts, string sort)
        {
            switch (sort)
            {
                case "x": return pts.OrderBy(p => p.X).ThenBy(p => p.Y).ToList();
                case "-x": return pts.OrderByDescending(p => p.X).ThenBy(p => p.Y).ToList();
                case "y": return pts.OrderBy(p => p.Y).ThenBy(p => p.X).ToList();
                case "-y": return pts.OrderByDescending(p => p.Y).ThenBy(p => p.X).ToList();
                default: return pts;
            }
        }

        // ================= 从实体取点 =================

        private static List<Point3d> PointsOf(Entity ent, string kind)
        {
            var list = new List<Point3d>();

            if (kind == "bbox_center" || kind == "bbox_corner")
            {
                var ex = Dxf.ExtentsOf(ent);
                if (ex.HasValue)
                {
                    var e = ex.Value;
                    if (kind == "bbox_center")
                        list.Add(new Point3d((e.MinPoint.X + e.MaxPoint.X) / 2.0,
                                             (e.MinPoint.Y + e.MaxPoint.Y) / 2.0, 0));
                    else
                    {
                        list.Add(new Point3d(e.MinPoint.X, e.MinPoint.Y, 0));
                        list.Add(new Point3d(e.MaxPoint.X, e.MinPoint.Y, 0));
                        list.Add(new Point3d(e.MaxPoint.X, e.MaxPoint.Y, 0));
                        list.Add(new Point3d(e.MinPoint.X, e.MaxPoint.Y, 0));
                    }
                }
                return list;
            }

            var line = ent as Line;
            if (line != null)
            {
                var s = new Point3d(line.StartPoint.X, line.StartPoint.Y, 0);
                var e2 = new Point3d(line.EndPoint.X, line.EndPoint.Y, 0);
                if (kind == "start") list.Add(s);
                else if (kind == "end") list.Add(e2);
                else if (kind == "mid") list.Add(new Point3d((s.X + e2.X) / 2.0, (s.Y + e2.Y) / 2.0, 0));
                return list;
            }

            var circ = ent as Circle;
            if (circ != null && kind == "center")
            {
                list.Add(new Point3d(circ.Center.X, circ.Center.Y, 0));
                return list;
            }

            var arc = ent as Arc;
            if (arc != null && kind == "center")
            {
                list.Add(new Point3d(arc.Center.X, arc.Center.Y, 0));
                return list;
            }

            var dbText = ent as DBText;
            if (dbText != null && kind == "insert")
            {
                list.Add(new Point3d(dbText.Position.X, dbText.Position.Y, 0));
                return list;
            }

            var mt = ent as MText;
            if (mt != null && (kind == "insert" || kind == "center"))
            {
                list.Add(new Point3d(mt.Location.X, mt.Location.Y, 0));
                return list;
            }

            var br = ent as BlockReference;
            if (br != null && kind == "insert")
            {
                list.Add(new Point3d(br.Position.X, br.Position.Y, 0));
                return list;
            }

            var pl = ent as Polyline;
            if (pl != null)
            {
                if (kind == "vertex")
                {
                    for (int i = 0; i < pl.NumberOfVertices; i++)
                    {
                        var p = pl.GetPoint2dAt(i);
                        list.Add(new Point3d(p.X, p.Y, 0));
                    }
                }
                else if (kind == "start")
                {
                    if (pl.NumberOfVertices > 0)
                    {
                        var p = pl.GetPoint2dAt(0);
                        list.Add(new Point3d(p.X, p.Y, 0));
                    }
                }
                else if (kind == "end")
                {
                    if (pl.NumberOfVertices > 0)
                    {
                        var p = pl.GetPoint2dAt(pl.NumberOfVertices - 1);
                        list.Add(new Point3d(p.X, p.Y, 0));
                    }
                }
                return list;
            }

            return list;
        }

        // ================= 线段收集与求交 =================

        private List<Point3d[]> CollectSegments(Transaction tr, Database db, JObject spec, out JObject error)
        {
            error = null;
            var segs = new List<Point3d[]>();

            var hsArr = spec["handles"] as JArray;
            var layerName = (spec["layer"] ?? "").ToString().Trim();

            if (hsArr != null && hsArr.Count > 0)
            {
                foreach (var h in hsArr)
                {
                    var id = Dxf.HandleToId(db, h.ToString());
                    if (id.IsNull) continue;
                    var ent = tr.GetObject(id, OpenMode.ForRead, false) as Entity;
                    if (ent == null) continue;
                    AddSegsOf(segs, ent);
                }
                if (segs.Count == 0)
                    error = ErrObj("NO_SEGMENT", "handles 里没有可求交的直线或多段线", "圆、弧、文字不参与求交。");
                return segs;
            }

            if (layerName.Length == 0)
            {
                error = ErrObj("BAD_GRID", "grid 的每一侧都要给 layer 或 handles",
                    "例如 {\"grid_a\":{\"layer\":\"DOTE\"},\"grid_b\":{\"layer\":\"AXIS\"}}。");
                return segs;
            }

            var space = (BlockTableRecord)tr.GetObject(db.CurrentSpaceId, OpenMode.ForRead);
            foreach (ObjectId id in space)
            {
                var ent = tr.GetObject(id, OpenMode.ForRead, false) as Entity;
                if (ent == null) continue;
                if (!string.Equals(ent.Layer, layerName, StringComparison.OrdinalIgnoreCase)) continue;
                AddSegsOf(segs, ent);
                if (segs.Count > 5000) break;
            }
            return segs;
        }

        private static void AddSegsOf(List<Point3d[]> segs, Entity ent)
        {
            var line = ent as Line;
            if (line != null)
            {
                segs.Add(new[]
                {
                    new Point3d(line.StartPoint.X, line.StartPoint.Y, 0),
                    new Point3d(line.EndPoint.X, line.EndPoint.Y, 0)
                });
                return;
            }

            var pl = ent as Polyline;
            if (pl != null && pl.NumberOfVertices >= 2)
            {
                for (int i = 0; i + 1 < pl.NumberOfVertices; i++)
                {
                    var a = pl.GetPoint2dAt(i);
                    var b = pl.GetPoint2dAt(i + 1);
                    segs.Add(new[] { new Point3d(a.X, a.Y, 0), new Point3d(b.X, b.Y, 0) });
                }
                if (pl.Closed && pl.NumberOfVertices > 2)
                {
                    var a = pl.GetPoint2dAt(pl.NumberOfVertices - 1);
                    var b = pl.GetPoint2dAt(0);
                    segs.Add(new[] { new Point3d(a.X, a.Y, 0), new Point3d(b.X, b.Y, 0) });
                }
            }
        }

        private static Point3d? SegIntersect(Point3d p1, Point3d p2, Point3d p3, Point3d p4)
        {
            var d = (p2.X - p1.X) * (p4.Y - p3.Y) - (p2.Y - p1.Y) * (p4.X - p3.X);
            if (Math.Abs(d) < 1e-12) return null;   // 平行或共线

            var t = ((p3.X - p1.X) * (p4.Y - p3.Y) - (p3.Y - p1.Y) * (p4.X - p3.X)) / d;
            var u = ((p3.X - p1.X) * (p2.Y - p1.Y) - (p3.Y - p1.Y) * (p2.X - p1.X)) / d;

            if (t < -CoordEps || t > 1 + CoordEps) return null;
            if (u < -CoordEps || u > 1 + CoordEps) return null;

            return new Point3d(p1.X + t * (p2.X - p1.X), p1.Y + t * (p2.Y - p1.Y), 0);
        }

        private static Point3d? ParsePoint(JToken it)
        {
            var arr = it as JArray;
            if (arr != null && arr.Count >= 2)
                return new Point3d(arr[0].Value<double>(), arr[1].Value<double>(), 0);

            var obj = it as JObject;
            if (obj != null && obj["x"] != null && obj["y"] != null)
                return new Point3d(obj["x"].Value<double>(), obj["y"].Value<double>(), 0);

            return null;
        }
    }
}
