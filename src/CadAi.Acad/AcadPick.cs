using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Newtonsoft.Json.Linq;

namespace CadAi.Acad
{
    /// <summary>
    /// 反向通道：算不出来的位置，让用户在图上给。
    ///
    /// compute_points 能算出"几何上某个点在哪"，但算不出"我以为的那个位置"——
    /// 比如"这一片要单独编号""把这几块挑出来""从这里到这里"。
    /// 这类判断只有画图的人知道，硬猜一定错。
    ///
    /// 所以这里直接调 Editor.GetPoint / GetSelection / GetCorner，
    /// 在 CAD 里弹出一个拾取提示，等用户操作完把结果拿回来。
    ///
    /// 三个注意点：
    ///   1. 这三个 API 是**阻塞**的，会一直等到用户点、框或按 ESC。
    ///      所以必须在**事务外**调用（Execute 里的提前返回分支），
    ///      绝不能在持有事务时挂在这儿等——事务会一直开着，后续读实体全是旧状态。
    ///   2. GetPoint 返回的是 **UCS** 坐标。而数据库里存的是 WCS。
    ///      所以两个都给：point_ucs 直接喂回给命令（同一 UCS 解析，位置对得上），
    ///      point_wcs 给 draw_entities 或 compute_points（它们按世界坐标干活）。
    ///   3. 用户按 ESC 会抛 Autodesk.AutoCAD.Runtime.Exception。
    ///      这不是错误，是"他不想给"，要如实告诉模型，别让它重试同一个问题。
    /// </summary>
    internal sealed partial class AcadToolHost
    {
        private const string PickCancelHint =
            "用户在 CAD 里取消了（按 ESC 或空回车）。不要原样重试同一个提示——"
            + "先问他是不是不想给了，或者换个方式：给个大概位置、给个对象 handle、或者截图说明。";

        internal JObject Pick(Document doc, JObject a)
        {
            var ed = doc.Editor;
            var kind = (a["kind"] ?? "point").ToString().Trim().ToLowerInvariant();
            var prompt = (a["prompt"] ?? "").ToString().Trim();
            if (prompt.Length == 0) prompt = "请在图上点取位置";

            try
            {
                switch (kind)
                {
                    case "point":
                    case "points":
                        return PickPoints(ed, a, prompt);
                    case "selection":
                        return PickSelection(ed, prompt, a);
                    case "window":
                        return PickWindow(ed, prompt, a);
                    default:
                        return ErrObj("BAD_KIND", "kind 只能是 point / selection / window，收到的是「" + kind + "」",
                            "point=让用户点一个或多个点；selection=让用户点选或框选对象；window=让用户拉一个矩形范围。");
                }
            }
            catch (Autodesk.AutoCAD.Runtime.Exception ex)
            {
                if (ex.ErrorStatus == Autodesk.AutoCAD.Runtime.ErrorStatus.UserBreak)
                    return new JObject { ["cancelled"] = true, ["reason"] = PickCancelHint };
                return ErrObj("PICK_FAILED", "拾取时 AutoCAD 报错：" + ex.ErrorStatus, ex.Message);
            }
            catch (System.Exception ex)
            {
                return ErrObj("PICK_FAILED", "拾取失败：" + ex.Message,
                    "若 CAD 正忙（命令未结束、有模态框），先让用户回到命令行状态再试。");
            }
        }

