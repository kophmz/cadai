using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Newtonsoft.Json.Linq;

namespace CadAi.Acad
{
    /// <summary>
    /// 图纸自检（check_drawing）。
    ///
    /// 为什么单独做一个检查命令：靠提示词让模型"改完自己看一眼"是不可靠的 ——
    /// 模型会漏、会忘、会自我感觉良好。把检查项做成确定性代码，谁都能跑：
    /// 模型改完调它，主代理验收也调它，人排查也调它（AICHECK）。
    ///
    /// 只读：不动任何数据，只回 findings。输出按规则聚合（一条规则一条 finding +
    /// 若干 handle），避免一张脏图返回几万行。
    /// </summary>
    internal sealed partial class AcadToolHost
    {
        private JObject CheckDrawing(Transaction tr, Document doc, JObject a)
        {
            var db = doc.Database;

            var want = ToNameSet(a["checks"] as JArray);
            var onlyLayers = ToNameSet(a["layers"] as JArray);
            var prefixes = ToNameList(a["prefixes"] as JArray);
            var maxHandles = Math.Max(1, Math.Min(200, a.Value<int?>("max_handles") ?? 20));
            // 短标注判据的比例阈值：Measurement < 箭头尺寸 × DIMSCALE × ratio 就算「箭头挤满尺寸线」
            var annoRatio = Math.Max(0.1, Math.Min(20.0, a.Value<double?>("annotation_ratio") ?? 2.0));
            // 纸面最小字高（mm）。A3 图上低于 2mm 基本看不清。
            var minPrinted = Math.Max(0.1, Math.Min(50.0, a.Value<double?>("min_printed_text_height") ?? 2.0));

            bool Want(string name) { return want.Count == 0 || want.Contains(name); }

            var findings = new JArray();
            int errors = 0, warnings = 0, infos = 0;

            // 请求了但没查成的规则：给 coverage.not_checked 用。
            // 「没请求」和「请求了没查成」是两回事，不能混成一句"没检查"。
            var skippedRules = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            void Add(string code, string severity, string message, string suggestion, JObject detail)
            {
                var o = new JObject
                {
                    ["code"] = code,
                    ["severity"] = severity,
                    ["message"] = message
                };
                if (!string.IsNullOrWhiteSpace(suggestion)) o["suggestion"] = suggestion;
                if (detail != null) o["detail"] = detail;
                findings.Add(o);

                if (severity == "error") errors++;
                else if (severity == "warning") warnings++;
                else infos++;
            }

            JObject Handles(string key, List<string> list)
            {
                return new JObject
                {
                    ["count"] = list.Count,
                    [key] = new JArray(list.Take(maxHandles).Cast<object>().ToArray())
                };
            }

            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);

            int total = 0;
            var layerUse = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var emptyText = new List<string>();
            var zeroLen = new List<string>();
            var orphanRef = new List<string>();
            var proxies = new List<string>();
            var xrefStatus = new List<JObject>();
            var dimStale = new List<string>();
            var dimTooSmall = new List<string>();
            var printedSmall = new List<string>();
            var printedTexts = new List<double[]>();   // x, y, height
            var printedHandles = new List<string>();
            var notApplicable = new JArray();
            var dimDoublePrefix = new List<string>();
            var dimCaret = new List<string>();

