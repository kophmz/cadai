using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Autodesk.AutoCAD.DatabaseServices;
using Newtonsoft.Json.Linq;
using AcApp = Autodesk.AutoCAD.ApplicationServices.Application;

namespace CadAi.Acad
{
    /// <summary>
    /// 线型（linetype）支持：中文别名解析、按需从 .lin 加载、设置到实体，
    /// 以及"设了虚线但屏幕上还是实线"的 LTSCALE 提醒。
    ///
    /// 为什么单开一个文件：draw_entities 和 transform_entities(set_linetype) 共用同一套解析；
    /// 线型的两个坑（表里没有 → 要从 acadiso.lin 加载；LTSCALE 太小 → 看着像实线）
    /// 集中在这里，改一处两边都受益。
    ///
    /// 关键事实：实体的 Linetype 默认是 "ByLayer"，所以只要图层线型对，画出来就是对的。
    /// 这就是以前"只能在 CAD 里手工设层线型"的原因；现在实体可以直接带线型。
    /// </summary>
    internal sealed partial class AcadToolHost
    {
        /// <summary>
        /// 中文/简称 → 标准线型名。键不区分大小写。
        /// 只放"人所共知"的对应，认不出的名字原样交给线型表去查，
        /// 查不到再从 .lin 加载 —— 不给未知名字瞎猜。
        /// </summary>
        private static readonly Dictionary<string, string> LinetypeAliases =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            // 随层 / 随块
            { "随层", "ByLayer" },
            { "bylayer", "ByLayer" },
            { "随块", "ByBlock" },
            { "byblock", "ByBlock" },

            // 实线
            { "实线", "Continuous" },
            { "continuous", "Continuous" },
            { "solid", "Continuous" },

            // 虚线（GB 细虚线 ≈ DASHED；HIDDEN 是国标里"不可见轮廓线"的短虚线）
            { "虚线", "DASHED" },
            { "dashed", "DASHED" },
            { "dash", "DASHED" },
            { "隐藏线", "HIDDEN" },
            { "隐线", "HIDDEN" },
            { "hidden", "HIDDEN" },

            // 点划线（长划-点-长划，轴线/中心线）
            { "点划线", "CENTER" },
            { "中心线", "CENTER" },
            { "轴线", "CENTER" },
            { "center", "CENTER" },
            { "center2", "CENTER2" },
            { "dashdot", "DASHDOT" },

            // 双点划线（假想轮廓线/断裂线）
            { "双点划线", "PHANTOM" },
            { "双点长划线", "PHANTOM" },
            { "phantom", "PHANTOM" },

            // 其他常见
            { "点线", "DOT" },
            { "dot", "DOT" },
            { "分划线", "DIVIDE" },
            { "divide", "DIVIDE" },
            { "边界线", "BORDER" },
            { "border", "BORDER" },
            { "栅栏线", "FENCE" },
            { "fence", "FENCE" },
            { "波浪线", "ZIGZAG" },
            { "zigzag", "ZIGZAG" }
        };

        private static readonly object LinFileLock = new object();
        private static string _linFileCache;

        /// <summary>
        /// 把用户/AI 给的线型名解析成线型表里真实存在的名字（大小写取表里的写法）。
        /// 表里没有就先从 acadiso.lin / acad.lin 加载一次，再找。
        /// </summary>
        private static bool TryResolveLinetype(Transaction tr, Database db, string raw,
                                              out string name, out string error)
        {
            name = null;
            error = null;

            var key = (raw ?? "").Trim();
            if (key.Length == 0) { error = "linetype 不能为空"; return false; }

            string canonical;
            if (!LinetypeAliases.TryGetValue(key, out canonical)) canonical = key;

            var real = FindLinetypeRecord(tr, db, canonical);
            if (real != null) { name = real; return true; }

            if (TryLoadLinetype(db, canonical))
            {
                real = FindLinetypeRecord(tr, db, canonical);
                if (real != null) { name = real; return true; }
            }

            var avail = ListLinetypeNames(tr, db, 30);
            var sb = new StringBuilder();
            sb.Append("线型“").Append(key).Append("”不在本图线型表里，也没能从 .lin 文件加载到。");
            sb.Append("本图已有线型：").Append(string.Join(" / ", avail.ToArray())).Append("。");
            sb.Append("中文可直接写：实线、虚线、点划线、双点划线、隐藏线、随层。");
            error = sb.ToString();
            return false;
        }

