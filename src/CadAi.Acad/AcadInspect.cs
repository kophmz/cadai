using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using CadAi.Core;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CadAi.Acad
{
    /// <summary>
    /// 图纸差异对比（inspect）—— 回答"改之前和改之后有什么不一样"。
    ///
    /// <para>
    /// **为什么单独做这一件**：35 个工具里读的能力已经够了（info / layouts / selected /
    /// find / query / stats / measure / raster / text_styles），真正缺的是改动差异。
    /// 现在只能靠模型自己比对两次 get_entities_stats 的数字——改 3 处文字它看不出来，
    /// 改完也不知道自己改对了没有。check_drawing 查的是图纸质量（空文字、零长度、丢块），
    /// 跟"这次改动动了哪几个实体"是两回事，不重叠。
    /// </para>
    /// <para>
    /// **snapshot 为什么必须落文件**：单条记录约 130~150 字节，本机 38,903 实体的图集
    /// 就是 4.8MB；按 30 万实体外推 38MB ≈ 一千一百万 token，塞进上下文不可能。
    /// 所以一律写 <c>users\baseline\&lt;路径哈希&gt;.json</c>，只回路径与统计。
    /// </para>
    /// <para>
    /// 三个模式全只读。snapshot 只写 users 目录，不碰图纸。
    /// </para>
    /// </summary>
    internal sealed partial class AcadToolHost
    {
        /// <summary>快照格式版本。字段变了就加一，diff 遇到旧版本直接拒绝，别猜。
        /// v2（2026-12-06）：TextOf 开始认标注，标注的文字哈希从空变非空，
        /// 旧基线不加版本号会把所有标注误报成「文字变了」。</summary>
        private const int BaselineVersion = 2;

        /// <summary>diff 每类最多回多少条明细。计数始终是完整的，明细只是样例。</summary>
        private const int DiffSampleLimit = 200;

        private string InspectTool(Document doc, JObject a)
        {
            var mode = (a["mode"] ?? "").ToString().Trim().ToLowerInvariant();
            if (mode.Length == 0) mode = "bounds";

            if (mode == "snapshot") return InspectSnapshot(doc, a);
            if (mode == "bounds") return InspectBounds(doc, a);
            if (mode == "diff") return InspectDiff(doc, a);

            return ErrorJson("INVALID_ARGS",
                "mode 只能是 snapshot / bounds / diff，收到：" + mode,
                "snapshot 建基线、bounds 看范围、diff 比差异，三个都只读。",
                new JObject { ["available"] = new JArray("snapshot", "bounds", "diff") });
        }

        // ---------- snapshot ----------

        private string InspectSnapshot(Document doc, JObject a)
        {
            var layer = (a["layer"] ?? "").ToString().Trim();
            var handles = HandleSet(a["handles"]);

            var ents = new JObject();
            var byType = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var count = 0;

            using (var tr = doc.Database.TransactionManager.StartTransaction())
            {
                try
                {
                    foreach (var e in AllEntities(tr, doc))
                    {
                        if (handles != null && !handles.Contains(e.Handle.ToString())) continue;
                        if (layer.Length > 0 && !string.Equals(e.Layer, layer, StringComparison.OrdinalIgnoreCase)) continue;

                        var h = e.Handle.ToString();
                        var type = Dxf.TypeName(e);
                        ents[h] = Record(e, tr, type);
                        count++;

                        int c;
                        byType.TryGetValue(type, out c);
                        byType[type] = c + 1;
                    }
                    tr.Commit();
                }
                catch (Exception ex)
                {
                    try { tr.Abort(); } catch { }
                    return ErrorJson("SNAPSHOT_FAILED", "生成快照时出错：" + ex.Message);
                }
            }

            var file = doc.Database.Filename ?? "";
            var path = BaselinePath(file);

            var payload = new JObject
            {
                ["version"] = BaselineVersion,
                ["file"] = file,
                ["saved_at"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                ["units"] = doc.Database.Insunits.ToString(),
                ["count"] = count,
                ["entities"] = ents
            };

            long bytes = 0;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                var json = payload.ToString(Formatting.None);
                File.WriteAllText(path, json, new UTF8Encoding(false));
                bytes = new FileInfo(path).Length;
            }
            catch (Exception ex)
            {
                return ErrorJson("SNAPSHOT_WRITE_FAILED",
                    "快照已生成但写入失败：" + ex.Message,
                    "检查 " + DataRoot.Dir + "\\baseline 是否可写。");
            }

            var result = new JObject
            {
                ["mode"] = "snapshot",
                ["path"] = path,
                ["count"] = count,
                ["bytes"] = bytes,
                ["by_type"] = SortedCounts(byType)
            };
            if (string.IsNullOrEmpty(file))
                result["note"] = "当前图纸还没保存过，基线按空路径存放。命名保存后才与具体文件对应。";
            return result.ToString(Formatting.None);
        }

        // ---------- bounds ----------

        private string InspectBounds(Document doc, JObject a)
        {
            var layer = (a["layer"] ?? "").ToString().Trim();
            var handles = HandleSet(a["handles"]);

            var total = 0;
            var byType = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var byLayer = new Dictionary<string, LayerBox>(StringComparer.OrdinalIgnoreCase);
            Box all = null;

            using (var tr = doc.Database.TransactionManager.StartTransaction())
            {
                try
                {
                    foreach (var e in AllEntities(tr, doc))
                    {
                        if (handles != null && !handles.Contains(e.Handle.ToString())) continue;
                        if (layer.Length > 0 && !string.Equals(e.Layer, layer, StringComparison.OrdinalIgnoreCase)) continue;

                        total++;
                        var type = Dxf.TypeName(e);
                        int c;
                        byType.TryGetValue(type, out c);
                        byType[type] = c + 1;

                        var box = new Box();
                        var ex = Dxf.ExtentsOf(e);
                        if (ex.HasValue) box.Add(ex.Value);

                        LayerBox lb;
                        if (!byLayer.TryGetValue(e.Layer, out lb))
                        {
                            lb = new LayerBox();
                            byLayer[e.Layer] = lb;
                        }
                        lb.Count++;
                        lb.Box.Merge(box);

                        if (all == null) all = new Box();
                        all.Merge(box);
                    }
                    tr.Commit();
                }
                catch (Exception ex)
                {
                    try { tr.Abort(); } catch { }
                    return ErrorJson("BOUNDS_FAILED", "统计范围时出错：" + ex.Message);
                }
            }

            var layers = new JArray();
            foreach (var kv in byLayer.OrderByDescending(k => k.Value.Count).ThenBy(k => k.Key, StringComparer.Ordinal))
            {
                var o = new JObject { ["layer"] = kv.Key, ["count"] = kv.Value.Count };
                var e = kv.Value.Box.ToJObject();
                if (e != null) o["extents"] = e;
                layers.Add(o);
            }

            var result = new JObject
            {
                ["mode"] = "bounds",
                ["total"] = total,
                ["by_type"] = SortedCounts(byType),
                ["by_layer"] = layers
            };
            var ae = all == null ? null : all.ToJObject();
            if (ae != null) result["extents"] = ae;
            else result["note"] = "没有任何实体带有效几何范围（可能全为空文字或零长度对象）。";
            return result.ToString(Formatting.None);
        }

        // ---------- diff ----------

        private string InspectDiff(Document doc, JObject a)
        {
            var file = doc.Database.Filename ?? "";
            var path = (a["baseline"] ?? "").ToString().Trim();
            if (path.Length == 0) path = BaselinePath(file);

            if (!File.Exists(path))
                return ErrorJson("NO_BASELINE",
                    "还没有基线快照：" + path,
                    "先调 inspect mode=snapshot 建基线，改完再 diff。",
                    new JObject { ["expected_path"] = path });

            JObject old;
            try { old = JObject.Parse(File.ReadAllText(path, Encoding.UTF8)); }
            catch (Exception ex)
            {
                return ErrorJson("BASELINE_BROKEN", "基线文件读不出来：" + ex.Message,
                    "重新跑一次 inspect mode=snapshot 覆盖它。");
            }

            var ver = old["version"] == null ? 0 : old["version"].Value<int>();
            if (ver != BaselineVersion)
                return ErrorJson("BASELINE_VERSION",
                    "基线格式版本不匹配（文件 " + ver + "，当前 " + BaselineVersion + "）",
                    "重新生成一次基线。");

            var oldFile = (old["file"] ?? "").ToString();

            // 跨图：handle 对不上，但 Record 的五个字段（类型/图层/颜色/包围盒/文字哈希）
            // 与 handle 无关，可以直接当签名做多重集差。同图仍走下面的 handle 分支。
            if (!string.IsNullOrEmpty(oldFile) && !string.Equals(oldFile, file, StringComparison.OrdinalIgnoreCase))
            {
                var otherEnts = old["entities"] as JObject ?? new JObject();
                var otherLayer = (a["layer"] ?? "").ToString().Trim();
                return DiffBySignature(doc, otherEnts, oldFile, file, otherLayer, HandleSet(a["handles"]));
            }

            var oldEnts = old["entities"] as JObject ?? new JObject();
            var layer = (a["layer"] ?? "").ToString().Trim();
            var handles = HandleSet(a["handles"]);

            var added = new JArray();
            var removed = new JArray();
            var modified = new JArray();
            int nAdded = 0, nRemoved = 0, nModified = 0;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var currentCount = 0;

            using (var tr = doc.Database.TransactionManager.StartTransaction())
            {
                try
                {
                    foreach (var e in AllEntities(tr, doc))
                    {
                        if (handles != null && !handles.Contains(e.Handle.ToString())) continue;
                        if (layer.Length > 0 && !string.Equals(e.Layer, layer, StringComparison.OrdinalIgnoreCase)) continue;

                        currentCount++;
                        var h = e.Handle.ToString();
                        seen.Add(h);

                        var prev = oldEnts[h] as JObject;
                        if (prev == null)
                        {
                            nAdded++;
                            if (added.Count < DiffSampleLimit)
                                added.Add(new JObject
                                {
                                    ["handle"] = h,
                                    ["type"] = Dxf.TypeName(e),
                                    ["layer"] = e.Layer
                                });
                            continue;
                        }

                        var type = Dxf.TypeName(e);
                        var changes = Changes(prev, e, tr, type);
                        if (changes.Count == 0) continue;

                        nModified++;
                        if (modified.Count < DiffSampleLimit)
                            modified.Add(new JObject
                            {
                                ["handle"] = h,
                                ["type"] = type,
                                ["changes"] = new JArray(changes.Cast<object>().ToArray())
                            });
                    }
                    tr.Commit();
                }
                catch (Exception ex)
                {
                    try { tr.Abort(); } catch { }
                    return ErrorJson("DIFF_FAILED", "比对时出错：" + ex.Message);
                }
            }

            // 基线里有、当前没有 → 删掉了（也可能被 erase 掉）
            foreach (var p in oldEnts.Properties())
            {
                if (handles != null && !handles.Contains(p.Name)) continue;
                var prev = p.Value as JObject;
                if (prev != null)
                {
                    var pl = (prev["l"] ?? "").ToString();
                    if (layer.Length > 0 && !string.Equals(pl, layer, StringComparison.OrdinalIgnoreCase)) continue;
                }
                if (seen.Contains(p.Name)) continue;

                nRemoved++;
                if (removed.Count < DiffSampleLimit)
                {
                    var o = new JObject { ["handle"] = p.Name };
                    if (prev != null)
                    {
                        o["type"] = (prev["t"] ?? "").ToString();
                        o["layer"] = (prev["l"] ?? "").ToString();
                    }
                    removed.Add(o);
                }
            }

            var result = new JObject
            {
                ["mode"] = "diff",
                ["baseline"] = path,
                ["baseline_count"] = old["count"] == null ? 0 : old["count"].Value<int>(),
                ["current_count"] = currentCount,
                ["added"] = added,
                ["removed"] = removed,
                ["modified"] = modified,
                ["counts"] = new JObject
                {
                    ["added"] = nAdded,
                    ["removed"] = nRemoved,
                    ["modified"] = nModified
                }
            };

            if (nAdded == 0 && nRemoved == 0 && nModified == 0)
                result["note"] = "和基线完全一致。";

            // 明细被截断时要说清楚，否则调用方会以为只改了这么多
            if (nAdded > DiffSampleLimit || nRemoved > DiffSampleLimit || nModified > DiffSampleLimit)
                result["truncated"] = true;

            return result.ToString(Formatting.None);
        }

        // ---------- 共用 ----------

        /// <summary>一条实体的快照记录。key 用单字母是为省体积——30 万条时字段名也占地方。</summary>
        private static JObject Record(Entity e, Transaction tr, string type)
        {
            var o = new JObject
            {
                ["t"] = type,
                ["l"] = e.Layer,
                ["c"] = Dxf.ColorOf(e)
            };

            var ex = Dxf.ExtentsOf(e);
            if (ex.HasValue) o["b"] = BoxJson(ex.Value);

            var text = Dxf.TextOf(e, tr);
            if (!string.IsNullOrEmpty(text)) o["h"] = ShortHash(text);

            return o;
        }

        /// <summary>
        /// 跨图签名级对比。把两边的 Record 序列化成字符串做多重集差。
        /// 局限必须让调用方知道：移动 = 一加一减；整图平移/缩放无意义；
        /// 块内改动、线型线宽改动检测不到（它们不在签名里）。
        /// </summary>
        private string DiffBySignature(Document doc, JObject oldEnts, string oldFile, string file,
                                       string layer, HashSet<string> handles)
        {
            var oldBag = new Dictionary<string, int>(StringComparer.Ordinal);
            var oldSamples = new Dictionary<string, JObject>(StringComparer.Ordinal);
            int oldCount = 0;

            foreach (var kv in oldEnts)
            {
                var rec = kv.Value as JObject;
                if (rec == null) continue;
                if (layer.Length > 0 &&
                    !string.Equals((rec["l"] ?? "").ToString(), layer, StringComparison.OrdinalIgnoreCase)) continue;

                var sig = Signature(rec);
                int c;
                oldBag[sig] = oldBag.TryGetValue(sig, out c) ? c + 1 : 1;
                oldCount++;
                if (!oldSamples.ContainsKey(sig))
                {
                    var s = (JObject)rec.DeepClone();
                    s["handle"] = kv.Key;
                    oldSamples[sig] = s;
                }
            }

            var newBag = new Dictionary<string, int>(StringComparer.Ordinal);
            var newSamples = new Dictionary<string, JObject>(StringComparer.Ordinal);
            int currentCount = 0;

            using (var tr = doc.Database.TransactionManager.StartTransaction())
            {
                try
                {
                    foreach (var e in AllEntities(tr, doc))
                    {
                        if (handles != null && !handles.Contains(e.Handle.ToString())) continue;
                        if (layer.Length > 0 && !string.Equals(e.Layer, layer, StringComparison.OrdinalIgnoreCase)) continue;

                        currentCount++;
                        var type = Dxf.TypeName(e);
                        var rec = Record(e, tr, type);
                        var sig = Signature(rec);
                        int c;
                        newBag[sig] = newBag.TryGetValue(sig, out c) ? c + 1 : 1;
                        if (!newSamples.ContainsKey(sig))
                        {
                            var s = (JObject)rec.DeepClone();
                            s["handle"] = e.Handle.ToString();
                            newSamples[sig] = s;
                        }
                    }
                    tr.Commit();
                }
                catch (Exception ex)
                {
                    return ErrorJson("TOOL_FAILED_ROLLED_BACK", "跨图对比失败：" + ex.Message,
                        "只读操作，图没被改动。可先用 get_drawing_info 确认两张图都能正常打开。",
                        null, "not_applied");
                }
            }

            var added = new JArray();
            var removed = new JArray();
            int nAdded = 0, nRemoved = 0;

            foreach (var kv in newBag)
            {
                int oc;
                oldBag.TryGetValue(kv.Key, out oc);
                for (int i = 0; i < kv.Value - oc; i++)
                {
                    nAdded++;
                    if (added.Count < DiffSampleLimit && newSamples.ContainsKey(kv.Key))
                        added.Add(newSamples[kv.Key]);
                }
            }

            foreach (var kv in oldBag)
            {
                int nc;
                newBag.TryGetValue(kv.Key, out nc);
                for (int i = 0; i < kv.Value - nc; i++)
                {
                    nRemoved++;
                    if (removed.Count < DiffSampleLimit && oldSamples.ContainsKey(kv.Key))
                        removed.Add(oldSamples[kv.Key]);
                }
            }

            var res = new JObject
            {
                ["mode"] = "diff",
                ["comparison"] = "signature",
                ["baseline"] = oldFile,
                ["current_file"] = file,
                ["baseline_count"] = oldCount,
                ["current_count"] = currentCount,
                ["added"] = added,
                ["removed"] = removed,
                ["counts"] = new JObject { ["added"] = nAdded, ["removed"] = nRemoved },
                ["note"] = "签名级对比（类型/图层/颜色/包围盒/文字哈希），不按 handle 配对。"
                    + "移动 = 一加一减；整图平移或缩放结果无意义；块内改动、线型线宽改动、"
                    + "标注以外的文字样式变化检测不到。"
            };
            return res.ToString(Formatting.None);
        }

        /// <summary>签名：只取与 handle 无关的字段，稳定序列化。</summary>
        private static string Signature(JObject rec)
        {
            var o = new JObject
            {
                ["t"] = rec["t"] ?? "",
                ["l"] = rec["l"] ?? "",
                ["c"] = rec["c"] ?? 0
            };
            if (rec["b"] != null) o["b"] = rec["b"];
            if (rec["h"] != null) o["h"] = rec["h"];
            return o.ToString(Formatting.None);
        }

        /// <summary>列出这个实体相对基线有哪些变化。空列表表示没变。</summary>
        private static List<string> Changes(JObject prev, Entity e, Transaction tr, string type)
        {
            var list = new List<string>();

            if (!string.Equals((prev["t"] ?? "").ToString(), type, StringComparison.OrdinalIgnoreCase))
                list.Add("type");

            if (!string.Equals((prev["l"] ?? "").ToString(), e.Layer, StringComparison.Ordinal))
                list.Add("layer");

            var c = Dxf.ColorOf(e);
            var pc = prev["c"] == null ? c : prev["c"].Value<int>();
            if (pc != c) list.Add("color");

            var ex = Dxf.ExtentsOf(e);
            var pb = prev["b"] as JArray;
            if (ex.HasValue)
            {
                var nb = BoxJson(ex.Value);
                if (pb == null || !JToken.DeepEquals(pb, nb)) list.Add("bbox");
            }
            else if (pb != null)
            {
                list.Add("bbox");   // 原来有范围、现在没有了
            }

            var text = Dxf.TextOf(e, tr);
            var ph = (prev["h"] ?? "").ToString();
            var nh = string.IsNullOrEmpty(text) ? "" : ShortHash(text);
            if (!string.Equals(ph, nh, StringComparison.Ordinal)) list.Add("text");

            return list;
        }

        private static JArray BoxJson(Extents3d ex)
        {
            return new JArray(
                Round4(ex.MinPoint.X), Round4(ex.MinPoint.Y),
                Round4(ex.MaxPoint.X), Round4(ex.MaxPoint.Y));
        }

        private static double Round4(double v)
        {
            // 四位小数：毫米图里够用（0.1 微米），也把浮点噪声抹平，
            // 否则同一个没动过的实体两次快照会因为末位抖动被判成"改过"。
            return Math.Round(v, 4);
        }

        private static HashSet<string> HandleSet(JToken t)
        {
            var arr = t as JArray;
            if (arr == null || arr.Count == 0) return null;

            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var x in arr)
            {
                var s = (x ?? "").ToString().Trim();
                if (s.Length > 0) set.Add(s);
            }
            return set.Count == 0 ? null : set;
        }

        private static string BaselinePath(string file)
        {
            var dir = Path.Combine(DataRoot.Dir, "baseline");
            return Path.Combine(dir, PathHash(file) + ".json");
        }

        private static string PathHash(string path)
        {
            using (var sha = SHA1.Create())
            {
                var b = sha.ComputeHash(Encoding.UTF8.GetBytes((path ?? "").Trim().ToLowerInvariant()));
                var sb = new StringBuilder();
                for (var i = 0; i < 8; i++) sb.Append(b[i].ToString("x2"));
                return sb.ToString();
            }
        }

        private static string ShortHash(string text)
        {
            using (var sha = SHA1.Create())
            {
                var b = sha.ComputeHash(Encoding.UTF8.GetBytes(text ?? ""));
                var sb = new StringBuilder();
                for (var i = 0; i < 6; i++) sb.Append(b[i].ToString("x2"));
                return sb.ToString();
            }
        }

        private static JArray SortedCounts(Dictionary<string, int> d)
        {
            var arr = new JArray();
            foreach (var kv in d.OrderByDescending(k => k.Value).ThenBy(k => k.Key, StringComparer.Ordinal))
                arr.Add(new JObject { ["type"] = kv.Key, ["count"] = kv.Value });
            return arr;
        }

        /// <summary>累加包围盒。空 Box（没加过任何范围）在输出时给 null，别给 0。</summary>
        private sealed class Box
        {
            private bool _has;
            private double _minX, _minY, _maxX, _maxY;

            public void Add(Extents3d ex)
            {
                if (double.IsNaN(ex.MinPoint.X) || double.IsNaN(ex.MaxPoint.X)) return;
                if (!_has)
                {
                    _minX = ex.MinPoint.X; _minY = ex.MinPoint.Y;
                    _maxX = ex.MaxPoint.X; _maxY = ex.MaxPoint.Y;
                    _has = true;
                    return;
                }
                if (ex.MinPoint.X < _minX) _minX = ex.MinPoint.X;
                if (ex.MinPoint.Y < _minY) _minY = ex.MinPoint.Y;
                if (ex.MaxPoint.X > _maxX) _maxX = ex.MaxPoint.X;
                if (ex.MaxPoint.Y > _maxY) _maxY = ex.MaxPoint.Y;
            }

            public void Merge(Box other)
            {
                if (other == null || !other._has) return;
                if (!_has)
                {
                    _minX = other._minX; _minY = other._minY;
                    _maxX = other._maxX; _maxY = other._maxY;
                    _has = true;
                    return;
                }
                if (other._minX < _minX) _minX = other._minX;
                if (other._minY < _minY) _minY = other._minY;
                if (other._maxX > _maxX) _maxX = other._maxX;
                if (other._maxY > _maxY) _maxY = other._maxY;
            }

            public JObject ToJObject()
            {
                if (!_has) return null;
                return new JObject
                {
                    ["min_x"] = Round4(_minX),
                    ["min_y"] = Round4(_minY),
                    ["max_x"] = Round4(_maxX),
                    ["max_y"] = Round4(_maxY),
                    ["width"] = Round4(_maxX - _minX),
                    ["height"] = Round4(_maxY - _minY)
                };
            }
        }

        private sealed class LayerBox
        {
            public int Count;
            public readonly Box Box = new Box();
        }
    }
}
