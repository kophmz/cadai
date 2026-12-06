using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Newtonsoft.Json.Linq;

namespace CadAi.Acad
{
    /// <summary>
    /// 写入账簿：记录 CadAI 每个写工具「改动前是什么样」和「新建了哪些对象」，
    /// 让 undo 能撤销自己做过的事。
    ///
    /// 为什么不用 CAD 自带的 UNDO 命令：工具调用跑在 Application.Idle，也就是「应用上下文」。
    /// 这个上下文里发不出命令——SendStringToExecute 只是把字符串排队、实测不执行；
    /// ExecuteInCommandContextAsync 也不稳定（2026-11-24 真机约 20 次实验只成功 2 次，且不可复现）。
    /// 所以改成纯托管 API 记账：不碰命令队列，结果确定。
    ///
    /// 代价（必须写进工具返回，不能瞒）：撤销只能覆盖 CadAI 自己做的改动；
    /// 恢复出来的对象会拿到新 handle，因为 AutoCAD 不允许改写 handle。
    /// </summary>
    internal static class AcadJournal
    {
        private const int MaxEntries = 50;

        internal sealed class Snapshot
        {
            public string Handle;
            public ObjectId SpaceId;   // 原实体所在空间（modelspace / 某个布局）
            public Entity Copy;        // 改动前的游离副本
        }

        internal sealed class Entry
        {
            public string Tool;
            public string Op;
            public DateTime At;
            public List<Snapshot> Before = new List<Snapshot>();
            public List<string> Created = new List<string>();

            /// <summary>set_layer_state 改的是图层记录本身，不是实体，所以单独存状态快照。</summary>
            public List<LayerSnap> LayersBefore = new List<LayerSnap>();

            /// <summary>set_style_font 改的是文字样式记录的字体名。</summary>
            public List<StyleSnap> StylesBefore = new List<StyleSnap>();

            public bool Pushed;

            public void DisposeCopies()
            {
                foreach (var s in Before)
                {
                    try { if (s.Copy != null) s.Copy.Dispose(); } catch { }
                    s.Copy = null;
                }
            }
        }

        /// <summary>图层状态快照。只存"会被 set_layer_state 改"的三个开关。</summary>
        internal sealed class LayerSnap
        {
            public string Name;
            public bool IsOff;
            public bool IsFrozen;
            public bool IsLocked;
        }

        /// <summary>文字样式字体快照。</summary>
        internal sealed class StyleSnap
        {
            public string Name;
            public string Font;
            public string BigFont;
        }

        /// <summary>账簿挂在这个对象上，随 Document 一起活、一起死。</summary>
        internal sealed class Ledger
        {
            public List<Entry> Entries = new List<Entry>();

            /// <summary>
            /// 旧 handle → 恢复后的新 handle。必须挂在账簿上跨调用存活：
            /// draw → delete → undo → undo 是两次独立调用，只在单次调用内建别名等于没建。
            /// </summary>
            public Dictionary<string, string> Alias =
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        private const string UserDataKey = "CadAI.WriteJournal";

        // 只在拿不到 UserData 的极端情况下用（那时同进程共用一本账，比彻底记不上强）
        private static readonly Ledger Fallback = new Ledger();

        // 账簿必须挂在 Document 上，不能用 Database 当键：
        // 真机实测（2026-11-24 / R25.1）Document.Database 每次取都可能是新包装实例，
        // 同一次会话里 push 和 undo 拿到的 hash 不同，账就"记进去了、撤不出来"。
        // Document 本身跨调用稳定，UserData（只读的 Hashtable）是官方留给插件挂数据的口子。
        private static Ledger Of(Document doc)
        {
            System.Collections.Hashtable bag = null;
            try { bag = doc.UserData; } catch { }
            if (bag == null) return Fallback;

            var box = bag[UserDataKey] as Ledger;
            if (box == null)
            {
                box = new Ledger();
                bag[UserDataKey] = box;
            }
            return box;
        }

        /// <summary>
        /// 最近一次恢复失败的原因。只在确实有对象没恢复时返回给调用方。
        /// 每次 Undo 开始必须清空：否则这一次没有失败、上一次的残留原因会被挂到本次 warning 上。
        /// </summary>
        internal static string LastError = "";

