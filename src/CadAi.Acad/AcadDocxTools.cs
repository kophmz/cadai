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
    /// docx 文本化。和 xlsx 一样是 zip + XML，正文在 word/document.xml。
    /// 只提取文本与表格，样式、批注、页眉页脚、图片都不处理。
    /// </summary>
    internal sealed partial class AcadToolHost
    {
        private static readonly XNamespace WNs = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        private const int DocxMaxChars = 200000;

        private bool IsDocx(string ext)
        {
            return ext == ".docx" || ext == ".docm" || ext == ".dotx";
        }

        private JObject ReadDocx(string path, JObject a)
        {
            int maxChars = DefaultReadChars;
            if (a["max_chars"] != null)
            {
                try { maxChars = Math.Max(2000, Math.Min(a["max_chars"].Value<int>(), DocxMaxChars)); } catch { }
            }

            try
            {
                using (var zip = ZipFile.OpenRead(path))
                {
                    // 解压前先量：30MB 只管压缩包本身。见 ZipGuard 的注释。
                    long fileBytes = 0;
                    try { fileBytes = new FileInfo(path).Length; } catch { }
                    long zTotal, zBiggest; string zName;
                    var guard = ZipGuard.Check(zip, fileBytes, out zTotal, out zBiggest, out zName);
                    if (guard != null)
                        return ErrObj("ARCHIVE_TOO_LARGE",
                            "拒绝解压这个文档：" + guard,
                            "确认文件来源；正常 docx 解压后通常只有几 MB，压缩比不会超过 20:1。",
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

                    var entry = zip.GetEntry("word/document.xml");
                    if (entry == null)
                        return ErrObj("不是有效的 docx（缺少 word/document.xml）。老式 .doc 请另存为 .docx。");

                    XDocument doc;
                    using (var s = ZipGuard.Capped(entry)) doc = XDocument.Load(s);

                    var body = doc.Root.Element(WNs + "body");
                    if (body == null) return ErrObj("docx 正文为空");

                    var sb = new StringBuilder();
                    WalkBlock(body, sb);

                    var text = sb.ToString().TrimEnd();
                    bool truncated = text.Length > maxChars;
                    if (truncated) text = text.Substring(0, maxChars);

                    var r = new JObject
                    {
                        ["path"] = path,
                        ["kind"] = "docx",
                        ["chars"] = text.Length,
                        ["truncated"] = truncated,
                        ["content"] = text
                    };

                    if (truncated) r["note"] = "内容超过 " + maxChars + " 字符已截断，可调大 max_chars（上限 20 万）。";
                    r["note_style"] = "只提取了正文文字与表格，页眉页脚、批注、图片未包含。";
                    return r;
                }
            }
            catch (InvalidDataException)
            {
                return ErrObj("不是有效的 docx（可能是老式 .doc 或文件已损坏）：" + path);
            }
            catch (Exception ex)
            {
                return ErrObj("解析 docx 失败：" + ex.Message);
            }
        }

        /// <summary>
        /// 按文档顺序走：段落逐行输出；表格按行、单元格用制表符分隔。
        /// 只递归 body 的直接子元素，避免把表格里的段落重复输出。
        /// </summary>
        private static void WalkBlock(XElement node, StringBuilder sb)
        {
            foreach (var child in node.Elements())
            {
                if (child.Name == WNs + "p")
                {
                    sb.AppendLine(ParagraphText(child));
                }
                else if (child.Name == WNs + "tbl")
                {
                    foreach (var tr in child.Elements(WNs + "tr"))
                    {
                        var cells = new List<string>();
                        foreach (var tc in tr.Elements(WNs + "tc"))
                        {
                            var cellText = new StringBuilder();
                            foreach (var p in tc.Elements(WNs + "p"))
                            {
                                if (cellText.Length > 0) cellText.Append(' ');
                                cellText.Append(ParagraphText(p));
                            }
                            cells.Add(cellText.ToString());
                        }
                        sb.AppendLine(string.Join("\t", cells));
                    }
                    sb.AppendLine();
                }
                else if (child.Name == WNs + "sdt" || child.Name == WNs + "sdtContent")
                {
                    WalkBlock(child, sb);   // 内容控件里还可能是段落/表格
                }
            }
        }

        /// <summary>一段里的 w:t / w:tab / w:br 按出现顺序拼起来。</summary>
        private static string ParagraphText(XElement p)
        {
            var sb = new StringBuilder();

            foreach (var node in p.Descendants())
            {
                if (node.Name == WNs + "t") sb.Append(node.Value);
                else if (node.Name == WNs + "tab") sb.Append('\t');
                else if (node.Name == WNs + "br" || node.Name == WNs + "cr") sb.Append('\n');
            }

            return sb.ToString();
        }
    }
}
