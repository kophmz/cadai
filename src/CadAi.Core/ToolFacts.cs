using System;
using System.Collections.Generic;
using System.Globalization;
using Newtonsoft.Json.Linq;

namespace CadAi.Core
{
    /// <summary>
    /// 工具的"事实"：哪些会改图、这次调用到底有没有真的改、两次结果是不是同一份东西。
    ///
    /// <para>
    /// 为什么单独一个文件：这三个判断被三处用到（收尾的 unchecked_changes、重复调用检测、
    /// 无进展检测），散在 ChatSession 里迟早出现"这边算改过、那边不算"的分叉。
    /// </para>
    /// </summary>
    public static class ToolFacts
    {
        /// <summary>
        /// 会**改变图纸内容**的工具。只有这些算"改过图"，也就只有它们会要求收尾前跑 check_drawing。
        ///
        /// 刻意不收进来的：
        /// <c>new/open/save/close_drawing</c>（换的是当前文档，不是内容）、
        /// <c>write_file</c>（写外部文件）、
        /// <c>zoom_to</c>（视图）、<c>pick</c>（等人点）、
        /// <c>list_skills/load_skill</c>（读模板）。
        /// 把它们算进来会让"没跑 check"的警告每次保存都出现，警告一旦常态就等于没有。
        ///
        /// <para>
        /// 名单**不在这里写**——它在 <c>tools.json</c> 的 <c>x-cadai.mutating</c> 里，
        /// 跟工具定义放在一起。以前是两份硬编码（这里一份、StepTitles 的标题一份），
        /// 新增写类工具时漏登记不会有任何报错，只会静默变成"改了图也不要求自检"。
        /// </para>
        /// </summary>
        public static bool IsMutating(string tool)
        {
            return Flag(tool, "mutating");
        }

        /// <summary>
        /// 这次调用是不是**真的改了图**。
        ///
        /// 判据是"成功 + 是写工具 + 没有被预演门禁挡住"，不看具体改了几个实体：
        /// 各工具的返回字段不统一（applied / count / replaced / status），
        /// 按返回字段判等于给每个工具写一份规则，加一个工具就漏一处。
        ///
        /// 三个门禁全部来自 <c>tools.json</c> 的 <c>x-cadai</c>：
        ///   <c>mutating</c>      会改图纸内容
        ///   <c>defaultDryRun</c> dry_run 缺省为 true，显式 true 就是预演
        ///   <c>confirmGated</c>  必须 confirm=true 才落盘，否则只是预览/统计
        /// </summary>
        public static bool DidMutate(string tool, JObject args, bool ok)
        {
            if (!ok) return false;
            if (!IsMutating(tool)) return false;

            // 预演：显式 dry_run=true 什么都没动
            if (Flag(tool, "defaultDryRun") && IsTrue(args, "dry_run")) return false;

            // 门禁：需要 confirm 的工具，没给 confirm 就只是预览/统计
            if (Flag(tool, "confirmGated") && !IsTrue(args, "confirm")) return false;

            return true;
        }

        /// <summary>
        /// 读一个布尔标记。工具没写这条元数据、或者 tools.json 读不出来时一律 false——
        /// 宁可把某个写工具当成只读（少一条自检提醒），也不要凭猜测拦下一堆正常调用。
        /// </summary>
        private static bool Flag(string tool, string key)
        {
            if (string.IsNullOrEmpty(tool)) return false;

            var meta = ToolCatalog.Meta(tool);
            if (meta == null) return false;

            var token = meta[key];
            return token != null && token.Type == JTokenType.Boolean && (bool)token;
        }

        /// <summary>
        /// 工具输出内容的签名（FNV-1a + 长度）。
        ///
        /// 用来判断"这一轮有没有拿到新信息"：换了参数但读到同一份东西，签名一样。
        /// 不需要抗碰撞——同一进程内几百次调用，撞一次最多多算一步冗余，
        /// 后面还有"连续几轮才提醒"兜着。
        /// </summary>
        public static string ContentSignature(string text)
        {
            if (string.IsNullOrEmpty(text)) return "0:811c9dc5";

            unchecked
            {
                var hash = 0x811c9dc5u;

                for (var i = 0; i < text.Length; i++)
                {
                    hash = (hash ^ text[i]) * 0x01000193u;
                }

                return text.Length.ToString(CultureInfo.InvariantCulture) + ":" + hash.ToString("x8", CultureInfo.InvariantCulture);
            }
        }

        private static bool IsTrue(JObject args, string key)
        {
            if (args == null) return false;

            try
            {
                var token = args[key];
                return token != null && token.Type == JTokenType.Boolean && (bool)token;
            }
            catch
            {
                return false;
            }
        }
    }
}
