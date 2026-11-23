using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CadAi.Core
{
    /// <summary>
    /// 把过大的工具结果压到上限以内，**保持 JSON 合法**。
    ///
    /// <para>
    /// 旧做法是 <c>result.Substring(0, 8000) + "…(结果已截断)"</c>。这有两个毛病：
    /// 一是把 JSON 从中间切断，模型收到的是一段解析不了的残文；二是 read_file 明明
    /// 读满了 6 万字符、自己还在 <c>truncated:false</c> 里说"没截断"，跟实际自相矛盾。
    /// </para>
    /// <para>
    /// 现在按结构截：先砍最长的字符串字段（read_file 的 content、query_entity 的属性块），
    /// 再砍最长的数组（find_entities 的 handles），保留其余字段原样，
    /// 最后补一个 <c>_truncated</c> 标记。模型看到的始终是合法 JSON，
    /// 也知道自己拿到的是删节版。
    /// </para>
    /// </summary>
    public static class ToolResult
    {
        /// <summary>发给模型的上限。超过这个长度的结果，模型也读不完、还会白烧 token。</summary>
        public const int MaxChars = 8000;

        /// <summary>字符串字段短于这个长度就不值得再砍了——再砍信息量归零。</summary>
        private const int MinStringChars = 400;

        /// <summary>数组序列化后短于这个长度就不值得砍——砍了也省不下多少。</summary>
        private const int MinArrayChars = 1000;

        private const int MaxPasses = 12;

        /// <summary>标记字段名。下划线开头，跟工具自己的字段区分开。</summary>
        public const string TruncatedKey = "_truncated";

        /// <summary>
        /// 压缩到上限以内。输入不是 JSON 对象时退回纯文本切割（那种情况本来就无法结构化）。
        /// 本来就没超上限时**原样返回同一个字符串引用**，调用方可用 ReferenceEquals 判断。
        /// </summary>
        public static string Fit(string result, int maxChars = MaxChars)
        {
            if (string.IsNullOrEmpty(result)) return result;
            if (maxChars <= 0) maxChars = MaxChars;
            if (result.Length <= maxChars) return result;

            JObject root;
            try
            {
                var trimmed = result.TrimStart();
                if (trimmed.Length == 0 || trimmed[0] != '{') return CutText(result, maxChars);
                root = JObject.Parse(result);
            }
            catch (JsonException)
            {
                return CutText(result, maxChars);
            }

            var originalChars = result.Length;

            for (var pass = 0; pass < MaxPasses && root.ToString(Formatting.None).Length > maxChars; pass++)
            {
                // 先砍长字符串：read_file 的 content 通常是唯一的大头，一刀就能解决
                if (ShrinkLongestString(root)) continue;

                // 再砍长数组：find_entities 的 handles、get_entities_stats 的分组
                if (ShrinkLongestArray(root)) continue;

                // 结构上已经没有可砍的了（一堆短字段却总量超限）：只能退回文本切割
                return CutText(result, maxChars);
            }

            // 补标记。放在最后：前面几轮 Shrink 用的是原始对象，不该看到它
            root[TruncatedKey] = true;
            root["_original_chars"] = originalChars;

            var fitted = root.ToString(Formatting.None);

            // 极端情况：加了标记反而超了（字段多到离谱），再退一层
            return fitted.Length <= maxChars ? fitted : CutText(result, maxChars);
        }

        /// <summary>
        /// 把最长的那个字符串字段截半（保留开头，后面补省略说明）。
        /// 返回是否真的改了。短于 <see cref="MinStringChars"/> 的一律不动——
        /// 把 handle、状态、文件名砍掉等于毁数据。
        /// </summary>
        private static bool ShrinkLongestString(JObject root)
        {
            JValue longest = null;
            var longestLength = 0;

            foreach (var property in root.Properties())
            {
                var value = property.Value as JValue;
                if (value == null || value.Type != JTokenType.String) continue;

                var text = value.Value as string;
                if (text == null || text.Length <= MinStringChars) continue;

                if (text.Length > longestLength)
                {
                    longestLength = text.Length;
                    longest = value;
                }
            }

            if (longest == null) return false;

            var content = (string)longest.Value;
            var keep = Math.Max(MinStringChars, content.Length / 2);
            if (keep >= content.Length) keep = content.Length - 1;

            longest.Value = content.Substring(0, keep)
                + "\n…（原文共 " + content.Length + " 字符，此处已截断）";
            return true;
        }

        /// <summary>
        /// 把最长的数组截半。保留前一半（工具通常按重要性排序：
        /// find_entities 按遍历顺序、统计按数量倒序），后面记下被砍了多少项。
        /// </summary>
        private static bool ShrinkLongestArray(JObject root)
        {
            JArray longest = null;
            var longestSize = 0;
            var longestCount = 0;

            foreach (var property in root.Properties())
            {
                var array = property.Value as JArray;
                if (array == null || array.Count <= 1) continue;

                // 按**体积**而不是项数判断：5 项各 3000 字符的数组比 200 项各 5 字符的更该砍
                var size = array.ToString(Formatting.None).Length;
                if (size < MinArrayChars) continue;

                if (size > longestSize)
                {
                    longestSize = size;
                    longestCount = array.Count;
                    longest = array;
                }
            }

            if (longest == null) return false;

            var keep = Math.Max(1, longest.Count / 2);
            while (longest.Count > keep) longest.RemoveAt(longest.Count - 1);

            // 记下被砍掉多少：模型据此知道自己该分页读，而不是以为只有这些
            root["_truncated_items"] = longestCount - keep;
            return true;
        }

        /// <summary>纯文本（或坏 JSON）的兜底：切到上限，末尾说明被截。</summary>
        private static string CutText(string text, int maxChars)
        {
            // 留出说明文字的位置，别让输出反而超过上限
            var keep = Math.Max(0, maxChars - 40);
            if (keep >= text.Length) return text;

            return text.Substring(0, keep) + "\n…（原文共 " + text.Length + " 字符，已截断）";
        }
    }
}