        /// <summary>哪些工具的改动可以被账簿撤销。</summary>
        public static bool IsWriteTool(string tool)
        {
            switch (tool)
            {
                case "draw_entities":
                case "transform_entities":
                case "delete_entity":
                case "replace_text":
                case "annotate_coordinate":
                case "apply_ops":
                case "set_layer_state":
                case "set_style_font":
                case "trace_boundary":   // 只有 write=true 才真写，见 TryCapture 的特判
                    return true;
                default:
                    return false;
            }
        }

        // ---------- 记录 ----------

        /// <summary>
        /// 执行前把参数里点名的实体拍一份快照。必须在写事务开始之前调用。
        /// 只做只读打开、不改任何东西；失败也绝不抛，宁可少记也不影响主流程。
        /// </summary>
        public static Entry TryCapture(Document doc, string tool, JObject args)
        {
            // trace_boundary 默认只读（write=false），只在真写时才需要快照
            if (tool == "trace_boundary")
            {
                var w = args == null ? null : args["write"];
                if (w == null || w.Type == JTokenType.Null || !w.Value<bool>()) return null;
            }

            if (!IsWriteTool(tool)) return null;

            var entry = new Entry { Tool = tool, At = DateTime.Now };
            if (args != null)
            {
                var op = args["op"];
                if (op != null) entry.Op = op.ToString();
            }

            // 这两个工具改的不是实体，走状态快照（成本是一次遍历，几十条记录）
            if (tool == "set_layer_state")
            {
                CaptureLayers(doc, entry, args);
                return entry;
            }
            if (tool == "set_style_font")
            {
                CaptureStyles(doc, entry);
                return entry;
            }

            try
            {
                var handles = new List<string>();
                CollectHandleStrings(args, handles);
                if (handles.Count == 0) return entry;   // draw_entities 之类：没有既有实体要备份

                var db = doc.Database;
                using (var tr = db.TransactionManager.StartTransaction())
                {
                    foreach (var h in handles.Distinct())
                    {
                        try
                        {
                            var id = Dxf.HandleToId(db, h);
                            if (id.IsNull) continue;
                            var ent = tr.GetObject(id, OpenMode.ForRead, false) as Entity;
                            if (ent == null) continue;

                            var copy = ent.Clone() as Entity;
                            if (copy == null) continue;

                            entry.Before.Add(new Snapshot
                            {
                                Handle = h,
                                SpaceId = ent.OwnerId,
                                Copy = copy
                            });
                        }
                        catch { }
                    }
                    tr.Commit();
                }

            }
            catch (Exception ex)
            {
                // 快照失败不阻断执行，但要在返回里如实标记"这一步不可撤销"
                LastError = "capture: " + ex.GetType().Name + ": " + ex.Message;
            }

            return entry;
        }

        /// <summary>
        /// 全量快照图层状态（几十条记录，成本可忽略）。
        /// 撤销时只恢复「与快照不同」的那些 —— 用户没碰过的图层不会被误改回去。
        /// </summary>
        private static void CaptureLayers(Document doc, Entry entry, JObject args)
        {
            // 只记这次真正会动的图层：全量快照比差异会把用户事后手改的其它图层一并改回，
            // 违背 D-1「不撤手动操作」。args 没指定图层（全图操作）时才退回全量。
            HashSet<string> only = null;
            var larr = args == null ? null : args["layers"] as JArray;
            if (larr != null && larr.Count > 0)
            {
                only = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var x in larr)
                {
                    var t = (x ?? "").ToString().Trim();
                    if (t.Length > 0) only.Add(t);
                }
            }

            try
            {
                var db = doc.Database;
                using (var tr = db.TransactionManager.StartTransaction())
                {
                    var lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead, false);
                    foreach (ObjectId id in lt)
                    {
                        var ltr = tr.GetObject(id, OpenMode.ForRead, false) as LayerTableRecord;
                        if (ltr == null) continue;
                        if (only != null && !only.Contains(ltr.Name)) continue;
                        entry.LayersBefore.Add(new LayerSnap
                        {
                            Name = ltr.Name,
                            IsOff = ltr.IsOff,
                            IsFrozen = ltr.IsFrozen,
                            IsLocked = ltr.IsLocked
                        });
                    }
                    tr.Commit();
                }
            }
            catch (Exception ex) { LastError = "capture layers: " + ex.Message; }
        }

