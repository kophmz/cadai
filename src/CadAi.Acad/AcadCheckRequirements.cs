using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Newtonsoft.Json.Linq;

namespace CadAi.Acad
{
    /// <summary>
    /// check_drawing 的 requirements 求值：把「你说的合格」变成「机器能判的合格」。
    ///
    /// 定位（刻意不做的事）：只做**确定性可判**的检查 —— 数量、取值、属性、几何量、空间包含。
    /// 不做「AI 读图判断设计意图」（缺倒角标注、公差含义模糊那一类）：不可复现、
    /// 假失败多、也没法验收。这是规则引擎与 AI agent 的分界，业界分得很清。
    ///
    /// 判定六档，后四档**一律不算通过**：
    ///   pass            满足
    ///   fail            明确不满足
    ///   unknown         目标集合为空，无从判断（如"每个杆塔都要有塔号"但图上一个杆塔都没有）
    ///   unsupported     这条规则需要的信息图里没有（如要求测面积但目标是 LINE）
    ///   ambiguous       数据自相矛盾（如同一对象匹配到多个互斥取值）
    ///   not_applicable  规则本身不适用（如要求块属性齐全，但全图无块）
    ///
    /// kind 是**运算类型**（正交、通用），行业语义放在 target 和参数里：
    /// 这样加一个行业只是加一套模板（users/requirements/*.md），不用改这里的代码。
    /// </summary>
    internal sealed partial class AcadToolHost
    {
        private const string OPASS = "pass";
        private const string OFAIL = "fail";
        private const string OUNKNOWN = "unknown";
        private const string OUNSUP = "unsupported";
        private const string OAMBIG = "ambiguous";
        private const string ONA = "not_applicable";

        private static readonly string[] ReqKinds =
        {
            "text_exists", "text_value", "count", "property", "measure", "contain"
        };

        private JArray EvalRequirements(Transaction tr, Database db, BlockTableRecord ms, JArray reqs, int maxHandles)
        {
            var results = new JArray();
            for (int i = 0; i < reqs.Count; i++)
            {
                JObject r = null;
                try { r = reqs[i] as JObject; }
                catch { }

                if (r == null)
                {
                    var bad = new JObject
                    {
                        ["index"] = i,
                        ["verdict"] = OFAIL,
                        ["reason"] = "requirement 必须是对象"
                    };
                    results.Add(bad);
                    continue;
                }

                results.Add(EvalOne(tr, db, ms, r, i, maxHandles));
            }
            return results;
        }

        private JObject EvalOne(Transaction tr, Database db, BlockTableRecord ms, JObject req, int index, int maxHandles)
        {
            var res = new JObject { ["index"] = index };
            string id = (req["id"] ?? "").ToString();
            if (id.Length > 0) res["id"] = id;
            string desc = (req["desc"] ?? "").ToString();
            if (desc.Length > 0) res["desc"] = desc;

            var kind = (req["kind"] ?? "").ToString().Trim().ToLowerInvariant();
            res["kind"] = kind;

            if (Array.IndexOf(ReqKinds, kind) < 0)
            {
                return Verdict(res, OUNSUP, "不支持的 kind：「" + kind + "」，可用：" + string.Join(" / ", ReqKinds));
            }

            string target = (req["target"] ?? "").ToString().Trim();
            res["target"] = target.Length == 0 ? "(全部)" : target;

            string selErr;
            List<Entity> targets = SelectTargets(tr, ms, target, out selErr);
            if (selErr != null) return Verdict(res, OFAIL, "target 写法有误：" + selErr);

            res["matched"] = targets.Count;

            switch (kind)
            {
                case "text_exists": return EvalTextExists(res, tr, targets, req, maxHandles);
                case "text_value": return EvalTextValue(res, tr, targets, req, maxHandles);
                case "count": return EvalCount(res, targets, req);
                case "property": return EvalProperty(res, tr, targets, req, maxHandles);
                case "measure": return EvalMeasure(res, tr, targets, req, maxHandles);
                case "contain": return EvalContain(res, tr, targets, req, maxHandles);
                default: return Verdict(res, OUNSUP, "未实现：" + kind);
            }
        }

        // ---------------- 各 kind ----------------