            foreach (ObjectId id in ms)
            {
                if (id.IsErased) continue;

                Entity ent;
                try { ent = tr.GetObject(id, OpenMode.ForRead, false) as Entity; }
                catch { continue; }
                if (ent == null) continue;

                total++;
                var layer = string.IsNullOrEmpty(ent.Layer) ? "0" : ent.Layer;
                int c;
                layerUse[layer] = layerUse.TryGetValue(layer, out c) ? c + 1 : 1;

                string handle = null;
                try { handle = ent.Handle.ToString(); } catch { }

                // ---- 空文字 ----
                if (Want("empty_text"))
                {
                    var txt = ent as DBText;
                    if (txt != null && string.IsNullOrWhiteSpace(txt.TextString) && handle != null)
                        emptyText.Add(handle);

                    var mt = ent as MText;
                    if (mt != null && LooksEmpty(mt.Contents) && handle != null)
                        emptyText.Add(handle);
                }

                // ---- 零长度 / 退化几何 ----
                if (Want("zero_length") && handle != null)
                {
                    var line = ent as Line;
                    if (line != null && line.Length < 1e-9) zeroLen.Add(handle);

                    var circle = ent as Circle;
                    if (circle != null && circle.Radius < 1e-9) zeroLen.Add(handle);

                    var arc = ent as Arc;
                    if (arc != null && (arc.Radius < 1e-9 || Math.Abs(arc.EndAngle - arc.StartAngle) < 1e-12))
                        zeroLen.Add(handle);

                    var pl = ent as Polyline;
                    if (pl != null)
                    {
                        try { if (pl.Length < 1e-9) zeroLen.Add(handle); } catch { }
                    }
                }

                // ---- 纸面字高：先把模型文字的位置和字高收起来，循环后再按视口换算 ----
                if (Want("printed_text") && handle != null)
                {
                    var dtxt = ent as DBText;
                    if (dtxt != null)
                    {
                        try
                        {
                            printedTexts.Add(new[] { dtxt.Position.X, dtxt.Position.Y, dtxt.Height });
                            printedHandles.Add(handle);
                        }
                        catch { }
                    }
                    var mtx = ent as MText;
                    if (mtx != null)
                    {
                        try
                        {
                            printedTexts.Add(new[] { mtx.Location.X, mtx.Location.Y, mtx.TextHeight });
                            printedHandles.Add(handle);
                        }
                        catch { }
                    }
                }

                // ---- 标注文字 ----
                // 只查手改过文字的标注：默认标注 DimensionText 是空串（验证序 1 实测），
                // 空串表示跟随测量值，不存在「前缀重复」或「控制符」的问题。
                if (Want("dimensions") && handle != null)
                {
                    var dim = ent as Dimension;
                    if (dim != null)
                    {
                        string dt = null;
                        try { dt = dim.DimensionText; } catch { }

                        // 短标注与「文字有没有手改」无关，必须在 dt 判断之外
                        try
                        {
                            var ds = (DimStyleTableRecord)tr.GetObject(dim.DimensionStyle, OpenMode.ForRead);
                            var arrow = ds.Dimasz * ds.Dimscale;
                            if (arrow > 0 && dim.Measurement > 0 && dim.Measurement < arrow * annoRatio)
                                dimTooSmall.Add(handle);
                        }
                        catch { }

                        if (!string.IsNullOrWhiteSpace(dt))
                        {
                            // 去掉 <> 占位后再判前缀，否则「<>ØØ」会漏
                            var body = dt.Replace("<>", "").Trim();

                            // 重复的直径/半径前缀：ØØ150、%%c%%c150、RR50、R R50
                            if (Regex.IsMatch(body, @"^(%%[cC]|Ø|⌀)\s*(%%[cC]|Ø|⌀)", RegexOptions.IgnoreCase)
                                || Regex.IsMatch(body, @"^[Rr]\s*[Rr]"))
                                dimDoublePrefix.Add(handle);

                            // ^ 是 MTEXT 的堆叠控制符，出现在标注文字里多半是手误
                            if (dt.IndexOf('^') >= 0) dimCaret.Add(handle);

                            // 文字与测量值脱钩：非空且不含 <> 占位。
                            // 手改文字是合法用法，只列清单（info），不报警。
                            if (dt.IndexOf("<>", StringComparison.Ordinal) < 0) dimStale.Add(handle);
                        }
                    }
                }

                // ---- 块引用丢失 ----
                if (Want("blocks") && handle != null)
                {
                    var br = ent as BlockReference;
                    if (br != null)
                    {
                        bool bad = false;
                        try
                        {
                            var bid = br.BlockTableRecord;
                            if (bid.IsNull || !bid.IsValid) bad = true;
                            else if (tr.GetObject(bid, OpenMode.ForRead, false) == null) bad = true;
                        }
                        catch { bad = true; }

                        if (bad) orphanRef.Add(handle);
                    }
                }

                // ---- 代理对象（原生自定义实体，CAD 里看不到真实几何）----
                if (Want("proxy") && handle != null)
                {
                    try
                    {
                        if (ent.GetType().Name.IndexOf("Proxy", StringComparison.OrdinalIgnoreCase) >= 0)
                            proxies.Add(handle);
                    }
                    catch { }
                }
            }

            // ---------------- 图层 ----------------
            var lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
            int layerTotal = 0;
            var illegalNames = new List<string>();
            var badPrefix = new List<string>();
            var offWithEnt = new List<string>();
            var frozenWithEnt = new List<string>();
            var lockedWithEnt = new List<string>();
            var xrefUnresolved = new List<string>();

