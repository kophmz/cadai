using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Newtonsoft.Json.Linq;

namespace CadAi.Core
{
    /// <summary>
    /// 工具清单来自内嵌的 tools.json —— 改工具定义不用改 C# 代码，
    /// 也避免了在源文件里手写大段 JSON 转义出错。
    /// </summary>
    public static class ToolCatalog
    {
        private static string _json;
        private static string[] _names;
        private static readonly object _lock = new object();

        public const string ResourceName = "CadAi.Core.Web.tools.json";

        public static string Json
        {
            get
            {
                if (_json != null) return _json;
                lock (_lock)
                {
                    if (_json != null) return _json;
                    var asm = typeof(ToolCatalog).GetTypeInfo().Assembly;
                    using (var s = asm.GetManifestResourceStream(ResourceName))
                    {
                        if (s == null)
                            throw new FileNotFoundException("找不到内嵌资源 " + ResourceName);
                        using (var r = new StreamReader(s))
                            _json = r.ReadToEnd();
                    }
                }
                return _json;
            }
        }

        /// <summary>
        /// 工具名数组。错误协议里 detail.available 用它 ——
        /// "未知工具"时直接把可选值列给调用方，别让它靠猜。
        /// </summary>
        public static string[] Names
        {
            get
            {
                if (_names != null) return _names;
                lock (_lock)
                {
                    if (_names != null) return _names;

                    var list = new List<string>();
                    try
                    {
                        var arr = JArray.Parse(Json);
                        foreach (var item in arr)
                        {
                            var n = (item["function"] == null ? null : item["function"]["name"]);
                            if (n != null) list.Add(n.ToString());
                        }
                    }
                    catch { }

                    _names = list.ToArray();
                    return _names;
                }
            }
        }

        private static JArray _schemas;

        /// <summary>
        /// 发给模型的 schema：<c>Json</c> 去掉 <c>x-cadai</c> 扩展字段之后的版本。
        ///
        /// <para>
        /// 扩展字段是给宿主自己看的（中文标题、是否改图、是否要 confirm），
        /// 模型不需要也不该看到——多一份它读不懂的字段，只会多一份被模仿的可能。
        /// 严格校验的服务端甚至会因为未知字段直接拒掉整个请求。
        /// </para>
        /// <para>
        /// 缓存同一个实例：它只被序列化，不会被修改。要改请改 <c>tools.json</c>。
        /// </para>
        /// </summary>
        public static JArray Schemas
        {
            get
            {
                if (_schemas != null) return _schemas;
                lock (_lock)
                {
                    if (_schemas != null) return _schemas;

                    var arr = JArray.Parse(Json);
                    foreach (var item in arr)
                    {
                        var fn = item["function"] as JObject;
                        if (fn != null) fn.Remove("x-cadai");
                    }

                    _schemas = arr;
                    return _schemas;
                }
            }
        }

        /// <summary>
        /// 某个工具的扩展元数据（<c>tools.json</c> 里的 <c>x-cadai</c>）。
        /// 没有就返回 null —— 调用方必须自己兜底，不能假设每个工具都写全了。
        /// </summary>
        public static JObject Meta(string tool)
        {
            if (string.IsNullOrEmpty(tool)) return null;

            var map = Metas();
            JObject meta;
            return map.TryGetValue(tool, out meta) ? meta : null;
        }

        private static Dictionary<string, JObject> _metas;

        private static Dictionary<string, JObject> Metas()
        {
            if (_metas != null) return _metas;

            lock (_lock)
            {
                if (_metas != null) return _metas;

                var map = new Dictionary<string, JObject>(System.StringComparer.Ordinal);
                try
                {
                    var arr = JArray.Parse(Json);
                    foreach (var item in arr)
                    {
                        var fn = item["function"] as JObject;
                        if (fn == null) continue;

                        var name = (fn["name"] ?? "").ToString();
                        var meta = fn["x-cadai"] as JObject;
                        if (name.Length > 0 && meta != null) map[name] = meta;
                    }
                }
                catch
                {
                    // tools.json 坏掉时退化成"没有元数据"，界面回落到工具名，不能让对话起不来
                }

                _metas = map;
                return _metas;
            }
        }
    }
}
