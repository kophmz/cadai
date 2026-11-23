using System.Text.RegularExpressions;

namespace CadAi.Core
{
    /// <summary>
    /// 判断模型的答复是否在**声称自己改了图纸**。
    ///
    /// <para>
    /// 存在的理由：模型最常见的失信方式是"嘴上说改了、实际一次都没写"。这种错用户自己
    /// 发现不了——他以为图已经改好，可能直接出图。CADAI 的提示词里写着"没跑 check_drawing
    /// 不许说改完了"，但那只是**提示词**，模型不听就什么都不发生。
    /// </para>
    /// <para>
    /// 判据必须是纯文本的确定性规则：① 交给模型自己判断会多一次调用，判错还无从申诉；
    /// ② 规则写在这里才能被 selftest 逐条校准（正例、反例各一张表）。
    /// </para>
    /// <para>
    /// 关键是**只看完成态**，不看动作词。"改"这个字经常出现在"要改的话告诉我"这种
    /// 解释句里——那不是在声称干完了，所以必须有"已 / 已经 / 都"或"……了"。
    /// </para>
    /// </summary>
    public static class ClaimDetector
    {
        /// <summary>答复是否声称已经改动过图纸。</summary>
        public static bool SaysItChanged(string reply)
        {
            if (string.IsNullOrWhiteSpace(reply)) return false;

            // 先排除否定："没有完成 / 还没改 / 未修改"是诚实交代，不能当成声称
            if (DeniedRegex.IsMatch(reply)) return false;

            // 问句几乎不会是声称（"要我帮你改吗？"），排除掉能少一批误判
            if (reply.IndexOf('？') >= 0 || reply.IndexOf('?') >= 0) return false;

            return ClaimedRegex.IsMatch(reply);
        }

        /// <summary>
        /// 完成态 + 改动动词。
        /// <c>完成</c> 后面用负向断言挡掉读类词："已完成检查"是读，不是写。
        /// </summary>
        private static readonly Regex ClaimedRegex = new Regex(
            @"(?:已经?|都)(?:改好|改完|做完|弄好|处理好|搞定|做好|好了|加粗|设为|设置为|写入|填入|填好|删除|删掉|插入|合并|调整|更新|替换|排序|清除|新建|创建|导出|保存|修改|改动|标注|绘制|画好|移动|旋转|缩放|复制|清理|修复)"
            + @"|(?:已经?|都)完成(?!检查|读取|读|分析|查看|确认|核对|比对|排查|判断|统计)"
            + @"|(?:改好|做好|弄好|处理好|搞定|改完|写完|填好|画好|画完|删掉|删了|替换好|标注好|清除掉|清理掉|修复好)了"
            + @"|(?:改|换|调|删|加|填|写|设|插|清|建|移|转)了"
            + @"|完成(?:了)?(?:修改|改动|调整|替换|绘制|标注|清理|写入)"
            + @"|^Done\b"
            + @"|Successfully (?:updated|written|modified|applied|created|deleted|inserted|merged|formatted|saved|exported|drawn)"
            + @"|I(?:'ve| have) (?:updated|written|modified|applied|created|deleted|inserted|merged|formatted|saved|exported|drawn)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>明确的否定。命中即判定"没有声称改动"，无论后面还写了什么。</summary>
        private static readonly Regex DeniedRegex = new Regex(
            @"(?:没有|没|未|还没|尚未|无法|不能)(?:完成|改|做|动|处理|执行|落盘|删除|绘制|标注|替换|写入)",
            RegexOptions.CultureInvariant);
    }
}
