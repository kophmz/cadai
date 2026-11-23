using System;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CadAi.Core;
using Newtonsoft.Json.Linq;

namespace CadAi.Harness
{
    internal static class Program
    {
        private static async Task<int> Main(string[] args)
        {
            // .NET Framework 下重定向输出时设置编码可能抛异常，不能让它挡住启动
            try { Console.OutputEncoding = Encoding.UTF8; } catch { }

            var cfg = AppConfig.Load(Arg(args, "--config"));
            var key = Arg(args, "--key");
            // 运行期覆盖：只影响本次进程，不落盘
            if (!string.IsNullOrWhiteSpace(key)) cfg.KeyOverride = key;

            // 纯本地自检：不碰网络，验证"每个已注册工具都有中文标题"这条底线。
            // 新增工具忘了在 StepTitles 里加条目时，这里会直接报出来。
            if (args.Contains("--selftest")) return SelfTest();

            // 只看压缩后的摘要长什么样。摘要是给模型读的，质量要肉眼确认过一次。
            if (args.Contains("--trim-demo")) return TrimDemo();

            var chat = cfg.ChatEndpoint();
            if (string.IsNullOrWhiteSpace(chat.ApiKey))
            {
                Console.WriteLine("缺少 api_key：用 --key=sk-xxx 传入，或设置环境变量 CADAI_API_KEY，");
                Console.WriteLine("或先手工创建 " + AppConfig.DefaultPath);
                return 2;
            }

            var host = new MockToolHost();

            if (args.Contains("--ask"))
            {
                var question = string.Join(" ", args.SkipWhile(a => a != "--ask").Skip(1));
                if (string.IsNullOrWhiteSpace(question)) question = "这张图里有什么？按类型统计数量和面积。";

                Console.WriteLine("主模型：" + chat.Describe() + "  端点：" + LlmClient.BuildUrl(chat.Endpoint));
                var vis = cfg.VisionEndpoint();
                Console.WriteLine("视觉：" + (cfg.VisionIsDistinct() ? vis.Describe() : "跟随主模型")
                    + (cfg.VisionIsDistinct() ? "  端点：" + LlmClient.BuildUrl(vis.Endpoint) : ""));
                Console.WriteLine("问题：" + question);
                Console.WriteLine(new string('-', 60));

                var session = new ChatSession(cfg, host);
                await session.RunAsync(question, PrintEvent, CancellationToken.None);
                return 0;
            }

            int port = 5199;
            var p = Arg(args, "--port");
            if (p != null) int.TryParse(p, out port);

            // 和正式插件一样给 /api/tool 挂令牌；--token 可固定，方便脚本
            var token = Arg(args, "--token");
            if (string.IsNullOrWhiteSpace(token)) token = Guid.NewGuid().ToString("N");

            var server = new UiServer(cfg, host, port, token);
            server.Start();
            Console.WriteLine("离线验证台已启动：" + server.Url);
            Console.WriteLine("工具通道令牌：" + token + "（请求头 X-CadAI-Token）");
            Console.WriteLine("（假图纸 + 真实模型；回车退出）");
            if (args.Contains("--open")) server.OpenBrowser();

            // 后台/重定向运行时没有控制台输入，用休眠保持进程存活
            if (Console.IsInputRedirected)
            {
                while (true) Thread.Sleep(60000);
            }

            Console.ReadLine();
            server.Dispose();
            return 0;
        }

        private static void PrintEvent(string json)
        {
            JObject o;
            try { o = JObject.Parse(json); } catch { return; }

            var type = (o["type"] ?? "").ToString();
            switch (type)
            {
                case "status":
                    Console.WriteLine("\n[..] " + o["text"]);
                    break;
                case "tool":
                    // 中文标题 + 参数摘要都由宿主给，离线台跟面板看到的是同一套词
                    Console.WriteLine("  → " + (o["title"] ?? o["name"]) + Summary(o["summary"])
                        + "  " + Compact(o["args"]));
                    break;
                case "tool_result":
                    Console.WriteLine("  ← " + (o["title"] ?? o["name"])
                        + " " + (o["ok"] != null && o["ok"].Type == JTokenType.Boolean && (bool)o["ok"] ? "OK" : "失败")
                        + " " + o["ms"] + "ms" + Summary(o["summary"]));
                    break;
                case "delta":
                    Console.Write(o["text"]);
                    break;
                case "error":
                    Console.WriteLine("\n[错误] " + o["message"]);
                    break;
                case "done":
                    Console.WriteLine("\n[完成]" + Usage(o["usage"]) + Steps(o["trace"]) + Warns(o["warnings"]));
                    break;
            }
        }

