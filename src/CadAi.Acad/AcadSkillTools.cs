using System;
using CadAi.Core;
using Newtonsoft.Json.Linq;

namespace CadAi.Acad
{
    /// <summary>
    /// skill 相关工具：list_skills / load_skill。
    ///
    /// 这两个只读文件、不碰 Database，所以放在 Execute 的最前面（连"没有打开图纸"的判断之前），
    /// 用户哪怕没开图也能先问"有哪些流程"。
    ///
    /// 为什么不把 skill 全文塞进 system：skill 会越写越多，全文注入等于每轮白烧 token。
    /// 目录（name + when）进 system，正文按需 load —— 这是渐进披露。
    /// </summary>
    internal sealed partial class AcadToolHost
    {
        private static JObject ListSkillsTool(JObject a)
        {
            var all = SkillStore.List();
            var arr = new JArray();
            foreach (var s in all)
            {
                var o = new JObject
                {
                    ["name"] = s.Name,
                    ["when"] = s.When ?? "",
                    ["chars"] = s.Chars
                };
                if (!string.IsNullOrWhiteSpace(s.Tools)) o["tools"] = s.Tools;
                arr.Add(o);
            }

            var res = new JObject
            {
                ["count"] = all.Count,
                ["dir"] = SkillStore.Dir,
                ["skills"] = arr
            };

            if (all.Count == 0)
                res["note"] = "还没有 skill。把 .md 放进 dir 指向的目录即可（目录里的 _模板.md 有格式说明），"
                            + "改完不用重启 CAD，下一轮就能看到。";
            else
                res["next"] = "用 load_skill {name:\"...\"} 读某个 skill 的完整步骤，再照着执行。";

            return res;
        }

        private static JObject LoadSkillTool(JObject a)
        {
            var name = (a["name"] ?? "").ToString().Trim();
            if (name.Length == 0)
                return ErrObj("ARGS_REQUIRED", "缺少 name 参数",
                    "先用 list_skills 看有哪些，再把 name 原样传进来。", null);

            var s = SkillStore.Find(name);
            if (s == null)
            {
                var names = new JArray();
                foreach (var x in SkillStore.List()) names.Add(x.Name);
                return ErrObj("SKILL_NOT_FOUND", "没有找到 skill：" + name,
                    "先 list_skills 对照准确名字；目录里的 .md 文件名（去扩展名）也可以直接当 name。",
                    new JObject { ["available"] = names, ["dir"] = SkillStore.Dir });
            }

            var body = s.Body ?? "";
            if (body.Length > SkillStore.MaxChars)
                body = body.Substring(0, SkillStore.MaxChars) + "\n…（内容过长已截断）";

            return new JObject
            {
                ["name"] = s.Name,
                ["when"] = s.When ?? "",
                ["chars"] = s.Chars,
                ["body"] = body,
                ["next"] = "按 body 里的步骤执行。里面写的闸门（先预览再 confirm、必须先问用户）严格照做，"
                         + "不要因为步骤看起来繁琐就跳步。"
            };
        }
    }
}
