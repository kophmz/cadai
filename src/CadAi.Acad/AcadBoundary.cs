using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Newtonsoft.Json.Linq;

namespace CadAi.Acad
{
    /// <summary>
    /// 边界追踪（trace_boundary）。
    ///
    /// 验证序 4（2026-12-06 真机）结论：
    ///   · 走 Editor.TraceBoundary，**不弹对话框、不占消息循环**，0.36 秒返回
    ///   · 命令行 -BOUNDARY 那条路不走：2026 默认禁 SendCommand，且会先问「选择对象」
    ///   · **硬约束：它只扫当前视图可见范围**。不先缩放就返回 0，必须先 ZoomExtents 再追踪，
    ///     追踪完把视图还原（否则用户的视角被改）。
    /// </summary>
    internal sealed partial class AcadToolHost
    {
        private JObject TraceBoundaryTool(Transaction tr, Document doc, JObject a)
        {
            var p = ParsePoint(a["point"]);
            if (p == null)
                return ErrObj("INVALID_ARGS",
                    "需要 point：区域内部的一点，如 [50, 30]",
                    "给一个落在闭合区域内部的点。",
                    DetailAvailable("point"));

            bool write = a["write"] != null && a["write"].Type != JTokenType.Null && a["write"].Value<bool>();
            var layer = (a["layer"] ?? "").ToString().Trim();

            var ed = doc.Editor;
            ViewTableRecord saved = null;
            DBObjectCollection found = null;

            try
            {
                saved = ed.GetCurrentView();

                // Editor.ZoomExtents 在 AutoCAD .NET 里不存在，用现成的 ZoomToBox
                var dbEx = SafeDbExtents(doc.Database);
                if (!dbEx.HasValue)
                {
                    var empty = ErrObj("BOUNDARY_NOT_FOUND", "图纸为空，没有可追踪的范围",
                        "先画一个闭合区域再试。");
                    ApplyOutcome(empty, "not_applied");
                    return empty;
                }
                ZoomToBox(ed, dbEx.Value);

                found = ed.TraceBoundary(p.Value, true);
            }
            catch (Exception ex)
            {
                var err = ErrObj("TOOL_FAILED_ROLLED_BACK", "边界追踪失败：" + ex.Message,
                    "图没被改动。确认点确实在闭合区域内。");
                ApplyOutcome(err, "not_applied");
                return err;
            }
            finally
            {
                if (saved != null)
                {
                    try { ed.SetCurrentView(saved); } catch { }
                    try { saved.Dispose(); } catch { }
                }
            }

            if (found == null || found.Count == 0)
            {
                var err = ErrObj("BOUNDARY_NOT_FOUND",
                    "这个点周围没有闭合区域",
                    "确认区域是闭合的（可用 find_gaps 查缺口），或换一个点再试。");
                ApplyOutcome(err, "not_applied");
                return err;
            }

            // 闭合性校验（边匹配）：
            // TraceBoundary 对开口区域会自动补一条虚拟边，返回的 Closed 仍是 true，
            // 光看返回值判断不了。所以把返回边界的每条边拿去和图上已有曲线段比对，
            // 找不到对应曲线的就是补出来的边 → 原始区域不闭合。
            double mtol = a.Value<double?>("tolerance") ?? 0.01;
            if (mtol <= 0) mtol = 0.01;

            var segs = CollectSegments(tr, doc);
            // 直线段之外的曲线（圆/弧/椭圆/样条）：端点匹配不到时用中点落在曲线上判定，
            // 否则纯圆这种「天然闭合」的区域会被误判成不闭合（实测坐实）。
            var curves = CollectNonLineCurves(tr, doc);
            var unmatched = CountUnmatchedEdges(found, segs, curves, mtol);
            if (unmatched > 0)
            {
                foreach (DBObject d0 in found) { try { d0.Dispose(); } catch { } }
                var bad = ErrObj("BOUNDARY_NOT_FOUND",
                    "区域不闭合：边界里有 " + unmatched + " 条边在图里找不到对应曲线（AutoCAD 自动补的）",
                    "用 find_gaps 查缺口把区域补闭合，再试。本次没有写入任何实体。");
                ApplyOutcome(bad, "not_applied");
                return bad;
            }

            var types = new JArray();
            var handles = new JArray();

            if (!write)
            {
                foreach (DBObject o in found)
                {
                    var e = o as Entity;
                    if (e != null) types.Add(Dxf.TypeName(e));
                    try { o.Dispose(); } catch { }
                }

                return new JObject
                {
                    ["found"] = found.Count,
                    ["types"] = types,
                    ["written"] = false,
                    ["note"] = "只读探测：报告找到几个边界实体，没有写入图纸。要落图传 write=true。"
                };
            }

            var db = doc.Database;
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            // 写到当前空间：在布局里追踪就写进布局，不强行塞进模型空间
            var ms = (BlockTableRecord)tr.GetObject(db.CurrentSpaceId, OpenMode.ForWrite);

            foreach (DBObject o in found)
            {
                var e = o as Entity;
                if (e == null) continue;

                try
                {
                    if (layer.Length > 0 && !string.Equals(e.Layer, layer, StringComparison.OrdinalIgnoreCase))
                    {
                        var lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
                        if (!lt.Has(layer))
                        {
                            var ltr = new LayerTableRecord { Name = layer };
                            lt.UpgradeOpen();
                            lt.Add(ltr);
                            tr.AddNewlyCreatedDBObject(ltr, true);
                        }
                        e.Layer = layer;
                    }

                    ms.AppendEntity(e);
                    tr.AddNewlyCreatedDBObject(e, true);
                    types.Add(Dxf.TypeName(e));
                    handles.Add(e.Handle.ToString());
                }
                catch
                {
                    try { e.Dispose(); } catch { }
                }
            }

            return new JObject
            {
                ["found"] = found.Count,
                ["types"] = types,
                ["handles"] = handles,
                ["written"] = handles.Count > 0,
                ["note"] = "已把边界写入模型空间。"
            };
        }

