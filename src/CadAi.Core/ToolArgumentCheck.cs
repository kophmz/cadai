using System;
using System.Collections.Generic;
using System.Globalization;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CadAi.Core
{
    /// <summary>
    /// 调工具之前的参数体检。
    ///
    /// <para>
    /// 存在的理由：模型给出的参数坏掉时，最常见的是"根本没送进来"，而不是"工具执行失败"。
    /// 旧实现在解析失败时直接 <c>new JObject()</c> —— 参数被静默丢光，工具只能回一句
    /// "缺 handle"，模型看不出是被截断，于是原样再发一遍，白烧一轮。
    /// </para>
    /// <para>
    /// 处置分两档（先救、救不了才教）：
    /// 能无损转的自动转（数字/布尔被加了引号、数组被写成字符串），
    /// 不让模型为一对引号多跑一轮；转不了的给出**可执行的纠正**，
    /// 说清缺哪个字段、哪个值类型不对。
    /// </para>
    /// <para>
    /// 提示里绝不能出现"已执行""已修改"，否则模型会当成成功。
    /// </para>
    /// </summary>
    public static class ToolArgumentCheck
    {
        /// <summary>体检结果。<see cref="Problem"/> 非空时这次调用不能执行。</summary>
        public sealed class Verdict
        {
            public JObject Args;
            public string Problem;
            public string Suggestion;
            public JObject Detail;

            public bool Ok { get { return Problem == null; } }
        }

        private static Dictionary<string, JObject> _schemas;
        private static readonly object _lock = new object();

        /// <summary>
        /// 检查并按需纠正。工具不在清单里时原样放行——那是 ToolCatalog 的职责，
        /// 不在这里判两次（两处判据必然漂）。
        /// </summary>
        public static Verdict Inspect(string tool, string rawArgs)
        {
            var schema = Schema(tool);
            if (schema == null) return new Verdict { Args = TryParse(rawArgs) };

            var raw = (rawArgs ?? "").Trim();

            JObject args;
            if (raw.Length == 0)
            {
                args = new JObject();
            }
            else
            {
                try
                {
                    args = JObject.Parse(raw);
                }
                catch (JsonException)
                {
                    // 半截 JSON 几乎总是 max_tokens 截断：这时"补全"没用，得让它拆小。
                    return Bad(tool,
                        tool + " 的参数不是合法 JSON（通常是被截断了），工具未执行",
                        "把参数完整放进 tool call 再发一次；内容本身太长就拆成多次调用，每次改一部分",
                        new JObject { ["args_head"] = Head(raw, 160) });
                }
            }

            /* 先查"拼错"，再查"缺必填"。
             *
             * 顺序反了会绕远路：模型把 ops 写成 opeartion 时，先报"缺 ops"它只会
             * 再补一个 ops，参数里变成两个键，下一轮接着错。先说"不认识 opeartion"
             * 一轮就能改对。 */
            var misspelled = InspectUnknown(tool, schema, args);
            if (misspelled != null) return misspelled;

            var missing = MissingRequired(schema, args);
            if (missing.Count > 0)
            {
                var listed = new JArray();
                foreach (var name in missing) listed.Add(name);

                return Bad(tool,
                    tool + " 缺必填字段：" + string.Join("、", missing) + "，工具未执行",
                    "把这些字段补进 tool call 的参数里重新发一次（不要写在正文里）",
                    new JObject { ["missing"] = listed });
            }

            var coerced = Coerce(schema, args);
            return new Verdict { Args = coerced ?? args };
        }

        /// <summary>
        /// 找出"认得出是拼错了"的字段名。
        ///
        /// <para>
        /// 为什么只拦"能匹配上"的：CADAI 的 tools.json 是手写 schema，不像反射生成的那样天然完整。
        /// 如果无差别拒收所有未知键，schema 一旦漏写某个实际支持的参数，我们就开始误伤合法调用。
        /// 编辑距离能匹配上的，才是有把握判断的拼写错误（<c>opeartion</c> → <c>ops</c>）；
        /// 完全无关的字段放行，宁可漏判也不误杀。
        /// </para>
        /// <para>
        /// 为什么必须在"缺必填"之前判：模型把 <c>ops</c> 写成 <c>opeartion</c> 时，
        /// 先报"缺 ops"它只会再补一个 ops，参数里变成两个键，下一轮接着错。
        /// 先说"不认识 opeartion，是不是想写 ops"，一轮就能改对。
        /// </para>
        /// </summary>
        private static Verdict InspectUnknown(string tool, JObject schema, JObject args)
        {
            var properties = schema["properties"] as JObject;
            if (properties == null) return null;

            var legal = LegalNames(properties);

            var guessed = new JObject();
            var reported = new List<string>();

            foreach (var key in WalkUnknown(args, properties, ""))
            {
                // 取叶子名做比较：ops[0].addres 该跟 args 的字段比，不是跟整串比
                var leaf = key.Substring(key.LastIndexOf('.') + 1);
                var near = Closest(leaf, legal, 1);
                if (near.Length == 0) continue;

                guessed[key] = near[0];
                reported.Add(key);
            }

            if (reported.Count == 0) return null;

            var pairs = new List<string>();
            foreach (var key in reported) pairs.Add(key + " → " + guessed[key]);

            return Bad(tool,
                tool + " 不认识这些字段：" + string.Join("、", pairs) + "，工具未执行",
                "合法字段：" + string.Join(" / ", legal) + "；照这个改一遍重发",
                new JObject { ["did_you_mean"] = guessed });
        }

        /// <summary>
        /// 可匹配的字段名全集：顶层的 + 一层嵌套的。
        ///
        /// 必须并进来：<c>ops[0].arg</c> 该跟 <c>args</c> 比，而 args 只在嵌套层。
        /// 只拿顶层 [ops / dry_run / confirm] 去比，"arg" 跟谁都不像，拼错就漏判。
        /// officeai 的 NestedFieldCandidates 做的是同一件事。
        /// </summary>
        private static List<string> LegalNames(JObject properties)
        {
            var legal = new List<string>();

            foreach (var property in properties)
            {
                if (!legal.Contains(property.Key)) legal.Add(property.Key);

                var items = (property.Value as JObject)?["items"] as JObject;
                var nested = items?["properties"] as JObject;
                if (nested == null) continue;

                foreach (var child in nested)
                {
                    if (!legal.Contains(child.Key)) legal.Add(child.Key);
                }
            }

            return legal;
        }

        /// <summary>
        /// 逐层找出 schema 不认识的键。只做一层嵌套（数组元素的直接属性）：
        /// apply_ops 的 <c>ops[].args</c> 是自由形状，再往里没有字段定义可比。
        /// </summary>
        private static IEnumerable<string> WalkUnknown(JObject target, JObject properties, string prefix)
        {
            foreach (var pair in target)
            {
                var propSchema = properties[pair.Key] as JObject;
                if (propSchema == null)
                {
                    yield return prefix + pair.Key;
                    continue;
                }

                // 数组元素如果是对象且有字段定义，进去查一层
                var items = propSchema["type"] == null || propSchema["type"].ToString() != "array"
                    ? null
                    : propSchema["items"] as JObject;
                if (items == null) continue;

                var itemProps = items["properties"] as JObject;
                if (itemProps == null) continue;

                var array = pair.Value as JArray;
                if (array == null) continue;

                for (var i = 0; i < array.Count; i++)
                {
                    var element = array[i] as JObject;
                    if (element == null) continue;

                    foreach (var nested in WalkUnknown(element, itemProps, prefix + pair.Key + "[" + i + "]."))
                        yield return nested;
                }
            }
        }

        /// <summary>
        /// 最接近的候选名。阈值随名字长度放宽（短名最多差 2 个字符），
        /// 精确命中不再建议——那时模型该改的是别的字段，不是名字。
        /// </summary>
        public static string[] Closest(string input, IList<string> candidates, int take)
        {
            if (string.IsNullOrWhiteSpace(input) || candidates == null || candidates.Count == 0)
                return new string[0];

            var needle = input.ToLowerInvariant();
            var scored = new List<KeyValuePair<int, string>>();

            for (var i = 0; i < candidates.Count; i++)
            {
                var candidate = candidates[i];
                if (string.IsNullOrEmpty(candidate)) continue;
                if (string.Equals(candidate, input, StringComparison.OrdinalIgnoreCase)) continue;

                var distance = Distance(needle, candidate.ToLowerInvariant());
                var limit = Math.Max(2, Math.Min(needle.Length, candidate.Length) / 3);
                if (distance <= limit) scored.Add(new KeyValuePair<int, string>(distance, candidate));
            }

            scored.Sort(delegate (KeyValuePair<int, string> a, KeyValuePair<int, string> b)
            {
                var byDistance = a.Key.CompareTo(b.Key);
                return byDistance != 0 ? byDistance : string.CompareOrdinal(a.Value, b.Value);
            });

            var result = new List<string>();
            for (var i = 0; i < scored.Count && i < take; i++) result.Add(scored[i].Value);
            return result.ToArray();
        }

        /// <summary>Levenshtein。字段名最长几十个字符，朴素 DP 足够。</summary>
        private static int Distance(string a, string b)
        {
            if (a.Length == 0) return b.Length;
            if (b.Length == 0) return a.Length;

            var previous = new int[b.Length + 1];
            var current = new int[b.Length + 1];

            for (var j = 0; j <= b.Length; j++) previous[j] = j;

            for (var i = 1; i <= a.Length; i++)
            {
                current[0] = i;

                for (var j = 1; j <= b.Length; j++)
                {
                    var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                    var best = Math.Min(current[j - 1] + 1, previous[j] + 1);
                    current[j] = Math.Min(best, previous[j - 1] + cost);
                }

                var swap = previous;
                previous = current;
                current = swap;
            }

            return previous[b.Length];
        }

        /// <summary>某个工具在 tools.json 里的 <c>parameters</c> 节点；找不到返回 null。</summary>
        public static JObject Schema(string tool)
        {
            if (string.IsNullOrEmpty(tool)) return null;

            var map = Schemas();
            JObject schema;
            return map.TryGetValue(tool, out schema) ? schema : null;
        }

        /// <summary>
        /// 列出 schema 完全不认识的键（含一层嵌套，写法如 <c>ops[0].arg</c>）。
        ///
        /// <para>
        /// 只供直连通道做**软告警**，不进 <see cref="Inspect"/> 的拦截判据。
        /// 两件事要分开看：<c>InspectUnknown</c> 硬拦的是"编辑距离够近、有把握是拼错"的键，
        /// 因为手写 schema 可能漏写真实支持的参数，无差别拒收会误伤合法调用；
        /// 但完全不提也不行 —— <c>undo</c> 传 <c>count</c>（正确是 <c>steps</c>）时，
        /// 工具用默认值跑完还回"成功"，调用方永远不知道自己传的键被丢了。
        /// </para>
        /// <para>
        /// 所以这里只回答"哪些键我不认识"，怎么处置交给调用方（见 UiServer 的 _ignored_args）。
        /// </para>
        /// </summary>
        public static string[] UnknownKeys(string tool, JObject args)
        {
            if (args == null) return new string[0];

            var schema = Schema(tool);
            var properties = schema == null ? null : schema["properties"] as JObject;
            if (properties == null) return new string[0];

            var keys = new List<string>();
            foreach (var key in WalkUnknown(args, properties, ""))
                if (!keys.Contains(key)) keys.Add(key);

            return keys.ToArray();
        }

        private static Dictionary<string, JObject> Schemas()
        {
            if (_schemas != null) return _schemas;

            lock (_lock)
            {
                if (_schemas != null) return _schemas;

                var map = new Dictionary<string, JObject>(StringComparer.Ordinal);
                try
                {
                    var arr = JArray.Parse(ToolCatalog.Json);
                    foreach (var item in arr)
                    {
                        var fn = item["function"] as JObject;
                        if (fn == null) continue;

                        var name = (fn["name"] ?? "").ToString();
                        var parameters = fn["parameters"] as JObject;
                        if (name.Length > 0 && parameters != null) map[name] = parameters;
                    }
                }
                catch
                {
                    // tools.json 坏掉时退化成"不体检"，不能因此让整个对话起不来
                }

                _schemas = map;
                return _schemas;
            }
        }

        private static List<string> MissingRequired(JObject schema, JObject args)
        {
            var missing = new List<string>();
            var required = schema["required"] as JArray;
            if (required == null) return missing;

            foreach (var token in required)
            {
                var name = token == null ? null : token.ToString();
                if (string.IsNullOrEmpty(name)) continue;

                // 显式 null 等同于没给：工具反序列化出来也是 null，早报比晚报好
                var value = args[name];
                if (value == null || value.Type == JTokenType.Null) missing.Add(name);
            }

            return missing;
        }

        /// <summary>
        /// 把明显写错类型的值改回来。只动"声明了类型、值却是字符串"的情况：
        ///   <c>"5"</c> → <c>5</c>、<c>"true"</c> → <c>true</c>、
        ///   <c>"[\"3F2\"]"</c> → <c>["3F2"]</c>（数组被写成字符串，模型常犯）
        ///
        /// 不动字符串字段：把 <c>"007"</c> 当数字转会吃掉前导零，那是数据损坏不是纠正。
        /// 返回 null 表示无需改动。
        /// </summary>
        private static JObject Coerce(JObject schema, JObject args)
        {
            var properties = schema["properties"] as JObject;
            if (properties == null) return null;

            JObject copy = null;

            foreach (var property in properties)
            {
                var declared = DeclaredType(property.Value);
                if (declared == null) continue;

                var value = args[property.Key];
                if (value == null || value.Type != JTokenType.String) continue;

                var text = value.ToString();
                JToken replacement = null;

                if (declared == "boolean")
                {
                    bool flag;
                    if (bool.TryParse(text.Trim(), out flag)) replacement = new JValue(flag);
                }
                else if (declared == "integer")
                {
                    long whole;
                    if (long.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out whole))
                        replacement = new JValue(whole);
                }
                else if (declared == "number")
                {
                    double number;
                    if (double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out number))
                        replacement = new JValue(number);
                }
                else if (declared == "array" || declared == "object")
                {
                    // 只在这种"整串就是一个 JSON"的形态上救：模型把数组序列化成了字符串。
                    var trimmed = text.Trim();
                    var looksJson = trimmed.Length > 1 && (trimmed[0] == '[' || trimmed[0] == '{');
                    if (looksJson)
                    {
                        try
                        {
                            var parsed = JToken.Parse(trimmed);
                            if (declared == "array" && parsed is JArray) replacement = parsed;
                            if (declared == "object" && parsed is JObject) replacement = parsed;
                        }
                        catch (JsonException)
                        {
                            // 不是 JSON，就是普通字符串，保持原样
                        }
                    }
                }

                if (replacement == null) continue;

                if (copy == null) copy = (JObject)args.DeepClone();
                copy[property.Key] = replacement;
            }

            return copy;
        }

        private static string DeclaredType(JToken schema)
        {
            if (schema == null) return null;

            var type = schema["type"];
            if (type != null && type.Type == JTokenType.String) return type.ToString();

            // 有些 schema 用 type: ["string","null"] 这种联合类型
            var arr = type as JArray;
            if (arr == null) return null;

            foreach (var item in arr)
            {
                var name = item == null ? null : item.ToString();
                if (!string.IsNullOrEmpty(name) && name != "null") return name;
            }

            return null;
        }

        private static JObject TryParse(string rawArgs)
        {
            if (string.IsNullOrWhiteSpace(rawArgs)) return new JObject();

            try
            {
                return JObject.Parse(rawArgs);
            }
            catch
            {
                return new JObject();
            }
        }

        private static Verdict Bad(string tool, string problem, string suggestion, JObject detail)
        {
            detail["tool"] = tool;
            return new Verdict { Args = new JObject(), Problem = problem, Suggestion = suggestion, Detail = detail };
        }

        private static string Head(string text, int max)
        {
            return text.Length <= max ? text : text.Substring(0, max) + "…";
        }
    }
}
