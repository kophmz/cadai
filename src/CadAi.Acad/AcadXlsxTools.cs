using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using Newtonsoft.Json.Linq;

namespace CadAi.Acad
{
    /// <summary>
    /// xlsx / xlsm 文本化。xlsx 本质是 zip + XML，不需要 Office 或第三方库：
    ///   xl/sharedStrings.xml 存共享字符串，xl/worksheets/sheetN.xml 存单元格。
    /// 输出成 TSV 文本交给模型；样式、公式、合并单元格不解析（公式只取缓存值）。
    /// </summary>
    internal sealed partial class AcadToolHost
    {
        private static readonly XNamespace MainNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        private static readonly XNamespace RelNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        private static readonly XNamespace PkgRelNs = "http://schemas.openxmlformats.org/package/2006/relationships";

        private const int XlsxMaxRowsPerSheet = 400;
        private const int XlsxMaxCols = 40;

        private bool IsXlsx(string ext)
        {
            return ext == ".xlsx" || ext == ".xlsm" || ext == ".xltx" || ext == ".xltm";
        }

        private JObject ReadXlsx(string path, JObject a)
        {
            int maxChars = DefaultReadChars;
            if (a["max_chars"] != null)
            {
                try { maxChars = Math.Max(2000, Math.Min(a["max_chars"].Value<int>(), 200000)); } catch { }
            }

            string want = (a["sheet"] ?? "").ToString().Trim();

            try
            {
                using (var zip = ZipFile.OpenRead(path))
                {
                    // 解压前先量：30MB 只管压缩包本身，一个 149KB 的包能声明解压出 30MB。
                    // 不解压就按声明的解压大小判比率，避免 XDocument.Load 把内存打爆。
                    long fileBytes = 0;
                    try { fileBytes = new FileInfo(path).Length; } catch { }
                    long zTotal, zBiggest; string zName;
                    var guard = ZipGuard.Check(zip, fileBytes, out zTotal, out zBiggest, out zName);
                    if (guard != null)
                        return ErrObj("ARCHIVE_TOO_LARGE",
                            "拒绝解压这个表格：" + guard,
                            "确认文件来源；正常 xlsx 解压后通常只有几 MB，压缩比不会超过 20:1。",
                            new JObject
                            {
                                ["compressed_bytes"] = fileBytes,
                                ["declared_total_bytes"] = zTotal,
                                ["largest_entry_bytes"] = zBiggest,
                                ["largest_entry_name"] = zName,
                                ["limits"] = new JObject
                                {
                                    ["max_entry_mb"] = ZipGuard.Mb(ZipGuard.MaxEntryBytes),
                                    ["max_total_mb"] = ZipGuard.Mb(ZipGuard.MaxTotalBytes),
                                    ["max_ratio"] = ZipGuard.MaxRatio
                                }
                            });

                    var shared = ReadSharedStrings(zip);
                    var sheets = ReadSheetList(zip);
                    if (sheets.Count == 0) return ErrObj("这个 Excel 里没有找到工作表");

                    var sb = new StringBuilder();
                    var names = new JArray();
                    int totalRows = 0;
                    bool truncated = false;

                    foreach (var sheet in sheets)
                    {
                        if (want.Length > 0 && sheet.Name.IndexOf(want, StringComparison.OrdinalIgnoreCase) < 0)
                            continue;

                        names.Add(sheet.Name);

                        int rows;
                        var text = ReadSheet(zip, sheet.EntryPath, shared, out rows);
                        totalRows += rows;

                        sb.Append("--- 工作表：").Append(sheet.Name);
                        sb.Append("（").Append(rows).Append(" 行");
                        if (rows > XlsxMaxRowsPerSheet) sb.Append("，仅显示前 ").Append(XlsxMaxRowsPerSheet).Append(" 行");
                        sb.AppendLine("）---");
                        sb.AppendLine(text);
                        sb.AppendLine();

                        if (sb.Length > maxChars) { truncated = true; break; }
                    }

                    if (names.Count == 0)
                        return ErrObj("没有匹配的工作表「" + want + "」。可用：" + string.Join("、", SheetNames(sheets)));

                    var content = sb.ToString();
                    if (content.Length > maxChars)
                    {
                        content = content.Substring(0, maxChars);
                        truncated = true;
                    }

                    var r = new JObject
                    {
                        ["path"] = path,
                        ["kind"] = "xlsx",
                        ["sheets"] = names,
                        ["rows_total"] = totalRows,
                        ["chars"] = content.Length,
                        ["truncated"] = truncated,
                        ["content"] = content
                    };

                    if (truncated)
                        r["note"] = "内容已截断。可以传 sheet 参数只读某个工作表，或调大 max_chars（上限 20 万）。";

                    r["note_style"] = "输出是制表符分隔的纯文本；日期可能显示为 Excel 序列号，公式只取缓存结果。";
                    return r;
                }
            }
            catch (InvalidDataException)
            {
                return ErrObj("不是有效的 xlsx（可能是老式 .xls 或文件已损坏）：" + path);
            }
            catch (Exception ex)
            {
                return ErrObj("解析 Excel 失败：" + ex.Message);
            }
        }

        private sealed class SheetRef
        {
            public string Name;
            public string EntryPath;
        }

