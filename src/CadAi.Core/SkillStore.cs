using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace CadAi.Core
{
    /// <summary>一个 skill（流程模板）。</summary>
    public sealed class SkillInfo
    {
        public string Name;      // 显示名（front-matter 的 name，缺省取文件名）
        public string When;      // 一句话触发条件（给模型看，决定要不要用它）
        public string Tools;     // 建议用到的工具（可选，逗号分隔）
        public string FilePath;
        public string Body;      // 去掉 front-matter 的正文
        public int Chars;        // 正文字符数
        public DateTime Mtime;

        public bool HasMeta { get { return !string.Equals(Name, Path.GetFileNameWithoutExtension(FilePath), StringComparison.Ordinal); } }
    }

    /// <summary>
    /// skill 库：`&lt;包根&gt;\users\skills\*.md`（兜底时是 %LOCALAPPDATA%\CadAI\skills），
    /// 一个文件一个流程模板，用户自己维护。
    ///
    /// 为什么要它：工具解决"能不能做"，skill 解决"按团队自己的规矩怎么做"。
    /// 把审查要点、出图流程这类东西写成 md，业务同事改文件即可生效，
    /// 不用改 C#、不用重新编译、不用重启 CAD。
    ///
    /// 渐进披露（和 Claude Skills 一个思路）：
    ///   system prompt 里只放目录（name + when，几十个 skill 也只占几十行），
    ///   模型判断要用时才调 load_skill 拿全文 —— 全文不进每轮的上下文。
    ///
    /// 文件格式：
    ///   ---
    ///   name: 施工图审查
    ///   when: 用户要求审查/检查施工图、出审查意见时用
    ///   tools: check_drawing, list_xrefs
    ///   ---
    ///   （正文：步骤、闸门、判据）
    /// front-matter 可省略，此时 name 取文件名、when 取正文第一行非空内容。
    /// </summary>
    public static class SkillStore
    {
        /// <summary>单个 skill 正文上限，防呆（超过只截断返回，不影响使用）</summary>
        public const int MaxChars = 20000;

        /// <summary>目录里最多认多少个 skill（防手滑复制几百个文件把提示词撑爆）</summary>
        public const int MaxSkills = 40;

        private static readonly object Sync = new object();
        private static List<SkillInfo> _cache;
        private static DateTime _stamp = DateTime.MinValue;
        private static int _count = -1;

        public static string Dir
        {
            get { return DataRoot.SkillsDir; }
        }

        /// <summary>取清单。目录级别的 mtime + 文件数没变就直接用缓存（每次聊天会调好几次）。</summary>
        public static List<SkillInfo> List()
        {
            lock (Sync)
            {
                try
                {
                    if (!Directory.Exists(Dir)) return new List<SkillInfo>();

                    var files = Directory.GetFiles(Dir, "*.md", SearchOption.TopDirectoryOnly);
                    var stamp = Directory.GetLastWriteTimeUtc(Dir);
                    foreach (var f in files)
                    {
                        var t = File.GetLastWriteTimeUtc(f);
                        if (t > stamp) stamp = t;
                    }
                    if (_cache != null && stamp == _stamp && files.Length == _count) return _cache;

                    var list = new List<SkillInfo>();
                    foreach (var f in files)
                    {
                        var name0 = Path.GetFileName(f);
                        if (name0.StartsWith("_")) continue;   // _模板.md 之类不参与
                        var info = Parse(f);
                        if (info != null && info.Body.Trim().Length > 0) list.Add(info);
                    }
                    list.Sort(delegate(SkillInfo x, SkillInfo y)
                    {
                        return string.Compare(x.Name, y.Name, StringComparison.OrdinalIgnoreCase);
                    });
                    if (list.Count > MaxSkills) list = list.GetRange(0, MaxSkills);

                    _cache = list;
                    _stamp = stamp;
                    _count = files.Length;
                    return list;
                }
                catch
                {
                    return _cache ?? new List<SkillInfo>();
                }
            }
        }

        /// <summary>按名字找（先精确、再忽略大小写、再文件名匹配）。</summary>
        public static SkillInfo Find(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            var want = name.Trim();
            var all = List();

            foreach (var s in all)
                if (string.Equals(s.Name, want, StringComparison.Ordinal)) return s;
            foreach (var s in all)
                if (string.Equals(s.Name, want, StringComparison.OrdinalIgnoreCase)) return s;
            foreach (var s in all)
                if (string.Equals(Path.GetFileNameWithoutExtension(s.FilePath), want, StringComparison.OrdinalIgnoreCase)) return s;
            foreach (var s in all)
                if (s.Name.IndexOf(want, StringComparison.OrdinalIgnoreCase) >= 0) return s;

            return null;
        }

        /// <summary>给 system prompt 用的目录文本。没有 skill 时返回空串（保持 system 稳定）。</summary>
        public static string CatalogText()
        {
            var all = List();
            if (all.Count == 0) return "";

            var sb = new StringBuilder();
            foreach (var s in all)
            {
                sb.Append("  ").Append(s.Name);
                if (!string.IsNullOrWhiteSpace(s.When)) sb.Append(" —— ").Append(s.When.Trim());
                sb.AppendLine();
            }
            return sb.ToString().TrimEnd();
        }

        /// <summary>首次运行时放两个示例进去，否则用户面对空目录不知道格式。</summary>
        public static void EnsureSeed()
        {
            try
            {
                if (!Directory.Exists(Dir)) Directory.CreateDirectory(Dir);

                var hasAny = false;
                foreach (var f in Directory.GetFiles(Dir, "*.md", SearchOption.TopDirectoryOnly))
                {
                    var t = File.ReadAllText(f, Encoding.UTF8).Trim();
                    if (t.Length > 0 && !t.StartsWith("<!--")) { hasAny = true; break; }
                }
                if (hasAny) return;

                WriteIfMissing("_模板.md", Template);
                WriteIfMissing("批量改文字.md", SampleReplace);
            }
            catch { }
        }

        private static void WriteIfMissing(string fileName, string content)
        {
            try
            {
                var p = Path.Combine(Dir, fileName);
                if (File.Exists(p)) return;
                File.WriteAllText(p, content.Replace("\r\n", "\n"), new UTF8Encoding(false));
            }
            catch { }
        }

        private static SkillInfo Parse(string path)
        {
            try
            {
                var raw = File.ReadAllText(path, Encoding.UTF8).Replace("\r\n", "\n");
                var info = new SkillInfo
                {
                    FilePath = path,
                    Name = Path.GetFileNameWithoutExtension(path),
                    Mtime = File.GetLastWriteTimeUtc(path)
                };

                var body = raw;
                var text = raw.TrimStart('\uFEFF');
                if (text.StartsWith("---"))
                {
                    var end = text.IndexOf("\n---", 3, StringComparison.Ordinal);
                    if (end > 0)
                    {
                        var head = text.Substring(3, end - 3);
                        body = text.Substring(end + 4).TrimStart('\n');
                        foreach (var line in head.Split('\n'))
                        {
                            var i = line.IndexOf(':');
                            if (i <= 0) continue;
                            var k = line.Substring(0, i).Trim().ToLowerInvariant();
                            var v = line.Substring(i + 1).Trim().Trim('"', '\'');
                            if (k == "name" && v.Length > 0) info.Name = v;
                            else if (k == "when" && v.Length > 0) info.When = v;
                            else if (k == "tools" && v.Length > 0) info.Tools = v;
                        }
                    }
                }

                info.Body = body.Trim();
                info.Chars = info.Body.Length;

                if (string.IsNullOrWhiteSpace(info.When))
                {
                    foreach (var line in info.Body.Split('\n'))
                    {
                        var t = line.Trim().TrimStart('#', '-', '*', ' ');
                        if (t.Length > 0) { info.When = t.Length > 60 ? t.Substring(0, 60) + "…" : t; break; }
                    }
                }
                return info;
            }
            catch { return null; }
        }

        private const string Template = @"---
name: 模板
when: 写自己流程时照这个格式改（这个文件不会被加载，文件名下划线开头）
tools: check_drawing, apply_ops
---

<!--
用法：
1. 复制这个文件，改成你要的名字（比如 施工图审查.md）
2. 改 front-matter 的 name / when / tools
3. 正文写步骤。文件名下划线开头（_xxx.md）的文件不会加载，可以留着当模板

写步骤的四条经验：
- 把“必须等用户确认才能 confirm=true”这类闸门写进去，别指望模型自觉
- 不要重复工具本身的参数说明（schema 里已经有了）
- 一个 skill 只解决一件事
- 写完可以自己加一行“验收标准”，模型会更认真收尾
-->

## 步骤
1. 先 xxx
2. 再 xxx

## 验收
- xxx
";

        private const string SampleReplace = @"---
name: 批量改文字
when: 需要一次替换多处文字（图号、图名、专业名）并验收时用
tools: replace_text, find_entities, apply_ops, check_drawing
---

## 步骤
1. 先 `replace_text` **不带 confirm** 调一次，拿到命中数量和样例；
   命中数 > 100 时先问用户是不是范围给宽了。
2. 把数量、样例（前 5 条）和影响范围（哪些图层/哪些块属性）说给用户，等他确认。
3. 用户确认后，同样的参数加 `confirm=true` + `dry_run=false` 再调一次。
4. 涉及多个不同替换或多个图层时，改用 `apply_ops` 一次提交（原子性：要么全成要么全不写）。
5. 收尾必须跑 `check_drawing`，把 error 级问题如实报告。

## 闸门
- 第 1 步绝不带 confirm；用户没说“确认/可以/改吧”之前，第 3 步不许发。
- 用户只给了模糊范围（“图里那些旧图号”）时，先用 `find_entities` 或 `get_selected_entities` 明确范围再动手。

## 验收
- 命中数前后一致（改完复检同一条件，结果应为 0 或只剩不该改的）。
- `check_drawing` 无 error。
";
    }
}
