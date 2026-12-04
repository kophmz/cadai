using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;

namespace CadAi.Core
{
    /// <summary>
    /// 单个供应商的完整配置。与 EAToolCAD 的 suppliers.&lt;名称&gt; 结构一致，
    /// 一套 key/endpoint/model 存一份，随时切换。
    /// </summary>
    public sealed class SupplierConfig
    {
        public string api_key = "";
        public string api_url = "";
        public string model = "";

        /// <summary>协议：openai / anthropic / gemini。空则按端点自动判断。</summary>
        public string protocol = "";

        /// <summary>0 表示沿用顶层（当前供应商）的值。</summary>
        public int max_tokens = 0;

        /// <summary>该供应商是否具备图像输入能力（仅作标记与 UI 提示）。</summary>
        public bool vision = false;

        /// <summary>该供应商的视觉模型名，可与主模型不同。</summary>
        public string vision_model = "";

        /// <summary>厂商私有请求参数（JSON 对象字符串），如 {"enable_thinking": false}。</summary>
        public string extra_body = "";

        public SupplierConfig Clone()
        {
            return new SupplierConfig
            {
                api_key = api_key,
                api_url = api_url,
                model = model,
                protocol = protocol,
                max_tokens = max_tokens,
                vision = vision,
                vision_model = vision_model,
                extra_body = extra_body
            };
        }
    }

    /// <summary>内置供应商模板：选中即带出 endpoint、协议与可选模型清单。</summary>
    public sealed class ProviderTemplate
    {
        public string name;
        public string api_url;
        /// <summary>默认模型（models 的第一个，方便老逻辑继续用）。</summary>
        public string model;
        /// <summary>这家能选的模型清单，前端下拉自动带出来。</summary>
        public string[] models;
        public bool vision;
        public string vision_model;
        public string note;
        /// <summary>openai / anthropic / gemini —— 这家真正吃哪套协议。</summary>
        public string protocol;

        public ProviderTemplate(string name, string apiUrl, string[] models,
            bool vision, string visionModel, string note, string protocol = LlmProtocol.OpenAi)
        {
            this.name = name;
            api_url = apiUrl;
            this.models = models ?? new string[0];
            model = this.models.Length > 0 ? this.models[0] : "";
            this.vision = vision;
            vision_model = visionModel;
            this.note = note;
            this.protocol = LlmProtocol.Normalize(protocol);
        }
    }

    public static class ProviderTemplates
    {
        public const string Custom = "自定义";

        /// <summary>
        /// 每家填的是**它真正吃的那套协议 + 官方 base 地址**：
        ///   openai    → 以 /v1 结尾（千问必须带 /compatible-mode，智谱必须带 /paas/v4）
        ///   anthropic → 只填到域名或 /v1，代码自动补 /messages
        ///   gemini    → 只填到域名，代码自动补 /v1beta/models/{模型}:generateContent
        /// 模型清单只是"给个默认值 + 下拉候选"，真名以厂商 /models 接口返回的为准（前端会自动拉）。
        /// </summary>
        public static readonly ProviderTemplate[] All =
        {
            // 这两个是真机 /models 拉回来的（2026-10）：deepseek-flash、deepseek-v4-pro
            new ProviderTemplate("DeepSeek", "https://api.deepseek.com/v1",
                new[] { "deepseek-flash", "deepseek-v4-pro" },
                false, "", ""),

            new ProviderTemplate("通义千问", "https://dashscope.aliyuncs.com/compatible-mode/v1",
                new[] { "qwen-max", "qwen-plus", "qwen-turbo", "qwen-long", "qwen-vl-max", "qwen-vl-plus" },
                true, "qwen-vl-max", "OpenAI 兼容模式，base 必须带 /compatible-mode/v1"),

            new ProviderTemplate("智谱AI", "https://open.bigmodel.cn/api/paas/v4",
                new[] { "glm-4-plus", "glm-4-air", "glm-4-flash", "glm-4v-plus" },
                true, "glm-4v-plus", "base 必须带 /paas/v4"),

            new ProviderTemplate("腾讯混元", "https://api.hunyuan.cloud.tencent.com/v1",
                new[] { "hunyuan-turbo", "hunyuan-pro", "hunyuan-standard", "hunyuan-vision" },
                true, "hunyuan-vision", ""),

            new ProviderTemplate("MiniMax", "https://api.minimax.chat/v1",
                new[] { "MiniMax-Text-01", "MiniMax-VL-01", "abab6.5s-chat" },
                true, "MiniMax-VL-01", ""),

            new ProviderTemplate("Kimi", "https://api.moonshot.cn/v1",
                new[] { "kimi-latest", "moonshot-v1-128k", "moonshot-v1-32k", "moonshot-v1-8k" },
                true, "moonshot-v1-128k", ""),

            // 只内置国内直连可用的厂商。OpenAI / Anthropic / Gemini 的官方端点在国内连不上
            // （实测：前六家 401 秒回，googleapis 8 秒无响应），需要的人选「自定义」，
            // 自己填端点（含代理/镜像）并在协议下拉里选 openai / anthropic / gemini。
            // 协议实现全在 LlmProtocol 里，三家都没有缩水。
            new ProviderTemplate(Custom, "",
                new string[0],
                false, "", "手填端点；协议在下面选 openai / anthropic / gemini，模型名可手填或自动拉")
        };

