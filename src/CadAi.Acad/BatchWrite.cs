using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.DatabaseServices;
using Newtonsoft.Json.Linq;

namespace CadAi.Acad
{
    /// <summary>
    /// 批量写操作的统一语义：**先预检、全通过才执行、执行期失败整批回滚**。
    ///
    /// 为什么不沿用「逐条 try/catch、失败就 continue」：
    /// 改到一半的图纸是无效状态 —— 用户看不出哪几处改了、哪几处没改，比完全没改更难收场。
    /// 而全局失败判据 `StepTitles.Failed()` 只认 `error` / `status` 两个键，
    /// 原来的返回体两个都没有，于是「5 个全失败」也会被判成功、前端打绿勾。
    ///
    /// 预检分两层（业界叫 phased validation）：
    ///   **第一层 参数**：op / scale / layer 之类。错一条就停 —— 参数错了每一项都会失败，
    ///                  一次报 100 条同样的话是噪音，不是信息。
    ///   **第二层 目标**：每个 handle 单独查。这些检查彼此正交，所以**一次报全** ——
    ///                  否则用户改一个提交一次，改十个提交十次。
    /// </summary>
    internal static class BatchWrite
    {
        internal const string OkState = "ok";
        internal const string FailState = "failed";
        internal const string SkipState = "skipped";

        internal sealed class Item
        {
            public string Target;
            public string State;
            public string Error;

            public static Item Ok(string target)
            {
                return new Item { Target = target, State = OkState };
            }

            public static Item Fail(string target, string error)
            {
                return new Item { Target = target, State = FailState, Error = error };
            }

            public static Item Skip(string target, string reason)
            {
                return new Item { Target = target, State = SkipState, Error = reason };
            }
        }

        /// <summary>
        /// handle 列表去重（保序）。
        ///
        /// 不去重会**把同一个目标执行多次**：move 传 [A,A] 位移叠加成两倍、
        /// copy 画两个副本、delete 第二次撞"已删除"、
        /// replace_text 把 changed_texts 算成两倍。
        /// 而返回体照样说 succeeded，属于静默错误 —— 用户只看数字看不出。
        ///
        /// 空串不去掉：交给预检报"handle 是空串"，比悄悄吞掉安全。
        /// </summary>
        internal static List<string> DedupeHandles(IEnumerable<string> raw, out int removed)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var list = new List<string>();
            removed = 0;

            if (raw != null)
                foreach (var s in raw)
                {
                    var h = (s ?? "").Trim();
                    if (!seen.Add(h)) { removed++; continue; }
                    list.Add(h);
                }

            return list;
        }

        /// <summary>
        /// 第二层预检：一批 handle 能不能改。
        /// 只读打开、不改任何东西；一次把所有问题报全。
        /// 返回的列表与入参顺序一一对应。
        /// </summary>
        internal static List<Item> PrecheckHandles(Transaction tr, Database db, IEnumerable<string> handles)
        {
            var items = new List<Item>();
            LayerTable lt = null;
            try { lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead, false); }
            catch { }

            foreach (var raw in handles)
            {
                var h = (raw ?? "").Trim();
                if (h.Length == 0) { items.Add(Item.Fail("(空)", "handle 是空串")); continue; }

                ObjectId id;
                try { id = Dxf.HandleToId(db, h); }
                catch { items.Add(Item.Fail(h, "handle 格式不合法")); continue; }
                if (id.IsNull) { items.Add(Item.Fail(h, "handle 不存在")); continue; }

                Entity ent = null;
                try { ent = tr.GetObject(id, OpenMode.ForRead, false) as Entity; }
                catch (Exception ex) { items.Add(Item.Fail(h, "打不开：" + ex.Message)); continue; }
                if (ent == null) { items.Add(Item.Fail(h, "不是实体（可能是图层/块定义等非图元对象）")); continue; }

                var layer = ent.Layer ?? "0";

                // 外部参照来的实体：名字形如 "参照名|图层名"，只读，改了也不进本图
                if (layer.IndexOf('|') >= 0)
                {
                    items.Add(Item.Fail(h, "属于外部参照（图层 " + layer + "），不能直接改"));
                    continue;
                }

                if (lt != null)
                {
                    try
                    {
                        if (lt.Has(layer))
                        {
                            var ltr = tr.GetObject(lt[layer], OpenMode.ForRead, false) as LayerTableRecord;
                            if (ltr != null && ltr.IsLocked && !ltr.IsFrozen)
                            {
                                items.Add(Item.Fail(h, "图层 " + layer + " 已锁定"));
                                continue;
                            }
                        }
                    }
                    catch { }
                }

                items.Add(Item.Ok(h));
            }

            return items;
        }

        internal static bool AnyFailed(List<Item> items)
        {
            foreach (var it in items) if (it.State == FailState) return true;
            return false;
        }

        /// <summary>失败时把没尝试过的项标成 skipped，让调用方知道"不是它们的问题"。</summary>
        internal static void MarkRestSkipped(List<Item> items, string reason)
        {
            foreach (var it in items)
                if (it.State == OkState) { it.State = SkipState; it.Error = reason; }
        }

        /// <summary>
        /// 折成统一返回体。**没有 failed 时 status=ok；有 failed 时 status=error**，
        /// 这样 <see cref="CadAi.Core.StepTitles.Failed"/> 只认 error/status 也能正确判失败。
        /// </summary>
        internal static JObject Result(string action, List<Item> items, bool rolledBack, string note)
        {
            int ok = 0, failed = 0, skipped = 0;
            var arr = new JArray();

            foreach (var it in items)
            {
                var o = new JObject
                {
                    ["index"] = arr.Count,
                    ["target"] = it.Target,
                    ["status"] = it.State
                };
                if (!string.IsNullOrEmpty(it.Error)) o["error"] = it.Error;
                arr.Add(o);

                if (it.State == OkState) ok++;
                else if (it.State == FailState) failed++;
                else skipped++;
            }

            var res = new JObject
            {
                ["action"] = action,
                ["status"] = failed > 0 ? "error" : "ok",
                ["ok"] = failed == 0,
                ["summary"] = new JObject
                {
                    ["total"] = items.Count,
                    ["succeeded"] = ok,
                    ["failed"] = failed,
                    ["skipped"] = skipped
                },
                ["items"] = arr
            };

            // 向后兼容：外部脚本和测试还在读这两个顶层计数字段
            res["succeeded"] = ok;
            res["failed"] = failed;

            if (rolledBack)
            {
                res["rolled_back"] = true;
                res["note"] = note ?? "整批已回滚，图纸没有任何改动（包括失败之前的成功项）。";
            }
            else if (!string.IsNullOrEmpty(note))
            {
                res["note"] = note;
            }

            if (failed > 0)
            {
                res["code"] = "BATCH_FAILED";
                res["outcome"] = "not_applied";   // 整批回滚，图没留半截改动
                res["retryable"] = true;
                res["error"] = "有 " + failed + " 个目标失败，整批未提交（共 " + items.Count + " 个）";
                res["suggestion"] = "按 items 里 status=failed 的 error 逐个修正，或先剔掉这些 handle 再重试。";
            }

            return res;
        }
    }
}