            foreach (ObjectId lid in lt)
            {
                LayerTableRecord ltr;
                try { ltr = tr.GetObject(lid, OpenMode.ForRead, false) as LayerTableRecord; }
                catch { continue; }
                if (ltr == null) continue;
                if (ltr.IsDependent) continue;

                layerTotal++;
                var name = ltr.Name ?? "";
                int used;
                if (!layerUse.TryGetValue(name, out used)) used = 0;

                if (onlyLayers.Count > 0 && !onlyLayers.Contains(name)) continue;

                if (Want("layers"))
                {
                    if (HasIllegalLayerChar(name) || name.Trim().Length != name.Length)
                        illegalNames.Add(name);

                    if (prefixes.Count > 0
                        && !name.Equals("0", StringComparison.OrdinalIgnoreCase)
                        && !name.Equals("Defpoints", StringComparison.OrdinalIgnoreCase)
                        && !prefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
                        badPrefix.Add(name);

                    if (used > 0)
                    {
                        if (ltr.IsOff) offWithEnt.Add(name + "(" + used + ")");
                        if (ltr.IsFrozen) frozenWithEnt.Add(name + "(" + used + ")");
                        if (ltr.IsLocked) lockedWithEnt.Add(name + "(" + used + ")");
                    }
                }
            }

            // ---------------- 外部参照 ----------------
            if (Want("xrefs"))
            {
                foreach (ObjectId bid in bt)
                {
                    BlockTableRecord btr;
                    try { btr = tr.GetObject(bid, OpenMode.ForRead, false) as BlockTableRecord; }
                    catch { continue; }
                    if (btr == null) continue;

                    try
                    {
                        if (!btr.IsFromExternalReference) continue;
                        if (!btr.IsResolved) xrefUnresolved.Add(btr.Name);

                        // 状态明细：路径、是否解析、是否卸载、覆盖型、文件在不在、嵌套几层。
                        // 只作为 XREF_UNRESOLVED 的明细，不新增 finding 码。
                        xrefStatus.Add(XrefStatusItem(btr, db));
                    }
                    catch { }
                }
            }

            // ---------------- 汇总成 findings ----------------
            if (emptyText.Count > 0)
                Add("EMPTY_TEXT", "warning",
                    "空文字 " + emptyText.Count + " 处（DBText/MTEXT 内容为空或全是空格）",
                    "确认是否模板残留；要清就 delete_entity，要预览先 find_entities text_contains=\"\"。",
                    Handles("handles", emptyText));

            if (zeroLen.Count > 0)
                Add("ZERO_LENGTH", "warning",
                    "零长度/退化几何 " + zeroLen.Count + " 个（线段长度 0、圆半径 0、弧起止角相同）",
                    "这类对象看不见却会被统计，建议 delete_entity 清掉；先 query_entity 核对。",
                    Handles("handles", zeroLen));

            // 脱钩只列清单，用 info：手改文字是合法用法，不该让 ok 变 false，也不该当问题报。
            if (dimStale.Count > 0)
                Add("DIMENSION_STALE", "info",
                    "标注文字与测量值脱钩 " + dimStale.Count + " 处（手改过文字，且没保留 <> 占位）",
                    "这是合法用法，列出来只为提醒：后续改了几何，这些标注不会自动跟着变。"
                    + "要恢复跟随测量值，把文字改回 <> 或清空。",
                    Handles("handles", dimStale));

            if (dimTooSmall.Count > 0)
                Add("ANNOTATION_TOO_SMALL", "warning",
                    "短标注 " + dimTooSmall.Count + " 处（尺寸值小于箭头尺寸的 " + annoRatio + " 倍，箭头会挤满尺寸线）",
                    "调小标注样式的箭头尺寸（DIMASZ），或放大标注比例。阈值可用 annotation_ratio 调整。",
                    Handles("handles", dimTooSmall));

            // 纸面字高：同一段文字可能出现在多个不同比例的视口里，取最小的那个纸面字高
            if (Want("printed_text"))
            {
                var vps = CollectViewports(tr, db);
                if (vps.Count == 0)
                {
                    notApplicable.Add(new JObject
                    {
                        ["rule"] = "printed_text",
                        ["reason"] = "没有布局视口，无法把模型文字换算成纸面字高"
                    });
                }
                else
                {
                    for (int i = 0; i < printedTexts.Count; i++)
                    {
                        var t = printedTexts[i];
                        double best = double.MaxValue;
                        foreach (var v in vps)
                        {
                            if (t[0] < v.Left || t[0] > v.Right || t[1] < v.Bottom || t[1] > v.Top) continue;
                            var scale = v.Height / v.ViewHeight;   // 纸面/模型
                            var printed = t[2] * scale;
                            if (printed < best) best = printed;
                        }
                        if (best < double.MaxValue && best < minPrinted) printedSmall.Add(printedHandles[i]);
                    }
                }
            }

            if (printedSmall.Count > 0)
                Add("PRINTED_TEXT_TOO_SMALL", "warning",
                    "纸面字高过小 " + printedSmall.Count + " 处（按所在视口比例换算后小于 " + minPrinted + " mm）",
                    "放大文字高度，或把这段文字放进比例更小的视口。阈值可用 min_printed_text_height 调整。",
                    Handles("handles", printedSmall));

            // 标注两条都用 warning：不让以前能过的图因为新规则突然 ok=false。
            if (dimDoublePrefix.Count > 0)
                Add("DIMENSION_DOUBLE_PREFIX", "warning",
                    "标注文字前缀重复 " + dimDoublePrefix.Count + " 处（ØØ / %%c%%c / RR 这类写了两遍）",
                    "用 query_entity 看 dimension_text，改成一遍即可；改文字会让标注与测量值脱钩，"
                    + "replace_text 不代改，需要人工确认。",
                    Handles("handles", dimDoublePrefix));

            if (dimCaret.Count > 0)
                Add("TEXT_CARET_CODE", "warning",
                    "标注文字含 ^ 控制符 " + dimCaret.Count + " 处（^ 只在 MTEXT 里是堆叠码，标注里通常是手误）",
                    "用 query_entity 看 dimension_text，把 ^ 去掉或改成正确的公差写法。",
                    Handles("handles", dimCaret));

            if (orphanRef.Count > 0)
                Add("BLOCK_REF_ORPHAN", "error",
                    "块引用丢失定义 " + orphanRef.Count + " 处（INSERT 指向不存在的块定义）",
                    "用 get_drawing_info 看块定义列表；必要时从源图重新插入，或用 -PURGE 后重新定义块。",
                    Handles("handles", orphanRef));

            if (proxies.Count > 0)
                Add("PROXY_ENTITIES", "warning",
                    "代理对象 " + proxies.Count + " 个（来自第三方/高层 API 的自定义实体）",
                    "当前 CAD 没有对应 Object Enabler，几何可能显示不全；需要导出请在装插件的机器上做。",
                    Handles("handles", proxies));

            if (illegalNames.Count > 0)
                Add("LAYER_NAME_ILLEGAL", "error",
                    "图层名不合法 " + illegalNames.Count + " 个（含 <>\\\"/:;?*|,= 或首尾空格）",
                    "图层名会被脚本/外部系统解析，建议 set_layer_state 前先改名（RENAME 命令或 LISP）。",
                    new JObject { ["count"] = illegalNames.Count, ["layers"] = new JArray(illegalNames.Take(maxHandles).Cast<object>().ToArray()) });

            if (badPrefix.Count > 0)
                Add("LAYER_PREFIX", "warning",
                    "图层名不符合约定前缀 " + badPrefix.Count + " 个（要求：" + string.Join(" / ", prefixes) + "）",
                    "按项目规范改名；不想管就调 check_drawing 时去掉 prefixes 参数。",
                    new JObject { ["count"] = badPrefix.Count, ["layers"] = new JArray(badPrefix.Take(maxHandles).Cast<object>().ToArray()) });

            if (offWithEnt.Count > 0)
                Add("LAYER_OFF_WITH_ENTITIES", "warning",
                    "关闭的图层上还有实体 " + offWithEnt.Count + " 个图层",
                    "这些实体在出图/统计时会被漏掉；确认后 set_layer_state {on:true} 打开。",
                    new JObject { ["count"] = offWithEnt.Count, ["layers"] = new JArray(offWithEnt.Take(maxHandles).Cast<object>().ToArray()) });

            if (frozenWithEnt.Count > 0)
                Add("LAYER_FROZEN_WITH_ENTITIES", "warning",
                    "冻结的图层上还有实体 " + frozenWithEnt.Count + " 个图层",
                    "冻结层不参与重生成，批量处理前建议先解冻；set_layer_state {frozen:false}。",
                    new JObject { ["count"] = frozenWithEnt.Count, ["layers"] = new JArray(frozenWithEnt.Take(maxHandles).Cast<object>().ToArray()) });

            if (lockedWithEnt.Count > 0)
                Add("LAYER_LOCKED_WITH_ENTITIES", "info",
                    "锁定的图层上还有实体 " + lockedWithEnt.Count + " 个图层",
                    "锁定不影响出图，但会挡住批量修改；要改就先 set_layer_state {locked:false}。",
                    new JObject { ["count"] = lockedWithEnt.Count, ["layers"] = new JArray(lockedWithEnt.Take(maxHandles).Cast<object>().ToArray()) });

            if (xrefUnresolved.Count > 0)
                Add("XREF_UNRESOLVED", "warning",
                    "外部参照未解析 " + xrefUnresolved.Count + " 个",
                    "确认源文件路径；批量体检时这类图的统计会偏小。",
                    new JObject { ["count"] = xrefUnresolved.Count, ["xrefs"] = new JArray(xrefUnresolved.Take(maxHandles).Cast<object>().ToArray()) });

            // 0 层承载实体：单独一条，别和"图层名不合法"混在一起
            if (Want("layers"))
            {
                int onZero;
                if (layerUse.TryGetValue("0", out onZero) && onZero > 0)
                    Add("ENTITIES_ON_LAYER_0", onZero > 20 ? "warning" : "info",
                        "0 层上承载 " + onZero + " 个实体",
                        "按专业约定 0 层只放块内几何；确认后用 transform_entities {op:\"set_layer\"} 归层。",
                        new JObject { ["count"] = onZero });
            }

            // ---------------- 字体 ----------------
            // 换台机器最典型的故障：样式里的字体本机没有，文字全变问号。
            // 这类问题肉眼要一张张翻，代码一遍就能列全。
            if (Want("fonts"))
            {
                List<StyleFont> styles = null;
                try { styles = AcadFonts.Scan(tr, db); }
                catch (Exception ex) { skippedRules["fonts"] = "字体扫描抛异常：" + ex.Message; }

                if (styles == null && !skippedRules.ContainsKey("fonts"))
                    skippedRules["fonts"] = "字体扫描没有返回结果";

                if (styles != null)
                {
                    var missing = new List<string>();
                    foreach (var s in styles)
                    {
                        if (!string.IsNullOrEmpty(s.Font) && s.FontPath == null)
                            missing.Add(s.Name + " → " + s.Font);
                        if (!string.IsNullOrEmpty(s.BigFont) && s.BigFontPath == null)
                            missing.Add(s.Name + " 大字体 → " + s.BigFont);
                    }

                    if (missing.Count > 0)
                        Add("FONT_MISSING", "warning",
                            "文字样式字体本机找不到 " + missing.Count + " 项（文字会显示成问号）",
                            "用 set_style_font 换成本机已有的字体（如 simplex.shx / gbcbig.shx），"
                            + "dry_run 看清单后 confirm=true 落改，再跑一次本检查。",
                            new JObject
                            {
                                ["count"] = missing.Count,
                                ["items"] = new JArray(missing.Take(maxHandles).Cast<object>().ToArray())
                            });
                }
            }

            // ---------------- 单位 ----------------
            if (Want("units"))
            {
                try
                {
                    if (db.Insunits == UnitsValue.Undefined)
                        Add("UNITS_UNDEFINED", "error",
                            "图纸单位未定义（INSUNITS=0）",
                            "外部系统无法判断长度含义；用 set_units {units:\"mm\"} 补齐后 save_drawing。",
                            null);
                }
                catch (Exception ex)
                {
                    skippedRules["units"] = "读 INSUNITS 失败：" + ex.Message;
                }
            }

            var checkedRules = new JArray();
            var checkedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in new[] { "empty_text", "zero_length", "dimensions", "printed_text", "layers", "blocks", "xrefs", "proxy", "fonts", "units" })
                if (Want(r)) { checkedRules.Add(r); checkedSet.Add(r); }

