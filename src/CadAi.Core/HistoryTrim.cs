using System;
using System.Collections.Generic;
using System.Text;
using Newtonsoft.Json.Linq;

namespace CadAi.Core
{
    /// <summary>
    /// 历史裁剪。
    ///
    /// <para>
    /// 原来的做法是"只带最近 24 条"。24 条 ≈ 12 轮问答，第 13 轮开始最早的对话凭空消失——
    /// 用户说"按刚才说的那批图号改"，模型就不知道"刚才"是哪批，只能重新问一遍。
    /// 更糟的是 24 条和内容长短无关：三条各 5000 字的需求和三条"嗯"一样占一个名额。
    /// </para>
    /// <para>
    /// 现在改成按**字节**算：总量不到阈值就一条不裁；超了才把最旧的一段折成一条摘要，
    /// 最近的部分原样保留。裁的时候只在 user 边界切，保证模型看到的第一条是用户的话，
    /// 不会以"助手的一个回答"开头而上下文错乱。
    /// </para>
    /// <para>
    /// 只用机械摘要，不调模型：压缩是优化不是功能，为它多花一次模型调用、还可能失败，
    /// 不划算。等到真的撞上上下文窗口，再考虑上摘要模型。
    /// </para>
    /// </summary>
    public static class HistoryTrim
    {
        /// <summary>超过这个体积才开始裁。40KB ≈ 1.3 万字中文，正常对话远到不了。</summary>
        public const int TriggerBytes = 40 * 1024;

        /// <summary>最近这段原样保留。留太少会把"刚才说过的话"也压掉，模型立刻答非所问。</summary>
        public const int KeepBytes = 16 * 1024;

        /// <summary>摘要消息的前缀。必须一眼看出这不是用户原话，否则模型会当成新指令执行。</summary>
        public const string SummaryPrefix = "[此前对话摘要｜系统压缩生成，不是用户原话]";

        /// <summary>裁剪结果。<see cref="Trimmed"/> 为 false 时 <see cref="Messages"/> 仍可直接用。</summary>
        public sealed class Result
        {
            public List<JObject> Messages;
            public bool Trimmed;
            public int FoldedTurns;
            public long BeforeBytes;
        }

        /// <summary>
        /// 按需裁剪。输入是内部历史（只有 user / assistant 文字），返回可直接发给模型的消息列表。
        /// 不修改传入的列表——历史本身要完整留着，回放和"清空历史"都依赖它。
        /// </summary>
        public static Result Trim(IReadOnlyList<JObject> history)
        {
            var result = new Result { Messages = new List<JObject>(), Trimmed = false };

            if (history == null || history.Count == 0) return result;

            long total = 0;
            for (var i = 0; i < history.Count; i++) total += ByteSize(history[i]);
            result.BeforeBytes = total;

            // 没超阈值、或条数太少（少到裁了就剩不下什么）：原样带走
            if (total < TriggerBytes || history.Count <= 3)
            {
                for (var i = 0; i < history.Count; i++) result.Messages.Add((JObject)history[i].DeepClone());
                return result;
            }

            // 从末尾往前累加到 KeepBytes，再前推到最近的 user
            long accumulated = 0;
            var cut = history.Count - 1;
            for (; cut > 0; cut--)
            {
                accumulated += ByteSize(history[cut]);
                if (accumulated >= KeepBytes) break;
            }

            while (cut > 0 && RoleOf(history[cut]) != "user") cut--;

            // 切点退到 0 或退到只剩最后一两条：不值得裁，裁了反而丢掉刚说的话
            if (cut <= 0 || cut >= history.Count - 1)
            {
                for (var i = 0; i < history.Count; i++) result.Messages.Add((JObject)history[i].DeepClone());
                return result;
            }

            result.Trimmed = true;
            result.FoldedTurns = cut;

            var summary = Summarize(history, cut);

            /* 摘要 + 切点那条 user 合成一条。
             *
             * 不合的话就是两条连续的 user：OpenAI 能收，Anthropic 要求角色交替会直接报错。
             * 合成一条只在切点那条是纯文本 user 时做——带附件的那种（content 是数组）
             * 不能拼字符串，宁可留两条 user。 */
            var head = history[cut];
            if (RoleOf(head) == "user" && IsPlainText(head))
            {
                result.Messages.Add(new JObject
                {
                    ["role"] = "user",
                    ["content"] = summary + "\n\n" + TextOf(head)
                });
                for (var i = cut + 1; i < history.Count; i++)
                    result.Messages.Add((JObject)history[i].DeepClone());
            }
            else
            {
                result.Messages.Add(new JObject { ["role"] = "user", ["content"] = summary });
                for (var i = cut; i < history.Count; i++)
                    result.Messages.Add((JObject)history[i].DeepClone());
            }

            return result;
        }