        /// <summary>在线型表里按名字（不区分大小写）找，返回表里记录的真实写法；找不到返回 null。</summary>
        private static string FindLinetypeRecord(Transaction tr, Database db, string name)
        {
            try
            {
                var lt = (LinetypeTable)tr.GetObject(db.LinetypeTableId, OpenMode.ForRead);
                foreach (ObjectId id in lt)
                {
                    var r = tr.GetObject(id, OpenMode.ForRead, false) as LinetypeTableRecord;
                    if (r != null && r.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return r.Name;
                }
            }
            catch { }
            return null;
        }

        private static List<string> ListLinetypeNames(Transaction tr, Database db, int limit)
        {
            var list = new List<string>();
            try
            {
                var lt = (LinetypeTable)tr.GetObject(db.LinetypeTableId, OpenMode.ForRead);
                foreach (ObjectId id in lt)
                {
                    if (list.Count >= limit) break;
                    var r = tr.GetObject(id, OpenMode.ForRead, false) as LinetypeTableRecord;
                    if (r != null) list.Add(r.Name);
                }
            }
            catch { }
            return list;
        }

        /// <summary>表里没有就从 .lin 里加载。名字在文件里不存在就失败，交给上层报错。</summary>
        private static bool TryLoadLinetype(Database db, string name)
        {
            var file = FindLinFile(db);
            if (file == null) return false;
            try
            {
                db.LoadLineTypeFile(name, file);
                return true;
            }
            catch
            {
                return false;   // 文件里没这个线型 / 已存在 / 上下文不允许，都当失败
            }
        }

        /// <summary>找 acadiso.lin（米制）或 acad.lin。按"支持路径 → 图形目录 → 安装目录"的顺序。</summary>
        private static string FindLinFile(Database db)
        {
            lock (LinFileLock)
            {
                if (!string.IsNullOrEmpty(_linFileCache) && File.Exists(_linFileCache)) return _linFileCache;
            }

            foreach (var c in CandidateLinFiles(db))
            {
                try
                {
                    if (!File.Exists(c)) continue;
                    lock (LinFileLock) _linFileCache = c;
                    return c;
                }
                catch { }
            }
            return null;
        }

        private static List<string> CandidateLinFiles(Database db)
        {
            var list = new List<string>();
            var names = new[] { "acadiso.lin", "acad.lin", "acadltiso.lin" };

            // 1) 支持文件搜索路径（ACADPREFIX，分号分隔；老版本元素可能带尾部分号）
            try
            {
                var prefix = AcApp.GetSystemVariable("ACADPREFIX") as string;
                if (!string.IsNullOrEmpty(prefix))
                {
                    foreach (var dir in prefix.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        var d = dir.Trim();
                        if (d.Length == 0) continue;
                        foreach (var n in names) list.Add(Path.Combine(d, n));
                    }
                }
            }
            catch { }

            // 2) 图形所在目录（有的单位把自定义 .lin 放在图纸旁边）
            try
            {
                var dir = Path.GetDirectoryName(db.Filename ?? "");
                if (!string.IsNullOrEmpty(dir))
                    foreach (var n in names) list.Add(Path.Combine(dir, n));
            }
            catch { }

            // 3) 安装目录兜底（ACADPREFIX 在某些精简环境下不完整）
            try
            {
                var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                var autodesk = Path.Combine(pf, "Autodesk");
                if (Directory.Exists(autodesk))
                {
                    foreach (var d in Directory.GetDirectories(autodesk))
                    {
                        list.Add(Path.Combine(d, "Support", "acadiso.lin"));
                        list.Add(Path.Combine(d, "Support", "acad.lin"));
                    }
                }
            }
            catch { }

            return list;
        }

        /// <summary>
        /// 给实体设线型 + 线型比例。解析失败抛异常（由调用方收集成该实体的 error）。
        /// notes 非 null 时，会在"设了虚线但看不出来"的情况下追加一条提示。
        /// </summary>
        private static void ApplyLinetype(Transaction tr, Database db, Entity ent, string raw,
                                          JToken scaleToken, JArray notes)
        {
            string name, error;
            if (!TryResolveLinetype(tr, db, raw, out name, out error)) throw new Exception(error);

            ent.Linetype = name;

            double? scale = null;
            if (scaleToken != null && scaleToken.Type != JTokenType.Null)
            {
                double sc = scaleToken.Value<double>();
                if (sc <= 0) throw new Exception("linetype_scale 必须大于 0");
                ent.LinetypeScale = sc;
                scale = sc;
            }

            if (notes != null) AddLtscaleHint(tr, db, ent, name, scale, notes);
        }

        /// <summary>
        /// 线型周期 = 图案长度 × LTSCALE × 实体线型比例。周期远小于图元长度时，
        /// 屏幕上就是一根实线 —— 这是"我明明设了虚线啊"的头号原因，所以主动提示并给一个建议值。
        /// </summary>
        private static void AddLtscaleHint(Transaction tr, Database db, Entity ent, string name,
                                           double? appliedScale, JArray notes)
        {
            if (name.Equals("Continuous", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("ByLayer", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("ByBlock", StringComparison.OrdinalIgnoreCase)) return;

            double patternLen = PatternLengthOf(tr, db, name);
            if (patternLen <= 1e-9) return;

            double global = 1.0;
            try { global = db.Ltscale; } catch { }
            if (global <= 1e-9) global = 1.0;

            double period = patternLen * global * (appliedScale ?? 1.0);
            if (period <= 1e-9) return;

            double entLen = 0;
            try
            {
                var len = Dxf.LengthOf(ent);
                if (len.HasValue) entLen = len.Value;
            }
            catch { }

            // 周期不到图元长度的 1/8 才值得提醒；短线段本身就看不出图案，不必啰嗦
            if (entLen <= 1e-9 || period * 8 >= entLen) return;

            foreach (var n in notes)
                if (n.ToString().IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0) return;

            double suggest = NiceScale(entLen / (patternLen * 6.0));
            notes.Add("线型 " + name + " 已设上，但当前 LTSCALE=" + R(global) + "，线型周期只有 " + R(period)
                + " 个图形单位，相对这根图元的长度 " + R(entLen) + " 太细，屏幕上仍会看着像实线。"
                + "要真看出图案，再画一次并传 linetype_scale=" + R(suggest)
                + "（按出图比例给：1:100 常用 50~100），或者把全图 LTSCALE 调到相近的量级。");
        }

        private static double PatternLengthOf(Transaction tr, Database db, string name)
        {
            try
            {
                var lt = (LinetypeTable)tr.GetObject(db.LinetypeTableId, OpenMode.ForRead);
                foreach (ObjectId id in lt)
                {
                    var r = tr.GetObject(id, OpenMode.ForRead, false) as LinetypeTableRecord;
                    if (r != null && r.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return r.PatternLength;
                }
            }
            catch { }
            return 0;
        }

        /// <summary>把 37.42 这样的建议比例收成 20 / 25 / 50 / 100 这种顺眼的数。</summary>
        private static double NiceScale(double v)
        {
            if (v <= 1) return 1;
            double p = Math.Pow(10, Math.Floor(Math.Log10(v)));
            double m = v / p;
            double r = m <= 1.2 ? 1 : m <= 1.8 ? 1.5 : m <= 2.5 ? 2 : m <= 3.5 ? 3 : m <= 5 ? 5 : 10;
            return r * p;
        }

        private static string R(double v)
        {
            return Math.Round(v, 3).ToString("0.###");
        }

        /// <summary>线型是用在"看不见"的地方最多的一类，顺手把可用清单摊开给调用方排查。</summary>
        private static JObject LinetypeErrorDetail(Transaction tr, Database db)
        {
            var avail = new JArray();
            foreach (var n in ListLinetypeNames(tr, db, 30)) avail.Add(n);
            return new JObject { ["available"] = avail };
        }
    }
}