        private sealed class Seg
        {
            public double AX, AY, BX, BY;
        }

        /// <summary>图上所有直线段（Line + LWPolyline 的每一段）。</summary>
        private List<Seg> CollectSegments(Transaction tr, Document doc)
        {
            var list = new List<Seg>();
            foreach (var e in AllEntities(tr, doc))
            {
                var line = e as Line;
                if (line != null)
                {
                    list.Add(new Seg
                    {
                        AX = line.StartPoint.X, AY = line.StartPoint.Y,
                        BX = line.EndPoint.X, BY = line.EndPoint.Y
                    });
                    continue;
                }

                var pl = e as Polyline;
                if (pl != null)
                {
                    try
                    {
                        int n = pl.NumberOfVertices;
                        for (int i = 0; i < n; i++)
                        {
                            var p1 = pl.GetPoint2dAt(i);
                            var p2 = pl.GetPoint2dAt((i + 1) % n);
                            list.Add(new Seg { AX = p1.X, AY = p1.Y, BX = p2.X, BY = p2.Y });
                        }
                    }
                    catch { }
                }
            }
            return list;
        }

        /// <summary>返回边界里有多少条边在图上找不到对应曲线段（正反两个方向都试）。</summary>
        private static int CountUnmatchedEdges(DBObjectCollection found, List<Seg> segs,
                                               List<Curve> curves, double tol)
        {
            int bad = 0;

            foreach (DBObject o in found)
            {
                var pl = o as Polyline;
                if (pl == null) continue;

                int n;
                try { n = pl.NumberOfVertices; } catch { continue; }
                if (n < 2) continue;

                for (int i = 0; i < n; i++)
                {
                    Point2d a, b;
                    try
                    {
                        a = pl.GetPoint2dAt(i);
                        b = pl.GetPoint2dAt((i + 1) % n);
                    }
                    catch { continue; }

                    bool ok = false;
                    foreach (var s in segs)
                    {
                        if ((Dist(a.X, a.Y, s.AX, s.AY) <= tol && Dist(b.X, b.Y, s.BX, s.BY) <= tol)
                         || (Dist(a.X, a.Y, s.BX, s.BY) <= tol && Dist(b.X, b.Y, s.AX, s.AY) <= tol))
                        {
                            ok = true;
                            break;
                        }
                    }
                    // 端点没对上，可能是圆弧段：看这条边的中点是否落在某条已有曲线上
                    if (!ok) ok = BothEndsOnCurves(a, b, curves, tol);
                    if (!ok) bad++;
                }
            }
            return bad;
        }

        /// <summary>图上除直线/多段线之外的曲线（圆、弧、椭圆、样条）。</summary>
        private List<Curve> CollectNonLineCurves(Transaction tr, Document doc)
        {
            var list = new List<Curve>();
            foreach (var e in AllEntities(tr, doc))
            {
                var c = e as Curve;
                if (c == null) continue;
                if (c is Line || c is Polyline) continue;   // 这两类已由 CollectSegments 覆盖
                list.Add(c);
            }
            return list;
        }

        /// <summary>
        /// 边的两个端点是否都落在同一条曲线上（容差内）。
        /// 不能判中点：TraceBoundary 返回的圆是多段线近似，弦的中点比圆弧更靠内，
        /// 误差约 R·θ²/8（100 段、R=100 时约 0.049，远大于 0.01 容差）。
        /// 离散化的顶点是精确落在原曲线上的，所以判端点。
        /// </summary>
        private static bool BothEndsOnCurves(Point2d a, Point2d b, List<Curve> curves, double tol)
        {
            if (curves == null || curves.Count == 0) return false;

            var pa = new Point3d(a.X, a.Y, 0);
            var pb = new Point3d(b.X, b.Y, 0);
            foreach (var c in curves)
            {
                try
                {
                    var ca = c.GetClosestPointTo(pa, false);
                    if (ca.DistanceTo(pa) > tol) continue;
                    var cb = c.GetClosestPointTo(pb, false);
                    if (cb.DistanceTo(pb) <= tol) return true;
                }
                catch { }
            }
            return false;
        }

        private static double Dist(double x1, double y1, double x2, double y2)
        {
            var dx = x1 - x2;
            var dy = y1 - y2;
            return Math.Sqrt(dx * dx + dy * dy);
        }

    }
}
