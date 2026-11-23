using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using CadAi.Core;
using Newtonsoft.Json.Linq;

namespace CadAi.Acad
{
    /// <summary>
    /// 布局 / 视口读取。模型空间里看不到"出图是怎么摆的"，一切视口参数都在布局里，
    /// 所以单独开一组只读工具，把 Layout + Viewport 的真实数值原样吐出来。
    /// </summary>
    internal sealed partial class AcadToolHost
    {
        // ---------- get_layouts ----------

        private JObject GetLayoutsTool(Transaction tr, Document doc, JObject a)
        {
            var db = doc.Database;
            string onlyName = (a["layout"] == null || a["layout"].Type == JTokenType.Null)
                ? null : a["layout"].ToString();
            bool withViewports = a["include_viewports"] == null || a["include_viewports"].Type == JTokenType.Null
                ? true : a["include_viewports"].Value<bool>();
            bool skipEmpty = a["skip_empty"] != null && a["skip_empty"].Type != JTokenType.Null
                && a["skip_empty"].Value<bool>();

            if (db.LayoutDictionaryId.IsNull)
                return ErrObj("NO_LAYOUTS", "图纸里没有布局字典。", "新建一张图或检查图纸是否损坏。");

            var dict = (DBDictionary)tr.GetObject(db.LayoutDictionaryId, OpenMode.ForRead);
            var arr = new JArray();
            int matched = 0;

            foreach (DBDictionaryEntry entry in dict)
            {
                var layout = tr.GetObject(entry.Value, OpenMode.ForRead, false) as Layout;
                if (layout == null) continue;

                string name = layout.LayoutName ?? entry.Key;
                if (onlyName != null && !string.Equals(name, onlyName, StringComparison.OrdinalIgnoreCase))
                    continue;

                var item = new JObject();
                item["name"] = name;
                item["tab_order"] = layout.TabOrder;
                item["is_model"] = layout.ModelType;

                // 纸面：自定义尺寸只有 UseStandardSheetSize=false 时才有意义
                var paper = new JObject();
                paper["media"] = SafeStr(() => layout.CanonicalMediaName);
                paper["units"] = SafeStr(() => layout.PlotPaperUnits.ToString());
                paper["rotation"] = SafeStr(() => layout.PlotRotation.ToString());
                var ps = SafePaperSize(layout);
                if (ps != null)
                {
                    paper["width"] = Math.Round(ps.Value.X, 3);
                    paper["height"] = Math.Round(ps.Value.Y, 3);
                }
                item["paper"] = paper;

                // 布局里的实体：分类型计数，视口另列
                var byType = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                var vps = new List<Viewport>();
                int total = 0;

                if (!layout.BlockTableRecordId.IsNull)
                {
                    var btr = (BlockTableRecord)tr.GetObject(layout.BlockTableRecordId, OpenMode.ForRead);
                    foreach (ObjectId id in btr)
                    {
                        if (id.IsErased) continue;
                        Entity ent;
                        try { ent = tr.GetObject(id, OpenMode.ForRead, false) as Entity; }
                        catch { continue; }
                        if (ent == null) continue;
                        total++;
                        var t = Dxf.TypeName(ent);
                        byType[t] = (byType.ContainsKey(t) ? byType[t] : 0) + 1;
                        var vp = ent as Viewport;
                        if (vp != null) vps.Add(vp);
                    }
                }

                item["entity_count"] = total;
                var typeObj = new JObject();
                foreach (var kv in byType.OrderByDescending(k => k.Value))
                    typeObj[kv.Key] = kv.Value;
                item["entity_types"] = typeObj;

                // Number == 1 的那个是"图纸空间本身"，不是用户建的浮动视口
                int realVp = vps.Count(v => SafeInt(() => v.Number) != 1);
                item["viewport_count"] = realVp;

                if (withViewports)
                {
                    var vpArr = new JArray();
                    foreach (var vp in vps.OrderBy(v => SafeInt(() => v.Number)))
                        vpArr.Add(DescribeViewport(vp));
                    item["viewports"] = vpArr;
                }

                if (skipEmpty && realVp == 0) continue;

                arr.Add(item);
                matched++;
            }

            if (matched == 0)
            {
                if (onlyName != null)
                    return ErrObj("LAYOUT_NOT_FOUND", "没有名为 " + onlyName + " 的布局。",
                        "先 get_layouts 不带参数，看全部布局名。",
                        new JObject
                        {
                            ["available"] = new JArray(dict.Cast<DBDictionaryEntry>().Select(e => e.Key).ToArray())
                        });
                return ErrObj("LAYOUT_NO", "图纸里读不到任何布局。",
                    "确认图纸已打开；若只有 Model，说明还没建布局。");
            }

            var res = new JObject();
            res["ok"] = true;
            res["layout_count"] = matched;
            res["layouts"] = arr;
            res["summary"] = BuildLayoutSummary(arr);
            return res;
        }

