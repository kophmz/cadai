using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using AcApp = Autodesk.AutoCAD.ApplicationServices.Application;

namespace CadAi.Acad
{
    /// <summary>
    /// 无头导出：把当前图纸的关键信息写成 JSON 文件。
    ///
    /// 为什么单独做：方案 3（accoreconsole 批处理）里没有 HTTP、没有 Idle 回调、
    /// 也没有 UI 线程，只有"跑脚本"这一条路。所以给一个能在命令上下文里直接把
    /// 结果落盘的命令，批处理侧只负责起进程、读 JSON、汇总。
    ///
    /// 输出：与图纸同目录的 &lt;dwg 文件名&gt;.cadai.json
    /// </summary>
    internal static class AcadExport
    {
        /// <summary>导出当前图纸概览，返回写入的文件路径（失败返回 null）。</summary>
        public static string ExportDrawing(Document doc, string outPath = null)
        {
            if (doc == null) return null;

            var db = doc.Database;
            var file = string.IsNullOrEmpty(db.Filename) ? "(未保存)" : db.Filename;

            if (string.IsNullOrEmpty(outPath))
            {
                // 批量只读体检时不要让产物散落在图纸目录里：
                // 设了 CADAI_EXPORT_DIR 就把 json 统一写到那里。
                var dir = Environment.GetEnvironmentVariable("CADAI_EXPORT_DIR");
                if (!string.IsNullOrWhiteSpace(dir) && !string.IsNullOrEmpty(db.Filename))
                {
                    try
                    {
                        Directory.CreateDirectory(dir);
                        outPath = Path.Combine(dir, Path.GetFileName(db.Filename) + ".cadai.json");
                    }
                    catch { outPath = null; }
                }
            }

            if (string.IsNullOrEmpty(outPath))
            {
                if (string.IsNullOrEmpty(db.Filename)) return null;
                outPath = db.Filename + ".cadai.json";
            }

            var byType = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var byLayer = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            // 图层 → (类型 → 数量)：回答"这个隐患图层上到底躺着什么"
            var layerTypes = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);
            var proxies = new JArray();
            int total = 0;
            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
            bool hasExtents = false;

            using (var tr = db.TransactionManager.StartTransaction())
            {
                var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);

                foreach (ObjectId id in ms)
                {
                    if (id.IsErased) continue;
                    var ent = tr.GetObject(id, OpenMode.ForRead, false) as Entity;
                    if (ent == null) continue;

                    total++;
                    var tn = ent.GetType().Name.ToUpperInvariant();
                    byType[tn] = byType.TryGetValue(tn, out var c1) ? c1 + 1 : 1;

                    var ln = string.IsNullOrEmpty(ent.Layer) ? "0" : ent.Layer;
                    byLayer[ln] = byLayer.TryGetValue(ln, out var c2) ? c2 + 1 : 1;

                    Dictionary<string, int> lt2;
                    if (!layerTypes.TryGetValue(ln, out lt2))
                    {
                        lt2 = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                        layerTypes[ln] = lt2;
                    }
                    lt2[tn] = lt2.TryGetValue(tn, out var c3) ? c3 + 1 : 1;

                    // 代理对象单独列清单：带 handle 才能回原软件里定位处理
                    if (tn == "PROXYENTITY" && proxies.Count < 3000)
                    {
                        proxies.Add(new JObject
                        {
                            ["handle"] = SafeHandle(ent),
                            ["layer"] = ln,
                            ["class"] = SafeDxfName(ent),
                            ["at"] = SafePoint(ent)
                        });
                    }

                    try
                    {
                        // Extents3d 是结构体，永不为 null；没有边界的实体直接抛异常，靠 catch 兜住
                        var ext = ent.GeometricExtents;
                        hasExtents = true;
                        if (ext.MinPoint.X < minX) minX = ext.MinPoint.X;
                        if (ext.MinPoint.Y < minY) minY = ext.MinPoint.Y;
                        if (ext.MaxPoint.X > maxX) maxX = ext.MaxPoint.X;
                        if (ext.MaxPoint.Y > maxY) maxY = ext.MaxPoint.Y;
                    }
                    catch { /* 某些实体没有边界 */ }
                }

