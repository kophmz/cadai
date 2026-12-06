using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Newtonsoft.Json.Linq;

namespace CadAi.Acad
{
    internal sealed partial class AcadToolHost
    {
        /// <summary>
        /// 文字样式字体工具：改样式的 SHX/TTF 字体。
        ///
        /// 为什么需要它：天正把"文字样式的字体"锁住了 ——
        ///   COM 写 FontFile 属性无效（值不变）
        ///   SetFont() 方法无效
        ///   STYLE 命令被天正接管，同样无效
        /// 只有进程内 ARX 直接改 TextStyleTableRecord 才生效。
        /// 天正文字（TCH_TEXT / TDB_TEXT）引用的是这些样式，改样式它们跟着变。
        ///
        /// 参数：
        ///   style    样式名（与 all 二选一）
        ///   all      true = 所有样式一起改
        ///   font     新主字体，如 simplex.shx / simhei.ttf
        ///   bigfont  新大字体，不传 = 保持原值不动；传空串 = 清掉
        ///   dry_run  默认 true：只回变更清单，不动图纸
        ///   confirm  真正落改必须为 true
        /// </summary>
        private static JObject SetStyleFontTool(Transaction tr, Document doc, JObject a)
        {
            var db = doc.Database;

            string styleArg = (a["style"]?.ToString() ?? "").Trim();
            string font = (a["font"]?.ToString() ?? "").Trim();
            string bigFont = a["bigfont"]?.ToString();          // null = 不动
            bool all = a.Value<bool?>("all") ?? false;
            bool dryRun = a.Value<bool?>("dry_run") ?? true;    // 与其它写工具一致：默认预览
            bool confirm = a.Value<bool?>("confirm") ?? false;

            if (string.IsNullOrEmpty(styleArg) && !all)
                return ErrObj("ARGS_REQUIRED", "要给 style（样式名）或 all=true",
                    "先用 get_text_styles 看有哪些样式；要全改就传 all=true（会影响天正内部样式）。",
                    DetailAvailable("style", "all"));

            if (string.IsNullOrEmpty(font))
                return ErrObj("ARGS_REQUIRED", "要给 font（新字体文件名）",
                    "例如 simplex.shx（单线体）或 simhei.ttf（黑体）；大字体另用 gbcbig.shx。");

            if (!AcadFonts.LooksLikeFont(font))
                return ErrObj("INVALID_ARGS", "font 不像字体文件名：" + font,
                    "要带扩展名（.shx / .ttf / .otf）。",
                    DetailAvailable(".shx", ".ttf", ".otf"));

            if (!dryRun && !confirm)
                return ErrObj("CONFIRM_REQUIRED", "实际修改需要 confirm=true",
                    "先用 dry_run=true（默认）看 changes 清单，确认后再以 dry_run=false + confirm=true 调用。");

            var st = (TextStyleTable)tr.GetObject(db.TextStyleTableId, OpenMode.ForRead);

            var targets = new List<ObjectId>();
            if (all)
            {
                foreach (ObjectId id in st) targets.Add(id);
            }
            else
            {
                if (!st.Has(styleArg))
                    return ErrObj("STYLE_NOT_FOUND", "样式不存在：" + styleArg,
                        "用 get_text_styles 看清单；样式名区分大小写以外的差异，别自己拼。",
                        DetailAvailable(AllStyleNames(tr, db)));
                targets.Add(st[styleArg]);
            }

            var changes = new JArray();
            var warnings = new JArray();
            int changed = 0, wouldChange = 0;

            // 新字体在本机找不找得到：找不到也要允许改（可能是网络字体/待安装），
            // 但必须告诉调用方 —— 否则改完还是问号，白忙一场。
            var fontPath = AcadFonts.Resolve(font);
            bool newIsTtf = AcadFonts.IsTrueType(font);

            foreach (var id in targets)
            {
                var rec = tr.GetObject(id, OpenMode.ForRead) as TextStyleTableRecord;
                if (rec == null) continue;

                string oldFont = rec.FileName ?? "";
                string oldBig = rec.BigFontFileName ?? "";
                string newBig = bigFont ?? oldBig;

                // 已经是目标值就不动，避免无意义的事务写
                if (string.Equals(oldFont, font, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(oldBig, newBig, StringComparison.OrdinalIgnoreCase))
                    continue;

                wouldChange++;

                bool oldIsTtf = AcadFonts.IsTrueType(oldFont);
                var kind = oldIsTtf == newIsTtf ? "same-kind"
                         : (newIsTtf ? "shx-to-ttf" : "ttf-to-shx");

                changes.Add(new JObject
                {
                    ["style"] = rec.Name,
                    ["old_font"] = oldFont,
                    ["old_bigfont"] = oldBig,
                    ["new_font"] = font,
                    ["new_bigfont"] = newBig,
                    ["font_kind"] = kind
                });

                // SHX ↔ TTF 换族会让字宽/字高观感变化；TTF 一般不能配大字体
                if (kind == "shx-to-ttf" && !string.IsNullOrEmpty(newBig))
                    warnings.Add(rec.Name + "：换成 TTF 后仍留着大字体 " + newBig + "，建议把 bigfont 传空串清掉");
                if (kind == "ttf-to-shx" && string.IsNullOrEmpty(newBig))
                    warnings.Add(rec.Name + "：换成 SHX 后没有大字体，中文可能显示为问号");

                if (dryRun) continue;

                rec.UpgradeOpen();
                rec.FileName = font;
                if (bigFont != null) rec.BigFontFileName = newBig;
                changed++;
            }

            if (!dryRun && changed > 0)
            {
                try { doc.Editor.Regen(); } catch { }
            }

            var result = new JObject
            {
                ["dry_run"] = dryRun,
                ["applied"] = !dryRun,
                ["matched"] = targets.Count,
                ["would_change"] = wouldChange,
                ["changed"] = changed,
                ["font_found"] = fontPath != null,
                ["font_path"] = fontPath,
                ["changes"] = changes
            };
            if (warnings.Count > 0) result["warnings"] = warnings;
            if (fontPath == null)
                result["font_note"] = "本机没找到 " + font
                    + "：可能是网络字体或还没安装。改完仍显示问号就先装字体，或换成本机已有的（simplex.shx / gbcbig.shx）。";
            if (dryRun && wouldChange > 0)
                result["note"] = "这是预演，图纸没有改动。确认 changes 后以 dry_run=false + confirm=true 再调一次。";

            return result;
        }

        /// <summary>列出所有文字样式及其当前字体，配合 set_style_font 用。</summary>
        private static JObject GetTextStylesTool(Transaction tr, Document doc, JObject a)
        {
            var db = doc.Database;
            var scanned = AcadFonts.Scan(tr, db);

            var list = new JArray();
            var missing = new JArray();

            foreach (var s in scanned)
            {
                var o = new JObject
                {
                    ["name"] = s.Name,
                    ["font"] = s.Font,
                    ["bigfont"] = s.BigFont,
                    ["is_shape"] = s.IsShapeFile,
                    ["font_exists"] = s.FontPath != null,
                    ["font_path"] = s.FontPath
                };
                if (!string.IsNullOrEmpty(s.BigFont))
                    o["bigfont_exists"] = s.BigFontPath != null;

                list.Add(o);

                if (!string.IsNullOrEmpty(s.Font) && s.FontPath == null) missing.Add(s.Name + " → " + s.Font);
                if (!string.IsNullOrEmpty(s.BigFont) && s.BigFontPath == null) missing.Add(s.Name + " 大字体 → " + s.BigFont);
            }

            var result = new JObject
            {
                ["count"] = list.Count,
                ["missing_count"] = missing.Count,
                ["styles"] = list
            };
            if (missing.Count > 0)
            {
                result["missing"] = missing;
                result["note"] = "字体本机找不到的样式，文字很可能显示成问号；用 set_style_font 换成本机已有字体。";
            }
            return result;
        }

        private static string[] AllStyleNames(Transaction tr, Database db)
        {
            try
            {
                return AcadFonts.Scan(tr, db).Select(x => x.Name).ToArray();
            }
            catch { return new string[0]; }
        }
    }
}