        // ---------- 让用户点一个或多个点 ----------
        private JObject PickPoints(Editor ed, JObject a, string prompt)
        {
            var count = a["count"] != null ? a["count"].Value<int>() : 1;
            if (count < 1) count = 1;
            if (count > 50) count = 50;

            var ucsPts = new JArray();
            var wcsPts = new JArray();
            var ucsArgs = new JArray();

            // UCS → WCS 的变换。AutoCAD 的 Editor.CurrentUserCoordinateSystem 就是这张矩阵。
            Matrix3d toWcs;
            try { toWcs = ed.CurrentUserCoordinateSystem; }
            catch { toWcs = Matrix3d.Identity; }

            for (var i = 0; i < count; i++)
            {
                var msg = count == 1
                    ? prompt
                    : prompt + "  （第 " + (i + 1) + "/" + count + " 点，回车结束）";

                var opt = new PromptPointOptions(msg);
                opt.AllowNone = i > 0;                 // 第一个点必须给，之后允许回车提前结束
                opt.AppendKeywordsToMessage = false;

                var pr = ed.GetPoint(opt);

                if (pr.Status == PromptStatus.Keyword)
                    return new JObject { ["kind"] = "keyword", ["keyword"] = pr.StringResult };

                if (pr.Status == PromptStatus.None) break;   // 回车结束
                if (pr.Status != PromptStatus.OK)
                    return new JObject { ["cancelled"] = true, ["reason"] = PickCancelHint };

                var pu = pr.Value;
                var pw = pu.TransformBy(toWcs);

                ucsPts.Add(new JArray(Math.Round(pu.X, 4), Math.Round(pu.Y, 4)));
                wcsPts.Add(new JArray(Math.Round(pw.X, 4), Math.Round(pw.Y, 4)));
                ucsArgs.Add(pu.X.ToString("0.####", CultureInfo.InvariantCulture)
                            + "," + pu.Y.ToString("0.####", CultureInfo.InvariantCulture));
            }

            if (ucsPts.Count == 0)
                return new JObject { ["cancelled"] = true, ["reason"] = PickCancelHint };

            var res = new JObject
            {
                ["kind"] = "point",
                ["count"] = ucsPts.Count,
                ["point_ucs"] = ucsPts,
                ["point_wcs"] = wcsPts,
                ["args_strings"] = ucsArgs
            };
            if (ucsPts.Count == 1)
            {
                res["point_ucs"] = ucsPts[0];
                res["point_wcs"] = wcsPts[0];
            }
            res["next"] = "point_ucs / args_strings 可直接当命令行输入（同一 UCS 解析，位置严格对得上）；"
                        + "point_wcs 给 draw_entities 或 compute_points（它们按世界坐标）。"
                        + "用户点得准不准取决于他当时的 OSNAP 设置，需要精确贴点时让他开着端点/交点捕捉再点。";
            return res;
        }

        // ---------- 让用户点选或框选对象 ----------
        private JObject PickSelection(Editor ed, string prompt, JObject a)
        {
            var allowEmpty = a["allow_empty"] != null && a["allow_empty"].Value<bool>();
            var opt = new PromptSelectionOptions
            {
                MessageForAdding = prompt,
                AllowDuplicates = false,
                RejectObjectsOnLockedLayers = true
            };

            var psr = ed.GetSelection(opt);

            if (psr.Status == PromptStatus.Error)          // 空回车
            {
                if (allowEmpty) return new JObject { ["kind"] = "selection", ["count"] = 0 };
                return new JObject { ["cancelled"] = true, ["reason"] = "用户没选任何对象就回车了。" + PickCancelHint };
            }
            if (psr.Status != PromptStatus.OK)
                return new JObject { ["cancelled"] = true, ["reason"] = PickCancelHint };

            var ids = psr.Value.GetObjectIds();
            var handles = new JArray();
            var byType = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            var doc = ed.Document;
            using (var tr = doc.Database.TransactionManager.StartTransaction())
            {
                foreach (var id in ids)
                {
                    var ent = tr.GetObject(id, OpenMode.ForRead, false) as Entity;
                    if (ent == null) continue;
                    handles.Add(ent.Handle.ToString());
                    var tn = ent.GetType().Name;
                    byType[tn] = byType.TryGetValue(tn, out var c) ? c + 1 : 1;
                }
            }

            var res = new JObject
            {
                ["kind"] = "selection",
                ["count"] = handles.Count,
                ["handles"] = handles
            };
            var t = new JObject();
            foreach (var kv in byType.OrderByDescending(k => k.Value)) t[kv.Key] = kv.Value;
            res["by_type"] = t;
            res["next"] = "handles 可以直接给 query_entity / transform_entities。"
                        + "数量和类型分布先跟用户核一遍——用户框选常会多选（框到隔壁房间的墙、框到图框线），"
                        + "by_type 里出现意料之外的类型就值得问一句。";
            return res;
        }

