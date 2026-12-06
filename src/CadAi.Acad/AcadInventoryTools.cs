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
                    // ByBlock 也是「跟随块」，不是自己指定的；块参照的默认值就是 ByBlock，
                    // 只排除 ByLayer 会把所有块参照都算成显式指定
                    if (!string.IsNullOrEmpty(lt) &&
                        !string.Equals(lt, "ByLayer", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(lt, "ByBlock", StringComparison.OrdinalIgnoreCase))
                        s.LinetypeOverride++;
                }
                catch { }

                try
                {
                    if (ent.LineWeight != LineWeight.ByLayer && ent.LineWeight != LineWeight.ByBlock)
                        s.LineWeightOverride++;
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

        // ---------- get_block_inventory ----------

        private JObject GetBlockInventory(Transaction tr, Document doc, JObject a)
        {
            bool withAttrs = a["include_attributes"] != null
                && a["include_attributes"].Type != JTokenType.Null
                && a["include_attributes"].Value<bool>();

            var db = doc.Database;
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);

            var map = new Dictionary<string, BlockStat>(StringComparer.OrdinalIgnoreCase);
            int totalRefs = 0;

            foreach (ObjectId id in ms)
            {
                if (id.IsErased) continue;
                BlockReference br;
                try { br = tr.GetObject(id, OpenMode.ForRead, false) as BlockReference; }
                catch { continue; }
                if (br == null) continue;

                totalRefs++;
                var name = RealBlockName(br, tr) ?? "(未知)";
                BlockStat s;
                if (!map.TryGetValue(name, out s)) { s = new BlockStat(); map[name] = s; }
                s.References++;

                try { if (br.IsDynamicBlock) s.Dynamic = true; } catch { }

                if (!withAttrs) continue;

                // 属性：只收非空值，按 tag 归到去重集合里（同一个块多次插入，值通常不同）
                try
                {
                    foreach (ObjectId aid in br.AttributeCollection)
                    {
                        var at = tr.GetObject(aid, OpenMode.ForRead, false) as AttributeReference;
                        if (at == null) continue;
                        var tag = at.Tag ?? "";
                        var val = at.TextString ?? "";
                        if (tag.Length == 0) continue;

                        HashSet<string> set;
                        if (!s.AttributeValues.TryGetValue(tag, out set))
                        {
                            set = new HashSet<string>(StringComparer.Ordinal);
                            s.AttributeValues[tag] = set;
                        }
                        if (val.Length > 0 && set.Count < 20) set.Add(val);
                    }
                }
                catch { }
            }

            var arr = new JArray();
            foreach (var kv in map.OrderByDescending(x => x.Value.References))
            {
                var o = new JObject
                {
                    ["name"] = kv.Key,
                    ["references"] = kv.Value.References
                };
                if (kv.Value.Dynamic) o["dynamic"] = true;

                if (withAttrs)
                {
                    var tags = new JArray();
                    var vals = new JObject();
                    foreach (var t in kv.Value.AttributeValues.OrderBy(x => x.Key, StringComparer.Ordinal))
                    {
                        tags.Add(t.Key);
                        vals[t.Key] = new JArray(t.Value.ToArray());
                    }
                    o["attribute_tags"] = tags;
                    o["attribute_values"] = vals;
                }

                arr.Add(o);
            }

            return new JObject
            {
                ["blocks"] = arr,
                ["total_definitions_used"] = arr.Count,
                ["total_references"] = totalRefs,
                ["note"] = "只看模型空间。块名取的是真实定义名（动态块不会返回 *U 匿名名）。"
                    + (withAttrs ? "" : "没传 include_attributes，所以不含属性；要看属性值加这个参数。")
            };
        }

        /// <summary>
        /// 真实块名。动态块直接读 br.Name 会拿到 *U12 这类匿名名，盘点就废了，
        /// 所以优先走 DynamicBlockTableRecord（对非动态块也返回自身定义，Name 同样正确）。
        /// </summary>
        private static string RealBlockName(BlockReference br, Transaction tr)
        {
            try
            {
                var id = br.DynamicBlockTableRecord;
                if (!id.IsNull)
                {
                    var btr = tr.GetObject(id, OpenMode.ForRead, false) as BlockTableRecord;
                    if (btr != null && !string.IsNullOrWhiteSpace(btr.Name)) return btr.Name;
                }
            }
            catch { }
            try { return br.Name; } catch { return null; }
        }

        private sealed class BlockStat
        {
            public int References;
            public bool Dynamic;
            public readonly Dictionary<string, HashSet<string>> AttributeValues =
                new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        }
    }
}