        /// <summary>参数摘要：空串时什么都不加，别留一对孤零零的「 · 」。</summary>
        private static string Summary(JToken summary)
        {
            if (summary == null || summary.Type == JTokenType.Null) return "";
            var text = summary.ToString();
            return text.Length == 0 ? "" : " · " + text;
        }

        /// <summary>用量一行：供应商不给就返回空串（null 是"不知道"，不是 0）。</summary>
        private static string Usage(JToken usage)
        {
            if (usage == null) return "";

            var parts = new System.Collections.Generic.List<string>();
            var prompt = usage["prompt"];
            var completion = usage["completion"];
            var hit = usage["cache_hit"];
            var miss = usage["cache_miss"];

            if (prompt != null && prompt.Type != JTokenType.Null) parts.Add("↑" + prompt);
            if (completion != null && completion.Type != JTokenType.Null) parts.Add("↓" + completion);

            if (hit != null && hit.Type != JTokenType.Null)
            {
                long h = 0, m = 0;
                long.TryParse(hit.ToString(), out h);
                if (miss != null && miss.Type != JTokenType.Null) long.TryParse(miss.ToString(), out m);
                if (h + m > 0) parts.Add("缓存 " + (h * 100 / (h + m)) + "%");
            }

            return parts.Count == 0 ? "" : "  tokens " + string.Join(" ", parts);
        }

        private static string Steps(JToken trace)
        {
            if (trace == null) return "";
            var count = (trace as JArray)?.Count ?? 0;
            return count == 0 ? "" : "  步骤 " + count + " 个";
        }

        /// <summary>收尾留痕：改过图没自检 / 说改了其实没动 / 预算用光。</summary>
        private static string Warns(JToken warnings)
        {
            var arr = warnings as JArray;
            if (arr == null || arr.Count == 0) return "";

            var list = new System.Collections.Generic.List<string>();
            foreach (var item in arr) list.Add(item == null ? "" : item.ToString());
            return "  警告: " + string.Join(", ", list);
        }