        /// <summary>单个视口的全量参数。几何是图纸坐标，View* 是模型坐标，别混。</summary>
        private JObject DescribeViewport(Viewport vp)
        {
            var o = new JObject();
            o["handle"] = SafeStr(() => vp.Handle.ToString());
            o["number"] = SafeInt(() => vp.Number);
            o["is_paperspace"] = SafeInt(() => vp.Number) == 1;

            var c = SafePoint3d(() => vp.CenterPoint);
            if (c != null) o["center"] = new JArray(Math.Round(c.Value.X, 4), Math.Round(c.Value.Y, 4));
            o["width"] = Math.Round(SafeDouble(() => vp.Width), 4);
            o["height"] = Math.Round(SafeDouble(() => vp.Height), 4);
            o["custom_scale"] = Math.Round(SafeDouble(() => vp.CustomScale), 8);
            o["twist_deg"] = Math.Round(SafeDouble(() => vp.TwistAngle) * 180.0 / Math.PI, 4);
            o["view_height"] = Math.Round(SafeDouble(() => vp.ViewHeight), 4);
            o["locked"] = SafeBool(() => vp.Locked);
            o["on"] = SafeBool(() => vp.On);

            var vc = SafePoint2d(() => vp.ViewCenter);
            if (vc != null) o["view_center"] = new JArray(Math.Round(vc.Value.X, 4), Math.Round(vc.Value.Y, 4));

            var vt = SafePoint3d(() => vp.ViewTarget);
            if (vt != null)
                o["view_target"] = new JArray(Math.Round(vt.Value.X, 4), Math.Round(vt.Value.Y, 4),
                                              Math.Round(vt.Value.Z, 4));

            var vd = SafeVector3d(() => vp.ViewDirection);
            if (vd != null)
                o["view_direction"] = new JArray(Math.Round(vd.Value.X, 4), Math.Round(vd.Value.Y, 4),
                                                 Math.Round(vd.Value.Z, 4));
            return o;
        }

        private static string BuildLayoutSummary(JArray layouts)
        {
            if (layouts.Count == 0) return "没有布局。";
            var parts = new List<string>();
            foreach (var t in layouts)
            {
                var ps = t["paper"];
                string sz = (ps != null && ps["width"] != null)
                    ? (Math.Round(ps["width"].Value<double>(), 1) + "x" + Math.Round(ps["height"].Value<double>(), 1) + "mm")
                    : "纸面未知";
                parts.Add(t["name"] + "(" + sz + ", " + t["viewport_count"] + " 个视口)");
            }
            return string.Join("; ", parts);
        }

        // ---------- 容错读取：老图纸里这些属性偶尔会抛，不能让它把整个工具带崩 ----------

        private static string SafeStr(Func<object> f) { try { var v = f(); return v == null ? null : v.ToString(); } catch { return null; } }
        private static bool SafeBool(Func<bool> f) { try { return f(); } catch { return false; } }
        private static int SafeInt(Func<int> f) { try { return f(); } catch { return 0; } }
        private static double SafeDouble(Func<double> f) { try { return f(); } catch { return 0.0; } }
        private static Point2d? SafePoint2d(Func<Point2d> f) { try { return f(); } catch { return null; } }
        private static Point3d? SafePoint3d(Func<Point3d> f) { try { return f(); } catch { return null; } }
        private static Vector3d? SafeVector3d(Func<Vector3d> f) { try { return f(); } catch { return null; } }
        private static Point2d? SafePaperSize(Layout l)
        {
            try
            {
                var p = l.PlotPaperSize;
                if (p.X <= 0 || p.Y <= 0) return null;
                return new Point2d(p.X, p.Y);
            }
            catch { return null; }
        }
    }
}
