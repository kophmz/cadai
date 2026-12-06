using System;
using System.Collections.Generic;
using System.Text;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Newtonsoft.Json.Linq;

namespace CadAi.Acad
{
    /// <summary>
    /// 扩展工具示例：量算 + 批量改文字。
    ///
    /// 这是一个独立的 partial 文件，加工具时**不需要动原有文件**：
    ///   1. 在本文件里写一个 private JObject Xxx(Transaction tr, Document doc, JObject a)
    ///   2. 在 AcadToolHost.Execute 的 switch 里加一行 case
    ///   3. 在 CadAi.Core/Web/tools.json 里加对应的 schema
    ///   4. 在 ChatSession.BuildSystemPrompt 的【可用工具】清单里补上名字
    /// </summary>
    internal sealed partial class AcadToolHost
    {
        // ---------- 量算 ----------

        private JObject Measure(Transaction tr, Document doc, JObject a)
        {
            var fromArr = a["from"] as JArray;
            var toArr = a["to"] as JArray;

            // 模式一：两点距离
            if (fromArr != null && toArr != null)
            {
                var p1 = ToPoint(fromArr);
                var p2 = ToPoint(toArr);
                double dx = p2.X - p1.X;
                double dy = p2.Y - p1.Y;
                double dz = p2.Z - p1.Z;
                double dist = p1.DistanceTo(p2);

                double ang = Math.Atan2(dy, dx) * 180.0 / Math.PI;
                if (ang < 0) ang += 360.0;

                return new JObject
                {
                    ["mode"] = "distance",
                    ["distance"] = Math.Round(dist, 4),
                    ["dx"] = Math.Round(dx, 4),
                    ["dy"] = Math.Round(dy, 4),
                    ["dz"] = Math.Round(dz, 4),
                    ["angle_deg"] = Math.Round(ang, 4),
                    ["note"] = "角度从 +X 轴逆时针起算，0-360 度"
                };
            }

            // 模式二：汇总一批实体
            var handlesArr = a["handles"] as JArray;
            if (handlesArr == null || handlesArr.Count == 0)
                return ErrObj("measure 需要 handles 数组，或者 from + to 两个点");

            var db = doc.Database;
            int ok = 0, failed = 0, lenCount = 0, areaCount = 0;
            double totalLen = 0, totalArea = 0;
            var errors = new JArray();
            var byType = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            foreach (var token in handlesArr)
            {
                var h = token.ToString();
                var id = Dxf.HandleToId(db, h);
                if (id.IsNull) { failed++; errors.Add(h + ": handle 不存在"); continue; }

                var ent = tr.GetObject(id, OpenMode.ForRead, false) as Entity;
                if (ent == null) { failed++; errors.Add(h + ": 不是实体"); continue; }

                ok++;
                var t = Dxf.TypeName(ent);
                byType[t] = (byType.ContainsKey(t) ? byType[t] : 0) + 1;

                var len = Dxf.LengthOf(ent);
                if (len.HasValue) { totalLen += len.Value; lenCount++; }

                var area = Dxf.AreaOf(ent);
                if (area.HasValue) { totalArea += area.Value; areaCount++; }
            }

            return new JObject
            {
                ["mode"] = "entities",
                ["count"] = ok,
                ["failed"] = failed,
                ["total_length"] = Math.Round(totalLen, 4),
                ["length_count"] = lenCount,
                ["total_area"] = Math.Round(totalArea, 4),
                ["area_count"] = areaCount,
                ["by_type"] = ToCountArray(byType, "type"),
                ["errors"] = errors,
                ["note"] = "只有能算出长度/面积的类型才计入总和，length_count / area_count 是参与统计的实体数"
            };
        }

        // ---------- 批量改文字 ----------