        private static void CaptureStyles(Document doc, Entry entry)
        {
            try
            {
                var db = doc.Database;
                using (var tr = db.TransactionManager.StartTransaction())
                {
                    var st = (TextStyleTable)tr.GetObject(db.TextStyleTableId, OpenMode.ForRead, false);
                    foreach (ObjectId id in st)
                    {
                        var rec = tr.GetObject(id, OpenMode.ForRead, false) as TextStyleTableRecord;
                        if (rec == null) continue;
                        entry.StylesBefore.Add(new StyleSnap
                        {
                            Name = rec.Name,
                            Font = rec.FileName ?? "",
                            BigFont = rec.BigFontFileName ?? ""
                        });
                    }
                    tr.Commit();
                }
            }
            catch (Exception ex) { LastError = "capture styles: " + ex.Message; }
        }

        /// <summary>把结果里新建的 handle 记进账簿。事务已提交后调用。</summary>
        public static void Push(Document doc, Entry entry, JObject result)
        {
            if (entry == null || entry.Pushed || result == null) return;
            entry.Pushed = true;

            try
            {
                var effect = HasEffect(result);
                CollectCreatedHandles(result, entry.Created);

                if (!effect) { entry.DisposeCopies(); return; }

                if (entry.Before.Count == 0 && entry.Created.Count == 0
                    && entry.LayersBefore.Count == 0 && entry.StylesBefore.Count == 0)
                {
                    entry.DisposeCopies();
                    return;
                }

                var list = Of(doc).Entries;
                list.Add(entry);

                while (list.Count > MaxEntries)
                {
                    var old = list[0];
                    list.RemoveAt(0);
                    old.DisposeCopies();
                }
            }
            catch (Exception ex)
            {
                LastError = "push: " + ex.GetType().Name + ": " + ex.Message;
                entry.DisposeCopies();
            }
        }

        /// <summary>apply_ops 是外层壳，子结果收在 LastBatchResults 里，单独喂进来。</summary>
        public static void PushBatch(Document doc, Entry entry, string rawJson, List<JObject> batchResults)
        {
            if (entry == null || entry.Pushed) return;

            JObject parsed = null;
            try { parsed = JObject.Parse(rawJson); } catch { }

            if (parsed != null && !HasEffect(parsed))
            {
                entry.Pushed = true;
                entry.DisposeCopies();
                return;
            }

            if (batchResults != null)
                foreach (var r in batchResults) CollectCreatedHandles(r, entry.Created);

            entry.Pushed = false;
            Push(doc, entry, parsed ?? new JObject { ["status"] = "ok" });
        }

        /// <summary>预演 / 整批回滚 / 一个都没改成功 = 没有可撤销的改动。</summary>
        internal static bool HasEffect(JObject r)
        {
            var dry = r["dry_run"];
            if (dry != null && dry.Type == JTokenType.Boolean && dry.Value<bool>()) return false;

            var status = r["status"];
            if (status != null && status.ToString() == "dry_run") return false;

            var rb = r["rolled_back"];
            if (rb != null && rb.Type == JTokenType.Boolean && rb.Value<bool>()) return false;

            var applied = r["applied"];
            if (applied != null && applied.Type == JTokenType.Boolean && !applied.Value<bool>()) return false;

            // replace_text 的 applied 表示"真的跑了"，命中 0 次时它也是 true，
            // 这种一步没改的调用不该占一个撤销步。
            if (NumOf(r, "matched_entities") == 0 && NumOf(r, "changed_texts") == 0
                && r["matched_entities"] != null)
                return false;

            // 图层状态工具：changed 是最权威的「改了几个图层」（冻结/锁定也计入）
            if (r["changed"] != null)
            {
                if (NumOf(r, "changed") == 0) return false;
            }
            // 老返回体没有 changed：退回看 turned_on / thawed / unlocked
            else if (r["turned_on"] != null || r["thawed"] != null || r["unlocked"] != null)
            {
                if (NumOf(r, "turned_on") + NumOf(r, "thawed") + NumOf(r, "unlocked") == 0)
                    return false;
            }

            // 全部失败：created / succeeded / deleted 都是 0 且没有新 handle
            int effect = NumOf(r, "created") + NumOf(r, "succeeded") + NumOf(r, "deleted") + NumOf(r, "applied");
            if (effect == 0 && !HasNonEmptyArray(r, "handles") && !HasNonEmptyArray(r, "new_handles"))
            {
                // transform 的 set_layer 之类只改属性，succeeded 会计数，不会落到这里
                if (NumOf(r, "failed") > 0) return false;
            }

            // trace_boundary：written=false 就是只读探测，没写任何东西
            var written = r["written"];
            if (written != null && written.Type == JTokenType.Boolean && !written.Value<bool>()) return false;

            return true;
        }

