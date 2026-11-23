using System;
using System.Collections.Generic;
using System.Text;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using AcApp = Autodesk.AutoCAD.ApplicationServices.Application;

namespace CadAi.Acad
{
    /// <summary>
    /// 给模型/外部编排器用的两个维护工具。挂在 AcadToolHost 上，和其它工具一样
    /// 走 CadDispatcher（主线程 + 文档锁），但事务里做不了 —— Purge 要求所有对象
    /// 已关闭，所以这两个在 Execute 里排在事务之前。
    /// </summary>
    internal sealed partial class AcadToolHost
    {
        /// <summary>
        /// 设置图纸单位。args: {units: "mm"|"m"|"cm"|"inch"|整数}
        /// 只改数据库里的 INSUNITS，不动几何。
        /// </summary>
        private static Newtonsoft.Json.Linq.JObject SetUnitsTool(Document doc, Newtonsoft.Json.Linq.JObject a)
        {
            var db = doc.Database;
            var before = (int)db.Insunits;

            UnitsValue target;
            var raw = (a["units"] ?? "").ToString().Trim().ToLowerInvariant();
            switch (raw)
            {
                case "mm": case "millimeter": case "millimeters": case "毫米": target = UnitsValue.Millimeters; break;
                case "cm": case "centimeter": case "厘米": target = UnitsValue.Centimeters; break;
                case "m": case "meter": case "meters": case "米": target = UnitsValue.Meters; break;
                case "inch": case "in": case "英寸": target = UnitsValue.Inches; break;
                case "ft": case "feet": case "英尺": target = UnitsValue.Feet; break;
                case "":
                    target = UnitsValue.Millimeters; break;
                default:
                    int iv;
                    if (int.TryParse(raw, out iv)) target = (UnitsValue)iv;
                    else return ErrObj("units 只支持 mm / cm / m / inch / ft 或整数");
                    break;
            }

            db.Insunits = target;

            return new Newtonsoft.Json.Linq.JObject
            {
                ["units_before"] = before,
                ["units_after"] = (int)db.Insunits,
                ["changed"] = before != (int)db.Insunits,
                ["note"] = "只改了 INSUNITS；要落盘请再 save_drawing"
            };
        }

        /// <summary>
        /// 清理未使用的命名对象（块定义 / 图层 / 文字样式 / 标注样式 / 线型）。
        /// 不传 confirm 只回预览（候选数量），传 confirm=true 才真清。
        /// 不碰几何：零长度线、空文字一律不动。
        /// </summary>
        private static Newtonsoft.Json.Linq.JObject PurgeUnusedTool(Document doc, Newtonsoft.Json.Linq.JObject a)
        {
            var db = doc.Database;
            bool confirm = false;
            try { if (a["confirm"] != null) confirm = a.Value<bool?>("confirm") ?? false; } catch { }

            if (!confirm)
            {
                var scan = AcadMaint.CountByCategory(db);
                return new Newtonsoft.Json.Linq.JObject
                {
                    ["will_purge"] = false,
                    ["candidates"] = new Newtonsoft.Json.Linq.JObject
                    {
                        ["block_definitions"] = scan.Blocks,
                        ["layers"] = scan.Layers,
                        ["styles"] = scan.Styles,
                        ["linetypes"] = scan.Linetypes
                    },
                    ["note"] = "这是预览，还没清。数字是候选上限（被引用的 CAD 会自动跳过）。"
                             + "确认后同样的参数再调一次并传 confirm=true。"
                };
            }

            var stats = AcadMaint.PurgeUnused(db);

            return new Newtonsoft.Json.Linq.JObject
            {
                ["purged"] = stats.Purged,
                ["rounds"] = stats.Detail,
                ["block_definitions_left"] = AcadMaint.NamedBlockCount(db),
                ["layers_left"] = AcadMaint.CountLayers(db),
                ["note"] = "只清命名对象，没有动几何；要落盘请再 save_drawing"
            };
        }
    }

    /// <summary>
    /// 图纸维护：单位 + 清理未使用的命名对象。
    ///
    /// 为什么不用命令行 -PURGE：它是一串交互提示（类别、名称、是否逐个确认），
    /// 在 accoreconsole 里喂脚本很容易对不上，实测会把进程卡在提示符上空转。
    /// Database.Purge 是纯 API：给一批 ObjectId，能清的直接清，不能清的自动跳过，
    /// 没有提示、没有交互、也不会碰几何。
    ///
    /// 明确不做的：零长度线、空文字。那是几何清理（-PURGE All 会顺带做），
    /// 删不删该由人决定，不放进自动流程。
    ///
    /// 清理逻辑只在这里实现一份：工具（purge_unused）与命令（CADAI_MAINT）都调它。
    /// </summary>
    internal static class AcadMaint
    {
        internal sealed class PurgeStats
        {
            public int Candidates;
            public int Purged;
            public string Detail = "";
        }

        internal sealed class ScanCounts
        {
            public int Blocks, Layers, Styles, Linetypes;
        }

        /// <summary>CADAI_MAINT 命令用：单位补齐 + 清理，返回一行摘要。</summary>
        public static string Run(Document doc)
        {
            if (doc == null) return "没有打开的图纸";
            var db = doc.Database;

            int unitsBefore = (int)db.Insunits;
            bool unitsChanged = false;
            if (db.Insunits == UnitsValue.Undefined)
            {
                db.Insunits = UnitsValue.Millimeters;
                unitsChanged = true;
            }

            string detail;
            int purged = 0;
            try
            {
                var stats = PurgeUnused(db);
                purged = stats.Purged;
                detail = stats.Detail;
            }
            catch (Exception ex)
            {
                detail = "清理失败：" + ex.Message;
            }

            return string.Format("units {0}->{1}{2}, purged {3} ({4})",
                unitsBefore, (int)db.Insunits, unitsChanged ? " (已改毫米)" : "", purged, detail);
        }