        /// <summary>
        /// 演示历史压缩：造一段超阈值的历史，把折叠后的摘要打出来看。
        /// 摘要是**给模型读**的，措辞不对会让模型把摘要当成新指令，所以要肉眼过一遍。
        /// </summary>
        private static int TrimDemo()
        {
            var history = new System.Collections.Generic.List<JObject>
            {
                Say("user", "帮我把 A101 这张图里所有图框的编号统一改成 JS 开头"),
                Say("assistant", "好的，我先查一下图框在哪一层。找到 12 个图框，编号是 TK-001 到 TK-012。"),
                Say("user", "对，就是这批。改成 JS-001 到 JS-012，保持顺序"),
                Say("assistant", "收到。我先预览一遍替换结果，命中 12 处，样例 TK-001 → JS-001。确认后我再写入。"),
                Say("user", "确认，改吧。改完记得跑一下自检"),
            };

            // 再灌一些长内容把总量顶过 40KB。内容写成真会出现在图纸对话里的句子，
            // 不然看不出摘要读起来顺不顺。
            var asksDemo = new[]
            {
                "另外现场说这一版出图比例统一按 1:500，图框右下角的会签栏换成新模板，旧的会签栏内容要保留但位置往下挪两格",
                "还有几个图框的编号是手写文字不是属性块，替换的时候要单独处理，一层一层筛，别把标注里的数字也改了",
                "总图那边的图层名还是旧的，需要按新标准重新命名，重命名之后原本挂在旧图层上的对象要保持颜色不变",
                "出图前请再确认一遍所有图框的图幅都是 A1，有 A2 的单独列出来，我要先跟设计确认能不能统一",
                "文字样式里有几个字体在本机不存在，显示成问号了，换成宋体之前先告诉我哪些样式受影响",
                "标注的比例因子跟图框对不上，标注文字显得特别小，统一调整之前先把受影响的标注列个清单",
            };
            var repliesDemo = new[]
            {
                "好，这条我记下了，等改完编号再一起处理，不会和前面的替换混在一起",
                "收到，我会按图层逐个筛，改完把每一层改了几处报给你核对",
                "明白，重命名图层会保留对象属性，颜色不会跟着图层名走",
                "这条需要你先确认图幅口径，我先把 A2 的挑出来列清单",
                "字体问题我先查样式清单，找出 font_exists=false 的那几个再动手",
                "标注比例这块建议单独跑一次，避免和文字替换互相影响",
            };

            for (var i = 0; i < 60; i++)
            {
                var ask = asksDemo[i % asksDemo.Length];
                var reply = repliesDemo[i % repliesDemo.Length];
                history.Add(Say("user", "第 " + (i + 1) + " 条：" + ask + "。" + ask + "。" + ask + "。"));
                history.Add(Say("assistant", reply + "。" + reply + "。" + reply + "。"));
            }

            history.Add(Say("user", "刚才那批图号现在改了几处了？"));

            var result = HistoryTrim.Trim(history);
            Console.WriteLine("原始 " + history.Count + " 条 / " + (result.BeforeBytes / 1024) + "KB");
            Console.WriteLine("折叠 " + result.FoldedTurns + " 条，保留 " + result.Messages.Count + " 条");
            Console.WriteLine(new string('-', 60));
            Console.WriteLine(Text(result.Messages[0]));
            Console.WriteLine(new string('-', 60));
            Console.WriteLine("之后接着的消息（末条）：");
            Console.WriteLine(Text(result.Messages[result.Messages.Count - 1]));
            return 0;
        }