        private static int NumOf(JObject r, string key)
        {
            var t = r[key];
            if (t == null) return 0;
            int v;
            if (t.Type == JTokenType.Integer && int.TryParse(t.ToString(), out v)) return v;
            return 0;
        }

        private static bool HasNonEmptyArray(JObject r, string key)
        {
            var a = r[key] as JArray;
            return a != null && a.Count > 0;
        }

        // ---------- JSON 遍历 ----------

        private static void CollectHandleStrings(JToken token, List<string> into)
        {
            if (token == null) return;

            var obj = token as JObject;
            if (obj != null)
            {
                foreach (var p in obj.Properties())
                {
                    if (p.Name == "handles" || p.Name == "handle")
                    {
                        var arr = p.Value as JArray;
                        if (arr != null)
                        {
                            foreach (var t in arr)
                                if (t.Type == JTokenType.String) into.Add(t.ToString());
                        }
                        else if (p.Value.Type == JTokenType.String)
                        {
                            into.Add(p.Value.ToString());
                        }
                        continue;
                    }
                    CollectHandleStrings(p.Value, into);
                }
                return;
            }

            var arr2 = token as JArray;
            if (arr2 != null)
                foreach (var t in arr2) CollectHandleStrings(t, into);
        }

        /// <summary>
        /// 结果里「新建出来」的 handle。只认 handles / new_handles 两个键，
        /// 刻意不认单个 handle —— replace_text 的 samples 里每项都带 handle，
        /// 那是被修改的对象，不是新对象，认了就会在撤销时误删。
        /// </summary>
        private static void CollectCreatedHandles(JToken token, List<string> into)
        {
            if (token == null) return;

            var obj = token as JObject;
            if (obj != null)
            {
                foreach (var p in obj.Properties())
                {
                    if (p.Name == "new_handles" || p.Name == "handles")
                    {
                        var arr = p.Value as JArray;
                        if (arr != null)
                            foreach (var t in arr)
                                if (t.Type == JTokenType.String) into.Add(t.ToString());
                        continue;
                    }
                    CollectCreatedHandles(p.Value, into);
                }
                return;
            }

            var arr2 = token as JArray;
            if (arr2 != null)
                foreach (var t in arr2) CollectCreatedHandles(t, into);
        }

        // ---------- 撤销 ----------

