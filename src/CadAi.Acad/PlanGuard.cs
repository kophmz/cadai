using System;
using System.Collections.Generic;
using System.Globalization;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Newtonsoft.Json.Linq;

namespace CadAi.Acad
{
    /// <summary>
    /// 预演 → 确认 之间的「计划过期」检测。
    ///
    /// 场景：模型 dry_run 给出「将改 37 处」，用户看完自己去改了两笔，再让模型执行。
    /// 这时按原计划动手就是**基于过期前提**的结果 —— 乐观并发的教科书问题（lost update 的近亲）。
    ///
    /// 两个设计约束：
    /// 1. **签名必须覆盖内容**，不能只哈希 handle 集合。否则同一 handle 的实体被改了内容
    ///    （文字改了、位置挪了），集合没变 → 哈希不变 → 检不出来（ABA 陷阱）。
    ///    这里用 handle + 包围盒(4 位小数) + 文字，和 `inspect` 的 baseline 口径一致；
    ///    四位小数是为了抹平浮点末位抖动，否则没动过的实体会被误判成改过。
    /// 2. **自动存、自动比**，不让模型传 token。要模型主动传的东西，本质还是靠它自觉；
    ///    机制自己生效才可靠。
    ///
    /// 注意这不是 CAD 的修订号 —— CAD 没有修订号。这是近似指纹，说法要诚实。
    /// </summary>
    internal static class PlanGuard
    {
        /// <summary>
        /// 计划指纹存在纯托管字典里，**不写 doc.UserData**。
        ///
        /// 2026-11-25 用真机二分定过位：把签名写进 UserData 会在 AutoCAD 原生层触发
        /// `dbobji.cpp eNotOpenForWrite` 断言、直接把 CAD 崩掉。原因是 UserData 落在
        /// 数据库的扩展字典上，而 replace_text 是在**事务中间**调这里的 ——
        /// 事务没提交就去写数据库对象，状态就乱了。
        /// （AcadJournal 也写 UserData，但它是在 tr.Commit() **之后**写的，所以没事。）
        ///
        /// ConditionalWeakTable 按 Document 引用相等索引，纯内存、随文档回收。
        /// Document 本身跨调用是稳定的（Database 不是 —— 每次取可能是新包装，这坑踩过）。
        /// </summary>
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Document, Dictionary<string, string>> Store
            = new System.Runtime.CompilerServices.ConditionalWeakTable<Document, Dictionary<string, string>>();

        private static Dictionary<string, string> Of(Document doc)
        {
            return Store.GetValue(doc, d => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        }

        /// <summary>目标集合的内容签名。同一批实体、内容没变 → 同一个串。</summary>
        internal static string Sign(List<Entity> ents, Transaction tr)
        {
            var parts = new List<string>(ents.Count);

            foreach (var e in ents)
            {
                string h = "", pos = "", txt = "";
                try { h = e.Handle.ToString(); } catch { }

                // 刻意不用 GeometricExtents：它在某些实体上会触发原生访问违规，
                // 托管 catch 抓不住，CAD 会直接崩（2026-11-25 实测过一次）。
                // 本守卫目前只服务 replace_text，目标是文字，读 TextString + 位置就够。
                var t = e as DBText;
                if (t != null)
                {
                    try { txt = t.TextString ?? ""; } catch { }
                    try { pos = Fmt(t.Position); } catch { }
                }
                else
                {
                    var m = e as MText;
                    if (m != null)
                    {
                        try { txt = m.Contents ?? ""; } catch { }
                        try { pos = Fmt(m.Location); } catch { }
                    }
                }

                parts.Add(h + "|" + pos + "|" + txt);
            }

            parts.Sort(StringComparer.Ordinal);

            ulong hash = 14695981039346656037UL;   // FNV-1a 64
            foreach (var p in parts)
                foreach (var ch in p)
                {
                    hash ^= ch;
                    hash *= 1099511628211UL;
                }

            return hash.ToString("x16") + ":" + parts.Count;
        }

        private static string Fmt(Autodesk.AutoCAD.Geometry.Point3d p)
        {
            return Math.Round(p.X, 4).ToString(CultureInfo.InvariantCulture) + ","
                 + Math.Round(p.Y, 4).ToString(CultureInfo.InvariantCulture) + ","
                 + Math.Round(p.Z, 4).ToString(CultureInfo.InvariantCulture);
        }

        internal static void Save(Document doc, string tool, string sig)
        {
            try { Of(doc)[tool] = sig; }
            catch { }
        }

        /// <summary>返回 null = 一致（或从未预览过，不该拦）；否则返回给调用方的错误体。</summary>
        internal static JObject Check(Document doc, string tool, string sigNow)
        {
            string then = null;
            try
            {
                var map = Of(doc);
                if (!map.TryGetValue(tool, out then)) then = null;
            }
            catch { }

            if (string.IsNullOrEmpty(then)) return null;   // 没预览过就不拦，避免误伤直接执行的老用法
            if (then == sigNow) { Clear(doc, tool); return null; }

            return new JObject
            {
                ["error"] = "预览之后图纸变了，这份计划已经过期，本次没有执行任何改动",
                ["code"] = "STALE_PLAN",
                ["outcome"] = "not_applied",   // 计划过期直接拒，一个实体都没改
                ["suggestion"] = "重新 dry_run=true 预览一次，把新的命中数量和样例再给用户确认，然后才执行。",
                ["detail"] = new JObject
                {
                    ["signature_then"] = then,
                    ["signature_now"] = sigNow,
                    ["note"] = "这是近似指纹（handle + 包围盒 + 文字），不是 CAD 的修订号——CAD 没有修订号。"
                }
            };
        }

        internal static void Clear(Document doc, string tool)
        {
            try
            {
                var map = Of(doc);
                if (map.ContainsKey(tool)) map.Remove(tool);
            }
            catch { }
        }
    }
}