        public static ProviderTemplate Find(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            foreach (var t in All)
                if (string.Equals(t.name, name.Trim(), StringComparison.OrdinalIgnoreCase)) return t;
            return null;
        }

        /// <summary>按端点反推一个模板名，用于旧配置迁移。</summary>
        public static string GuessName(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return Custom;
            var u = url.ToLowerInvariant();
            if (u.Contains("deepseek")) return "DeepSeek";
            if (u.Contains("dashscope") || u.Contains("aliyuncs")) return "通义千问";
            if (u.Contains("bigmodel")) return "智谱AI";
            if (u.Contains("minimax")) return "MiniMax";
            if (u.Contains("tencentmaas")) return "腾讯混元";
            if (u.Contains("anthropic")) return Custom;   // 无内置模板，按自定义处理
            if (u.Contains("openai.com")) return Custom;
            return Custom;
        }
    }

    /// <summary>
    /// 应用配置。分三层，别再退回"只有一组扁平字段"的老结构：
    ///
    ///   第 1 层  供应商模板表（ProviderTemplates）  → 下拉选中带出 url 与默认模型
    ///   第 2 层  suppliers 字典                    → 每家存一份完整配置，随时切换
    ///   第 3 层  主模型 / 视觉模型分离              → 聊天用一个，看图用另一个
    ///
    /// 权威数据只有 suppliers + current_supplier。顶层 api_key / api_endpoint / model /
    /// max_tokens 是"当前供应商的投影"，落盘时同步写入，方便旧版与 EAToolCAD 直接读。
    /// 手工改配置请改 suppliers 里对应条目 —— 顶层字段会被投影覆盖。
    /// </summary>
    public class AppConfig
    {
        /// <summary>视觉来源的特殊取值：复用当前供应商的 key 与端点。</summary>
        public const string FollowCurrent = "跟随当前供应商";

        // ---------------- 顶层投影（当前供应商展开后的运行时值） ----------------
        public string api_endpoint = "https://api.deepseek.com";
        public string api_key = "";
        public string model = "deepseek-flash";
        public int max_tokens = 16384;

        /// <summary>
        /// 推理型模型的思维链 token 也计入 max_tokens。
        /// 低于 4096 时复杂请求会出现"正文为空、finish_reason=length"。
        /// </summary>
        public double temperature = 0.2;

        public int request_timeout_sec = 300;

