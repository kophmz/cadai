using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CadAi.Core;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CadAi.Harness
{
    /// <summary>
    /// 内存里的假图纸。用来在没有 AutoCAD 的环境里验证
    /// 「LLM → 工具调用 → 结果回填 → 再回答」这条链路。
    /// </summary>
    internal sealed class MockToolHost : IToolHost
    {
        private sealed class Item
        {
            public string Handle;
            public string Type;
            public string Layer;
            public int Color = 256;
            public string Text;
            public string BlockName;
            public double? Area;
            public double? Length;
            public double[] Min;
            public double[] Max;
            public int X = 10;
        }

        private readonly List<Item> _items = new List<Item>
        {
            new Item { Handle = "10", Type = "LINE", Layer = "0", Color = 7, Length = 120, Min = new[] { 0.0, 0.0 }, Max = new[] { 120.0, 0.0 } },
            new Item { Handle = "11", Type = "LINE", Layer = "电力线路", Color = 1, Length = 88.5, Min = new[] { 120.0, 0.0 }, Max = new[] { 208.5, 0.0 } },
            new Item { Handle = "20", Type = "LWPOLYLINE", Layer = "植被", Color = 3, Area = 1250.75, Length = 160, Min = new[] { 0.0, 20.0 }, Max = new[] { 50.0, 45.0 } },
            new Item { Handle = "21", Type = "LWPOLYLINE", Layer = "植被", Color = 3, Area = 860.25, Length = 130, Min = new[] { 60.0, 20.0 }, Max = new[] { 100.0, 42.0 } },
            new Item { Handle = "30", Type = "TEXT", Layer = "标注", Color = 7, Text = "西樵山", Min = new[] { 10.0, 60.0 }, Max = new[] { 30.0, 63.0 } },
            new Item { Handle = "31", Type = "TEXT", Layer = "标注", Color = 7, Text = "钻孔 ZK1", Min = new[] { 10.0, 70.0 }, Max = new[] { 40.0, 73.0 } },
            new Item { Handle = "40", Type = "CIRCLE", Layer = "0", Color = 5, Area = 78.54, Min = new[] { 150.0, 50.0 }, Max = new[] { 160.0, 60.0 } }
        };

        public string ContextBrief()
        {
            return "文件：mock.dwg（离线验证台）；单位：Millimeters；当前图层：0；当前选择集：2 个对象";
        }

        public string Invoke(string tool, JObject a)
        {
            try
            {
                switch (tool)
                {
                    case "get_drawing_info": return Info();
                    case "get_selected_entities": return Selected();
                    case "find_entities": return Find(a);
                    case "query_entity": return Query(a);
                    case "get_entities_stats": return Stats(a);
                    case "list_system_variables": return SysVars(a);
                    case "get_layer_inventory": return LayerInventory();
                    case "get_block_inventory": return BlockInventory(a);
                    case "find_gaps": return FindGapsMock(a);
                    case "trace_boundary": return "{\"found\":0,\"types\":[],\"note\":\"mock\"}";
                    case "measure": return Measure(a);
                    case "list_raster_images": return ListRaster();
                    case "show_raster_image": return ShowRaster(a);
                    case "capture_view": return ShowRaster(a);   // 离线台没有绘图引擎，复用同一张图验证多模态通路
                    case "transform_entities": return Transform(a);
                    case "draw_entities": return Draw(a);
                    case "replace_text": return ReplaceText(a);
                    case "delete_entity": return Delete(a);
                    case "undo": return new JObject { ["undo_steps"] = a["steps"] == null ? 1 : a["steps"].Value<int>() }.ToString(Formatting.None);
                    case "zoom_to": return new JObject { ["zoomed"] = "mock" }.ToString(Formatting.None);
                    default: return Err("未知工具：" + tool);
                }
            }
            catch (Exception ex)
            {
                return Err(ex.Message);
            }
        }

        private string Info()
        {
            var byType = _items.GroupBy(i => i.Type)
                .Select(g => new JObject { ["type"] = g.Key, ["count"] = g.Count() });
            var byLayer = _items.GroupBy(i => i.Layer)
                .Select(g => new JObject { ["name"] = g.Key, ["entities"] = g.Count() });

            return new JObject
            {
                ["file"] = "mock.dwg",
                ["units"] = "Millimeters",
                ["modelspace_total"] = _items.Count,
                ["by_type"] = new JArray(byType),
                ["layers"] = new JArray(byLayer),
                ["current_layer"] = "0",
                ["selection_count"] = 2
            }.ToString(Formatting.None);
        }

        private string Selected()
        {
            var arr = new JArray(_items.Take(2).Select(Brief));
            return new JObject { ["count"] = arr.Count, ["matches"] = arr }.ToString(Formatting.None);
        }

        private string Find(JObject a)
        {
            var q = _items.AsEnumerable();
            var layer = Str(a, "layer");
            var type = Str(a, "type");
            var text = Str(a, "text_contains");
            var block = Str(a, "block_name");
            var color = a["color"] != null ? a["color"].Value<int>() : (int?)null;

            if (layer != null) q = q.Where(i => string.Equals(i.Layer, layer, StringComparison.OrdinalIgnoreCase));
            if (type != null) q = q.Where(i => i.Type.IndexOf(type, StringComparison.OrdinalIgnoreCase) >= 0);
            if (text != null) q = q.Where(i => i.Text != null && i.Text.IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0);
            if (block != null) q = q.Where(i => i.BlockName != null && i.BlockName.IndexOf(block, StringComparison.OrdinalIgnoreCase) >= 0);
            if (color.HasValue) q = q.Where(i => i.Color == color.Value);

            var list = q.ToList();
            int limit = a["limit"] != null ? a["limit"].Value<int>() : 50;
            var arr = new JArray(list.Take(limit).Select(Brief));

            return new JObject
            {
                ["total_matches"] = list.Count,
                ["returned"] = arr.Count,
                ["truncated"] = list.Count > limit,
                ["matches"] = arr
            }.ToString(Formatting.None);
        }

        private string Query(JObject a)
        {
            var h = Str(a, "handle");
            var it = _items.FirstOrDefault(i => i.Handle == h);
            if (it == null) return Err("handle 不存在：" + h);
            var o = Brief(it);
            if (it.Area.HasValue) o["area"] = it.Area.Value;
            if (it.Length.HasValue) o["length"] = it.Length.Value;
            return o.ToString(Formatting.None);
        }

        private string Stats(JObject a)
        {
            var q = _items.AsEnumerable();
            var layer = Str(a, "layer");
            var type = Str(a, "type");
            if (layer != null) q = q.Where(i => string.Equals(i.Layer, layer, StringComparison.OrdinalIgnoreCase));
            if (type != null) q = q.Where(i => i.Type.IndexOf(type, StringComparison.OrdinalIgnoreCase) >= 0);

            var list = q.ToList();
            var byType = list.GroupBy(i => i.Type).Select(g => new JObject
            {
                ["type"] = g.Key,
                ["count"] = g.Count(),
                ["area_sum"] = Math.Round(g.Sum(i => i.Area ?? 0), 4),
                ["length_sum"] = Math.Round(g.Sum(i => i.Length ?? 0), 4),
                ["length_count"] = g.Count(i => i.Length.HasValue)
            });

            return new JObject
            {
                ["total_entities"] = list.Count,
                ["total_area"] = Math.Round(list.Sum(i => i.Area ?? 0), 4),
                ["by_type"] = new JArray(byType)
            }.ToString(Formatting.None);
        }

        private string FindGapsMock(JObject a)
        {
            return new JObject
            {
                ["tolerance"] = a.Value<double?>("tolerance") ?? 1.0,
                ["dangling"] = new JArray(),
                ["near_misses"] = new JArray(),
                ["counts"] = new JObject { ["dangling"] = 0, ["near_misses"] = 0 },
                ["scanned"] = new JObject { ["entities"] = _items.Count, ["endpoints"] = 0 },
                ["truncated"] = false,
                ["note"] = "mock"
            }.ToString(Formatting.None);
        }

        private string BlockInventory(JObject a)
        {
            var arr = new JArray();
            return new JObject
            {
                ["blocks"] = arr,
                ["total_definitions_used"] = 0,
                ["total_references"] = 0,
                ["note"] = "mock"
            }.ToString(Formatting.None);
        }

        private string LayerInventory()
        {
            var byLayer = _items.GroupBy(i => i.Layer).Select(g => new JObject
            {
                ["name"] = g.Key,
                ["entities"] = g.Count(),
                ["linetype_override"] = 0,
                ["lineweight_override"] = 0,
                ["types"] = new JObject(g.GroupBy(i => i.Type)
                    .Select(t => new JProperty(t.Key, t.Count())).ToArray())
            });
            var arr = new JArray(byLayer);
            return new JObject
            {
                ["layers"] = arr,
                ["total_layers"] = arr.Count,
                ["total_entities"] = _items.Count,
                ["note"] = "mock"
            }.ToString(Formatting.None);
        }

        private string SysVars(JObject a)
        {
            var defaults = new[] { "LTSCALE", "DIMSCALE", "PSLTSCALE", "MSLTSCALE", "CANNOSCALE", "LWDISPLAY", "PDMODE" };
            var req = (a["names"] as JArray)
                ?.Select(t => t.ToString().Trim().ToUpperInvariant())
                .Where(s => s.Length > 0).ToList();
            var list = (req != null && req.Count > 0) ? req : defaults.ToList();

            var items = new JArray();
            foreach (var n in list)
            {
                JToken v;
                if (n == "CANNOSCALE") v = "1:100";
                else if (n == "LTSCALE" || n == "DIMSCALE") v = 1.0;
                else v = 1;
                items.Add(new JObject { ["name"] = n, ["value"] = v });
            }

            return new JObject
            {
                ["variables"] = items,
                ["count"] = items.Count,
                ["note"] = "mock"
            }.ToString(Formatting.None);
        }

        private string Transform(JObject a)
        {            var handles = (a["handles"] as JArray)?.Select(t => t.ToString()).ToList() ?? new List<string>();
            var op = Str(a, "op");
            int ok = handles.Count(h => _items.Any(i => i.Handle == h));
            return new JObject
            {
                ["op"] = op,
                ["succeeded"] = ok,
                ["failed"] = handles.Count - ok,
                ["errors"] = new JArray()
            }.ToString(Formatting.None);
        }

        private string Draw(JObject a)
        {
            var specs = a["entities"] as JArray ?? new JArray();
            var handles = new JArray();
            foreach (var s in specs)
            {
                var h = (0x1000 + _items.Count).ToString("X");
                _items.Add(new Item
                {
                    Handle = h,
                    Type = ((s["kind"] ?? "line").ToString()).ToUpperInvariant(),
                    Layer = Str(a, "layer") ?? "0",
                    Color = s["color"] != null ? s["color"].Value<int>() : 256
                });
                handles.Add(h);
            }
            return new JObject { ["created"] = handles.Count, ["failed"] = 0, ["handles"] = handles }.ToString(Formatting.None);
        }

        private string Measure(JObject a)
        {
            var from = a["from"] as JArray;
            var to = a["to"] as JArray;
            if (from != null && to != null)
            {
                double dx = to[0].Value<double>() - from[0].Value<double>();
                double dy = to[1].Value<double>() - from[1].Value<double>();
                double dist = Math.Sqrt(dx * dx + dy * dy);
                double ang = Math.Atan2(dy, dx) * 180.0 / Math.PI;
                if (ang < 0) ang += 360.0;
                return new JObject
                {
                    ["mode"] = "distance",
                    ["distance"] = Math.Round(dist, 4),
                    ["dx"] = dx,
                    ["dy"] = dy,
                    ["angle_deg"] = Math.Round(ang, 4)
                }.ToString(Formatting.None);
            }

            var handles = (a["handles"] as JArray)?.Select(t => t.ToString()).ToList() ?? new List<string>();
            if (handles.Count == 0) return Err("measure 需要 handles，或者 from + to 两个点");

            var hit = _items.Where(i => handles.Contains(i.Handle)).ToList();
            return new JObject
            {
                ["mode"] = "entities",
                ["count"] = hit.Count,
                ["failed"] = handles.Count - hit.Count,
                ["total_length"] = hit.Where(i => i.Length.HasValue).Sum(i => i.Length.Value),
                ["length_count"] = hit.Count(i => i.Length.HasValue),
                ["total_area"] = Math.Round(hit.Where(i => i.Area.HasValue).Sum(i => i.Area.Value), 4),
                ["area_count"] = hit.Count(i => i.Area.HasValue)
            }.ToString(Formatting.None);
        }

        private string ReplaceText(JObject a)
        {
            var find = Str(a, "find");
            if (find == null) return Err("find 不能为空");

            var repl = a["replace"] != null ? a["replace"].ToString() : "";
            bool substring = a["substring"] != null && a["substring"].Value<bool>();
            bool dryRun = a["dry_run"] == null || a["dry_run"].Value<bool>();
            bool confirm = a["confirm"] != null && a["confirm"].Value<bool>();
            if (!dryRun && !confirm) return Err("实际写入需要 confirm=true");

            var handles = (a["handles"] as JArray)?.Select(t => t.ToString()).ToList();
            var scope = _items.Where(i => i.Text != null && (handles == null || handles.Contains(i.Handle))).ToList();

            var samples = new JArray();
            int changed = 0;
            foreach (var it in scope)
            {
                string next = null;
                if (substring)
                {
                    if (it.Text.IndexOf(find, StringComparison.OrdinalIgnoreCase) >= 0)
                        next = it.Text.Replace(find, repl);
                }
                else if (string.Equals(it.Text.Trim(), find.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    next = repl;
                }

                if (next == null) continue;
                changed++;
                if (samples.Count < 8) samples.Add(new JObject { ["handle"] = it.Handle, ["old"] = it.Text, ["new"] = next });
                if (!dryRun) it.Text = next;
            }

            return new JObject
            {
                ["dry_run"] = dryRun,
                ["applied"] = !dryRun,
                ["matched_entities"] = changed,
                ["changed_texts"] = changed,
                ["samples"] = samples
            }.ToString(Formatting.None);
        }

        /// <summary>模拟光栅图像：真实图片路径由 CADAI_MOCK_IMAGE 指定，用来验证多模态注入链路。</summary>
        private static string MockImagePath()
        {
            var p = Environment.GetEnvironmentVariable("CADAI_MOCK_IMAGE");
            return string.IsNullOrWhiteSpace(p) ? "" : p.Trim();
        }

        private string ListRaster()
        {
            var p = MockImagePath();
            return new JObject
            {
                ["total"] = p.Length > 0 ? 1 : 0,
                ["returned"] = p.Length > 0 ? 1 : 0,
                ["images"] = p.Length > 0 ? new JArray(new JObject
                {
                    ["handle"] = "R1",
                    ["name"] = Path.GetFileName(p),
                    ["path"] = p,
                    ["embedded"] = false,
                    ["file_exists"] = File.Exists(p),
                    ["pixel_size"] = new JArray(1280, 800)
                }) : new JArray()
            }.ToString(Formatting.None);
        }

        private string ShowRaster(JObject a)
        {
            var p = MockImagePath();
            if (p.Length == 0) return Err("离线验证台未设置 CADAI_MOCK_IMAGE，没有可读的图片");
            if (!File.Exists(p)) return Err("mock 图片不存在：" + p);

            var bytes = File.ReadAllBytes(p);
            var ext = Path.GetExtension(p).ToLowerInvariant();
            var mime = (ext == ".jpg" || ext == ".jpeg") ? "jpeg" : "png";

            return new JObject
            {
                ["handle"] = Str(a, "handle") ?? "R1",
                ["path"] = p,
                ["bytes"] = bytes.Length,
                ["_images"] = new JArray("data:image/" + mime + ";base64," + Convert.ToBase64String(bytes))
            }.ToString(Formatting.None);
        }

        private string Delete(JObject a)
        {
            bool confirm = a["confirm"] != null && a["confirm"].Value<bool>();
            if (!confirm) return Err("拒绝删除：破坏性操作需要用户明确同意（confirm=true）");
            var handles = (a["handles"] as JArray)?.Select(t => t.ToString()).ToList() ?? new List<string>();
            int n = _items.RemoveAll(i => handles.Contains(i.Handle));
            return new JObject { ["deleted"] = n, ["failed"] = handles.Count - n }.ToString(Formatting.None);
        }

        private static JObject Brief(Item it)
        {
            var o = new JObject
            {
                ["handle"] = it.Handle,
                ["type"] = it.Type,
                ["layer"] = it.Layer,
                ["color"] = it.Color
            };
            if (it.Text != null) o["text"] = it.Text;
            if (it.BlockName != null) o["block_name"] = it.BlockName;
            if (it.Area.HasValue) o["area"] = it.Area.Value;
            if (it.Min != null && it.Max != null)
                o["extents"] = new JObject { ["min"] = new JArray(it.Min), ["max"] = new JArray(it.Max) };
            return o;
        }

        private static string Str(JObject a, string key)
        {
            if (a[key] == null) return null;
            var s = a[key].ToString();
            return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        }

        private static string Err(string msg)
        {
            return new JObject { ["error"] = msg }.ToString(Formatting.None);
        }
    }
}
