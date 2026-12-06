using System;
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

            // TraceBoundary 对「缺一条边」的开口区域也会返回一条开放曲线，
            // 但调用方要的是闭合区域。不闭合就整体失败，一条都不写。
            foreach (DBObject o in found)
            {
                var c = o as Curve;
                if (c != null && !c.Closed)
                {
                    foreach (DBObject d0 in found) { try { d0.Dispose(); } catch { } }
                    var bad = ErrObj("BOUNDARY_NOT_FOUND",
                        "区域不闭合：追踪结果里有开放曲线，不当作闭合边界",
                        "用 find_gaps 查缺口把区域补闭合，再试。本次没有写入任何实体。");
                    ApplyOutcome(bad, "not_applied");
                    return bad;
                }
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
            var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite);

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
    }
}