        /// <summary>
        /// 单轮的工具调用轮次预算。
        ///
        /// 原值 12 是按"一次小改动"估的，在真实的批量活上不够用：读图纸 → 找对象 →
        /// 预演 → 提交 → 自检 → 改错，六件事走完就到顶了，剩下的活只能让用户说"继续"，
        /// 而"继续"会从零重读一遍。
        ///
        /// 提到 20 是因为现在有**无进展检测兜底**（连续 6 轮拿不到新信息就收手），
        /// 不再靠压低预算来防"读到天荒地老"。预算大一点，跑偏由检测拦，而不是让正常任务
        /// 撞墙。CADAI 每次调用都要过 CAD 主线程，比纯读文件的场景贵，所以没往 40 抬。
        /// </summary>
        public int max_tool_rounds = 20;

        /// <summary>0 表示自动挑一个空闲端口。</summary>
        public int port = 0;

        /// <summary>
        /// 主代理直连通道（/api/tool）的令牌。留空则每次启动随机生成，
        /// 写在数据根的 runtime.json 里（正常是 &lt;包根&gt;\users\runtime.json），供外部编排器读取。
        /// </summary>
        public string api_token = "";

        /// <summary>
        /// CAD 启动后第一次激活文档时，自动把 AI 面板停靠出来。
        /// 默认关：WebView2 冷启动可能超过 30 秒，启动阶段弹面板会让人干等。
        /// 需要时按 AICHAT 打开即可。
        /// </summary>
        public bool auto_open_panel = false;

        /// <summary>
        /// 后台预热：不显示面板的前提下，提前把 WebView2 和页面建好，
        /// 让首次 AICHAT 秒开。代价是多占一份面板内存（约 300MB）。
        /// 默认关；内存紧张或不用面板时保持关闭。
        /// </summary>
        public bool prewarm_panel = false;

        /// <summary>
        /// 透传到请求体的额外参数（JSON 字符串，可为空）。
        /// 供应商条目里的 extra_body 优先，这里是没有单独配置时的兜底。
        /// </summary>
        public string extra_body = "";

        /// <summary>
        /// 面板形态：
        ///   "palette" —— 停靠进 CAD（默认）
        ///   "browser" —— 用系统浏览器打开（输入法/渲染异常时的兜底）
        /// 老版本 CAD（如 2020）若输入法仍有问题，把它改成 browser。
        /// </summary>
        public string ui_mode = "palette";

        /// <summary>附加到系统提示词末尾，用于写行业术语/单位约定。</summary>
        public string system_extra = "";

        // ---------------- 多供应商 ----------------
        public Dictionary<string, SupplierConfig> suppliers = new Dictionary<string, SupplierConfig>();

        /// <summary>当前（主/聊天）供应商名称。</summary>
        public string current_supplier = "";

        /// <summary>视觉来源：供应商名，或 "跟随当前供应商"。</summary>
        public string vision_supplier = FollowCurrent;

        /// <summary>视觉链路的独立覆盖，优先级高于 vision_supplier。留空表示不覆盖。</summary>
        public string vision_api_endpoint = "";
        public string vision_api_key = "";
        public string vision_model = "";

        /// <summary>视觉链路协议（openai/anthropic/gemini）。留空按端点自动判断。</summary>
        public string vision_protocol = "";

        /// <summary>当前主模型是否能直接吃图。为真且未单独指定视觉模型时不做分流。</summary>
        public bool chat_model_supports_vision = false;

        /// <summary>落盘时的说明文字，写给人看，不参与任何逻辑。</summary>
        public string _readme = "";

        // ---------------- 运行期覆盖（绝不落盘） ----------------
        // 环境变量与 Harness 的 --key 走这里，避免把临时 key 写进配置文件。

        [JsonIgnore] public string KeyOverride;
        [JsonIgnore] public string EndpointOverride;
        [JsonIgnore] public string ModelOverride;
        [JsonIgnore] public string VisionKeyOverride;
        [JsonIgnore] public string VisionEndpointOverride;
        [JsonIgnore] public string VisionModelOverride;

        [JsonIgnore]
        public string FilePath { get; private set; }

        /// <summary>配置文件：正常是 &lt;包根&gt;\users\config.json（纯绿色，跟着包走）；
        /// 只有包目录不可写时才退回 %LOCALAPPDATA%\CadAI\config.json（%APPDATA% 下的老位置已废弃）</summary>
        public static string DefaultPath
        {
            get { return DataRoot.ConfigPath; }
        }

