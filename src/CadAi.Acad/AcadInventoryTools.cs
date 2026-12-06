using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Newtonsoft.Json.Linq;

namespace CadAi.Acad
{
    /// <summary>
    /// 图层清单（get_layer_inventory）。
    ///
    /// 为什么单独做一个工具、不扩 get_drawing_info：后者的返回体进每轮图纸快照，
    /// 往里加字段等于每轮都多付 token，还可能扰动前缀缓存（实测 system 变一处命中从 2176 掉到 0）。
    ///
    /// 与 get_entities_stats 的分工：那个回答「有多少、多大、多长」，这个回答
    /// 「哪个层上有哪些类型、有多少实体是显式指定了线型/线宽（没随层）」。
    /// 计数口径必须一致 —— 都用 Dxf.TypeName，都只扫模型空间。
    /// </summary>
    internal sealed partial class AcadToolHost
    {
        private JObject GetLayerInventory(Transaction tr, Document doc, JObject a)
        {
            var db = doc.Database;
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);

            var map = new Dictionary<string, LayerStat>(StringComparer.OrdinalIgnoreCase);
            int total = 0;

            foreach (ObjectId id in ms)
            {
                if (id.IsErased) continue;

                Entity ent;
                try { ent = tr.GetObject(id, OpenMode.ForRead, false) as Entity; }
                catch { continue; }
                if (ent == null) continue;

                total++;
                var name = string.IsNullOrEmpty(ent.Layer) ? "0" : ent.Layer;
                LayerStat s;
                if (!map.TryGetValue(name, out s)) { s = new LayerStat(); map[name] = s; }
                s.Count++;

                var t = Dxf.TypeName(ent);
                int c;
                s.Types[t] = s.Types.TryGetValue(t, out c) ? c + 1 : 1;

                // 显式覆盖：不是 ByLayer 才算「这个实体自己指定了」
                try
                {
                    var lt = ent.Linetype;
                    if (!string.IsNullOrEmpty(lt) &&
                        !string.Equals(lt, "ByLayer", StringComparison.OrdinalIgnoreCase))
                        s.LinetypeOverride++;
                }
                catch { }

                try
                {
                    if (ent.LineWeight != LineWeight.ByLayer) s.LineWeightOverride++;
                }
                catch { }
            }

            var arr = new JArray();
            foreach (var kv in map.OrderByDescending(x => x.Value.Count))
            {
                var o = new JObject
                {
                    ["name"] = kv.Key,
                    ["entities"] = kv.Value.Count,
                    ["linetype_override"] = kv.Value.LinetypeOverride,
                    ["lineweight_override"] = kv.Value.LineWeightOverride
                };
                var types = new JObject();
                foreach (var t in kv.Value.Types.OrderByDescending(x => x.Value)) types[t.Key] = t.Value;
                o["types"] = types;
                arr.Add(o);
            }

            return new JObject
            {
                ["layers"] = arr,
                ["total_layers"] = arr.Count,
                ["total_entities"] = total,
                ["note"] = "只看模型空间。linetype_override / lineweight_override 是「显式指定了、没随层」的实体数；"
                    + "要找具体是哪几个实体用 find_entities。"
            };
        }

        private sealed class LayerStat
        {
            public int Count;
            public int LinetypeOverride;
            public int LineWeightOverride;
            public readonly Dictionary<string, int> Types =
                new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        }
    }
}