                var layers = new JArray();
                var lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
                foreach (ObjectId lid in lt)
                {
                    var ltr = tr.GetObject(lid, OpenMode.ForRead) as LayerTableRecord;
                    if (ltr == null) continue;

                    JObject typeCounts = null;
                    Dictionary<string, int> counts;
                    if (layerTypes.TryGetValue(ltr.Name, out counts) && counts.Count > 0)
                    {
                        typeCounts = new JObject();
                        foreach (var kv in counts) typeCounts[kv.Key] = kv.Value;
                    }

                    layers.Add(new JObject
                    {
                        ["name"] = ltr.Name,
                        ["color"] = ltr.Color == null ? 7 : ltr.Color.ColorIndex,
                        ["on"] = ltr.IsOff == false,
                        ["frozen"] = ltr.IsFrozen,
                        ["locked"] = ltr.IsLocked,
                        ["entities"] = byLayer.TryGetValue(ltr.Name, out var n) ? n : 0,
                        ["types"] = typeCounts
                    });
                }

                var types = new JArray();
                foreach (var kv in byType)
                    types.Add(new JObject { ["type"] = kv.Key, ["count"] = kv.Value });

                // 命名块定义：排除 *Model_Space / *Paper_Space / *U 这类匿名块。
                // 不要用 Count()-2 —— 布局块数量随图纸变化，减 2 是错的。
                var namedBlocks = 0;
                foreach (ObjectId bid in bt)
                {
                    try
                    {
                        var br = tr.GetObject(bid, OpenMode.ForRead) as BlockTableRecord;
                        if (br != null && !br.Name.StartsWith("*", StringComparison.Ordinal)) namedBlocks++;
                    }
                    catch { }
                }

                var result = new JObject
                {
                    ["file"] = file,
                    ["units"] = db.Insunits.ToString(),
                    ["modelspace_total"] = total,
                    ["by_type"] = types,
                    ["layers"] = layers,
                    ["proxy_entities"] = proxies,
                    ["proxy_total"] = byType.TryGetValue("PROXYENTITY", out var pn) ? pn : 0,
                    ["block_definitions"] = namedBlocks,
                    ["layout_count"] = db.LayoutDictionaryId.IsNull ? 0 : CountLayouts(tr, db),
                    ["extents"] = hasExtents
                        ? new JObject
                        {
                            ["min"] = new JArray(Math.Round(minX, 4), Math.Round(minY, 4)),
                            ["max"] = new JArray(Math.Round(maxX, 4), Math.Round(maxY, 4))
                        }
                        : null,
                    ["exported_at"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
                };

                tr.Commit();

                var dir = Path.GetDirectoryName(outPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(outPath, result.ToString(Formatting.Indented), new UTF8Encoding(false));
            }

            return outPath;
        }

        private static string SafeHandle(Entity ent)
        {
            try { return ent.Handle.ToString(); } catch { return null; }
        }

        private static string SafeDxfName(Entity ent)
        {
            // 代理对象拿不到真实类名时，退回 .NET 类名，别让整个导出失败
            try { return ent.GetRXClass() == null ? ent.GetType().Name : ent.GetRXClass().DxfName; }
            catch { return ent.GetType().Name; }
        }

        private static JArray SafePoint(Entity ent)
        {
            try
            {
                // Extents3d 是结构体，没有 null 可判；没边界的实体会抛异常
                var ext = ent.GeometricExtents;
                return new JArray(
                    Math.Round((ext.MinPoint.X + ext.MaxPoint.X) / 2, 3),
                    Math.Round((ext.MinPoint.Y + ext.MaxPoint.Y) / 2, 3));
            }
            catch { return null; }
        }

        private static int CountLayouts(Transaction tr, Database db)
        {
            try
            {
                var dict = (DBDictionary)tr.GetObject(db.LayoutDictionaryId, OpenMode.ForRead);
                return dict.Count;
            }
            catch { return 0; }
        }
    }
}