        /// <summary>
        /// 机械摘要：折叠段里说过什么、最后停在哪儿。
        ///
        /// 取样是"首 + 尾"而不是"前三条"：第一条通常是主线任务（最该留），
        /// 折叠段最后的几条是当前的进度。只取前三条的话，中间做的所有事
        /// 在摘要里一个字都不剩，模型会以为任务还停在开头。
        ///
        /// 最后那条 assistant 的开头必须留下——它就是用户下一句"刚才那个"所指的东西。
        /// </summary>
        private static string Summarize(IReadOnlyList<JObject> history, int cut)
        {
            var asks = new List<string>();
            var asksTotal = 0;
            string lastReply = null;

            // 先把折叠段里的 user 消息按顺序收起来，后面好取首尾
            var userTexts = new List<string>();

            for (var i = 0; i < cut; i++)
            {
                var role = RoleOf(history[i]);
                var text = TextOf(history[i]);
                if (string.IsNullOrWhiteSpace(text)) continue;

                if (role == "user")
                {
                    asksTotal++;
                    userTexts.Add(Flatten(text));
                }
                else if (role == "assistant")
                {
                    lastReply = Flatten(text);      // 循环结束后就是"最后一条回复"
                }
            }

            // 首 2 条 + 尾 2 条，中间用「…」示意省略
            var picks = new List<int>();
            for (var i = 0; i < userTexts.Count && i < 2; i++) picks.Add(i);
            for (var i = Math.Max(2, userTexts.Count - 2); i < userTexts.Count; i++) picks.Add(i);

            foreach (var index in picks)
            {
                // 取到第一个句号为止：截在"出图前请再…"这种半截上，模型只能猜后半句
                var text = userTexts[index];
                var sentence = FirstSentence(text, 60);
                asks.Add(sentence.Length >= 8 ? sentence : Clip(text, 60));
            }

            var sb = new StringBuilder();
            sb.Append(SummaryPrefix).Append('\n');
            sb.Append("此前有 ").Append(asksTotal).Append(" 轮问答已被压缩，细节不再逐条保留。");

            if (asks.Count > 0)
            {
                sb.Append("用户的要求（按先后）：");

                for (var i = 0; i < asks.Count; i++)
                {
                    if (asks.Count > 2 && i == 2) sb.Append("（中间若干条略）");

                    sb.Append(asks[i]);

                    // 句子自带标点时不再补分隔符：补了会出现「统一。；第 35 条」这种双标点
                    if (i < asks.Count - 1)
                    {
                        var text = asks[i];
                        var last = text.Length == 0 ? ' ' : text[text.Length - 1];
                        if ("。！？；.!?;".IndexOf(last) < 0) sb.Append('；');
                    }
                }

                var tailText = asks[asks.Count - 1];
                var tailLast = tailText.Length == 0 ? ' ' : tailText[tailText.Length - 1];
                if ("。！？；.!?;".IndexOf(tailLast) < 0) sb.Append('。');
            }

            if (!string.IsNullOrWhiteSpace(lastReply))
            {
                var sentence = FirstSentence(lastReply, 120);
                sb.Append("压缩前最后一轮已答复到：").Append(sentence);
                if (sentence.Length > 0 && "。！？；.!?;".IndexOf(sentence[sentence.Length - 1]) < 0) sb.Append('。');
            }

            sb.Append("用户说「刚才」「上面」「之前那批」时指的是这段已经压缩的内容，");
            sb.Append("不要重新问一遍已经确认过的事。");

            return sb.ToString();
        }

        /// <summary>
        /// 取一句完整的话。直接截断会把"我先查了图层，找到 12 个图框，编号是 TK-00"这种
        /// 半截话塞给模型——它只能猜后半句是什么。
        /// </summary>
        private static string FirstSentence(string text, int max)
        {
            if (string.IsNullOrEmpty(text)) return "";

            var limit = Math.Min(text.Length, max);
            var cut = -1;

            for (var i = 0; i < limit; i++)
            {
                var ch = text[i];
                if (ch == '。' || ch == '！' || ch == '？' || ch == '；' || ch == '.' || ch == '!' || ch == '?')
                {
                    cut = i + 1;
                    break;
                }
            }

            if (cut > 0) return text.Substring(0, cut);
            return text.Length <= max ? text : text.Substring(0, max) + "…";
        }

        private static int ByteSize(JObject message)
        {
            var text = TextOf(message);
            return text.Length == 0 ? 0 : Encoding.UTF8.GetByteCount(text);
        }

        private static string RoleOf(JObject message)
        {
            if (message == null) return "";
            var role = message["role"];
            return role == null ? "" : role.ToString();
        }

        /// <summary>content 是纯字符串（不是数组）——只有这种才能和摘要拼成一句话。</summary>
        private static bool IsPlainText(JObject message)
        {
            if (message == null) return false;
            var content = message["content"];
            return content == null || content.Type == JTokenType.String;
        }

        private static string TextOf(JObject message)
        {
            if (message == null) return "";

            var content = message["content"];
            if (content == null || content.Type == JTokenType.Null) return "";
            return content.Type == JTokenType.String ? content.ToString() : "";
        }

        /// <summary>多行压成一行：摘要里出现换行会把一条消息拆成多段，读起来像好几条指令。</summary>
        private static string Flatten(string text)
        {
            return text.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ').Replace("  ", " ").Trim();
        }

        private static string Clip(string text, int max)
        {
            if (string.IsNullOrEmpty(text)) return "";
            return text.Length <= max ? text : text.Substring(0, max) + "…";
        }
    }
}