        /// <summary>
        /// 多轮清理，直到某一轮一个都清不掉。
        /// 第一轮先清块定义，图层这时候还被这些块引用着；块没了之后第二轮才能把空闲图层清掉。
        /// CAD 自带的 PURGE 也是这么做的。
        /// </summary>
        public static PurgeStats PurgeUnused(Database db, int maxPasses = 3)
        {
            var stats = new PurgeStats();
            var detail = new StringBuilder();

            for (int pass = 0; pass < maxPasses; pass++)
            {
                var ids = CollectCandidates(db);
                if (ids.Count == 0) break;

                int candidate = ids.Count;
                db.Purge(ids);

                // Purge 是 void：用"清完之后还没被抹掉的 id 数"反推清掉了多少
                int remain = 0;
                foreach (ObjectId id in ids)
                {
                    try { if (id.IsValid && !id.IsErased) remain++; }
                    catch { }
                }

                int done = candidate - remain;
                stats.Candidates += candidate;
                stats.Purged += done;
                detail.Append("第").Append(pass + 1).Append("轮 候选").Append(candidate)
                      .Append(" 清掉").Append(done).Append("；");

                if (done == 0) break;
            }

            stats.Detail = detail.ToString();
            return stats;
        }

        /// <summary>预览用：各类候选对象数量（上限，被引用的清不掉）。</summary>
        public static ScanCounts CountByCategory(Database db)
        {
            var scan = new ScanCounts();
            using (var tr = db.TransactionManager.StartTransaction())
            {
                scan.Blocks = Count(tr, db.BlockTableId, IsPurgeableBlock);
                scan.Layers = Count(tr, db.LayerTableId, n => IsPurgeableLayer(tr, db, n));
                scan.Styles = Count(tr, db.TextStyleTableId, n => true)
                           + Count(tr, db.DimStyleTableId, n => true);
                scan.Linetypes = Count(tr, db.LinetypeTableId, IsPurgeableLinetype);
                tr.Commit();
            }
            return scan;
        }

        /// <summary>命名块定义数量（排除 *Model_Space / *Paper_Space / *U 这类匿名块）。</summary>
        public static int NamedBlockCount(Database db)
        {
            int n = 0;
            using (var tr = db.TransactionManager.StartTransaction())
            {
                var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                foreach (ObjectId id in bt)
                {
                    try
                    {
                        var rec = tr.GetObject(id, OpenMode.ForRead) as BlockTableRecord;
                        if (rec != null && !rec.Name.StartsWith("*", StringComparison.Ordinal)) n++;
                    }
                    catch { }
                }
                tr.Commit();
            }
            return n;
        }

        public static int CountLayers(Database db)
        {
            using (var tr = db.TransactionManager.StartTransaction())
            {
                int n = Count(tr, db.LayerTableId, x => true);
                tr.Commit();
                return n;
            }
        }

        // ---------------- 内部 ----------------

        private static ObjectIdCollection CollectCandidates(Database db)
        {
            var ids = new ObjectIdCollection();
            using (var tr = db.TransactionManager.StartTransaction())
            {
                Collect(tr, db.BlockTableId, ids, IsPurgeableBlock);
                Collect(tr, db.LayerTableId, ids, n => IsPurgeableLayer(tr, db, n));
                Collect(tr, db.TextStyleTableId, ids, n => true);
                Collect(tr, db.DimStyleTableId, ids, n => true);
                Collect(tr, db.LinetypeTableId, ids, IsPurgeableLinetype);
                tr.Commit();
            }
            return ids;
        }

        private static bool IsPurgeableBlock(string name)
        {
            // 跳过布局块 / 匿名块（*U、*D…）
            return !name.StartsWith("*", StringComparison.Ordinal);
        }

        private static bool IsPurgeableLayer(Transaction tr, Database db, string name)
        {
            if (name.Equals("0", StringComparison.OrdinalIgnoreCase)) return false;
            if (name.Equals("Defpoints", StringComparison.OrdinalIgnoreCase)) return false;
            if (name.StartsWith("*", StringComparison.Ordinal)) return false;     // 布局/匿名
            if (name.StartsWith("|", StringComparison.Ordinal)) return false;     // 外部参照依赖层

            try
            {
                var cl = tr.GetObject(db.Clayer, OpenMode.ForRead) as LayerTableRecord;
                if (cl != null && cl.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return false;
            }
            catch { }
            return true;
        }

        private static bool IsPurgeableLinetype(string name)
        {
            return !name.Equals("ByBlock", StringComparison.OrdinalIgnoreCase)
                && !name.Equals("ByLayer", StringComparison.OrdinalIgnoreCase)
                && !name.Equals("Continuous", StringComparison.OrdinalIgnoreCase);
        }

        private static int Count(Transaction tr, ObjectId tableId, Func<string, bool> keep)
        {
            var ids = new ObjectIdCollection();
            Collect(tr, tableId, ids, keep);
            return ids.Count;
        }

        internal static void Collect(Transaction tr, ObjectId tableId, ObjectIdCollection ids,
                                    Func<string, bool> keep)
        {
            var table = tr.GetObject(tableId, OpenMode.ForRead) as SymbolTable;
            if (table == null) return;

            foreach (ObjectId id in table)
            {
                try
                {
                    var rec = tr.GetObject(id, OpenMode.ForRead) as SymbolTableRecord;
                    if (rec == null) continue;
                    if (rec.IsDependent) continue;      // 外部参照里的，别动
                    if (!keep(rec.Name)) continue;
                    ids.Add(id);
                }
                catch { }
            }
        }
    }
}