        private JObject ReplaceText(Transaction tr, Document doc, JObject a)
        {
            var find = (a["find"] ?? "").ToString();
            if (find.Length == 0)
                return ErrObj("ARGS_REQUIRED", "find 不能为空",
                    "给出要查的文字；不确定就先 find_entities 用 text_contains 子串查一下实际内容。");

            var repl = a["replace"] != null ? a["replace"].ToString() : "";
            bool substring = a["substring"] != null && a["substring"].Value<bool>();
            bool matchCase = a["match_case"] != null && a["match_case"].Value<bool>();
            // 默认只预览，防止一句"把 XX 改成 YY"直接把整张图改坏
            bool dryRun = a["dry_run"] == null || a["dry_run"].Value<bool>();
            bool confirm = a["confirm"] != null && a["confirm"].Value<bool>();

            if (!dryRun && !confirm)
                return ErrObj("CONFIRM_REQUIRED",
                    "实际写入需要 confirm=true。",
                    "先用 dry_run=true（默认）预览命中数量，把数量和样例给用户看，同意后再以 dry_run=false + confirm=true 调用。");

            if (find == repl)
                return ErrObj("INVALID_ARGS", "find 与 replace 相同，没有意义",
                    "要删除这段文字就把 replace 传空字符串。");

            var cmp = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            var db = doc.Database;

            // 收集候选实体
            var candidates = new List<Entity>();

            var handlesArr = a["handles"] as JArray;
            var badHandles = new JArray();   // 传了但找不到的 handle：不能静默丢，要报给调用方
            if (handlesArr != null && handlesArr.Count > 0)
            {
                // 去重：同一 handle 传两次会把 changed_texts 算成两倍、samples 里出现重复项
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var token in handlesArr)
                {
                    var hs = token.ToString().Trim();
                    if (!seen.Add(hs)) continue;

                    var id = Dxf.HandleToId(db, hs);
                    if (id.IsNull) { badHandles.Add(hs); continue; }
                    var ent = dryRun
                        ? tr.GetObject(id, OpenMode.ForRead, false) as Entity
                        : tr.GetObject(id, OpenMode.ForWrite, false) as Entity;
                    if (ent != null) candidates.Add(ent);
                }
            }
            else
            {
                var f = Filter.From(a);
                if (!f.HasAny)
                    return ErrObj("FILTER_REQUIRED",
                        "必须给 handles，或至少一个过滤条件，避免误改全图",
                        "给 handles，或加 layer / type / text_contains / block_name / color / xdata_app / xdata_contains 之一。",
                        DetailAvailable("handles", "layer", "type", "text_contains", "block_name", "color", "xdata_app", "xdata_contains"));
                foreach (var e in AllEntities(tr, doc))
                    if (f.Match(e, tr)) candidates.Add(e);
            }

            // 故意收完再判：MaxScan 是防"不带条件改全图"的安全阀，不是性能保护。
            // 报错要把真实命中数给出去，模型才知道范围宽到什么程度、该收窄多少；
            // 在匹配循环里提前 break 只能报 2001，反而说不出真实规模。
            const int MaxScan = 2000;
            if (candidates.Count > MaxScan)
                return ErrObj("FILTER_TOO_BROAD",
                    "命中 " + candidates.Count + " 个实体，超过上限 " + MaxScan + "。",
                    "加更严格的过滤条件（layer / 更长的 text_contains），不要一次改全图。",
                    new JObject { ["count"] = candidates.Count, ["valid_range"] = new JObject { ["max"] = MaxScan } });

            // ★ 走 filter 分支时，候选实体是 AllEntities 用 ForRead 打开的（只读）。
            // 直接 slot.Set 会触发 AutoCAD 原生断言 dbobji.cpp eNotOpenForWrite，**CAD 直接崩**。
            // handles 分支按 dryRun 选了模式，filter 分支没有 —— 这里统一补升级。
            if (!dryRun)
            {
                foreach (var ent in candidates)
                {
                    try { if (!ent.IsWriteEnabled) ent.UpgradeOpen(); }
                    catch { /* 个别对象升级不了就到 Set 时再报，不因一个坏对象整批不做 */ }
                }
            }

            int matchedEntities = 0, changedTexts = 0;
            var samples = new JArray();
            var items = new List<BatchWrite.Item>();