        private static List<string> SheetNames(List<SheetRef> sheets)
        {
            var list = new List<string>();
            foreach (var s in sheets) list.Add(s.Name);
            return list;
        }

        /// <summary>workbook.xml 给名字和 r:id，rels 把 r:id 映射到实际部件路径。</summary>
        private static List<SheetRef> ReadSheetList(ZipArchive zip)
        {
            var result = new List<SheetRef>();

            var wb = zip.GetEntry("xl/workbook.xml");
            if (wb == null) return result;

            XDocument wbDoc;
            using (var s = ZipGuard.Capped(wb)) wbDoc = XDocument.Load(s);

            var rels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var relEntry = zip.GetEntry("xl/_rels/workbook.xml.rels");
            if (relEntry != null)
            {
                XDocument relDoc;
                using (var s = ZipGuard.Capped(relEntry)) relDoc = XDocument.Load(s);

                foreach (var rel in relDoc.Root.Elements(PkgRelNs + "Relationship"))
                {
                    var id = (string)rel.Attribute("Id");
                    var target = (string)rel.Attribute("Target");
                    if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(target)) continue;

                    if (target.StartsWith("/")) target = target.TrimStart('/');
                    else target = "xl/" + target.Replace("\\", "/");

                    rels[id] = target;
                }
            }

            var sheetsNode = wbDoc.Root.Element(MainNs + "sheets");
            if (sheetsNode == null) return result;

            foreach (var sheet in sheetsNode.Elements(MainNs + "sheet"))
            {
                var name = (string)sheet.Attribute("name") ?? "Sheet";
                var rid = (string)sheet.Attribute(RelNs + "id");

                string entry;
                if (rid == null || !rels.TryGetValue(rid, out entry)) entry = "xl/worksheets/sheet1.xml";

                result.Add(new SheetRef { Name = name, EntryPath = entry });
            }

            return result;
        }

        private static List<string> ReadSharedStrings(ZipArchive zip)
        {
            var list = new List<string>();
            var entry = zip.GetEntry("xl/sharedStrings.xml");
            if (entry == null) return list;

            XDocument doc;
            using (var s = ZipGuard.Capped(entry)) doc = XDocument.Load(s);

            foreach (var si in doc.Root.Elements(MainNs + "si"))
            {
                var sb = new StringBuilder();
                foreach (var t in si.Descendants(MainNs + "t")) sb.Append(t.Value);
                list.Add(sb.ToString());
            }

            return list;
        }

        /// <summary>把一张表转成 TSV。列号从单元格 r 属性("C7")里的字母推算，空格子补空串。</summary>
        private static string ReadSheet(ZipArchive zip, string entryPath, List<string> shared, out int rowCount)
        {
            rowCount = 0;

            var entry = zip.GetEntry(entryPath);
            if (entry == null) return "(空表)";

            XDocument doc;
            using (var s = ZipGuard.Capped(entry)) doc = XDocument.Load(s);

            var sheetData = doc.Root.Element(MainNs + "sheetData");
            if (sheetData == null) return "(空表)";

            var sb = new StringBuilder();

            foreach (var row in sheetData.Elements(MainNs + "row"))
            {
                rowCount++;
                if (rowCount > XlsxMaxRowsPerSheet) break;

                var cells = new List<string>();
                int next = 0;

                foreach (var c in row.Elements(MainNs + "c"))
                {
                    var r = (string)c.Attribute("r");
                    int col = r == null ? next : ColumnIndex(r);
                    if (col < 0) col = next;

                    while (cells.Count < col && cells.Count < XlsxMaxCols) cells.Add("");
                    if (col >= XlsxMaxCols) continue;

                    cells.Add(CellText(c, shared));
                    next = col + 1;
                }

                while (cells.Count > 0 && cells[cells.Count - 1].Length == 0) cells.RemoveAt(cells.Count - 1);

                sb.AppendLine(string.Join("\t", cells));
            }

            return sb.Length == 0 ? "(空表)" : sb.ToString().TrimEnd();
        }

        private static string CellText(XElement c, List<string> shared)
        {
            var type = (string)c.Attribute("t");

            if (type == "inlineStr")
            {
                var isNode = c.Element(MainNs + "is");
                if (isNode == null) return "";
                var sb = new StringBuilder();
                foreach (var t in isNode.Descendants(MainNs + "t")) sb.Append(t.Value);
                return sb.ToString();
            }

            var v = c.Element(MainNs + "v");
            var raw = v == null ? "" : v.Value;

            if (type == "s")
            {
                int idx;
                if (int.TryParse(raw, out idx) && idx >= 0 && idx < shared.Count) return shared[idx];
                return "";
            }

            return raw ?? "";
        }

        /// <summary>"AB12" → 27（0 基）。取前面的字母部分。</summary>
        private static int ColumnIndex(string cellRef)
        {
            int col = 0, letters = 0;

            foreach (var ch in cellRef)
            {
                if (ch >= 'A' && ch <= 'Z') { col = col * 26 + (ch - 'A' + 1); letters++; }
                else if (ch >= 'a' && ch <= 'z') { col = col * 26 + (ch - 'a' + 1); letters++; }
                else break;
            }

            return letters == 0 ? -1 : col - 1;
        }
    }
}