        private JObject EvalTextExists(JObject res, Transaction tr, List<Entity> targets, JObject req, int maxHandles)
        {
            string pattern = (req["pattern"] ?? "").ToString();
            if (pattern.Length == 0) return Verdict(res, OFAIL, "text_exists 需要 pattern");

            Regex rx;
            try { rx = new Regex(pattern, RegexOptions.CultureInvariant); }
            catch (Exception ex) { return Verdict(res, OFAIL, "pattern 不是合法正则：" + ex.Message); }

            int min = req.Value<int?>("min") ?? 1;
            int max = req.Value<int?>("max") ?? int.MaxValue;

            if (targets.Count == 0)
                return Verdict(res, OUNKNOWN, "目标集合为空（target 没命中任何实体），这条要求无从判断");

            var hits = new List<string>();
            foreach (var ent in targets)
            {
                var texts = TextOf(tr, ent);
                foreach (var t in texts)
                    if (rx.IsMatch(t)) { hits.Add(HandleOf(ent)); break; }
            }

            res["found"] = hits.Count;
            res["expected"] = min + " ≤ 条数 ≤ " + (max == int.MaxValue ? "∞" : max.ToString());

            if (hits.Count < min)
            {
                res["handles"] = new JArray(hits.Take(maxHandles).Cast<object>().ToArray());
                return Verdict(res, OFAIL, "只找到 " + hits.Count + " 处匹配 " + pattern + "，至少要 " + min + " 处");
            }
            if (hits.Count > max)
            {
                res["handles"] = new JArray(hits.Take(maxHandles).Cast<object>().ToArray());
                return Verdict(res, OFAIL, "找到 " + hits.Count + " 处匹配 " + pattern + "，超过上限 " + max);
            }

            return Verdict(res, OPASS, "找到 " + hits.Count + " 处匹配");
        }

        private JObject EvalTextValue(JObject res, Transaction tr, List<Entity> targets, JObject req, int maxHandles)
        {
            string pattern = (req["pattern"] ?? "").ToString();
            var allowed = req["values"] as JArray;
            double? lo = req.Value<double?>("min");
            double? hi = req.Value<double?>("max");

            if (pattern.Length == 0 && targets.Count == 0)
                return Verdict(res, OUNKNOWN, "既没给 pattern 也没命中目标，无从判断");
            if (allowed == null && lo == null && hi == null)
                return Verdict(res, OFAIL, "text_value 需要 values 或 min/max 之一");

            Regex rx = null;
            if (pattern.Length > 0)
            {
                try { rx = new Regex(pattern, RegexOptions.CultureInvariant); }
                catch (Exception ex) { return Verdict(res, OFAIL, "pattern 不是合法正则：" + ex.Message); }
            }

            var bad = new JArray();
            var seen = new JArray();
            int checkedCount = 0;
            int noNumber = 0;

            foreach (var ent in targets)
            {
                var texts = TextOf(tr, ent);
                foreach (var t in texts)
                {
                    if (rx != null && !rx.IsMatch(t)) continue;
                    checkedCount++;

                    bool ok;
                    string note;
                    if (allowed != null)
                    {
                        ok = allowed.Any(v => string.Equals(v.ToString(), t.Trim(), StringComparison.OrdinalIgnoreCase));
                        note = t.Trim();
                    }
                    else
                    {
                        var nums = ExtractNumbers(t);
                        if (nums.Count == 0) { noNumber++; continue; }
                        ok = nums.All(n => (lo == null || n >= lo.Value) && (hi == null || n <= hi.Value));
                        note = string.Join(",", nums.Select(n => n.ToString("0.####")));
                    }

                    if (seen.Count < 5) seen.Add(note);
                    if (!ok && bad.Count < maxHandles)
                        bad.Add(new JObject { ["handle"] = HandleOf(ent), ["value"] = note });
                }
            }

            res["checked"] = checkedCount;
            if (seen.Count > 0) res["samples"] = seen;

            if (checkedCount == 0)
                return Verdict(res, OUNKNOWN, "没有匹配到任何文字，这条要求无从判断");
            if (allowed == null && noNumber == checkedCount)
                return Verdict(res, OUNSUP, "匹配到的文字里没有数字，无法按 min/max 判");

            if (bad.Count > 0)
            {
                res["violations"] = bad;
                return Verdict(res, OFAIL, "有 " + bad.Count + " 处取值不在允许范围内");
            }

            return Verdict(res, OPASS, checkedCount + " 处取值都在范围内");
        }