        public static AppConfig CreateDefault()
        {
            var cfg = new AppConfig();
            cfg.suppliers = new Dictionary<string, SupplierConfig>();
            cfg.suppliers["DeepSeek"] = new SupplierConfig
            {
                api_url = "https://api.deepseek.com",
                model = "deepseek-flash",
                max_tokens = 16384
            };
            cfg.current_supplier = "DeepSeek";
            cfg.vision_supplier = FollowCurrent;
            cfg.Normalize();
            return cfg;
        }

        public static AppConfig Load(string path = null)
        {
            path = path ?? DefaultPath;
            AppConfig cfg = null;
            try
            {
                if (File.Exists(path))
                    cfg = JsonConvert.DeserializeObject<AppConfig>(File.ReadAllText(path));
            }
            catch
            {
                cfg = null;
            }

            if (cfg == null) cfg = CreateDefault();
            cfg.FilePath = path;

            cfg.Normalize();
            cfg.ApplyEnvironment();
            return cfg;
        }

        // ================= 供应商操作 =================

        /// <summary>按名称找供应商，先精确后忽略大小写，找不到返回 null。</summary>
        public SupplierConfig FindSupplier(string name)
        {
            if (suppliers == null || string.IsNullOrWhiteSpace(name)) return null;
            SupplierConfig hit;
            if (suppliers.TryGetValue(name.Trim(), out hit) && hit != null) return hit;

            var key = suppliers.Keys.FirstOrDefault(k =>
                string.Equals(k, name.Trim(), StringComparison.OrdinalIgnoreCase));
            return key == null ? null : suppliers[key];
        }