        /// <summary>
        /// 本地自检：35 个工具是否都有中文标题 + 各条判据的正反例。
        /// 打网络之前先跑这个，能省掉"改完发现界面漏出英文工具名"的来回。
        /// </summary>
        private static int SelfTest()
        {
            var fails = 0;
            var names = ToolCatalog.Names;

            Console.WriteLine("已注册工具 " + names.Length + " 个");
            foreach (var name in names)
            {
                var desc = StepTitles.Describe(name, new JObject());
                if (string.IsNullOrEmpty(desc.Title) || desc.Title.StartsWith("调用工具", StringComparison.Ordinal))
                {
                    fails++;
                    Console.WriteLine("  ✕ " + name + " —— 没有中文标题");
                }
                else
                {
                    Console.WriteLine("  ✓ " + name + "  →  " + desc.Title
                        + (desc.Args.Length > 0 ? " · " + desc.Args : ""));
                }
            }

            Console.WriteLine();
            Console.WriteLine("结果排版：");

            // 失败：必须先说人话，再给 code 和建议
            var failed = "{\"error\":\"找不到 handle 3F2\",\"code\":\"not_found\","
                + "\"suggestion\":\"先用 find_entities 确认目标\"}";
            Check("失败结果", StepTitles.Failed(failed) && StepTitles.Output(failed, 4000).StartsWith("失败："),
                "失败时先说人话", ref fails);

            // check_drawing 那种带 summary.error 统计的成功结果，不能被判成失败
            var checkedOk = "{\"ok\":true,\"summary\":{\"error\":0,\"warning\":2},\"findings\":[]}";
            Check("自检统计", !StepTitles.Failed(checkedOk), "summary.error 不算失败", ref fails);

            // apply_ops 的预演计划要一行一条
            var plan = "{\"status\":\"dry_run\",\"applied\":0,\"would_apply\":2,"
                + "\"plan\":[\"改 TEXT 3F2 内容\",\"删 LINE 3F3\"]}";
            var planText = StepTitles.Output(plan, 4000);
            Check("预演计划", planText.IndexOf("改 TEXT 3F2 内容", StringComparison.Ordinal) >= 0,
                "plan 逐条列出", ref fails);

            // 坏 JSON 不能抛
            Check("坏结果", StepTitles.Output("{不是json", 4000).Length > 0, "坏 JSON 原样返回", ref fails);

            // 参数摘要：中文 + 不超长
            var args = new JObject { ["find"] = "图框编号", ["replace"] = "JS-001", ["dry_run"] = false };
            var replace = StepTitles.Describe("replace_text", args);
            Check("参数摘要", replace.Title == "替换文字" && replace.Args.IndexOf("图框编号", StringComparison.Ordinal) >= 0,
                "replace_text 带正文摘要", ref fails);

            var dry = StepTitles.Describe("apply_ops", new JObject { ["ops"] = new JArray(1, 2, 3), ["dry_run"] = true });
            Check("预演标题", dry.Title == "预演批量修改" && dry.Args.IndexOf("3", StringComparison.Ordinal) >= 0,
                "dry_run 与真改的标题要分开", ref fails);

            // x-cadai 是宿主的扩展字段，模型不该看见——严格校验的服务端会因此拒掉整个请求
            var leaked = 0;
            foreach (var item in ToolCatalog.Schemas)
            {
                var fn = item["function"] as JObject;
                if (fn != null && fn["x-cadai"] != null) leaked++;
            }
            Check("schema 不带扩展字段", leaked == 0, "发给模型的 35 个工具都不含 x-cadai", ref fails);

            // draw_entities 的 kind 枚举与参数声明必须同步：给 kind 加了值却忘了声明参数，
            // 传上去会被 _ignored_args 当成键名拼错，模型会以为自己写错了
            var drawFn = ToolCatalog.Schemas
                .Select(x => x["function"] as JObject)
                .FirstOrDefault(f => f != null && (f["name"] ?? "").ToString() == "draw_entities");
            var drawItem = drawFn == null ? null
                : drawFn["parameters"]?["properties"]?["entities"]?["items"]?["properties"] as JObject;

            var kindEnum = drawItem == null ? null : drawItem["kind"]?["enum"] as JArray;
            var kinds = kindEnum == null ? new string[0] : kindEnum.Select(x => x.ToString()).ToArray();
            var missKinds = new[] { "ellipse", "spline", "hatch", "block", "dimension" }
                .Where(k => !kinds.Contains(k)).ToArray();
            Check("draw_entities 覆盖新图元", drawItem != null && missKinds.Length == 0,
                "缺 " + string.Join(",", missKinds), ref fails);

            var wantKeys = new[] { "bulges", "major_radius", "minor_radius", "fit_tolerance",
                                   "pattern", "pattern_scale", "pattern_angle_deg",
                                   "block", "scale", "scale_xyz",
                                   "dim_type", "dim_rotation_deg", "dim_style", "dim_text" };
            var missKeys = drawItem == null
                ? wantKeys
                : wantKeys.Where(k => drawItem[k] == null).ToArray();
            Check("新图元参数已声明", missKeys.Length == 0,
                "未声明会被 _ignored_args 误报成拼错：" + string.Join(",", missKeys), ref fails);

            // 反向：元数据本身必须读得到，否则标题会退回英文工具名
            var noMeta = 0;
            foreach (var name in names) if (ToolCatalog.Meta(name) == null) noMeta++;
            Check("每个工具都有元数据", noMeta == 0, "tools.json 的 x-cadai 覆盖全部工具", ref fails);

            Console.WriteLine();
            Console.WriteLine("空口承诺判定（ClaimDetector）：");

            Check("正例-已替换", ClaimDetector.SaysItChanged("已经把 3 个图框的编号替换好了。"), "完成态 + 动词 = 声称", ref fails);
            Check("正例-删掉了", ClaimDetector.SaysItChanged("多余的外框已经删掉了。"), "「……了」也算", ref fails);
            Check("反例-否定", !ClaimDetector.SaysItChanged("这次没有改动图纸，只做了统计。"), "否定句不算声称", ref fails);
            Check("反例-问句", !ClaimDetector.SaysItChanged("要我帮你改吗？"), "问句不算声称", ref fails);
            Check("反例-纯描述", !ClaimDetector.SaysItChanged("这张图里有 7 个实体，总面积 2189.54。"), "没完成态就不算", ref fails);
            Check("反例-读操作", !ClaimDetector.SaysItChanged("已经完成检查，没有发现空文字。"), "「完成检查」是读", ref fails);

            Console.WriteLine();
            Console.WriteLine("改写判定（ToolFacts.DidMutate）：");

            Check("预演不算改", !ToolFacts.DidMutate("apply_ops", JObject.Parse("{\"dry_run\":true}"), true), "dry_run=true", ref fails);
            Check("提交算改", ToolFacts.DidMutate("apply_ops", JObject.Parse("{\"confirm\":true}"), true), "confirm=true", ref fails);
            Check("失败不算改", !ToolFacts.DidMutate("apply_ops", JObject.Parse("{\"confirm\":true}"), false), "ok=false", ref fails);
            Check("只读不算改", !ToolFacts.DidMutate("get_entities_stats", new JObject(), true), "只读工具", ref fails);
            Check("缺 confirm 不算改", !ToolFacts.DidMutate("delete_entity", new JObject(), true), "门禁没开", ref fails);
            Check("直接画算改", ToolFacts.DidMutate("draw_entities", new JObject(), true), "没有门禁的写工具", ref fails);
            Check("保存不算改内容", !ToolFacts.DidMutate("save_drawing", JObject.Parse("{\"confirm\":true}"), true), "换文档不是改内容", ref fails);

            Console.WriteLine();
            Console.WriteLine("参数体检（ToolArgumentCheck）：");

            var truncated = ToolArgumentCheck.Inspect("apply_ops", "{\"ops\":[{\"op\":\"replace_text\"");
            Check("截断 JSON", !truncated.Ok && truncated.Problem.IndexOf("截断", StringComparison.Ordinal) >= 0,
                "半截 JSON 要报「被截断」", ref fails);

            var lacking = ToolArgumentCheck.Inspect("apply_ops", "{}");
            Check("缺必填", !lacking.Ok && lacking.Problem.IndexOf("ops", StringComparison.Ordinal) >= 0,
                "要点名缺哪个字段", ref fails);

            var quoted = ToolArgumentCheck.Inspect("undo", "{\"steps\":\"2\"}");
            Check("数字带引号", quoted.Ok && quoted.Args["steps"] != null && quoted.Args["steps"].Type == JTokenType.Integer,
                "自动转成数字", ref fails);

            var stringified = ToolArgumentCheck.Inspect("measure", "{\"handles\":\"[\\\"3F2\\\",\\\"3F3\\\"]\"}");
            Check("数组写成字符串", stringified.Ok && stringified.Args["handles"] is JArray
                && ((JArray)stringified.Args["handles"]).Count == 2, "自动拆回数组", ref fails);

            var normal = ToolArgumentCheck.Inspect("find_entities", "{\"type\":\"circle\",\"limit\":5}");
            Check("正常参数", normal.Ok && normal.Args["type"].ToString() == "circle", "原样放行", ref fails);

            Console.WriteLine();
            Console.WriteLine("字段拼错拦截：");

            var typo = ToolArgumentCheck.Inspect("read_file", "{\"path\":\"a.txt\",\"maxchars\":100}");
            Check("拼错的字段要拦", !typo.Ok
                && typo.Detail["did_you_mean"]?["maxchars"]?.ToString() == "max_chars",
                "maxchars → max_chars", ref fails);

            var unrelated = ToolArgumentCheck.Inspect("read_file", "{\"path\":\"a.txt\",\"foo\":1}");
            Check("无关字段要放行", unrelated.Ok, "匹配不上就不误伤（schema 可能漏写）", ref fails);

            var nested = ToolArgumentCheck.Inspect("apply_ops",
                "{\"ops\":[{\"tool\":\"replace_text\",\"arg\":{}}],\"confirm\":true}");
            Check("嵌套字段也要查", !nested.Ok
                && nested.Detail["did_you_mean"]?["ops[0].arg"]?.ToString() == "args",
                "ops[0].arg → args", ref fails);

            var keep = ToolArgumentCheck.Inspect("apply_ops", "{\"ops\":[{\"tool\":\"undo\",\"args\":{}}]}");
            Check("嵌套合法字段不误报", keep.Ok, "args 是合法字段", ref fails);

            Console.WriteLine();
            Console.WriteLine("未知键告警（UnknownKeys）：");

            /* 这一组针对的是"编辑距离够远、拦不住，但确实被工具丢了"的键：
             * undo 传 count（正确是 steps）时工具用默认值跑完还回成功，调用方永远不知道。
             * 硬拦会误伤手写 schema 漏写的字段，所以只做告警（见 UiServer._ignored_args）。 */

            var staleCount = ToolArgumentCheck.UnknownKeys("undo", JObject.Parse("{\"count\":1}"));
            Check("被默认值掩盖的键要报", staleCount.Length == 1 && staleCount[0] == "count",
                "undo 传 count，工具会当没传", ref fails);

            var cleanUndo = ToolArgumentCheck.UnknownKeys("undo", JObject.Parse("{\"steps\":1}"));
            Check("合法键不报", cleanUndo.Length == 0, "steps 是合法字段", ref fails);

            var stalePoint = ToolArgumentCheck.UnknownKeys("draw_entities",
                JObject.Parse("{\"entities\":[{\"kind\":\"line\",\"p1\":[0,0],\"p2\":[1,1]}]}"));
            var stalePointText = string.Join(",", stalePoint);
            Check("嵌套层的未知键要报", stalePoint.Length == 2
                && stalePointText.IndexOf("entities[0].p1", StringComparison.Ordinal) >= 0
                && stalePointText.IndexOf("entities[0].p2", StringComparison.Ordinal) >= 0,
                "entities[0].p1 / p2 要能点名", ref fails);

            var freeShape = ToolArgumentCheck.UnknownKeys("apply_ops",
                JObject.Parse("{\"ops\":[{\"tool\":\"undo\",\"args\":{\"任意键\":1}}]}"));
            Check("自由形状的 args 不误报", freeShape.Length == 0,
                "ops[].args 没有字段定义，不该报", ref fails);

            Console.WriteLine();
            Console.WriteLine("系统提示词（Prompts）：");

            var prompt = Prompts.Build("", "", "");
            var pos415 = prompt.IndexOf("4.15 ", StringComparison.Ordinal);
            var pos5 = prompt.IndexOf("5. 结果里带 error", StringComparison.Ordinal);
            Check("编号已归位", pos415 > 0 && pos5 > 0 && pos415 < pos5,
                "4.12~4.15 排在 5 之前", ref fails);

            var missingTools = 0;
            foreach (var name in names)
            {
                if (prompt.IndexOf(name, StringComparison.Ordinal) < 0) missingTools++;
            }
            Check("工具清单完整", missingTools == 0,
                names.Length + " 个工具都出现在提示词里（从 tools.json 生成）", ref fails);

            Check("规则没丢", prompt.Contains("4.10 验收") && prompt.Contains("4.9 原子批")
                && prompt.Contains("4.11 字体") && prompt.Contains("9. 用户只是闲聊"),
                "关键规则逐条在位", ref fails);

            Console.WriteLine();
            Console.WriteLine("结果压缩（ToolResult）：");

            // read_file 的真实形状：content 是大头，元数据字段排在它后面。
            // 旧实现按字符切，会把 path / chars / truncated 这些全切掉，还留下坏 JSON。
            var bigText = new string('字', 30000);
            var bigFile = new JObject
            {
                ["path"] = "E:\\图纸\\说明.txt",
                ["chars"] = 60000,
                ["truncated"] = false,
                ["kind"] = "text",
                ["content"] = bigText,
            }.ToString(Newtonsoft.Json.Formatting.None);

            var fitted = ToolResult.Fit(bigFile, 8000);
            var fittedOk = true;
            JObject reparsed = null;
            try { reparsed = JObject.Parse(fitted); } catch { fittedOk = false; }

            Check("截断后仍是合法 JSON", fittedOk, "模型能解析", ref fails);
            Check("截断后不超上限", fitted.Length <= 8000, "实际 " + fitted.Length + " 字符", ref fails);
            Check("元数据字段还在", fittedOk && reparsed["path"] != null && reparsed["chars"] != null,
                "path / chars 不能跟着 content 一起丢", ref fails);
            Check("带截断标记", fittedOk && reparsed[ToolResult.TruncatedKey]?.Value<bool>() == true,
                "_truncated=true", ref fails);

            var manyHandles = new JObject { ["count"] = 120 };
            var handleArray = new JArray();
            for (var i = 0; i < 120; i++) handleArray.Add("H" + i.ToString("D6") + new string('x', 60));
            manyHandles["handles"] = handleArray;

            var cut = ToolResult.Fit(manyHandles.ToString(Newtonsoft.Json.Formatting.None), 8000);
            var cutOk = true;
            JObject cutParsed = null;
            try { cutParsed = JObject.Parse(cut); } catch { cutOk = false; }

            Check("长数组按项截", cutOk && ((JArray)cutParsed["handles"]).Count < 120,
                "元素被砍而不是切字符串", ref fails);
            Check("记下砍了多少", cutOk && cutParsed["_truncated_items"] != null,
                "_truncated_items 让模型知道要分页", ref fails);
            Check("count 字段不撒谎", cutOk && cutParsed["count"]?.ToString() == "120",
                "工具自报的总数原样保留", ref fails);

            var tinyJson = "{\"ok\":true}";
            Check("小结果不动", ReferenceEquals(ToolResult.Fit(tinyJson, 8000), tinyJson), "原样返回同一引用", ref fails);

            Console.WriteLine();
            Console.WriteLine("历史裁剪（HistoryTrim）：");

            var small = new System.Collections.Generic.List<JObject>();
            for (var i = 0; i < 10; i++)
            {
                small.Add(Say("user", "第 " + i + " 个问题"));
                small.Add(Say("assistant", "第 " + i + " 个回答"));
            }
            var smallResult = HistoryTrim.Trim(small);
            Check("小历史不裁", !smallResult.Trimmed && smallResult.Messages.Count == small.Count,
                "没超 40KB 一条不动", ref fails);

            var big = new System.Collections.Generic.List<JObject>();
            for (var i = 0; i < 40; i++)
            {
                big.Add(Say("user", "第 " + i + " 个要求：" + new string('问', 800)));
                big.Add(Say("assistant", "第 " + i + " 个答复：" + new string('答', 800)));
            }
            var bigResult = HistoryTrim.Trim(big);
            Check("大历史要裁", bigResult.Trimmed, "超过 40KB 触发", ref fails);
            Check("摘要打头", Text(bigResult.Messages[0]).StartsWith(HistoryTrim.SummaryPrefix, StringComparison.Ordinal),
                "第一条是摘要", ref fails);
            Check("首条是用户", RoleOf(bigResult.Messages[0]) == "user", "不能以 assistant 开头", ref fails);
            Check("体积降下来", Bytes(bigResult.Messages) < Bytes(big) / 2, "至少砍掉一半", ref fails);
            Check("没连续两条 user", NoConsecutiveUser(bigResult.Messages), "Anthropic 要求角色交替", ref fails);
            Check("末尾原样保留", Text(bigResult.Messages[bigResult.Messages.Count - 1]) == Text(big[big.Count - 1]),
                "最近的话不能被压掉", ref fails);

            Console.WriteLine();
            Console.WriteLine("MCP 端点（McpServer）：");

            // 假的执行器：叫 boom 的工具故意返回错误体，其余成功。
            Func<string, JObject, string> fakeExec = (n, a) =>
                n == "boom" ? "{\"error\":\"炸了\"}" : "{\"ok\":true,\"tool\":\"" + n + "\"}";

            var list = JObject.Parse(McpServer.Handle(
                "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}", fakeExec));
            var mcpTools = (JArray)list["result"]["tools"];
            Check("tools/list 数量与工具表一致", mcpTools.Count == ToolCatalog.Names.Length,
                "实际 " + mcpTools.Count + " / 工具表 " + ToolCatalog.Names.Length, ref fails);
            Check("每个工具都有 inputSchema",
                mcpTools.All(t => t["name"] != null && t["inputSchema"] != null
                                  && t["inputSchema"]["type"]?.ToString() == "object"),
                "name / description / inputSchema 三件套齐全", ref fails);
            Check("工具清单不含 x-cadai",
                !list.ToString().Contains("x-cadai"), "扩展字段不该泄给外部客户端", ref fails);

            var init = JObject.Parse(McpServer.Handle(
                "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"initialize\",\"params\":"
              + "{\"protocolVersion\":\"2025-03-26\",\"capabilities\":{},\"clientInfo\":{\"name\":\"t\",\"version\":\"1\"}}}",
                fakeExec));
            Check("initialize 回客户端要的版本",
                init["result"]["protocolVersion"]?.ToString() == "2025-03-26",
                "客户端只认自己发的版本，不能硬回最新的", ref fails);

            Check("通知不产生响应体",
                McpServer.Handle("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}", fakeExec) == null,
                "notifications/* 返回 null（HTTP 侧回 202）", ref fails);

            var callOk = JObject.Parse(McpServer.Handle(
                "{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/call\",\"params\":"
              + "{\"name\":\"get_drawing_info\",\"arguments\":{}}}", fakeExec));
            Check("tools/call 包成 text content",
                callOk["result"]["content"]?[0]?["type"]?.ToString() == "text"
                && callOk["result"]["isError"]?.Value<bool>() == false,
                "成功时 isError=false", ref fails);

            var callBad = JObject.Parse(McpServer.Handle(
                "{\"jsonrpc\":\"2.0\",\"id\":4,\"method\":\"tools/call\",\"params\":"
              + "{\"name\":\"boom\",\"arguments\":{}}}", fakeExec));
            Check("工具报错时 isError=true", callBad["result"]["isError"]?.Value<bool>() == true,
                "客户端据此判断失败，而不是去解析文本", ref fails);

            var unknown = JObject.Parse(McpServer.Handle(
                "{\"jsonrpc\":\"2.0\",\"id\":5,\"method\":\"nope\"}", fakeExec));
            Check("未知方法回 -32601", unknown["error"]?["code"]?.Value<int>() == -32601,
                "JSON-RPC 标准错误码", ref fails);

            var badJson = JObject.Parse(McpServer.Handle("{不是json", fakeExec));
            Check("坏 JSON 回 -32700", badJson["error"]?["code"]?.Value<int>() == -32700,
                "Parse error", ref fails);

            Console.WriteLine();
            Console.WriteLine(fails == 0 ? "全部通过。" : fails + " 项不通过。");
            return fails == 0 ? 0 : 1;
        }