        private JObject EvalCount(JObject res, List<Entity> targets, JObject req)
        {
            // 上下限都不给 → 区间是 [0, ∞]，任何数量都满足。
            // 那等于一条没有约束的规则，判 pass 只会制造"都通过了"的假象，
            // 和"没测到不能说成合格"是同一类错误。
            var minTok = req["min"];
            var maxTok = req["max"];
            bool hasMin = minTok != null && minTok.Type != JTokenType.Null;
            bool hasMax = maxTok != null && maxTok.Type != JTokenType.Null;
            if (!hasMin && !hasMax)
                return Verdict(res, OUNSUP,
                    "count 既没给 min 也没给 max，等于没有约束，判不出通过与否。补一个上下限（如 \"min\":1 或 \"max\":0）。");

            int min = req.Value<int?>("min") ?? 0;
            int max = req.Value<int?>("max") ?? int.MaxValue;

            res["found"] = targets.Count;
            res["expected"] = min + " ≤ 数量 ≤ " + (max == int.MaxValue ? "∞" : max.ToString());

            // 计数类的 0 是确定答案，不是"未知"
            if (targets.Count < min)
                return Verdict(res, OFAIL, "只有 " + targets.Count + " 个，至少需要 " + min + " 个");
            if (targets.Count > max)
                return Verdict(res, OFAIL, "有 " + targets.Count + " 个，超过上限 " + max);

            return Verdict(res, OPASS, "数量 " + targets.Count + " 符合要求");
        }

        private JObject EvalProperty(JObject res, Transaction tr, List<Entity> targets, JObject req, int maxHandles)
        {
            string attr = (req["attr"] ?? "").ToString().Trim().ToLowerInvariant();
            string op = ((req["op"] ?? "eq").ToString().Trim().ToLowerInvariant());
            var value = req["value"];
            string want = value == null ? "" : value.ToString();

            if (attr.Length == 0) return Verdict(res, OFAIL, "property 需要 attr（layer / color / linetype / height / rotation）");
            if (value == null) return Verdict(res, OFAIL, "property 需要 value（要拿来比的目标值，如 \"DL-地线\" 或 1）");
            if (targets.Count == 0) return Verdict(res, OUNKNOWN, "目标集合为空，无从判断");

            var bad = new JArray();
            int unsupportedCount = 0, checkedCount = 0;

            foreach (var ent in targets)
            {
                string actual;
                switch (attr)
                {
                    case "layer": actual = ent.Layer ?? ""; break;
                    case "color": actual = ent.ColorIndex.ToString(); break;
                    case "linetype": actual = ent.Linetype ?? ""; break;
                    case "height":
                    {
                        var h = TextHeightOf(ent);
                        if (h == null) { unsupportedCount++; continue; }
                        actual = h.Value.ToString("0.####");
                        break;
                    }
                    case "rotation":
                    {
                        double? rot = RotationDegOf(ent);
                        if (rot == null) { unsupportedCount++; continue; }
                        actual = rot.Value.ToString("0.###");
                        break;
                    }
                    default:
                        return Verdict(res, OUNSUP, "不支持的 attr：「" + attr + "」");
                }

                checkedCount++;
                if (!Compare(actual, want, op))
                {
                    if (bad.Count < maxHandles)
                        bad.Add(new JObject { ["handle"] = HandleOf(ent), ["actual"] = actual });
                }
            }

            res["checked"] = checkedCount;

            if (checkedCount == 0 && unsupportedCount > 0)
                return Verdict(res, OUNSUP, "目标实体都不带 " + attr + " 这个属性（" + unsupportedCount + " 个）");

            if (bad.Count > 0)
            {
                res["violations"] = bad;
                res["expected"] = attr + " " + op + " " + want;
                return Verdict(res, OFAIL, "有 " + bad.Count + " 个实体不满足 " + attr + " " + op + " " + want);
            }

            return Verdict(res, OPASS, checkedCount + " 个实体的 " + attr + " 都满足 " + op + " " + want);
        }