        public string ResolveSupplierName(string name)
        {
            if (suppliers == null || string.IsNullOrWhiteSpace(name)) return null;
            if (suppliers.ContainsKey(name.Trim())) return name.Trim();
            return suppliers.Keys.FirstOrDefault(k =>
                string.Equals(k, name.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>当前供应商。配置缺失时兜底创建一个，保证调用链不会拿到 null。</summary>
        [JsonIgnore]
        public SupplierConfig Current
        {
            get
            {
                if (suppliers == null) suppliers = new Dictionary<string, SupplierConfig>();

                var name = ResolveSupplierName(current_supplier);
                if (name == null)
                {
                    // 老配置没有 suppliers：把顶层扁平字段收编成一条
                    name = string.IsNullOrWhiteSpace(current_supplier)
                        ? ProviderTemplates.GuessName(api_endpoint)
                        : current_supplier.Trim();
                    if (suppliers.ContainsKey(name)) name = name + " 2";

                    suppliers[name] = new SupplierConfig
                    {
                        api_key = api_key ?? "",
                        api_url = api_endpoint ?? "",
                        model = model ?? "",
                        max_tokens = max_tokens,
                        vision = chat_model_supports_vision,
                        vision_model = ""
                    };
                    current_supplier = name;
                }
                else if (name != current_supplier)
                {
                    current_supplier = name;
                }

                return suppliers[current_supplier];
            }
        }

        public SupplierConfig AddSupplier(string name)
        {
            if (suppliers == null) suppliers = new Dictionary<string, SupplierConfig>();
            name = (name ?? "").Trim();
            if (name.Length == 0) name = "新供应商";

            var baseName = name;
            int n = 2;
            while (suppliers.ContainsKey(name)) { name = baseName + " " + n; n++; }

            suppliers[name] = new SupplierConfig();
            return suppliers[name];
        }

        public bool RemoveSupplier(string name)
        {
            var key = ResolveSupplierName(name);
            if (key == null) return false;
            if (suppliers.Count <= 1) return false; // 至少留一条，否则没有可用配置

            suppliers.Remove(key);

            if (ResolveSupplierName(current_supplier) == null)
                current_supplier = suppliers.Keys.First();

            if (string.Equals(vision_supplier, key, StringComparison.OrdinalIgnoreCase))
                vision_supplier = FollowCurrent;

            FlushCurrent();
            return true;
        }

        /// <summary>把当前供应商的值展开到顶层字段（投影，单向）。</summary>
        public void FlushCurrent()
        {
            var s = Current;
            if (s == null) return;

            api_key = s.api_key ?? "";
            api_endpoint = string.IsNullOrWhiteSpace(s.api_url) ? api_endpoint : s.api_url;
            model = string.IsNullOrWhiteSpace(s.model) ? model : s.model;
            max_tokens = s.max_tokens > 0 ? s.max_tokens : max_tokens;
        }

        /// <summary>
        /// 补齐结构 + 旧配置迁移。任何 Load 之后都要先跑这一遍。
        /// </summary>
        public void Normalize()
        {
            if (suppliers == null) suppliers = new Dictionary<string, SupplierConfig>();

            // 1. 空字典 + 有顶层值 → 迁移成一条
            if (suppliers.Count == 0)
            {
                var name = string.IsNullOrWhiteSpace(current_supplier)
                    ? ProviderTemplates.GuessName(api_endpoint)
                    : current_supplier.Trim();
                suppliers[name] = new SupplierConfig
                {
                    api_key = api_key ?? "",
                    api_url = api_endpoint ?? "",
                    model = model ?? "",
                    max_tokens = max_tokens,
                    vision = chat_model_supports_vision,
                    vision_model = ""
                };
                current_supplier = name;
            }

            // 2. 清掉空条目、空名字
            foreach (var key in suppliers.Keys.ToList())
                if (suppliers[key] == null) suppliers[key] = new SupplierConfig();

            // 3. current_supplier 必须指向真实存在的一条
            var cur = ResolveSupplierName(current_supplier);
            if (cur == null)
            {
                cur = suppliers.Keys.First();
                current_supplier = cur;

                // 顶层有值而新指向的条目是空的 → 把顶层值收编，避免升级后配置丢失
                var s = suppliers[cur];
                if (string.IsNullOrWhiteSpace(s.api_url)) s.api_url = api_endpoint;
                if (string.IsNullOrWhiteSpace(s.model)) s.model = model;
                if (string.IsNullOrWhiteSpace(s.api_key)) s.api_key = api_key;
                if (s.max_tokens <= 0) s.max_tokens = max_tokens;
            }
            else
            {
                current_supplier = cur;
            }

            // 4. 视觉来源必须合法
            if (!string.IsNullOrWhiteSpace(vision_supplier)
                && !string.Equals(vision_supplier, FollowCurrent, StringComparison.OrdinalIgnoreCase)
                && ResolveSupplierName(vision_supplier) == null)
            {
                vision_supplier = FollowCurrent;
            }
            if (string.IsNullOrWhiteSpace(vision_supplier)) vision_supplier = FollowCurrent;

            // 5. 补齐 protocol：老配置里没有这个字段，别让它每次都靠"按端点猜"
            foreach (var kv in suppliers)
            {
                var sc = kv.Value;
                if (!string.IsNullOrWhiteSpace(sc.protocol))
                {
                    sc.protocol = LlmProtocol.Normalize(sc.protocol);
                    continue;
                }

                // 端点是最强信号（anthropic.com / googleapis 一眼能认）
                var byUrl = LlmProtocol.GuessFromUrl(sc.api_url);
                if (byUrl != LlmProtocol.OpenAi)
                {
                    sc.protocol = byUrl;
                    continue;
                }

                var t = ProviderTemplates.Find(kv.Key);
                sc.protocol = (t != null && !string.IsNullOrWhiteSpace(t.protocol))
                    ? LlmProtocol.Normalize(t.protocol)
                    : LlmProtocol.OpenAi;
            }

            // 6. 投影
            FlushCurrent();
        }

        /// <summary>
        /// 环境变量覆盖（优先级高于配置文件，且不落盘）。
        /// 同时认 CADAI_* 与 EAToolCAD 的 AI_SEG_*，方便两套系统共用一份环境。
        /// </summary>
        public void ApplyEnvironment()
        {
            KeyOverride = Env("CADAI_API_KEY", "AI_SEG_API_KEY");
            EndpointOverride = Env("CADAI_API_URL", "AI_SEG_API_URL");
            ModelOverride = Env("CADAI_MODEL", "AI_SEG_MODEL");

            VisionKeyOverride = Env("CADAI_VISION_API_KEY", "AI_SEG_VISION_API_KEY");
            VisionEndpointOverride = Env("CADAI_VISION_API_URL", "AI_SEG_VISION_API_URL");
            VisionModelOverride = Env("CADAI_VISION_MODEL", "AI_SEG_VISION_MODEL");

            // AI_SEG_VISION 在参考实现里是"视觉开关/覆盖"的混合变量：
            // 形如 "on"/"1" 只表示启用；带模型名时顺带当视觉模型用。
            var v = Env("CADAI_VISION", "AI_SEG_VISION");
            if (!string.IsNullOrWhiteSpace(v) && !IsTruthy(v) && string.IsNullOrWhiteSpace(VisionModelOverride))
                VisionModelOverride = v;
        }

        private static string Env(params string[] names)
        {
            foreach (var n in names)
            {
                var v = Environment.GetEnvironmentVariable(n);
                if (!string.IsNullOrWhiteSpace(v)) return v.Trim();
            }
            return null;
        }

        private static bool IsTruthy(string v)
        {
            return string.Equals(v, "1", StringComparison.Ordinal)
                || string.Equals(v, "true", StringComparison.OrdinalIgnoreCase)
                || string.Equals(v, "on", StringComparison.OrdinalIgnoreCase)
                || string.Equals(v, "yes", StringComparison.OrdinalIgnoreCase);
        }

        // ================= 端点解析 =================

        /// <summary>
        /// 该用哪套协议：供应商显式配置 > 内置模板 > 按端点猜。
        /// 猜是给老配置兜底的，别指望它认得所有自建网关。
        /// </summary>
        private string ProtocolFor(SupplierConfig s, string endpoint)
        {
            if (s != null && !string.IsNullOrWhiteSpace(s.protocol))
                return LlmProtocol.Normalize(s.protocol);

            var t = ProviderTemplates.Find(current_supplier);
            if (t != null && !string.IsNullOrWhiteSpace(t.protocol))
                return t.protocol;

            return LlmProtocol.GuessFromUrl(endpoint);
        }

        /// <summary>主（聊天）模型端点，已合并供应商配置与运行期覆盖。</summary>
        public LlmEndpoint ChatEndpoint()
        {
            var s = Current;
            var url = FirstNonEmpty(EndpointOverride, s.api_url, api_endpoint);
            var ep = new LlmEndpoint
            {
                Label = current_supplier,
                Endpoint = url,
                ApiKey = FirstNonEmpty(KeyOverride, s.api_key, api_key),
                Model = FirstNonEmpty(ModelOverride, s.model, model),
                Protocol = ProtocolFor(s, url),
                MaxTokens = s.max_tokens > 0 ? s.max_tokens : max_tokens,
                Temperature = temperature,
                TimeoutSec = request_timeout_sec,
                ExtraBody = FirstNonEmpty(s.extra_body, extra_body)
            };
            return ep;
        }

        /// <summary>
        /// 视觉端点。按参考实现的优先级解析：
        ///   顶层 vision_* 覆盖 > vision_supplier 指定的供应商 > 当前供应商
        /// 再往上叠环境变量。
        /// </summary>
        public LlmEndpoint VisionEndpoint()
        {
            var chat = Current;
            var name = vision_supplier;
            var follow = string.IsNullOrWhiteSpace(name)
                || string.Equals(name, FollowCurrent, StringComparison.OrdinalIgnoreCase);

            var vs = follow ? null : FindSupplier(name);
            if (vs == null) { follow = true; }

            // 注意：显式指定了另一家供应商时，端点/密钥只取它自己的，
            // 绝不回落到当前供应商 —— 那正是参考实现里"拿 A 的 key 打 B 的端点必然 401"的坑。
            var ep = new LlmEndpoint
            {
                Label = follow ? current_supplier : ResolveSupplierName(name),
                Endpoint = follow
                    ? FirstNonEmpty(EndpointOverride, chat.api_url, api_endpoint)
                    : (vs.api_url ?? ""),
                ApiKey = follow
                    ? FirstNonEmpty(KeyOverride, chat.api_key, api_key)
                    : (vs.api_key ?? ""),
                Model = follow
                    ? FirstNonEmpty(chat.vision_model, chat.model)
                    : FirstNonEmpty(vs.vision_model, vs.model),
                Protocol = follow
                    ? ProtocolFor(chat, FirstNonEmpty(chat.api_url, api_endpoint))
                    : ResolveVisionProtocol(vs, name),
                MaxTokens = follow
                    ? (chat.max_tokens > 0 ? chat.max_tokens : max_tokens)
                    : (vs.max_tokens > 0 ? vs.max_tokens : max_tokens),
                Temperature = temperature,
                TimeoutSec = request_timeout_sec,
                ExtraBody = follow
                    ? FirstNonEmpty(chat.extra_body, extra_body)
                    : (vs.extra_body ?? "")
            };

            // 顶层独立覆盖优先级最高
            ep.Endpoint = FirstNonEmpty(vision_api_endpoint, ep.Endpoint);
            ep.ApiKey = FirstNonEmpty(vision_api_key, ep.ApiKey);
            ep.Model = FirstNonEmpty(vision_model, ep.Model);
            if (!string.IsNullOrWhiteSpace(vision_protocol))
                ep.Protocol = LlmProtocol.Normalize(vision_protocol);

            // 端点换成了别家的地址时，协议要跟着端点走，否则会拿 OpenAI 的格式去打 Anthropic
            if (!follow && string.IsNullOrWhiteSpace(vs.protocol))
                ep.Protocol = LlmProtocol.GuessFromUrl(ep.Endpoint);
            if (follow && string.IsNullOrWhiteSpace(chat.protocol)
                && !string.IsNullOrWhiteSpace(vision_api_endpoint))
                ep.Protocol = LlmProtocol.GuessFromUrl(vision_api_endpoint);

            // 环境变量再高一档
            ep.Endpoint = FirstNonEmpty(VisionEndpointOverride, ep.Endpoint);
            ep.ApiKey = FirstNonEmpty(VisionKeyOverride, ep.ApiKey);
            ep.Model = FirstNonEmpty(VisionModelOverride, ep.Model);

            return ep;
        }

        /// <summary>视觉那家该用哪套协议：条目里写的 > 它的模板 > 按端点猜。</summary>
        private string ResolveVisionProtocol(SupplierConfig vs, string name)
        {
            if (vs != null && !string.IsNullOrWhiteSpace(vs.protocol))
                return LlmProtocol.Normalize(vs.protocol);

            var t = ProviderTemplates.Find(ResolveSupplierName(name) ?? name);
            if (t != null && !string.IsNullOrWhiteSpace(t.protocol)) return t.protocol;

            return LlmProtocol.GuessFromUrl(vs == null ? "" : vs.api_url);
        }

        /// <summary>视觉链路与主链路是否是"真的两个目标"（换端点/换 key/换模型）。</summary>
        public bool VisionIsDistinct()
        {
            var chat = ChatEndpoint();
            var vis = VisionEndpoint();
            return !chat.SameTargetAs(vis);
        }

        /// <summary>
        /// 主模型能不能直接吃图。能就**不做分流** —— 视觉链路只是兜底。
        /// 判定顺序（先具体后笼统）：
        ///   1. chat_model_supports_vision=true（兼容 EAToolCAD 字段，用户显式声明）
        ///   2. 顶层 vision_model（设置面板里"额外配置视觉模型"填的那个）与主模型不同 → 主模型不看图
        ///   3. 供应商条目里的 vision_model（旧配置）同上
        ///   4. 供应商的 vision 标记
        ///
        /// 第 2 条是关键：**同一份 Key 就能用视觉**，不需要第二个供应商。
        /// </summary>
        [JsonIgnore]
        public bool ChatCanSeeImages
        {
            get
            {
                if (chat_model_supports_vision) return true;

                var s = Current;
                if (s == null) return false;

                if (!string.IsNullOrWhiteSpace(vision_model))
                    return SameModel(vision_model, s.model);

                if (!string.IsNullOrWhiteSpace(s.vision_model))
                    return SameModel(s.vision_model, s.model);

                return s.vision;
            }
        }

        private static bool SameModel(string a, string b)
        {
            return !string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b)
                && string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 用户是否显式开了"额外配置视觉模型"。
        /// 没开就完全不分流，也不在面板里念叨缺 Key。
        /// </summary>
        [JsonIgnore]
        public bool VisionConfigured
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(vision_model)) return true;

                var vs = vision_supplier;
                if (!string.IsNullOrWhiteSpace(vs)
                    && !string.Equals(vs, FollowCurrent, StringComparison.OrdinalIgnoreCase))
                    return true;

                var s = Current;
                return s != null && !string.IsNullOrWhiteSpace(s.vision_model);
            }
        }

