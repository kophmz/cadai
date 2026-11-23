using System;
using System.Collections.Generic;
using System.IO;
using Autodesk.AutoCAD.DatabaseServices;
using AcApp = Autodesk.AutoCAD.ApplicationServices.Application;

namespace CadAi.Acad
{
    /// <summary>
    /// 字体文件名解析。文字样式只存"文件名"（如 tgeng.shx / simhei.ttf），
    /// 到底能不能找到由 CAD 的搜索路径决定 —— 换台机器就找不到，文字变问号。
    ///
    /// 这里按 CAD 实际查找顺序找一遍，给 check_drawing 和 set_style_font 共用：
    ///   1. 绝对路径直接用
    ///   2. ACADPREFIX（支持文件搜索路径，含 Fonts 目录）
    ///   3. Windows 字体目录
    ///   4. 环境变量 CADAI_FONT_DIRS（额外字体目录，分号分隔）
    /// </summary>
    internal static class AcadFonts
    {
        /// <summary>找到返回完整路径，找不到返回 null。</summary>
        public static string Resolve(string fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName)) return null;
            var name = fileName.Trim().Trim('"');
            if (name.Length == 0) return null;

            try
            {
                if (Path.IsPathRooted(name)) return File.Exists(name) ? name : null;
            }
            catch { }

            foreach (var dir in SearchDirs())
            {
                try
                {
                    var p = Path.Combine(dir, name);
                    if (File.Exists(p)) return p;
                }
                catch { }
            }
            return null;
        }

        public static IEnumerable<string> SearchDirs()
        {
            string prefix = null;
            try { prefix = (AcApp.GetSystemVariable("ACADPREFIX") ?? "").ToString(); }
            catch { }

            if (!string.IsNullOrEmpty(prefix))
            {
                foreach (var d in prefix.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var t = d.Trim().Trim('"');
                    if (t.Length > 0) yield return t;
                }
            }

            string winFonts = null;
            try { winFonts = Environment.GetFolderPath(Environment.SpecialFolder.Fonts); } catch { }
            if (!string.IsNullOrEmpty(winFonts)) yield return winFonts;

            string extra = null;
            try { extra = Environment.GetEnvironmentVariable("CADAI_FONT_DIRS"); } catch { }
            if (!string.IsNullOrEmpty(extra))
            {
                foreach (var d in extra.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var t = d.Trim().Trim('"');
                    if (t.Length > 0) yield return t;
                }
            }
        }

        /// <summary>像不像一个字体文件名。挡掉把样式名/路径片段传进 font 的低级错误。</summary>
        public static bool LooksLikeFont(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            var n = name.Trim();
            foreach (var ext in new[] { ".shx", ".ttf", ".ttc", ".otf", ".fon", ".fnt" })
                if (n.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        public static bool IsTrueType(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            var n = name.Trim();
            return n.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase)
                || n.EndsWith(".ttc", StringComparison.OrdinalIgnoreCase)
                || n.EndsWith(".otf", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>列出所有文字样式及其字体解析结果。check_drawing 与 get_text_styles 共用。</summary>
        public static List<StyleFont> Scan(Transaction tr, Database db)
        {
            var list = new List<StyleFont>();
            var st = (TextStyleTable)tr.GetObject(db.TextStyleTableId, OpenMode.ForRead);

            foreach (ObjectId id in st)
            {
                var rec = tr.GetObject(id, OpenMode.ForRead) as TextStyleTableRecord;
                if (rec == null) continue;

                var font = SafeGet(() => rec.FileName) ?? "";
                var big = SafeGet(() => rec.BigFontFileName) ?? "";
                var shape = false;
                try { shape = rec.IsShapeFile; } catch { }

                list.Add(new StyleFont
                {
                    Name = rec.Name ?? "",
                    Font = font,
                    BigFont = big,
                    IsShapeFile = shape,
                    FontPath = Resolve(font),
                    BigFontPath = Resolve(big)
                });
            }
            return list;
        }

        private static string SafeGet(Func<string> f)
        {
            try { return f(); } catch { return null; }
        }
    }

    internal sealed class StyleFont
    {
        public string Name;
        public string Font;
        public string BigFont;
        public bool IsShapeFile;
        public string FontPath;      // null = 本机找不到
        public string BigFontPath;   // 空大字体 → null
    }
}