            // 预演存指纹、执行比指纹：中间有人改过图就拒绝，别基于过期前提动手。
            var planSig = PlanGuard.Sign(candidates, tr);
            if (dryRun)
            {
                PlanGuard.Save(doc, "replace_text", planSig);
            }
            else
            {
                var stale = PlanGuard.Check(doc, "replace_text", planSig);
                if (stale != null) return stale;
            }

            // 第一遍：只取文字槽、不写值。取不到的攒起来一次报全，
            // 不要「改到第 50 个才发现第 30 个有问题」——那是半改状态。
            var plan = new List<KeyValuePair<Entity, List<TextSlot>>>();
            int dimSkipped = 0;
            foreach (var ent in candidates)
            {
                // 标注不提供文字槽：改标注文字会让文字和测量值脱钩，而 replace_text 是
                // 批量替换，误伤面积大。明确跳过并计数，不静默吞掉（否则就是
                // 「筛选命中、写入改不动」那种最坑的状态）。
                if (ent is Dimension) { dimSkipped++; continue; }

                string hh = "";
                try { hh = ent.Handle.ToString(); } catch { }
                try
                {
                    var slots = TextSlots(ent, tr, !dryRun);
                    plan.Add(new KeyValuePair<Entity, List<TextSlot>>(ent, slots));
                    items.Add(BatchWrite.Item.Ok(hh));
                }
                catch (Exception ex)
                {
                    items.Add(BatchWrite.Item.Fail(hh, ex.Message));
                }
            }

            if (BatchWrite.AnyFailed(items))
            {
                BatchWrite.MarkRestSkipped(items, "未执行：同批有其他实体取不到文字，整批不改");
                var bad = BatchWrite.Result("replace_text", items, true,
                    dryRun
                        ? "预览阶段就发现了问题，图纸本来就没改。按 items 里 status=failed 的 error 收窄过滤条件后重试。"
                        : "有实体取不到文字，一处都没改。按 items 里 status=failed 的 error 收窄过滤条件后重试。");
                bad["dry_run"] = dryRun;
                bad["applied"] = false;
                bad["matched_entities"] = 0;
                bad["changed_texts"] = 0;
                return bad;
            }

            // 第二遍：算替换、写值。这里不再逐条吞异常，失改由上抛让外层事务回滚。
            for (int i = 0; i < plan.Count; i++)
            {
                var ent = plan[i].Key;
                bool hit = false;

                foreach (var slot in plan[i].Value)
                {
                    var next = ApplyReplace(slot.Old, find, repl, substring, cmp);
                    if (next == null) continue;

                    hit = true;
                    changedTexts++;

                    if (samples.Count < 8)
                    {
                        samples.Add(new JObject
                        {
                            ["handle"] = EntHandle(ent),
                            ["type"] = Dxf.TypeName(ent),
                            ["old"] = Clip(slot.Old),
                            ["new"] = Clip(next)
                        });
                    }

                    if (!dryRun) slot.Set(next);
                }

                if (hit) matchedEntities++;
            }

            var result = BatchWrite.Result("replace_text", items, false,
                dryRun
                    ? "这是预览，图纸没有任何改动。"
                    : "已修改 " + changedTexts + " 处文字（涉及 " + matchedEntities + " 个实体）。");
            result["dry_run"] = dryRun;
            result["applied"] = !dryRun;
            result["matched_entities"] = matchedEntities;
            result["changed_texts"] = changedTexts;   // 向后兼容
            // 传了但找不到的 handle 要如实报，不能静默丢——调用方以为全改了，实际漏了几个
            result["failed"] = badHandles.Count;
            if (badHandles.Count > 0)
            {
                result["bad_handles"] = badHandles;
                result["note_bad_handles"] = badHandles.Count + " 个 handle 在图里找不到"
                    + "（可能已删除、来自别的图纸，或撤销后旧 handle 失效）。这些被跳过，其余照常处理。";
            }
            if (samples.Count > 0) result["samples"] = samples;
            if (dimSkipped > 0)
            {
                result["dimensions_skipped"] = dimSkipped;
                result["dimensions_note"] = "跳过了 " + dimSkipped + " 个标注：改标注文字会让文字和测量值脱钩，工具不代改。"
                    + "要改先用 query_entity 看清 dimension_text / measurement，再人工决定。";
            }
            if (dryRun)
                result["note"] = "这只是预览，图纸没有任何改动。确认数量和样例无误后，用 dry_run=false 且 confirm=true 再调用一次才会真正写入。";
            return result;
        }