        /// <summary>真正需要把图交给视觉链路的时候才为真。</summary>
        public bool ShouldRouteToVision()
        {
            return VisionConfigured && !ChatCanSeeImages && VisionIsDistinct();
        }

        /// <summary>视觉侧缺东西时给出能直接照做的中文说明；没问题返回 null。</summary>
        public string VisionProblem()
        {
            var v = VisionEndpoint();

            if (string.IsNullOrWhiteSpace(v.Endpoint))
                return "视觉链路没有配置端点。请到设置 → 「视觉来源」里选一个供应商，或填视觉专用端点。";
            if (string.IsNullOrWhiteSpace(v.ApiKey))
                return "视觉供应商「" + (v.Label ?? "未知") + "」还没有 API Key。两条路："
                     + "① 把 Key 填给它（供应商下拉切到它，填完保存再把视觉来源指回来）；"
                     + "② 改回「跟随当前供应商」，给当前供应商填一个视觉模型 —— 同一份 Key 就能用，不需要第二份。"
                     + "否则会拿当前供应商的密钥去请求它，必然 401。";
            if (string.IsNullOrWhiteSpace(v.Model))
                return "视觉模型名为空。请在设置 → 「视觉模型」里填上，例如 qwen-vl-max / glm-4v-plus / gpt-4o。";
            return null;
        }