            // ---------------- requirements ----------------
            // 传了才算"按需求验收"；不传时 ok 的语义和以前完全一样，只多一个 coverage。
            //
            // 类型必须显式校验：写成 `as JArray` 时，传对象/字符串会得到 null，
            // 静默退化成"没传 requirements" —— 返回 ok=true，但一条都没验。
            // 那是假通过，比报错危险得多（用户以为按需求验收过了）。
            var reqToken = a["requirements"];
            if (reqToken != null && reqToken.Type != JTokenType.Null && reqToken.Type != JTokenType.Array)
                return ErrObj("INVALID_ARGS",
                    "requirements 必须是数组（每条一个对象），这次给的是 " + reqToken.Type + "。",
                    "按 schema 传 [{\"kind\":\"count\",\"target\":\"type:TEXT\",\"min\":1}]；"
                    + "只写一个对象会被拒，因为分不清是一条还是多条的集合。");

            var reqArr = reqToken as JArray;
            JArray reqResults = null;

            if (reqArr != null && reqArr.Count > 0)
            {
                if (reqArr.Count > 50)
                    return ErrObj("TOO_MANY_REQUIREMENTS",
                        "requirements 最多 50 条，这次给了 " + reqArr.Count + " 条。",
                        "拆成多次调用；一次塞太多，失败原因也会挤成一团看不清。");

                reqResults = EvalRequirements(tr, db, ms, reqArr, maxHandles);
            }

