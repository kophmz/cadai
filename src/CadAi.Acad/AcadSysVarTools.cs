using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Newtonsoft.Json.Linq;
using AcApp = Autodesk.AutoCAD.ApplicationServices.Application;

namespace CadAi.Acad
{
    /// <summary>
    /// 系统变量只读查询（list_system_variables）。
    ///
    /// 为什么需要：LTSCALE 的建议只在「给某根线设线型」的那一刻触发（AcadLinetype 的
    /// AddLtscaleHint），模型没有任何办法主动问「这张图的 LTSCALE / DIMSCALE 是多少」。
    /// 出图比例不对的排查第一步就是看这几个值。
    ///
    /// 只读、白名单、不附建议值：建议值依赖出图比例，工具不知道比例，给错就是误导。
    /// </summary>
    internal sealed partial class AcadToolHost
    {
        /// <summary>
        /// 白名单 = 默认组。不放开任意变量名：GetSystemVariable 对未知名字会抛，
        /// 而且没必要让模型读一切系统变量。
        /// </summary>
        private static readonly string[] DefaultSysVars =
        {
            "LTSCALE", "DIMSCALE", "PSLTSCALE", "MSLTSCALE", "CANNOSCALE", "LWDISPLAY", "PDMODE"
        };

        private JObject ListSystemVariables(Transaction tr, Document doc, JObject a)
        {
            var wanted = new List<string>();
            var arr = a["names"] as JArray;

            if (arr != null && arr.Count > 0)
            {
                foreach (var t in arr)
                {
                    var n = (t == null || t.Type == JTokenType.Null) ? "" : t.ToString().Trim();
                    if (n.Length == 0) continue;

                    var hit = DefaultSysVars.FirstOrDefault(
                        x => string.Equals(x, n, StringComparison.OrdinalIgnoreCase));
                    if (hit == null)
                    {
                        return ErrObj("INVALID_ARGS",
                            "不支持的系统变量：" + n,
                            "只支持这些（只读）：" + string.Join(" / ", DefaultSysVars) + "。");
                    }
                    if (!wanted.Contains(hit)) wanted.Add(hit);
                }
            }

            if (wanted.Count == 0) wanted.AddRange(DefaultSysVars);

            var items = new JArray();
            foreach (var name in wanted)
            {
                try
                {
                    var v = AcApp.GetSystemVariable(name);
                    var o = new JObject { ["name"] = name };

                    // 类型不统一：DIMSCALE 是 double，PSLTSCALE/LWDISPLAY/PDMODE 是 short，
                    // CANNOSCALE 是字符串名。数值保留数值，其余转字符串。
                    if (v is double d) o["value"] = Math.Round(d, 6);
                    else if (v is short s) o["value"] = (int)s;
                    else if (v is int i) o["value"] = i;
                    else if (v is bool b) o["value"] = b;
                    else o["value"] = v == null ? JValue.CreateNull() : (JToken)v.ToString();

                    items.Add(o);
                }
                catch (Exception ex)
                {
                    items.Add(new JObject { ["name"] = name, ["error"] = ex.Message });
                }
            }

            return new JObject
            {
                ["variables"] = items,
                ["count"] = items.Count,
                ["note"] = "只读。不附建议值——比例是否合适要结合 get_layouts 的视口比例自己判断。"
            };
        }
    }
}
