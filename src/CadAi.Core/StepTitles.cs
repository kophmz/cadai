using System;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CadAi.Core
{
    /// <summary>
    /// 一次工具调用的「界面描述」：中文标题 + 中文参数摘要。
    /// 只给界面看，**不进模型上下文**——模型那边拿到的是工具原始 JSON，
    /// 两套东西混用的话，模型会开始引用我们自己写的界面文案。
    /// </summary>
    public sealed class StepDesc
    {
        public string Title { get; }
        public string Args { get; }

        public StepDesc(string title, string args)
        {
            Title = title ?? "";
            Args = args ?? "";
        }
    }

    /// <summary>
    /// 步骤标题的**唯一真源**：工具名 → 中文标题 + 中文参数摘要，外加结果预览的排版。
    ///
    /// <para>
    /// 为什么放在 C# 而不放在 chat.html：页面只负责画，不负责认工具。认工具的地方一旦有两份
    /// （页面一份、宿主一份），新增一个工具就会漏改一处，界面上开始出现 "get_entities_stats"
    /// 这种原始名。CADAI 的工具已经有 35 个，靠前端自己认是撑不住的。
    /// </para>
    /// <para>
    /// 兜底文案也是中文：认不出的工具显示「调用工具 xxx」，宁可难看也不漏回英文。
    /// 新增工具时**必须**在这里加一条，否则界面会漏出原始工具名。
    /// </para>
    /// </summary>
    public static class StepTitles
    {
        /// <summary>结果预览的字符上限。超过就截断——面板一屏放不下，模型也不看这段。</summary>
        public const int MaxOutputChars = 4000;

        /// <summary>参数摘要的字符上限。它是一行副标题，长了会把标题挤掉。</summary>
        public const int MaxArgsChars = 72;

        /// <summary>
        /// 描述一次工具调用。返回中文标题与参数摘要；<paramref name="args"/> 为空或坏掉也不抛，
        /// 参数摘要留空即可——步骤行不该因为一段坏参数而整块消失。
        /// </summary>
        public static StepDesc Describe(string tool, JObject args)
        {
            return new StepDesc(Title(tool, args), Summary(tool, args));
        }

        /// <summary>
        /// 中文标题。
        ///
        /// 基础标题来自 <c>tools.json</c> 的 <c>x-cadai.title</c>：一个工具"自己是什么"
        /// 应该跟它的定义放在一起，而不是散在界面代码里——否则加一个工具就要改两处，
        /// 漏改的那处表现为界面上突然冒出英文工具名。
        ///
        /// 预演态的标题（"预演替换" / "写入文件（预览）"）也用元数据里的
        /// <c>previewTitle</c> + <c>previewWhen</c> 表达，不在代码里写条件分支。
        /// </summary>
        private static string Title(string tool, JObject args)
        {
            // 参数驱动的标题，跟"预演"无关，只能在代码里判
            if (string.Equals(tool, "new_drawing", StringComparison.Ordinal))
            {
                return Str(args, "template").Length > 0 ? "新建图纸（模板）" : "新建图纸";
            }

            var meta = ToolCatalog.Meta(tool);
            if (meta == null) return "调用工具 " + tool;

            var title = Str(meta, "title");
            if (title.Length == 0) title = "调用工具 " + tool;

            var preview = Str(meta, "previewTitle");
            if (preview.Length == 0) return title;

            var when = Str(meta, "previewWhen");
            var isPreview = string.Equals(when, "no_confirm", StringComparison.Ordinal)
                ? !IsExplicitTrue(args, "confirm")
                : IsExplicitTrue(args, "dry_run");

            return isPreview ? preview : title;
        }

        /// <summary>
        /// 中文参数摘要。只回答"这次调用带了什么"，不碰标题；
        /// 认不出的工具返回空串——标题那边已经给了兜底文案。
        /// </summary>
        private static string Summary(string tool, JObject args)
        {
            switch (tool ?? "")
            {
                // ── 读 ──
                case "get_drawing_info":
                    return "";
                case "get_layouts":
                    var layout = Str(args, "layout");
                    return layout.Length > 0 ? "布局 " + layout : "全部布局";
                case "get_selected_entities":
                    return "";
                case "find_entities":
                    return Conditions(args);
                case "query_entity":
                    return Str(args, "handle");
                case "get_entities_stats":
                    return Conditions(args);
                case "measure":
                    return MeasureArgs(args);
                case "list_raster_images":
                    return "";
                case "show_raster_image":
                    return Str(args, "handle");
                case "capture_view":
                    return CaptureTarget(args);
                case "read_file":
                    var file = FileName(Str(args, "path"));
                    var sheet = Str(args, "sheet");
                    return sheet.Length > 0 ? Join(file, "工作表 " + sheet) : file;
                case "list_files":
                    return Join(FileName(Str(args, "path")), Str(args, "pattern"));
                case "get_text_styles":
                    return "";
                case "list_skills":
                    return "";
                case "load_skill":
                    return Str(args, "name");
                case "check_drawing":
                    return "";
                case "inspect":
                    var mode = Str(args, "mode");
                    if (mode.Length == 0) mode = "bounds";
                    var scope = Str(args, "layer");
                    return scope.Length > 0 ? mode + " · 图层 " + scope : mode;

                // ── 写 ──
                case "draw_entities":
                    var drawn = Count(args, "entities");
                    var drawLayer = Str(args, "layer");
                    return drawLayer.Length > 0 ? Join(drawn, "图层 " + drawLayer) : drawn;
                case "transform_entities":
                    return Join(OpName(Str(args, "op")), Count(args, "handles"));
                case "replace_text":
                    var find = Str(args, "find");
                    var repl = Str(args, "replace");
                    // 两个都空（只按 handles/layer 批量改）时不要拼出「」→「」这种空括号
                    return find.Length == 0 && repl.Length == 0
                        ? ""
                        : "「" + Clip(find, 16) + "」→「" + Clip(repl, 16) + "」";
                case "delete_entity":
                    return Count(args, "handles");
                case "undo":
                    var steps = Str(args, "steps");
                    return steps.Length > 0 ? steps + " 步" : "1 步";
                case "zoom_to":
                    var zoomHandle = Str(args, "handle");
                    if (zoomHandle.Length > 0) return zoomHandle;
                    return args != null && args["extents"] != null ? "范围" : "";
                case "annotate_coordinate":
                    return Join(AnnotSource(args), Count(args, "points"), StyleName(Str(args, "style")));
                case "compute_points":
                    return AnnotSource(args);
                case "set_layer_state":
                    var layers = Str(args, "layers");
                    if (layers.Length == 0) layers = Str(args, "except");
                    return Join(layers, LayerFlags(args));
                case "purge_unused":
                    return IsExplicitTrue(args, "confirm") ? "" : "只统计";
                case "set_units":
                    return UnitsName(Str(args, "units"));
                case "set_style_font":
                    var style = Str(args, "style");
                    var font = Str(args, "font");
                    return font.Length > 0 ? Join(style, "→ " + font) : style;
                case "write_file":
                    return Join(FileName(Str(args, "path")), Str(args, "mode"));

                // ── 图纸级 ──
                case "new_drawing":
                    return FileName(Str(args, "path"));
                case "open_drawing":
                    return FileName(Str(args, "path"));
                case "save_drawing":
                    return Join(FileName(Str(args, "path")), "原文件");
                case "close_drawing":
                    var closed = FileName(Str(args, "path"));
                    if (closed.Length > 0) return closed;
                    return IsExplicitTrue(args, "discard") ? "丢弃修改" : "";

                // ── 交互 / 批 ──
                case "pick":
                    return Join(PickKind(Str(args, "kind")), Clip(Str(args, "prompt"), 24));
                case "apply_ops":
                    return Count(args, "ops");

                default:
                    return "";
            }
        }

        /// <summary>
        /// 判断工具结果是否"执行失败"。
        ///
        /// 旧写法是 <c>result.Contains("\"error\"")</c>，但 check_drawing 的返回天然带
        /// summary.error 统计字段——哪怕 0 个错误，字符串里也有 "error"，面板于是显示 ✕，
        /// 看起来像工具挂了。这里只看顶层语义：
        ///   顶层 error 非空        → 失败
        ///   顶层 status == "error" → 失败（apply_ops 用这个）
        /// 非 JSON 结果退回字符串判断，避免漏判纯文本错误。
        ///
        /// **失败判据只有这一份**：ChatSession 用它决定图标，这里用它决定文案的措辞，
        /// 两处各写一套必然出现「图标是叉、文字却说成功」。
        /// </summary>
        public static bool Failed(string result)
        {
            if (string.IsNullOrWhiteSpace(result)) return false;

            var t = result.TrimStart();
            if (t.Length == 0 || t[0] != '{')
                return result.IndexOf("\"error\"", StringComparison.Ordinal) >= 0;

            try
            {
                var o = JObject.Parse(result);

                var err = o["error"];
                if (err != null && err.Type != JTokenType.Null && err.ToString().Trim().Length > 0)
                    return true;

                var st = o["status"];
                if (st != null && string.Equals(st.ToString(), "error", StringComparison.OrdinalIgnoreCase))
                    return true;

                return false;
            }
            catch
            {
                return result.IndexOf("\"error\"", StringComparison.Ordinal) >= 0;
            }
        }

        /// <summary>
        /// 把工具结果压成一段可读文本，给界面展开看。
        ///
        /// 顺序是刻意的：**先说人话，再挂原始 JSON**。用户点开步骤是来"看它到底读了什么 /
        /// 报了什么"，不是来看字段名的。失败侧把 code 和 suggestion 一并给出，
        /// 否则他会以为是插件坏了而不是模型参数写错了。
        /// </summary>
        public static string Output(string result, int maxChars)
        {
            if (maxChars <= 0) maxChars = MaxOutputChars;
            if (string.IsNullOrEmpty(result)) return "";

            JObject o;
            try
            {
                var t = result.TrimStart();
                if (t.Length == 0 || t[0] != '{') return Clip(result, maxChars);
                o = JObject.Parse(result);
            }
            catch
            {
                return Clip(result, maxChars);
            }

            var sb = new StringBuilder();

            if (Failed(result))
            {
                sb.Append("失败：").Append(ErrorText(o["error"]));

                var code = Str(o, "code");
                if (code.Length > 0) sb.Append("（").Append(code).Append("）");

                var suggestion = Str(o, "suggestion");
                if (suggestion.Length > 0) sb.Append("\n建议：").Append(suggestion);
            }
            else
            {
                // 有 plan 就一行一条：apply_ops 的预演结果本来就是给人逐条核对的。
                var plan = o["plan"] as JArray;
                if (plan != null && plan.Count > 0)
                {
                    for (var i = 0; i < plan.Count; i++)
                    {
                        if (i > 0) sb.Append('\n');
                        sb.Append(plan[i] == null ? "" : plan[i].ToString());
                    }
                }
                else
                {
                    var message = Str(o, "message");
                    if (message.Length > 0) sb.Append(message);
                }
            }

            // 挂上除"已经用过的字段"之外的全部内容，缩进后便于肉眼扫。
            var detail = new JObject();
            foreach (var p in o.Properties())
            {
                var key = p.Name;
                if (key == "error" || key == "code" || key == "suggestion" || key == "message") continue;
                if (!Failed(result) && key == "plan") continue;
                detail[key] = p.Value == null ? JValue.CreateNull() : p.Value.DeepClone();
            }

            if (detail.Count > 0)
            {
                var json = detail.ToString(Formatting.Indented);
                if (json.Length > 0 && json != "{}")
                {
                    if (sb.Length > 0) sb.Append("\n\n");
                    sb.Append(json);
                }
            }

            if (sb.Length == 0) sb.Append(Clip(result, maxChars));
            return Clip(sb.ToString(), maxChars);
        }

        // ------------------------------------------------------------------
        // 参数取值：全部做"缺字段就留空"，绝不抛
        // ------------------------------------------------------------------

        /// <summary>
        /// capture_view 的参数摘要：不带 target 就是截当前视图（留空），
        /// 带了就显示截的是什么——否则界面上两个 capture_view 看起来一模一样。
        /// </summary>
        private static string CaptureTarget(JObject args)
        {
            var tgt = args == null ? null : args["target"] as JObject;
            if (tgt == null) return "";
            var one = Str(tgt, "handle");
            if (one.Length > 0) return one;
            var many = tgt["handles"] as JArray;
            if (many != null && many.Count > 0) return many.Count + " 个实体";
            return "指定范围";
        }

        private static string Str(JObject args, string key)
        {
            if (args == null) return "";
            try
            {
                var token = args[key];
                if (token == null || token.Type == JTokenType.Null) return "";
                if (token.Type == JTokenType.Array)
                {
                    var arr = (JArray)token;
                    var list = new StringBuilder();
                    for (var i = 0; i < arr.Count && i < 3; i++)
                    {
                        if (i > 0) list.Append('、');
                        list.Append(arr[i] == null ? "" : arr[i].ToString());
                    }
                    if (arr.Count > 3) list.Append(" 等 ").Append(arr.Count).Append(" 项");
                    return list.ToString();
                }
                return token.ToString().Trim();
            }
            catch
            {
                return "";
            }
        }

        /// <summary>只认显式的 true。缺省、null、"false" 一律 false——
        /// 各工具的 dry_run 默认值不一样，靠猜必然出错，所以只在这里判断"用户/模型明确要求的"。</summary>
        private static bool IsExplicitTrue(JObject args, string key)
        {
            if (args == null) return false;
            try
            {
                var token = args[key];
                if (token == null || token.Type == JTokenType.Null) return false;
                return token.Type == JTokenType.Boolean && (bool)token;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>"3 个实体" / "3 个对象"。数组为空时返回空串，界面就只显示标题。</summary>
        private static string Count(JObject args, string key)
        {
            if (args == null) return "";
            try
            {
                var arr = args[key] as JArray;
                return arr == null || arr.Count == 0 ? "" : arr.Count + " 个";
            }
            catch
            {
                return "";
            }
        }

        /// <summary>搜索/统计类工具的条件摘要：fig 图层、circle、含「图框」。没有条件就是空串。</summary>
        private static string Conditions(JObject args)
        {
            if (args == null) return "";
            var sb = new StringBuilder();
            var type = Str(args, "type");
            if (type.Length > 0) sb.Append(type);
            var layer = Str(args, "layer");
            if (layer.Length > 0) Append(sb, "图层 " + layer);
            var block = Str(args, "block_name");
            if (block.Length > 0) Append(sb, "块 " + block);
            var text = Str(args, "text_contains");
            if (text.Length > 0) Append(sb, "含「" + Clip(text, 20) + "」");
            var xdata = Str(args, "xdata_app");
            if (xdata.Length > 0) Append(sb, "扩展数据 " + xdata);
            return sb.ToString();
        }

        private static string MeasureArgs(JObject args)
        {
            var count = Count(args, "handles");
            if (count.Length > 0) return count + "实体";
            if (args != null && args["from"] != null && args["to"] != null) return "两点之间";
            return "";
        }

        private static string AnnotSource(JObject args)
        {
            if (args == null) return "";
            if (args["grid_a"] != null || args["grid_b"] != null) return "轴网交点";
            var handles = Count(args, "handles");
            if (handles.Length > 0) return handles + "对象";
            var points = Count(args, "points");
            if (points.Length > 0) return points + "点";
            if (args["between"] != null) return "两点等分";
            return "";
        }

        private static string LayerFlags(JObject args)
        {
            if (args == null) return "";
            var sb = new StringBuilder();
            foreach (var key in new[] { "on", "frozen", "locked" })
            {
                var value = Str(args, key);
                if (value.Length == 0) continue;
                Append(sb, key + "=" + value);
            }
            return sb.ToString();
        }

        private static string OpName(string op)
        {
            switch ((op ?? "").ToLowerInvariant())
            {
                case "move": return "移动";
                case "copy": return "复制";
                case "rotate": return "旋转";
                case "scale": return "缩放";
                case "mirror": return "镜像";
                case "set": return "改属性";
                case "delete": return "删除";
                default: return op ?? "";
            }
        }

        private static string StyleName(string style)
        {
            switch ((style ?? "").ToLowerInvariant())
            {
                case "survey": return "测量坐标";
                case "building": return "建筑坐标";
                default: return style ?? "";
            }
        }

        private static string PickKind(string kind)
        {
            switch ((kind ?? "").ToLowerInvariant())
            {
                case "point": return "点";
                case "selection": return "选择对象";
                case "window": return "框选范围";
                default: return kind ?? "";
            }
        }

        private static string UnitsName(string units)
        {
            switch ((units ?? "").ToLowerInvariant())
            {
                case "mm": case "millimeter": case "millimeters": return "毫米";
                case "m": case "meter": case "meters": return "米";
                case "cm": return "厘米";
                case "inch": case "inches": return "英寸";
                default: return units ?? "";
            }
        }

        private static string ErrorText(JToken error)
        {
            if (error == null) return "未知错误";

            // 两种形状都收：{error:{message,suggestion}} 与 {error:"文本"}
            if (error is JObject obj)
            {
                var message = Str(obj, "message");
                if (message.Length > 0) return message;
                return obj.ToString(Formatting.None);
            }

            var text = error.ToString().Trim();
            return text.Length > 0 ? text : "未知错误";
        }

        /// <summary>路径取文件名即可：完整路径会把一行副标题占满，而用户认的是文件名。</summary>
        private static string FileName(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            var trimmed = path.TrimEnd('\\', '/');
            var cut = trimmed.LastIndexOfAny(new[] { '\\', '/' });
            return cut >= 0 && cut < trimmed.Length - 1 ? trimmed.Substring(cut + 1) : trimmed;
        }

        private static string Join(string a, string b)
        {
            if (string.IsNullOrEmpty(a)) return b ?? "";
            if (string.IsNullOrEmpty(b)) return a;
            return a + " · " + b;
        }

        private static string Join(string a, string b, string c)
        {
            var head = Join(a, b);
            return string.IsNullOrEmpty(head) ? (c ?? "") : Join(head, c);
        }

        private static void Append(StringBuilder sb, string part)
        {
            if (string.IsNullOrEmpty(part)) return;
            if (sb.Length > 0) sb.Append(" · ");
            sb.Append(part);
        }

        /// <summary>
        /// 截断。net472 没有范围索引（<c>s[..n]</c> 直接编译失败），统一用 Substring。
        /// 参数摘要超长时补省略号，但结果预览补的是"共 N 字符"，因为那里用户要知道被砍掉多少。
        /// </summary>
        private static string Clip(string text, int max)
        {
            if (string.IsNullOrEmpty(text) || text.Length <= max) return text ?? "";
            return text.Substring(0, max) + "…";
        }
    }
}