            bool reqAllPass = true;
            var reqSummary = new JObject();
            if (reqResults != null)
            {
                int pass = 0;
                foreach (var r in reqResults)
                    if ((r["verdict"] ?? "").ToString() == "pass") pass++;

                reqAllPass = pass == reqResults.Count;
                reqSummary["total"] = reqResults.Count;
                reqSummary["pass"] = pass;
                reqSummary["not_pass"] = reqResults.Count - pass;
            }

            // ---------------- coverage ----------------
            // 说清"查了什么、没查什么"。没查的两类原因分开：没请求，或请求了但没查成。
            var notChecked = new JArray();
            foreach (var r in new[] { "empty_text", "zero_length", "dimensions", "printed_text", "layers", "blocks", "xrefs", "proxy", "fonts", "units" })
            {
                if (checkedSet.Contains(r) && !skippedRules.ContainsKey(r)) continue;

                var o = new JObject { ["rule"] = r };
                o["reason"] = skippedRules.ContainsKey(r)
                    ? skippedRules[r]
                    : "checks 参数里没包含这一项";
                notChecked.Add(o);
            }

            // 空间维度：本工具只扫模型空间。布局里的实体一条都没查，必须让模型看见。
            var uncheckedSpaces = CollectUncheckedSpaces(tr, db);