        private JObject EvalMeasure(JObject res, Transaction tr, List<Entity> targets, JObject req, int maxHandles)
        {
            string what = (req["what"] ?? "length").ToString().Trim().ToLowerInvariant();
            double? lo = req.Value<double?>("min");
            double? hi = req.Value<double?>("max");

            if (lo == null && hi == null) return Verdict(res, OFAIL, "measure 需要 min 或 max");
            if (targets.Count == 0) return Verdict(res, OUNKNOWN, "目标集合为空，无从判断");

            var bad = new JArray();
            int unsupportedCount = 0, checkedCount = 0;
            double minSeen = double.MaxValue, maxSeen = double.MinValue;

            foreach (var ent in targets)
            {
                double? v = null;
                switch (what)
                {
                    case "length":
                    {
                        var c = ent as Curve;
                        if (c != null) { try { v = c.GetDistanceAtParameter(c.EndParam); } catch { } }
                        break;
                    }
                    case "radius":
                    {
                        var ci = ent as Circle;
                        if (ci != null) { v = ci.Radius; break; }
                        var ar = ent as Arc;
                        if (ar != null) v = ar.Radius;
                        break;
                    }
                    case "area":
                    {
                        var ar2 = Dxf.AreaOf(ent);
                        if (ar2.HasValue) v = ar2.Value;
                        break;
                    }
                    default:
                        return Verdict(res, OUNSUP, "不支持的 what：「" + what + "」（可用 length / radius / area）");
                }

                if (v == null) { unsupportedCount++; continue; }
                checkedCount++;
                if (v.Value < minSeen) minSeen = v.Value;
                if (v.Value > maxSeen) maxSeen = v.Value;

                bool ok = (lo == null || v.Value >= lo.Value) && (hi == null || v.Value <= hi.Value);
                if (!ok && bad.Count < maxHandles)
                    bad.Add(new JObject { ["handle"] = HandleOf(ent), ["actual"] = Math.Round(v.Value, 4) });
            }

            res["checked"] = checkedCount;
            if (checkedCount > 0)
            {
                res["range_seen"] = new JObject
                {
                    ["min"] = Math.Round(minSeen, 4),
                    ["max"] = Math.Round(maxSeen, 4)
                };
            }
            res["expected"] = (lo == null ? "−∞" : lo.Value.ToString("0.####"))
                            + " ≤ " + what + " ≤ " + (hi == null ? "∞" : hi.Value.ToString("0.####"));

            if (checkedCount == 0)
                return Verdict(res, OUNSUP, "目标实体都测不出 " + what + "（" + unsupportedCount + " 个）");

            if (bad.Count > 0)
            {
                res["violations"] = bad;
                return Verdict(res, OFAIL, "有 " + bad.Count + " 个实体的 " + what + " 超出范围");
            }

            return Verdict(res, OPASS, checkedCount + " 个实体的 " + what + " 都在范围内");
        }

        private JObject EvalContain(JObject res, Transaction tr, List<Entity> targets, JObject req, int maxHandles)
        {
            var box = req["in_extents"] as JObject;
            if (box == null)
            {
                if ((req["in_handle"] ?? "").ToString().Trim().Length > 0)
                    return Verdict(res, OUNSUP, "in_handle 暂不支持；请改用 in_extents 给一个矩形");

                return Verdict(res, OFAIL, "contain 需要 in_extents：{\"min\":[x,y],\"max\":[x,y]}");
            }

            Vector3d cmin, cmax;
            if (!ParseBox(box, out cmin, out cmax))
                return Verdict(res, OFAIL, "in_extents 格式应为 {\"min\":[x,y],\"max\":[x,y]}");

            if (targets.Count == 0) return Verdict(res, OUNKNOWN, "目标集合为空，无从判断");

            var bad = new JArray();
            int noBox = 0, checkedCount = 0;
            double tol = req.Value<double?>("tolerance") ?? 1e-6;

            foreach (var ent in targets)
            {
                // ★ 文字类实体不要碰 GeometricExtents：它要解析字体排版，
                // 字体缺失时 AutoCAD 原生层会直接崩（AccessViolationException 属损坏状态异常，
                // 托管 try/catch 抓不住 —— 2026-11-25 真崩过一次）。这类实体按"测不到"处理。
                if (ent is DBText || ent is MText || ent is AttributeReference || ent is AttributeDefinition)
                {
                    noBox++;
                    continue;
                }

                Extents3d ext;
                try { ext = ent.GeometricExtents; }
                catch { noBox++; continue; }

                checkedCount++;
                bool inside =
                    ext.MinPoint.X >= cmin.X - tol && ext.MinPoint.Y >= cmin.Y - tol &&
                    ext.MaxPoint.X <= cmax.X + tol && ext.MaxPoint.Y <= cmax.Y + tol;

                if (!inside && bad.Count < maxHandles)
                {
                    bad.Add(new JObject
                    {
                        ["handle"] = HandleOf(ent),
                        ["extents"] = ExtJson(ext)
                    });
                }
            }

            res["checked"] = checkedCount;
            res["container"] = new JObject
            {
                ["min"] = new JArray(Math.Round(cmin.X, 4), Math.Round(cmin.Y, 4)),
                ["max"] = new JArray(Math.Round(cmax.X, 4), Math.Round(cmax.Y, 4))
            };

            if (checkedCount == 0)
                return Verdict(res, OUNSUP, "目标实体都取不到包围盒（" + noBox + " 个）");

            if (bad.Count > 0)
            {
                res["violations"] = bad;
                return Verdict(res, OFAIL, "有 " + bad.Count + " 个实体超出指定范围");
            }

            return Verdict(res, OPASS, checkedCount + " 个实体都在范围内");
        }