        /// <summary>读 handle，坏对象不抛。</summary>
        private static string EntHandle(Entity ent)
        {
            try { return ent.Handle.ToString(); } catch { return ""; }
        }

        /// <summary>实体里可替换的文字槽位。limitReached 时只读打开，避免预览阶段产生写锁。</summary>
        private static List<TextSlot> TextSlots(Entity ent, Transaction tr, bool forWrite)
        {
            var list = new List<TextSlot>();

            // 要写就先确保可写。原来这里算了个 mode 变量却从没用过 ——
            // 真正写入前的升级全靠调用点顺手补的循环，少一处就是
            // dbobji.cpp eNotOpenForWrite（原生断言，托管 catch 抓不住，CAD 直接退）。
            // 把责任收到这里，调用点漏了也不会崩。
            if (forWrite && !ent.IsWriteEnabled)
            {
                try { ent.UpgradeOpen(); } catch { /* 升不了级会在 Set 时报，交给外层事务回滚 */ }
            }

            var t = ent as DBText;
            if (t != null)
            {
                list.Add(new TextSlot { Old = t.TextString, Set = v => t.TextString = v });
                return list;
            }

            var mt = ent as MText;
            if (mt != null)
            {
                // MText.Text 是只读的，只有 Contents 可写；Contents 可能含 \fSimSun|b0 这类格式码，
                // 所以匹配按完全一致或子串，替换只动匹配到的那一段，格式码原样保留。
                list.Add(new TextSlot { Old = mt.Contents, Set = v => mt.Contents = v });
                return list;
            }

            var ar = ent as AttributeReference;
            if (ar != null)
            {
                list.Add(new TextSlot { Old = ar.TextString, Set = v => ar.TextString = v });
                return list;
            }

            var br = ent as BlockReference;
            if (br != null)
            {
                foreach (ObjectId aid in br.AttributeCollection)
                {
                    // 统一「先只读、再按需升级」：直接 GetObject(ForWrite) 对已被打开过的对象
                    // 拿到的是只读副本，写它同样会走原生断言（和整批那次崩溃同一个根因）。
                    var at = tr.GetObject(aid, OpenMode.ForRead, false) as AttributeReference;
                    if (at == null) continue;
                    if (forWrite && !at.IsWriteEnabled) at.UpgradeOpen();

                    var captured = at;
                    list.Add(new TextSlot { Old = captured.TextString, Set = v => captured.TextString = v });
                }
            }

            return list;
        }

        /// <summary>不匹配返回 null；匹配返回替换后的文本。</summary>
        private static string ApplyReplace(string old, string find, string repl, bool substring, StringComparison cmp)
        {
            if (old == null) return null;

            // 精确匹配：忽略首尾空白（MText 常见结尾换行）
            if (!substring)
                return string.Equals(old.Trim(), find.Trim(), cmp) ? repl : null;

            if (old.IndexOf(find, cmp) < 0) return null;

            // 手写替换，避免 Regex 特殊字符（块名、编码里常见 - . ( )）出问题
            var sb = new StringBuilder(old.Length + 16);
            int i = 0;
            while (true)
            {
                int j = old.IndexOf(find, i, cmp);
                if (j < 0) { sb.Append(old, i, old.Length - i); break; }
                sb.Append(old, i, j - i);
                sb.Append(repl);
                i = j + find.Length;
                if (i > old.Length) break;
            }
            return sb.ToString();
        }

        private static string Clip(string s)
        {
            if (s == null) return null;
            s = s.Replace("\r", " ").Replace("\n", " ");
            return s.Length <= 60 ? s : s.Substring(0, 60) + "…";
        }

        private sealed class TextSlot
        {
            public string Old;
            public Action<string> Set;
        }
    }
}