            var coverage = new JObject
            {
                ["fixed_checks"] = new JObject
                {
                    ["checked"] = checkedRules,
                    ["not_checked"] = notChecked
                },
                ["spaces"] = new JObject
                {
                    ["checked"] = new JArray("modelspace"),
                    ["not_checked"] = uncheckedSpaces
                }
            };
            if (notApplicable.Count > 0) coverage["fixed_checks"]["not_applicable"] = notApplicable;
            if (reqResults != null) coverage["requirements"] = reqSummary;

            var result = new JObject
            {
                ["ok"] = errors == 0 && reqAllPass,
                ["modelspace_total"] = total,
                ["layers_total"] = layerTotal,
                ["summary"] = new JObject
                {
                    ["error"] = errors,
                    ["warning"] = warnings,
                    ["info"] = infos,
                    ["findings"] = findings.Count
                },
                ["findings"] = findings,
                ["checked"] = checkedRules,
                ["coverage"] = coverage,
                ["note"] = "只检查模型空间；改完再跑一次本检查，ok=true 才算收工。"
            };

            if (reqResults != null)
            {
                result["requirements"] = reqResults;
                // 这句话必须与 ok 一致：requirements 全过但固定自检有 error 时，
                // ok 仍是 false。原文案在这种情况下照样写"也没 error 级问题"，自相矛盾，
                // 模型会据此以为可以收工。
                if (reqAllPass && errors == 0)
                    result["note"] = "所有 requirements 都通过，固定自检也没 error 级问题。";
                else if (reqAllPass)
                    result["note"] = "requirements 全部通过，但固定自检还有 " + errors
                        + " 个 error，ok=false，先修掉这些再收工。";
                else
                    result["note"] = "固定自检 " + (errors == 0 ? "无 error" : errors + " 个 error")
                      + "；requirements " + reqSummary["pass"] + "/" + reqResults.Count + " 通过。"
                      + " **verdict 不是 pass 的项一律不算通过**——unknown 表示没测到，不等于合格，也不等于不合格。";
            }

            // xref 状态明细：没有 xref 时完全不加这个字段（验收 3：返回体逐字节不变）
            if (xrefStatus.Count > 0) result["xref_status"] = new JArray(xrefStatus);

            // 追加段：有未检查的布局就补一句，不覆盖上面的基础文案。
            // 没有非空布局时不追加，note 与改造前逐字节一致（验收 3）。
            if (uncheckedSpaces.Count > 0)
            {
                var parts = new List<string>();
                foreach (var s in uncheckedSpaces)
                    parts.Add((s["space"] ?? "?").ToString() + " 共 " + (s["entity_count"] ?? 0) + " 个实体");
                result["note"] = (result["note"] ?? "").ToString()
                    + " 注意：布局未检查（" + string.Join("、", parts) + "）。";
            }

            return result;
        }

        /// <summary>视口在模型空间的可见矩形。ViewCenter/ViewHeight 是模型坐标，Width/Height 是图纸坐标。</summary>
        private sealed class ViewportBox
        {
            public double Left, Right, Bottom, Top, ViewHeight, Height;
        }