        public static JObject Undo(Document doc, JObject a)
        {
            int steps = a["steps"] != null ? a["steps"].Value<int>() : 1;
            if (steps < 1) steps = 1;
            if (steps > 50) steps = 50;

            var db = doc.Database;
            var box = Of(doc);
            var list = box.Entries;

            if (list.Count == 0)
            {
                var det = new JObject { ["undoable_steps"] = 0 };

                return Err("NOTHING_TO_UNDO",
                    "账簿是空的：本次打开图纸后，CadAI 还没有做过任何写入。",
                    "要撤销你手动在 CAD 里做的操作，请用 AutoCAD 自己的 Ctrl+Z —— 那个不走 CadAI。",
                    det);
            }

            int n = Math.Min(steps, list.Count);
            var entries = list.Skip(list.Count - n).ToList();

            LastError = "";   // 必须清：否则上次的失败原因会被挂到本次结果上

            var report = new JArray();
            int erased = 0, restored = 0, skipped = 0;

            using (var tr = db.TransactionManager.StartTransaction())
            {
                try
                {
                    // 撤多步时会出现"先恢复、后又被更早一步删掉"的链：
                    // draw(A) → delete(A) → undo 两步，先恢复出 A'（新 handle），
                    // 再撤 draw 时只删原 handle A（已不存在），A' 就残留了。
                    // 别名表把 A→A' 记在账簿上，撤更早的步骤时连替代品一起删。
                    var alias = box.Alias;
                    if (alias.Count > 2000) alias.Clear();

                    // 从最新一步往回撤，语义才和用户脑子里的"撤销"一致
                    for (int i = entries.Count - 1; i >= 0; i--)
                    {
                        var e = entries[i];
                        int eErased = 0, eRestored = 0, eSkipped = 0;

                        foreach (var h in e.Created)
                        {
                            var r0 = EraseOne(tr, db, h);
                            if (r0 > 0) eErased++;
                            else if (r0 < 0) { eSkipped++; LastError = "erase " + h + " 失败"; }

                            // 这个对象如果曾被恢复成新 handle，替代品也要一起撤掉
                            string alt;
                            if (alias.TryGetValue(h, out alt))
                            {
                                if (EraseOne(tr, db, alt) > 0) eErased++;
                                alias.Remove(h);
                            }
                        }

                        foreach (var s in e.Before)
                        {
                            if (s.Copy == null) { eSkipped++; continue; }

                            try
                            {
                                // 改动前的那个对象如果还在（move / set_layer 这类），先删掉再放回原样
                                var id = Dxf.HandleToId(db, s.Handle);
                                if (!id.IsNull)
                                {
                                    // handle 已被删除时 GetObject 会抛 eWasErased（不是返回 null），
                                    // 这里必须单独吞掉，否则整条恢复被打断。
                                    Entity cur = null;
                                    try { cur = tr.GetObject(id, OpenMode.ForWrite, false) as Entity; }
                                    catch { }
                                    if (cur != null) { cur.Erase(); eErased++; }
                                }

                                var spaceId = ResolveSpace(tr, db, s.SpaceId);
                                var btr = tr.GetObject(spaceId, OpenMode.ForWrite) as BlockTableRecord;
                                if (btr == null) { eSkipped++; LastError = "restore " + s.Handle + ": 找不到目标空间"; continue; }

                                // Clone 副本保留了原 OwnerId，不清空时 AppendEntity 可能报"已在数据库中"
                                try { s.Copy.OwnerId = ObjectId.Null; } catch { }
                                btr.AppendEntity(s.Copy);
                                tr.AddNewlyCreatedDBObject(s.Copy, true);
                                try { alias[s.Handle] = s.Copy.Handle.ToString(); } catch { }
                                s.Copy = null;
                                eRestored++;
                            }
                            catch (Exception ex)
                            {
                                eSkipped++;
                                LastError = "restore " + s.Handle + ": " + ex.GetType().Name + ": " + ex.Message;
                            }
                        }

                        // 图层状态 / 字体：只恢复「与快照不同」的那些，
                        // 用户没碰过的图层与样式不会被误改回去。
                        if (e.LayersBefore.Count > 0)
                            RestoreLayers(tr, db, e, ref eRestored, ref eSkipped);
                        if (e.StylesBefore.Count > 0)
                            RestoreStyles(tr, db, e, ref eRestored, ref eSkipped);

                        erased += eErased;
                        restored += eRestored;
                        skipped += eSkipped;

                        var item = new JObject
                        {
                            ["tool"] = e.Tool,
                            ["at"] = e.At.ToString("HH:mm:ss"),
                            ["erased"] = eErased,
                            ["restored"] = eRestored
                        };
                        if (e.Op != null) item["op"] = e.Op;
                        if (eSkipped > 0) item["skipped"] = eSkipped;
                        report.Add(item);
                    }

                    tr.Commit();
                }
                catch (Exception ex)
                {
                    try { tr.Abort(); } catch { }
                    // 事务没成，快照可能已被销毁，这些条目再也撤不了 —— 从账簿移除，避免下次假装能撤
                    foreach (var e in entries) list.Remove(e);
                    return Err("UNDO_FAILED",
                        "撤销事务失败，图纸没有改动：" + ex.Message,
                        "这一步已经无法再通过 CadAI 撤销，请用 AutoCAD 的 Ctrl+Z 手动处理。",
                        new JObject { ["undone"] = 0, ["remaining"] = list.Count });
                }
            }

            // 事务成功，把这些条目从账簿移除
            foreach (var e in entries)
            {
                list.Remove(e);
                e.DisposeCopies();
            }

            try { doc.Editor.Regen(); } catch { }

            var res = new JObject
            {
                ["undone"] = entries.Count,
                ["steps_requested"] = steps,
                ["erased"] = erased,
                ["restored"] = restored,
                ["remaining"] = list.Count,
                ["entries"] = report,
                ["scope"] = "只撤销 CadAI 自己做过的写入。你手动在 CAD 里做的改动不在账簿里，那要用 Ctrl+Z。",
                ["note"] = "几何与属性已恢复到改动前；恢复出来的对象拿到的是新 handle（AutoCAD 不允许改写 handle），后续引用请重新 find_entities。"
            };
            if (skipped > 0)
            {
                res["skipped"] = skipped;
                res["warning"] = "有 " + skipped + " 个对象没能恢复"
                    + (string.IsNullOrEmpty(LastError) ? "。" : "：" + LastError);
            }
            return res;
        }