        // ---------------- 辅助 ----------------

        private static JObject Verdict(JObject res, string verdict, string reason)
        {
            res["verdict"] = verdict;
            if (!string.IsNullOrEmpty(reason)) res["reason"] = reason;
            return res;
        }

        /// <summary>
        /// target 语法：分号分隔的多个条件，全部满足才算命中。
        ///   layer:PAT   图层（支持 * ?）
        ///   type:TYPE   图元类型（LINE / TEXT / INSERT ...）
        ///   block:NAME  块名（仅 INSERT）
        ///   handles:A,B 指定 handle
        /// 空串 = 全部实体。
        /// </summary>
        private List<Entity> SelectTargets(Transaction tr, BlockTableRecord ms, string spec, out string error)
        {
            error = null;
            var list = new List<Entity>();

            var conds = new List<string>();
            if (!string.IsNullOrEmpty(spec))
                foreach (var part in spec.Split(';'))
                {
                    var p = part.Trim();
                    if (p.Length > 0) conds.Add(p);
                }

            HashSet<string> handleSet = null;
            foreach (var c in conds)
            {
                int colon = c.IndexOf(':');
                if (colon <= 0) { error = "条件「" + c + "」格式应为 key:value"; return list; }
                var key = c.Substring(0, colon).Trim().ToLowerInvariant();
                var val = c.Substring(colon + 1).Trim();

                if (key == "handles")
                {
                    handleSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var h in val.Split(',')) if (h.Trim().Length > 0) handleSet.Add(h.Trim());
                }
                else if (key != "layer" && key != "type" && key != "block")
                {
                    error = "不认识的 key「" + key + "」（可用 layer / type / block / handles）";
                    return list;
                }
            }

            foreach (ObjectId id in ms)
            {
                if (id.IsErased) continue;
                Entity ent;
                try { ent = tr.GetObject(id, OpenMode.ForRead, false) as Entity; }
                catch { continue; }
                if (ent == null) continue;

                bool ok = true;
                foreach (var c in conds)
                {
                    int colon = c.IndexOf(':');
                    var key = c.Substring(0, colon).Trim().ToLowerInvariant();
                    var val = c.Substring(colon + 1).Trim();

                    switch (key)
                    {
                        case "layer":
                            if (!Wildcard(val, ent.Layer ?? "0")) { ok = false; }
                            break;
                        case "type":
                            if (!string.Equals(Dxf.TypeName(ent), val, StringComparison.OrdinalIgnoreCase)) ok = false;
                            break;
                        case "block":
                        {
                            var br = ent as BlockReference;
                            string bn = "";
                            try { bn = br == null ? "" : br.Name; } catch { }
                            if (br == null || !string.Equals(bn, val, StringComparison.OrdinalIgnoreCase)) ok = false;
                            break;
                        }
                        case "handles":
                            if (handleSet == null || !handleSet.Contains(HandleOf(ent))) ok = false;
                            break;
                    }

                    if (!ok) break;
                }

                if (ok) list.Add(ent);
            }