        private static List<ViewportBox> CollectViewports(Transaction tr, Database db)
        {
            var list = new List<ViewportBox>();
            if (db.LayoutDictionaryId.IsNull) return list;

            var dict = (DBDictionary)tr.GetObject(db.LayoutDictionaryId, OpenMode.ForRead);
            foreach (DBDictionaryEntry entry in dict)
            {
                var layout = tr.GetObject(entry.Value, OpenMode.ForRead, false) as Layout;
                if (layout == null || layout.ModelType || layout.BlockTableRecordId.IsNull) continue;

                var btr = (BlockTableRecord)tr.GetObject(layout.BlockTableRecordId, OpenMode.ForRead);
                foreach (ObjectId id in btr)
                {
                    if (id.IsErased) continue;
                    Viewport vp;
                    try { vp = tr.GetObject(id, OpenMode.ForRead, false) as Viewport; }
                    catch { continue; }
                    if (vp == null || vp.Number == 1) continue;

                    try
                    {
                        double vh = vp.ViewHeight;
                        double ph = vp.Height;
                        if (vh <= 0 || ph <= 0) continue;

                        double pw = vh * (vp.Width / ph);   // 按视口框宽高比换算模型宽度
                        var c = vp.ViewCenter;
                        list.Add(new ViewportBox
                        {
                            Left = c.X - pw / 2,
                            Right = c.X + pw / 2,
                            Bottom = c.Y - vh / 2,
                            Top = c.Y + vh / 2,
                            ViewHeight = vh,
                            Height = ph
                        });
                    }
                    catch { }
                }
            }
            return list;
        }

        /// <summary>
        /// 单个外部参照的状态：路径、是否解析、是否卸载、覆盖型、文件在不在、嵌套几层。
        /// 只作为 XREF_UNRESOLVED 的明细，不新增 finding 码。
        /// </summary>
        private static JObject XrefStatusItem(BlockTableRecord btr, Database db)
        {
            var o = new JObject();
            string name = "", path = "";
            bool resolved = false, unloaded = false;   // overlay 拿不到：2015 API 没有 IsOverlayReference

            try { name = btr.Name ?? ""; } catch { }
            try { path = btr.PathName ?? ""; } catch { }
            try { resolved = btr.IsResolved; } catch { }
            try { unloaded = btr.XrefStatus == XrefStatus.Unloaded; } catch { }

            o["name"] = name;
            o["path"] = path;
            o["is_resolved"] = resolved;
            o["is_unloaded"] = unloaded;

            // 文件存在性：相对路径先按 CAD 的搜索逻辑解析，再判文件
            bool exists = false;
            try
            {
                if (path.Length > 0)
                {
                    var full = path;
                    if (!System.IO.Path.IsPathRooted(full))
                    {
                        var found = HostApplicationServices.Current.FindFile(path, db, FindFileHint.Default);
                        if (!string.IsNullOrEmpty(found)) full = found;
                    }
                    exists = System.IO.File.Exists(full);
                }
            }
            catch { }
            o["file_exists"] = exists;
            o["nested_depth"] = NestedXrefDepth(btr, 3);
            return o;
        }

        /// <summary>嵌套深度，最多往下挖 3 层。取不到当 0。</summary>
        private static int NestedXrefDepth(BlockTableRecord btr, int budget)
        {
            if (budget <= 0) return 0;
            try
            {
                using (var xdb = btr.GetXrefDatabase(true))
                {
                    if (xdb == null) return 0;
                    int best = 0;
                    // 外部参照库是独立 Database，必须在它自己的事务里打开块表
                    using (var tr2 = xdb.TransactionManager.StartOpenCloseTransaction())
                    {
                        using (var bt = (BlockTable)tr2.GetObject(xdb.BlockTableId, OpenMode.ForRead))
                        {
                            foreach (ObjectId id in bt)
                            {
                                var b = tr2.GetObject(id, OpenMode.ForRead) as BlockTableRecord;
                                if (b == null || !b.IsFromExternalReference) continue;
                                best = Math.Max(best, 1 + NestedXrefDepth(b, budget - 1));
                            }
                        }
                        tr2.Commit();
                    }
                    return best;
                }
            }
            catch { return 0; }
        }