        private static string FirstNonEmpty(params string[] values)
        {
            foreach (var v in values)
                if (!string.IsNullOrWhiteSpace(v)) return v.Trim();
            return "";
        }

        // ================= 落盘 =================

        public void Save()
        {
            Normalize();

            _readme = "suppliers 是权威配置；顶层 api_key/api_endpoint/model/max_tokens 是当前供应商的投影，"
                    + "手工修改请改 suppliers 里对应条目（改完重启或重开面板生效）。"
                    + "视觉链路看 vision_supplier / vision_* 字段。";

            var path = FilePath ?? DefaultPath;
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, JsonConvert.SerializeObject(this, Formatting.Indented));
            FilePath = path;
        }

        /// <summary>前端展示用：只露尾巴。绝不落盘。</summary>
        [JsonIgnore]
        public string MaskedKey
        {
            get { return Mask(api_key); }
        }

        public static string Mask(string key)
        {
            if (string.IsNullOrEmpty(key)) return "";
            if (key.Length <= 10) return "****";
            return key.Substring(0, 5) + "****" + key.Substring(key.Length - 4);
        }

        public void Validate()
        {
            var ep = ChatEndpoint();
            if (string.IsNullOrWhiteSpace(ep.Endpoint))
                throw new InvalidOperationException("api_endpoint 未配置（当前供应商：" + current_supplier + "）");
            if (string.IsNullOrWhiteSpace(ep.ApiKey))
                throw new InvalidOperationException("供应商「" + current_supplier + "」的 api_key 未配置，请打开面板「设置」填写后保存");
            if (string.IsNullOrWhiteSpace(ep.Model))
                throw new InvalidOperationException("供应商「" + current_supplier + "」的 model 未配置");
        }
    }
}