        private static void Check(string label, bool ok, string note, ref int fails)
        {
            if (!ok) fails++;
            Console.WriteLine("  " + (ok ? "✓" : "✕") + " " + label + " —— " + note);
        }

        // ---- 历史裁剪自检用的小工具 ----
        private static JObject Say(string role, string content) =>
            new JObject { ["role"] = role, ["content"] = content };

        private static string Text(JObject message)
        {
            var content = message == null ? null : message["content"];
            return content == null || content.Type != JTokenType.String ? "" : content.ToString();
        }

        private static string RoleOf(JObject message)
        {
            var role = message == null ? null : message["role"];
            return role == null ? "" : role.ToString();
        }

        private static long Bytes(System.Collections.Generic.List<JObject> list)
        {
            long total = 0;
            foreach (var message in list) total += System.Text.Encoding.UTF8.GetByteCount(Text(message));
            return total;
        }

        /// <summary>相邻两条不能都是 user —— Anthropic 要求角色交替，连着两条会 400。</summary>
        private static bool NoConsecutiveUser(System.Collections.Generic.List<JObject> list)
        {
            for (var i = 1; i < list.Count; i++)
            {
                if (RoleOf(list[i]) == "user" && RoleOf(list[i - 1]) == "user") return false;
            }
            return true;
        }

        private static string Compact(JToken t)
        {
            if (t == null) return "";
            var s = t.ToString(Newtonsoft.Json.Formatting.None).Replace("\r", "").Replace("\n", "");
            return s.Length <= 220 ? s : s.Substring(0, 220) + "…";
        }

        private static string Arg(string[] args, string name)
        {
            var hit = args.FirstOrDefault(a => a.StartsWith(name + "=", StringComparison.OrdinalIgnoreCase));
            return hit == null ? null : hit.Substring(name.Length + 1);
        }
    }
}