        /// <summary>
        /// 非模型布局里有多少实体、什么类型、几个视口。
        ///
        /// 只给 coverage.spaces 用，不参与任何规则判定 —— 让模型知道"这次检查没覆盖布局"，
        /// 而不是悄悄把布局当已检查。只列 entity_count > 0 的布局：空布局没什么可漏的。
        /// </summary>
        private static JArray CollectUncheckedSpaces(Transaction tr, Database db)
        {
            var arr = new JArray();
            if (db.LayoutDictionaryId.IsNull) return arr;

            var dict = (DBDictionary)tr.GetObject(db.LayoutDictionaryId, OpenMode.ForRead);
            foreach (DBDictionaryEntry entry in dict)
            {
                var layout = tr.GetObject(entry.Value, OpenMode.ForRead, false) as Layout;
                if (layout == null || layout.ModelType) continue;
                if (layout.BlockTableRecordId.IsNull) continue;

                var btr = (BlockTableRecord)tr.GetObject(layout.BlockTableRecordId, OpenMode.ForRead);
                var byType = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                int total = 0, vpCount = 0;

                foreach (ObjectId id in btr)
                {
                    if (id.IsErased) continue;
                    Entity ent;
                    try { ent = tr.GetObject(id, OpenMode.ForRead, false) as Entity; }
                    catch { continue; }
                    if (ent == null) continue;

                    // 视口不算「布局里有内容」：默认布局天生带一个视口，
                    // 把它算进 entity_count 会让每张正常图都提示「布局未检查」，纯噪音。
                    var vp = ent as Viewport;
                    if (vp != null)
                    {
                        try { if (vp.Number != 1) vpCount++; } catch { }
                        continue;
                    }

                    total++;
                    var t = Dxf.TypeName(ent);
                    byType[t] = (byType.ContainsKey(t) ? byType[t] : 0) + 1;
                }

                if (total == 0) continue;

                var o = new JObject
                {
                    ["space"] = layout.LayoutName ?? entry.Key,
                    ["reason"] = "check_drawing 只扫描模型空间，不扫描布局",
                    ["entity_count"] = total,
                    ["viewport_count"] = vpCount
                };
                var types = new JObject();
                foreach (var kv in byType.OrderByDescending(k => k.Value)) types[kv.Key] = kv.Value;
                o["entity_types"] = types;
                arr.Add(o);
            }
            return arr;
        }

        /// <summary>MTEXT 里可能全是格式码（{\fSimSun|b0;}），去掉后再判空。</summary>
        private static bool LooksEmpty(string mtext)
        {
            if (string.IsNullOrWhiteSpace(mtext)) return true;
            try
            {
                var s = Regex.Replace(mtext, @"\\[A-Za-z][^;]*;", "");
                s = s.Replace("{", "").Replace("}", "").Replace("\\P", "").Replace("\\~", "");
                return string.IsNullOrWhiteSpace(s);
            }
            catch { return false; }
        }

        private static bool HasIllegalLayerChar(string name)
        {
            if (string.IsNullOrEmpty(name)) return true;
            const string illegal = "<>/\\\":;?*|,=";
            foreach (var ch in name)
                if (illegal.IndexOf(ch) >= 0) return true;
            return false;
        }

        private static List<string> ToNameList(JArray arr)
        {
            var list = new List<string>();
            if (arr == null) return list;
            foreach (var t in arr)
            {
                var s = t == null ? null : t.ToString();
                if (!string.IsNullOrWhiteSpace(s)) list.Add(s.Trim());
            }
            return list;
        }

        /// <summary>AICHECK 命令用：跑一遍检查，返回一行摘要 + 前几条问题。</summary>
        internal static string RunCheckForCommand(Document doc)
        {
            if (doc == null) return "没有打开的图纸";

            try
            {
                using (doc.LockDocument())
                using (var tr = doc.Database.TransactionManager.StartTransaction())
                {
                    var host = new AcadToolHost();
                    var r = host.CheckDrawing(tr, doc, new JObject());
                    tr.Commit();
                    return Summarize(r);
                }
            }
            catch (Exception ex)
            {
                return "自查失败：" + ex.Message;
            }
        }

        internal static string Summarize(JObject r)
        {
            var sb = new StringBuilder();
            var s = r["summary"] as JObject;
            bool ok = r.Value<bool?>("ok") ?? false;

            sb.Append(ok ? "CHECK OK" : "CHECK FAIL");
            sb.Append("  error=").Append(s == null ? "?" : s["error"].ToString());
            sb.Append(" warning=").Append(s == null ? "?" : s["warning"].ToString());
            sb.Append(" info=").Append(s == null ? "?" : s["info"].ToString());
            sb.Append("  实体 ").Append(r["modelspace_total"]).Append(" / 图层 ").Append(r["layers_total"]);

            var findings = r["findings"] as JArray;
            if (findings != null)
            {
                var n = 0;
                foreach (var f in findings)
                {
                    if (n++ >= 8) break;
                    sb.Append("\n  - [").Append(f["severity"]).Append("] ")
                      .Append(f["code"]).Append("  ").Append(f["message"]);
                }
            }
            return sb.ToString();
        }
    }
}