        // ---------- 让用户拉一个矩形范围 ----------
        private JObject PickWindow(Editor ed, string prompt, JObject a)
        {
            Matrix3d toWcs;
            try { toWcs = ed.CurrentUserCoordinateSystem; }
            catch { toWcs = Matrix3d.Identity; }

            var p1opt = new PromptPointOptions(prompt + "：第一个角点");
            var p1r = ed.GetPoint(p1opt);
            if (p1r.Status != PromptStatus.OK)
                return new JObject { ["cancelled"] = true, ["reason"] = PickCancelHint };

            // GetCorner 自带橡皮筋矩形预览，这就是"框出来"的手感
            var p2r = ed.GetCorner(prompt + "：对角点", p1r.Value);
            if (p2r.Status != PromptStatus.OK)
                return new JObject { ["cancelled"] = true, ["reason"] = PickCancelHint };

            var p1 = p1r.Value;
            var p2 = p2r.Value;

            var minX = Math.Min(p1.X, p2.X);
            var maxX = Math.Max(p1.X, p2.X);
            var minY = Math.Min(p1.Y, p2.Y);
            var maxY = Math.Max(p1.Y, p2.Y);

            // 顺手把交叉窗口内的对象也捞出来，省一轮往返
            var handles = new JArray();
            try
            {
                var psr = ed.SelectCrossingWindow(new Point3d(minX, minY, 0), new Point3d(maxX, maxY, 0));
                if (psr.Status == PromptStatus.OK)
                {
                    var doc = ed.Document;
                    using (var tr = doc.Database.TransactionManager.StartTransaction())
                    {
                        foreach (var id in psr.Value.GetObjectIds())
                        {
                            var ent = tr.GetObject(id, OpenMode.ForRead, false) as Entity;
                            if (ent != null) handles.Add(ent.Handle.ToString());
                        }
                    }
                }
            }
            catch
            {
                // 框内没对象或选择失败都不影响返回范围本身
            }

            var c1 = p1.TransformBy(toWcs);
            var c2 = p2.TransformBy(toWcs);

            var res = new JObject
            {
                ["kind"] = "window",
                ["corner1_ucs"] = new JArray(Math.Round(p1.X, 4), Math.Round(p1.Y, 4)),
                ["corner2_ucs"] = new JArray(Math.Round(p2.X, 4), Math.Round(p2.Y, 4)),
                ["extents_wcs"] = new JObject
                {
                    ["min"] = new JArray(Math.Round(Math.Min(c1.X, c2.X), 4), Math.Round(Math.Min(c1.Y, c2.Y), 4)),
                    ["max"] = new JArray(Math.Round(Math.Max(c1.X, c2.X), 4), Math.Round(Math.Max(c1.Y, c2.Y), 4)),
                    ["width"] = Math.Round(Math.Abs(c2.X - c1.X), 4),
                    ["height"] = Math.Round(Math.Abs(c2.Y - c1.Y), 4)
                },
                ["handles_inside"] = handles,
                ["count_inside"] = handles.Count
            };
            res["next"] = "extents_wcs 可以给 zoom_to 的 extents、或作为 draw_entities 的作图区域；"
                        + "handles_inside 是交叉窗口（框到就算）命中的对象，框选边缘会带上半个对象，"
                        + "要严格包含就用 find_entities 按范围再筛一次。";
            return res;
        }
    }
}
