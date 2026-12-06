using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Newtonsoft.Json.Linq;

namespace CadAi.Acad
{
    /// <summary>
    /// 拓扑检查（find_gaps）：找悬空端点和近失端点。
    ///
    /// 只查 Line / LWPolyline / Polyline 的端点。用网格分桶做邻近查询——
    /// 大图端点可能几万个，全图两两比对是 O(n²)，跑不动。
    ///
    /// **误报治理是能不能用的关键**：图框线、标注引线、T 接端点天生就是「悬空」的，
    /// 不配合 exclude_layers 排除图层，结果没法看。这不是可选项。
    /// </summary>
    internal sealed partial class AcadToolHost
    {
        private sealed class Ep
        {
            public double X, Y;
            public string Handle, Type;
        }

        private JObject FindGaps(Transaction tr, Document doc, JObject a)
        {
            double tol = a.Value<double?>("tolerance") ?? 1.0;
            if (tol <= 0) tol = 1.0;

            int maxResults = a.Value<int?>("max_results") ?? 200;
            if (maxResults < 1) maxResults = 200;
            if (maxResults > 2000) maxResults = 2000;

            var include = StrSet(a["include_layers"]);
            var exclude = StrSet(a["exclude_layers"]);

            var eps = new List<Ep>();
            int scanned = 0;

            foreach (var e in AllEntities(tr, doc))
            {
                var layer = e.Layer ?? "";
                if (include != null && !include.Contains(layer)) continue;
                if (exclude != null && exclude.Contains(layer)) continue;

                string h;
                try { h = e.Handle.ToString(); } catch { h = ""; }

                var line = e as Line;
                if (line != null)
                {
                    scanned++;
                    AddEp(eps, line.StartPoint, h, "LINE");
                    AddEp(eps, line.EndPoint, h, "LINE");
                    continue;
                }

                // .NET 里 LWPolyline 的类名就是 Polyline
                var lw = e as Polyline;
                if (lw != null)
                {
                    scanned++;
                    try
                    {
                        for (int i = 0; i < lw.NumberOfVertices; i++)
                        {
                            var p = lw.GetPoint2dAt(i);
                            eps.Add(new Ep { X = p.X, Y = p.Y, Handle = h, Type = "LWPOLYLINE" });
                        }
                    }
                    catch { }
                    continue;
                }

                var p2 = e as Polyline2d;
                if (p2 != null)
                {
                    scanned++;
                    try
                    {
                        foreach (ObjectId vid in p2)
                        {
                            var v = tr.GetObject(vid, OpenMode.ForRead, false) as Vertex2d;
                            if (v == null) continue;
                            eps.Add(new Ep { X = v.Position.X, Y = v.Position.Y, Handle = h, Type = "POLYLINE" });
                        }
                    }
                    catch { }
                }
            }

            // 网格分桶：格边长 = 容差 × 3，查 3×3 邻格就一定覆盖容差内的所有点
            double cell = tol * 3.0;
            var grid = new Dictionary<long, List<int>>();
            for (int i = 0; i < eps.Count; i++)
            {
                var k = Pack((int)Math.Floor(eps[i].X / cell), (int)Math.Floor(eps[i].Y / cell));
                List<int> b;
                if (!grid.TryGetValue(k, out b)) { b = new List<int>(); grid[k] = b; }
                b.Add(i);
            }

            var dangling = new JArray();
            var near = new JArray();
            int nDangling = 0, nNear = 0;
            bool truncated = false;
            var seenPair = new HashSet<long>();

            for (int i = 0; i < eps.Count; i++)
            {
                var p = eps[i];
                int cx = (int)Math.Floor(p.X / cell), cy = (int)Math.Floor(p.Y / cell);
                bool any = false;

                for (int dx = -1; dx <= 1; dx++)
                {
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        List<int> b;
                        if (!grid.TryGetValue(Pack(cx + dx, cy + dy), out b)) continue;

                        foreach (var j in b)
                        {
                            if (j == i) continue;
                            var q = eps[j];
                            // 同一实体的两个端点（短线）不能互为邻居：
                            // 否则 0.5 长的线在容差 1 下会自己跟自己「接上」，两端都不算悬空
                            if (string.Equals(p.Handle, q.Handle, StringComparison.OrdinalIgnoreCase)) continue;
                            var ddx = p.X - q.X;
                            var ddy = p.Y - q.Y;
                            var d = Math.Sqrt(ddx * ddx + ddy * ddy);
                            if (d > tol) continue;

                            any = true;
                            if (d <= 1e-9) continue;   // 完全重合：闭合多段线首尾、共点，不算近失

                            if (!seenPair.Add(PairKey(i, j))) continue;
                            nNear++;
                            if (near.Count < maxResults)
                            {
                                near.Add(new JObject
                                {
                                    ["distance"] = Math.Round(d, 6),
                                    ["a"] = p.Handle,
                                    ["b"] = q.Handle,
                                    ["point_a"] = new JArray(Math.Round(p.X, 4), Math.Round(p.Y, 4)),
                                    ["point_b"] = new JArray(Math.Round(q.X, 4), Math.Round(q.Y, 4))
                                });
                            }
                            else truncated = true;
                        }
                    }
                }

                if (any) continue;

                nDangling++;
                if (dangling.Count < maxResults)
                {
                    dangling.Add(new JObject
                    {
                        ["handle"] = p.Handle,
                        ["type"] = p.Type,
                        ["point"] = new JArray(Math.Round(p.X, 4), Math.Round(p.Y, 4))
                    });
                }
                else truncated = true;
            }

            return new JObject
            {
                ["tolerance"] = tol,
                ["dangling"] = dangling,
                ["near_misses"] = near,
                ["counts"] = new JObject { ["dangling"] = nDangling, ["near_misses"] = nNear },
                ["scanned"] = new JObject { ["entities"] = scanned, ["endpoints"] = eps.Count },
                ["truncated"] = truncated,
                ["note"] = "只查 Line / LWPolyline / Polyline 的端点。图框线、标注引线、T 接会大量命中，"
                    + "必须用 exclude_layers 排除这些图层，否则结果没法看。不检测「交叉不打断」。"
            };
        }

        private static void AddEp(List<Ep> list, Point3d p, string h, string type)
        {
            list.Add(new Ep { X = p.X, Y = p.Y, Handle = h, Type = type });
        }

        private static long Pack(int x, int y)
        {
            return ((long)x << 32) ^ (uint)y;
        }

        private static long PairKey(int i, int j)
        {
            int lo = Math.Min(i, j), hi = Math.Max(i, j);
            return ((long)lo << 32) | (uint)hi;
        }

        private static HashSet<string> StrSet(JToken t)
        {
            var arr = t as JArray;
            if (arr == null || arr.Count == 0) return null;

            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var x in arr)
            {
                var s = (x ?? "").ToString().Trim();
                if (s.Length > 0) set.Add(s);
            }
            return set.Count > 0 ? set : null;
        }
    }
}