            return list;
        }

        /// <summary>简单通配：* 任意长、? 单字符，忽略大小写。不用 VB 的 Like 以免引入依赖。</summary>
        private static bool Wildcard(string pattern, string text)
        {
            if (string.IsNullOrEmpty(pattern) || pattern == "*") return true;
            var sb = new System.Text.StringBuilder("^");
            foreach (var ch in pattern)
            {
                if (ch == '*') sb.Append(".*");
                else if (ch == '?') sb.Append('.');
                else sb.Append(Regex.Escape(ch.ToString()));
            }
            sb.Append("$");
            try { return Regex.IsMatch(text ?? "", sb.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant); }
            catch { return false; }
        }

        private static string HandleOf(Entity ent)
        {
            try { return ent.Handle.ToString(); } catch { return ""; }
        }

        private static List<string> TextOf(Transaction tr, Entity ent)
        {
            var list = new List<string>();

            var t = ent as DBText;
            if (t != null) { list.Add(t.TextString ?? ""); return list; }

            var mt = ent as MText;
            if (mt != null) { list.Add(mt.Contents ?? ""); return list; }

            var ar = ent as AttributeReference;
            if (ar != null) { list.Add(ar.TextString ?? ""); return list; }

            // 块参照里的属性
            var br = ent as BlockReference;
            if (br != null)
            {
                try
                {
                    foreach (ObjectId aid in br.AttributeCollection)
                    {
                        var a = tr.GetObject(aid, OpenMode.ForRead, false) as AttributeReference;
                        if (a != null) list.Add(a.TextString ?? "");
                    }
                }
                catch { }
            }

            return list;
        }

        private static List<double> ExtractNumbers(string text)
        {
            var nums = new List<double>();
            if (string.IsNullOrEmpty(text)) return nums;
            foreach (Match m in Regex.Matches(text, @"-?\d+(?:\.\d+)?"))
            {
                double d;
                if (double.TryParse(m.Value, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out d))
                    nums.Add(d);
            }
            return nums;
        }

        private static double? TextHeightOf(Entity ent)
        {
            var t = ent as DBText;
            if (t != null) return t.Height;
            var mt = ent as MText;
            if (mt != null) return mt.TextHeight;
            var ar = ent as AttributeReference;
            if (ar != null) return ar.Height;
            return null;
        }

        private static double? RotationDegOf(Entity ent)
        {
            var t = ent as DBText;
            if (t != null) return t.Rotation * 180.0 / Math.PI;
            return null;
        }

        private static bool Compare(string actual, string want, string op)
        {
            if (op == "eq" || op == "ne")
            {
                bool eq = string.Equals((actual ?? "").Trim(), (want ?? "").Trim(), StringComparison.OrdinalIgnoreCase);
                return op == "eq" ? eq : !eq;
            }

            double a, b;
            if (!double.TryParse((actual ?? "").Trim(), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out a)) return false;
            if (!double.TryParse((want ?? "").Trim(), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out b)) return false;

            switch (op)
            {
                case "gt": return a > b;
                case "ge": return a >= b;
                case "lt": return a < b;
                case "le": return a <= b;
                default: return false;
            }
        }

        private static bool ParseBox(JObject box, out Vector3d cmin, out Vector3d cmax)
        {
            cmin = new Vector3d();
            cmax = new Vector3d();

            var mn = box["min"] as JArray;
            var mx = box["max"] as JArray;
            if (mn == null || mx == null || mn.Count < 2 || mx.Count < 2) return false;

            try
            {
                cmin = new Vector3d(mn[0].Value<double>(), mn[1].Value<double>(), 0);
                cmax = new Vector3d(mx[0].Value<double>(), mx[1].Value<double>(), 0);
            }
            catch { return false; }

            return true;
        }

        private static JArray ExtJson(Extents3d ext)
        {
            return new JArray(
                new JArray(Math.Round(ext.MinPoint.X, 3), Math.Round(ext.MinPoint.Y, 3)),
                new JArray(Math.Round(ext.MaxPoint.X, 3), Math.Round(ext.MaxPoint.Y, 3)));
        }
    }
}