        /// <summary>
        /// 按 handle 删一个实体。返回 1=删掉了，0=本来就不在（安静跳过），-1=删除失败。
        /// handle 指向已删除对象时 GetObject 抛 eWasErased 而非返回 null，必须单独吞。
        /// </summary>
        private static int EraseOne(Transaction tr, Database db, string handle)
        {
            var id = Dxf.HandleToId(db, handle);
            if (id.IsNull) return 0;

            Entity ent = null;
            try { ent = tr.GetObject(id, OpenMode.ForWrite, false) as Entity; }
            catch { return 0; }
            if (ent == null) return 0;

            try { ent.Erase(); return 1; }
            catch { return -1; }
        }

        private static ObjectId ResolveSpace(Transaction tr, Database db, ObjectId preferred)
        {
            try
            {
                if (!preferred.IsNull && !preferred.IsErased)
                {
                    var btr = tr.GetObject(preferred, OpenMode.ForRead, false) as BlockTableRecord;
                    if (btr != null) return preferred;
                }
            }
            catch { }
            return db.CurrentSpaceId;
        }

        /// <summary>图层状态回放：只恢复与快照不同的项。</summary>
        private static void RestoreLayers(Transaction tr, Database db, Entry e, ref int restored, ref int skipped)
        {
            try
            {
                var lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead, false);
                foreach (var s in e.LayersBefore)
                {
                    try
                    {
                        if (!lt.Has(s.Name)) { skipped++; continue; }

                        var ltr = tr.GetObject(lt[s.Name], OpenMode.ForRead, false) as LayerTableRecord;
                        if (ltr == null) { skipped++; continue; }

                        bool same = ltr.IsOff == s.IsOff && ltr.IsFrozen == s.IsFrozen && ltr.IsLocked == s.IsLocked;
                        if (same) continue;   // 没被改过，不动

                        ltr.UpgradeOpen();
                        if (ltr.IsOff != s.IsOff) ltr.IsOff = s.IsOff;
                        if (ltr.IsFrozen != s.IsFrozen) ltr.IsFrozen = s.IsFrozen;
                        if (ltr.IsLocked != s.IsLocked) ltr.IsLocked = s.IsLocked;
                        restored++;
                    }
                    catch { skipped++; }
                }
            }
            catch (Exception ex) { LastError = "restore layers: " + ex.Message; }
        }

        private static void RestoreStyles(Transaction tr, Database db, Entry e, ref int restored, ref int skipped)
        {
            try
            {
                var st = (TextStyleTable)tr.GetObject(db.TextStyleTableId, OpenMode.ForRead, false);
                foreach (var s in e.StylesBefore)
                {
                    try
                    {
                        if (!st.Has(s.Name)) { skipped++; continue; }

                        var rec = tr.GetObject(st[s.Name], OpenMode.ForRead, false) as TextStyleTableRecord;
                        if (rec == null) { skipped++; continue; }

                        bool same = string.Equals(rec.FileName ?? "", s.Font ?? "", StringComparison.OrdinalIgnoreCase)
                                 && string.Equals(rec.BigFontFileName ?? "", s.BigFont ?? "", StringComparison.OrdinalIgnoreCase);
                        if (same) continue;

                        rec.UpgradeOpen();
                        if (!string.Equals(rec.FileName ?? "", s.Font ?? "", StringComparison.OrdinalIgnoreCase))
                            rec.FileName = s.Font;
                        if (!string.Equals(rec.BigFontFileName ?? "", s.BigFont ?? "", StringComparison.OrdinalIgnoreCase))
                            rec.BigFontFileName = s.BigFont;
                        restored++;
                    }
                    catch { skipped++; }
                }
            }
            catch (Exception ex) { LastError = "restore styles: " + ex.Message; }
        }

        private static JObject Err(string code, string message, string suggestion, JObject detail)
        {
            var o = new JObject
            {
                ["error"] = message,
                ["code"] = code,
                ["suggestion"] = suggestion
            };
            if (detail != null) o["detail"] = detail;
            return o;
        }
    }
}
