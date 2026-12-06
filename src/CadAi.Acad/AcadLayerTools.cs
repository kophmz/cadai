using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Newtonsoft.Json.Linq;

namespace CadAi.Acad
{
    /// <summary>
    /// 图层状态工具：开/关、冻结/解冻、锁定/解锁。
    ///
    /// 为什么单独一个工具：图上"看不见的东西"几乎都藏在这三个开关后面
    /// （关闭层、冻结层、锁定层），批量体检之后的处置就是把这些状态归位。
    /// 一次可以只动指定图层，也可以按当前状态批量归位。
    /// </summary>
    internal sealed partial class AcadToolHost
    {
        /// <summary>
        /// args:
        ///   layers  : 图层名数组；省略 = 全部
        ///   except  : 要跳过的图层名数组（一般放当前层、Defpoints）
        ///   on      : true=打开（IsOff=false）
        ///   frozen  : false=解冻
        ///   locked  : false=解锁
        /// 只改图层表记录，不动任何实体；只动"当前状态与目标不一致"的层。
        /// </summary>
        private static JObject SetLayerStateTool(Transaction tr, Document doc, JObject a)
        {
            var db = doc.Database;

            var wanted = ToNameSet(a["layers"] as JArray);
            var except = ToNameSet(a["except"] as JArray);

            bool? on = null, frozen = null, locked = null;
            if (a["on"] != null) on = a.Value<bool?>("on");
            if (a["frozen"] != null) frozen = a.Value<bool?>("frozen");
            if (a["locked"] != null) locked = a.Value<bool?>("locked");

            if (on == null && frozen == null && locked == null)
                return ErrObj("至少要给 on / frozen / locked 里的一个（true/false）");

            string curLayer = "";
            try
            {
                var cl = tr.GetObject(db.Clayer, OpenMode.ForRead) as LayerTableRecord;
                if (cl != null) curLayer = cl.Name;
            }
            catch { }
            except.Add(curLayer);      // 当前层永远不锁
            except.Add("0");
            except.Add("Defpoints");

            var lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
            int matched = 0, turnedOn = 0, thawed = 0, unlocked = 0, skipped = 0;
            var touched = new List<string>();

            foreach (ObjectId lid in lt)
            {
                var ltr = tr.GetObject(lid, OpenMode.ForRead) as LayerTableRecord;
                if (ltr == null) continue;
                if (ltr.IsDependent) continue;                       // 外部参照层不动
                var name = ltr.Name;
                if (name.StartsWith("*", StringComparison.Ordinal) || name.StartsWith("|", StringComparison.Ordinal)) continue;
                if (wanted.Count > 0 && !wanted.Contains(name)) continue;
                if (except.Contains(name)) { skipped++; continue; }

                matched++;
                bool changed = false;

                if (on.HasValue)
                {
                    bool isOff = ltr.IsOff;
                    if (isOff == on.Value)                     // 目标=开 且当前是关 → 要改
                    {
                        ltr.UpgradeOpen();
                        ltr.IsOff = !on.Value;
                        turnedOn++;
                        changed = true;
                    }
                }

                if (frozen.HasValue && ltr.IsFrozen != frozen.Value)
                {
                    ltr.UpgradeOpen();
                    ltr.IsFrozen = frozen.Value;
                    if (!frozen.Value) thawed++;
                    changed = true;
                }

                if (locked.HasValue && ltr.IsLocked != locked.Value)
                {
                    ltr.UpgradeOpen();
                    ltr.IsLocked = locked.Value;
                    if (!locked.Value) unlocked++;
                    changed = true;
                }

                if (changed) touched.Add(name);
            }

            return new JObject
            {
                ["matched"] = matched,
                ["turned_on"] = turnedOn,
                ["thawed"] = thawed,
                ["unlocked"] = unlocked,
                ["skipped"] = skipped,
                // 实际改了几个图层。turned_on/thawed/unlocked 只统计「开/解冻/解锁」三个方向，
                // 冻结和锁定不计数——只看那三个会把「冻结一批层」误判成没动过，进不了撤销账。
                ["changed"] = touched.Count,
                ["layers_changed"] = new JArray(touched.ToArray()),
                ["note"] = "只改了图层开关状态，没有动实体；要落盘请再 save_drawing"
            };
        }

        private static HashSet<string> ToNameSet(JArray arr)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (arr != null)
                foreach (var t in arr)
                {
                    var s = t == null ? null : t.ToString();
                    if (!string.IsNullOrWhiteSpace(s)) set.Add(s.Trim());
                }
            return set;
        }
    }
}
