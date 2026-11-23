using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Newtonsoft.Json.Linq;

namespace CadAi.Acad
{
    /// <summary>
    /// 点位解析：把"哪里"变成一串精确坐标。
    ///
    /// 起因：CAD 原生命令里有大量 getpoint 提示——画墙要起点、圈面积要点、
    /// 布门窗要给插入点、打断要两点。这些提示看着非鼠标不可，其实 AutoCAD 命令行
    /// 本来就能吃 "x,y"（绝对）和 "@dx,dy"（相对），所以点根本不必来自鼠标，
    /// 只要"那个位置"能被算出来。
    ///
    /// 能算的：两组线求交（轴网）、对象几何上的端点/中点/圆心/顶点/插入点/包围盒、
    /// 两点等分、整体平移。算不出来的（该不该算阳台、标注放哪侧、这个房间怎么分）
    /// 属于设计意图，必须问人。
    ///
    /// 输出两种形态：
    ///   points         [[x,y],...]        给 draw_entities / annotate_coordinate
    ///   args_strings   ["x,y",...]        直接当命令行输入
    /// 顺带把 "@dx,dy" 的差值也算好放在 deltas 里，省得模型自己做减法和拼字符串。
    /// </summary>
    internal sealed partial class AcadToolHost
    {
        private JObject ComputePoints(Transaction tr, Document doc, JObject a)
        {
            var db = doc.Database;
            var pts = new List<Point3d>();
            string source = null;

            // ---------- 1. 直接给坐标 ----------
            var raw = a["points"] as JArray;
            if (raw != null && raw.Count > 0)
            {
                source = "points";
                foreach (var it in raw)
                {
                    var p = ParsePoint(it);
                    if (!p.HasValue)
                        return ErrObj("BAD_POINT", "points 里有无法解析的项：" + it.ToString(Newtonsoft.Json.Formatting.None),
                            "每项要么是 [x, y]，要么是 {\"x\":..,\"y\":..}。");
                    pts.Add(p.Value);
                }
            }

            // ---------- 2. 从对象几何取点 ----------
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
                    foreach (var k in kinds) pts.AddRange(PointsOf(ent, k));
                }
                if (pts.Count == 0)
                    return ErrObj("NO_POINT", "给了 handle 但按 point_kinds 一个点都没取到",
                        "point_kinds 可选 start / end / mid / center / vertex / insert / bbox_center / bbox_corner。"
                        + (bad.Count > 0 ? "另外这些 handle 不存在：" + bad.ToString(Newtonsoft.Json.Formatting.None) : ""));
            }

            // ---------- 3. 两组线求交（轴网） ----------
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
                        "grid_a/grid_b 支持 {\"layer\":\"图层名\"} 或 {\"handles\":[...]}。");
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
                        "可能两组线本来不相交，或其中一组不是直线段（圆、弧不参与求交）。");
            }

            // ---------- 4. 两点等分 ----------
            var bt = a["between"] as JObject;
            if (source == null && bt != null)
            {
                source = "between";
                var pf = ParsePoint(bt["from"]);
                var pt2 = ParsePoint(bt["to"]);
                if (!pf.HasValue || !pt2.HasValue)
                    return ErrObj("BAD_POINT", "between 需要 from 和 to 两个点",
                        "例如 {\"between\":{\"from\":[0,0],\"to\":[10000,0],\"divide\":5}}。");

                var div = bt["divide"] != null ? bt["divide"].Value<int>() : 1;
                if (div < 1) div = 1;
                if (div > 500) div = 500;
                var incEnds = bt["include_ends"] == null || bt["include_ends"].Value<bool>();

                for (var i = 0; i <= div; i++)
                {
                    if (!incEnds && (i == 0 || i == div)) continue;
                    var ratio = (double)i / div;
                    pts.Add(new Point3d(pf.Value.X + (pt2.Value.X - pf.Value.X) * ratio,
                                        pf.Value.Y + (pt2.Value.Y - pf.Value.Y) * ratio, 0));
                }
            }

            if (source == null)
                return ErrObj("NO_SOURCE", "没有给点位来源",
                    "四选一：points（坐标数组）／handles+point_kinds（从对象几何取点）／"
                    + "grid_a+grid_b（两组线求交，如轴网交点）／between（两点等分）。");

            // ---------- 5. 整体平移 ----------
            var off = a["offset"] as JArray;
            if (off != null && off.Count >= 2)
            {
                var dx = off[0].Value<double>();
                var dy = off[1].Value<double>();
                for (var i = 0; i < pts.Count; i++)
                    pts[i] = new Point3d(pts[i].X + dx, pts[i].Y + dy, pts[i].Z);
            }

            // ---------- 6. 排序与截断 ----------
            var sort = (a["sort"] ?? "none").ToString().Trim().ToLowerInvariant();
            pts = OrderPoints(pts, sort);

            var max = a["max"] != null ? a["max"].Value<int>() : 500;
            if (max < 1) max = 1;
            if (max > 5000) max = 5000;
            var truncated = false;
            if (pts.Count > max) { pts = pts.Take(max).ToList(); truncated = true; }

            // ---------- 7. 输出 ----------
            var prec = a["precision"] != null ? a["precision"].Value<int>() : 4;
            if (prec < 0) prec = 0;
            if (prec > 8) prec = 8;
            var f = "F" + prec.ToString(CultureInfo.InvariantCulture);
            // wcs=true 时给坐标加 "*" 前缀。AutoCAD 的点输入里 "*x,y" 强制按世界坐标解释，
            // 否则命令行会按当前 UCS 解析——图纸设过非世界 UCS 时，直接发 "x,y" 会整体偏移。
            var forceWcs = a["wcs"] != null && a["wcs"].Value<bool>();
            var wcsPrefix = forceWcs ? "*" : "";

            var arr = new JArray();
            var args = new JArray();
            var deltas = new JArray();

            Point3d? prev = null;
            foreach (var p in pts)
            {
                var xs = p.X.ToString(f, CultureInfo.InvariantCulture);
                var ys = p.Y.ToString(f, CultureInfo.InvariantCulture);
                arr.Add(new JArray(Math.Round(p.X, prec), Math.Round(p.Y, prec)));
                args.Add(wcsPrefix + xs + "," + ys);
                if (prev.HasValue)
                {
                    var dxs = (p.X - prev.Value.X).ToString(f, CultureInfo.InvariantCulture);
                    var dys = (p.Y - prev.Value.Y).ToString(f, CultureInfo.InvariantCulture);
                    deltas.Add("@" + dxs + "," + dys);
                }
                prev = p;
            }

            var res = new JObject
            {
                ["count"] = pts.Count,
                ["source"] = source,
                ["points"] = arr,
                ["args_strings"] = args
            };
            if (deltas.Count > 0) res["deltas"] = deltas;
            if (truncated) res["truncated"] = true;
            res["next"] = (forceWcs
                           ? "args_strings 带 * 前缀，按世界坐标解释，不受图纸 UCS 影响；"
                           : "args_strings 是绝对坐标，可直接当命令行输入用；图纸若设了非世界 UCS，"
                             + "这些数会按 UCS 解析而整体偏移——那种图纸改用 wcs=true 重算一次；")
                        + "要从上一点连下去就用 deltas 里的 @dx,dy。"
                        + "坐标都是 WCS，与 UCS 无关——如果图纸设了 UCS，先用 UCS 世界坐标核对一次。";
            return res;
        }
    }
}
