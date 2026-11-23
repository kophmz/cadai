using System;

namespace CadAi.Core
{
    /// <summary>
    /// 判断一个模型名是否支持看图。
    ///
    /// 厂商的 /models 接口基本都不回"能不能看图"，只能靠名字里的家族特征判断：
    /// OpenAI 的 gpt-4o/4.1/5、Anthropic 全系 Claude、Google 全系 Gemini 都默认多模态；
    /// 国产这边是显式的后缀——qwen-vl、glm-4v、MiniMax-VL、hunyuan-vision、...-vision。
    /// 名字里没有这些特征的一律给 unknown，让用户点「试一张图」实测，别瞎猜。
    /// </summary>
    public static class ModelCaps
    {
        public const string Yes = "yes";
        public const string No = "no";
        public const string Unknown = "unknown";

        // 命中即认定支持看图（按优先级从上往下匹配）
        private static readonly string[] VisionHints =
        {
            "-vl", "vl-", "vision", "-4v", "4.1v", "4.5v",
            "gpt-4o", "gpt-4.1", "gpt-4-turbo", "gpt-5", "chatgpt-4o",
            "claude-", "gemini-",
            "omni", "multimodal",
            "internvl", "llava", "minicpm-v", "cogvlm", "yi-vision",
            "phi-3-vision", "phi-4-multimodal", "step-1v", "glm-4v",
            "qwen-vl", "qwen2-vl", "qwen2.5-vl", "qwen3-vl",
            "kimi-latest", "moonshot-v1-8k-vision", "moonshot-v1-32k-vision",
            "moonshot-v1-128k-vision"
        };

        // 命中即认定纯文本（比 VisionHints 后判，避免 "deepseek-v3" 被 "-v" 之类误伤）
        //
        // 注意：这份名单是"官方标称"的快照，厂商随时会升级。deepseek-flash 就是反例 ——
        // 曾经被当成纯文本，实测（2026-10）收图后能准确说出随机颜色。所以 deepseek 全系
        // 已从名单移除，交给"试一张图"实测决定；判不准时返回 unknown，界面会提示去实测。
        private static readonly string[] TextHints =
        {
            "glm-4-flash", "glm-4-air", "glm-4-plus",
            "qwen-max", "qwen-plus", "qwen-turbo", "qwen-long",
            "qwen3.8-max", "qwen3.8-plus", "qwen3.8-turbo",
            "kimi-k2", "kimi-k3",
            "hunyuan-lite", "hunyuan-standard", "hunyuan-turbo",
            "minimax-text", "minimax-m2", "minimax-m3"
        };

        /// <summary>yes / no / unknown。</summary>
        public static string Vision(string model)
        {
            var m = (model ?? "").Trim().ToLowerInvariant();
            if (m.Length == 0) return Unknown;

            // "-vision" 这种后缀最可靠，先过一遍
            if (m.EndsWith("-vision", StringComparison.Ordinal)
                || m.IndexOf("-vision-", StringComparison.Ordinal) >= 0)
                return Yes;

            for (int i = 0; i < VisionHints.Length; i++)
                if (m.IndexOf(VisionHints[i], StringComparison.Ordinal) >= 0)
                    return Yes;

            for (int i = 0; i < TextHints.Length; i++)
                if (m.IndexOf(TextHints[i], StringComparison.Ordinal) >= 0)
                    return No;

            return Unknown;
        }

        /// <summary>给界面用的一句话。</summary>
        public static string Label(string cap)
        {
            if (cap == Yes) return "支持看图";
            if (cap == No) return "纯文本";
            return "不确定，可点「试一张图」";
        }

        /// <summary>候选列表里的小角标。</summary>
        public static string Badge(string cap)
        {
            if (cap == Yes) return "\u25C9";     // ◉
            if (cap == No) return "\u25CB";     // ○
            return "\u25D1";                    // ◑
        }
    }
}
