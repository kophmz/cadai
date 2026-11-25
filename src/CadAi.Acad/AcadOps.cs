using System;
using System.Linq;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CadAi.Acad
{
    /// <summary>
    /// 原子批（apply_ops）：一次提交多个写操作，**要么全成、要么全不写**。
    ///
    /// 做法很朴素，但这是唯一可靠的语义：所有 op 在同一个事务里跑；
    /// 任何一个 op 报错或有对象失败 → Abort，整批回滚；全部通过才 Commit。
    ///
    /// dry_run（默认）= 全部跑一遍然后 Abort。这样"预演"和"真做"走的是**同一条代码路径**，
    /// 不会出现"预览说 12 处、实际改了 13 处"这种鬼故事。
    ///
    /// 为什么不做逐工具 confirm：批量改 20 处要确认 20 次，人会烦、模型会漏。
    /// 一次 plan + 一次确认，责任清楚。
    ///
    /// 明确不放进批里的：
    ///   set_units —— INSUNITS 是数据库头变量，不走事务，Abort 也回不去；
    ///   图纸级操作（new/open/save/close）—— 结构性操作，见 DocJobs；
    ///   purge_unused —— 要求所有对象已关闭，不能和写入共处一个事务。
    /// </summary>
    internal sealed partial class AcadToolHost
    {
        private static readonly string[] BatchTools =
        {
            "replace_text", "transform_entities", "draw_entities", "delete_entity",
            "set_layer_state", "set_style_font"
        };

        private const int MaxBatchOps = 50;

        private string ApplyOps(Document doc, JObject a)
        {
            // 供写入账簿收集本批新建的 handle：apply_ops 对外只返回 plan 文字，
            // 账簿拿不到子结果就没法撤销批里的 draw / copy。
            LastBatchResults.Clear();

            var ops = a["ops"] as JArray;
            if (ops == null || ops.Count == 0)
                return ErrorJson("EMPTY_OPS", "ops 为空",
                    "传 {\"ops\":[{\"tool\":\"transform_entities\",\"args\":{...}}]}; 支持的 tool 见 detail.available。",
                    DetailAvailable(BatchTools));

            if (ops.Count > MaxBatchOps)
                return ErrorJson("TOO_MANY_OPS",
                    "一次最多 " + MaxBatchOps + " 个 op（收到 " + ops.Count + " 个）",
                    "拆成几批提交；每一批都是独立的原子单元。",
                    new JObject { ["valid_range"] = new JObject { ["min"] = 1, ["max"] = MaxBatchOps } });

            bool dryRun = a.Value<bool?>("dry_run") ?? true;
            bool confirm = a.Value<bool?>("confirm") ?? false;

            var plan = new JArray();
            var failures = new JArray();
            int applied = 0;

            using (var tr = doc.Database.TransactionManager.StartTransaction())
            {
                for (int i = 0; i < ops.Count; i++)
                {
                    var item = ops[i] as JObject;
                    var tool = (item == null ? "" : (item["tool"] ?? "").ToString()).Trim();
                    var args = (item == null ? null : item["args"] as JObject) ?? new JObject();

                    if (Array.IndexOf(BatchTools, tool) < 0)
                    {
                        failures.Add(Failure(i, tool, "OP_NOT_ALLOWED",
                            "原子批不支持这个工具：" + (tool.Length == 0 ? "(空)" : tool),
                            "可用：" + string.Join(" / ", BatchTools)
                            + "。set_units / 图纸级操作 / purge_unused 不能进批。",
                            null));
                        break;
                    }

                    // 破坏性操作只认整批的 confirm，防止"批里偷偷带一个删除"
                    if (tool == "delete_entity" && !confirm)
                    {
                        failures.Add(Failure(i, tool, "CONFIRM_REQUIRED",
                            "批量删除需要整批 confirm=true",
                            "先用默认的 dry_run 看 plan，向用户确认后再传 dry_run=false + confirm=true。",
                            null));
                        break;
                    }

                    // 批内不再各自预览/确认：预演与确认由整批统一负责
                    args["dry_run"] = false;
                    args["confirm"] = true;

                    JObject result;
                    try
                    {
                        result = ExecuteBatchOp(tr, doc, tool, args);
                    }
                    catch (Exception ex)
                    {
                        failures.Add(Failure(i, tool, "OP_EXCEPTION", ex.Message,
                            "检查该 op 的参数；整批已回滚。", null));
                        break;
                    }

                    if (result["error"] != null)
                    {
                        failures.Add(Failure(i, tool,
                            (result["code"] ?? "OP_REJECTED").ToString(),
                            result["error"].ToString(),
                            result["suggestion"] == null ? "修正该 op 后重试；整批已回滚。" : result["suggestion"].ToString(),
                            result["detail"] as JObject));
                        break;
                    }

                    int failed = result.Value<int?>("failed") ?? 0;
                    if (failed > 0)
                    {
                        failures.Add(Failure(i, tool, "PARTIAL_FAILURE",
                            "第 " + (i + 1) + " 个操作有 " + failed + " 个对象失败",
                            "原子语义下部分失败按整批失败处理；先核对 handle / 目标图层再提交。",
                            new JObject { ["failed"] = failed, ["errors"] = result["errors"] }));
                        break;
                    }

                    plan.Add(DescribeOp(tool, args, result));
                    LastBatchResults.Add(result);
                    applied++;
                }

                if (failures.Count > 0)
                {
                    tr.Abort();
                    return new JObject
                    {
                        ["status"] = "error",
                        ["applied"] = 0,
                        ["rolled_back"] = true,
                        ["would_apply"] = applied,
                        ["plan"] = new JArray(),
                        ["failures"] = failures,
                        ["note"] = "整批已回滚，图纸没有任何改动（包括失败之前的成功项）。修正 failures 后重试。"
                    }.ToString(Formatting.None);
                }

                if (dryRun || !confirm)
                {
                    tr.Abort();
                    return new JObject
                    {
                        ["status"] = "dry_run",
                        ["applied"] = 0,
                        ["would_apply"] = applied,
                        ["plan"] = plan,
                        ["note"] = "这是预演：所有 op 都在事务里跑过一遍，然后整批回滚，图纸没有任何改动。"
                                 + "确认 plan 后传 dry_run=false + confirm=true 才真正提交。"
                    }.ToString(Formatting.None);
                }

                tr.Commit();
            }

            return new JObject
            {
                ["status"] = "ok",
                ["applied"] = applied,
                ["committed"] = true,
                ["plan"] = plan,
                ["note"] = "整批已提交。建议接着调 check_drawing 验收（ok=true 才算收工）。"
            }.ToString(Formatting.None);
        }

        private JObject ExecuteBatchOp(Transaction tr, Document doc, string tool, JObject args)
        {
            switch (tool)
            {
                case "replace_text": return ReplaceText(tr, doc, args);
                case "transform_entities": return Transform(tr, doc, args);
                case "draw_entities": return Draw(tr, doc, args);
                case "delete_entity": return Delete(tr, doc, args);
                case "set_layer_state": return SetLayerStateTool(tr, doc, args);
                case "set_style_font": return SetStyleFontTool(tr, doc, args);
                default:
                    return ErrObj("OP_NOT_ALLOWED", "原子批不支持：" + tool);
            }
        }

        /// <summary>
        /// CADAI_OPS 命令用：在命令上下文里跑一批 op（无 HTTP 场景 / accoreconsole 批处理）。
        /// 命令本身已在文档上下文，这里再锁一次是幂等的。
        /// </summary>
        internal string RunOpsForCommand(Document doc, JObject body)
        {
            try
            {
                using (doc.LockDocument())
                    return ApplyOps(doc, body);
            }
            catch (Exception ex)
            {
                return ErrObj("OPS_FAILED", "原子批执行失败：" + ex.Message,
                    "检查 ops JSON；整批已回滚。").ToString(Formatting.None);
            }
        }

        /// <summary>给 CADAI_OPS 命令的一句话摘要（结果全文另落文件）。</summary>
        internal static string SummarizeOps(string json)
        {
            try
            {
                var o = JObject.Parse(json);
                var status = (o["status"] ?? "?").ToString();
                var applied = (o["applied"] ?? "0").ToString();
                var plan = o["plan"] as JArray;
                var failures = o["failures"] as JArray;
                return "status=" + status + " applied=" + applied
                     + " plan=" + (plan == null ? 0 : plan.Count)
                     + " failures=" + (failures == null ? 0 : failures.Count);
            }
            catch { return "status=?"; }
        }

        private static JObject Failure(int index, string tool, string code,
            string message, string suggestion, JObject detail)
        {
            var o = new JObject
            {
                ["index"] = index,
                ["tool"] = tool ?? "",
                ["code"] = code
            };
            o["error"] = message ?? "";
            if (!string.IsNullOrWhiteSpace(suggestion)) o["suggestion"] = suggestion;
            if (detail != null) o["detail"] = detail;
            return o;
        }

        /// <summary>人话版变更清单。GenOffice 的 plan 就是干这个的。</summary>
        private static string DescribeOp(string tool, JObject args, JObject result)
        {
            switch (tool)
            {
                case "replace_text":
                    return "replace_text: " + Num(result, "matched_entities") + " 个实体 / "
                         + Num(result, "changed_texts") + " 处文字  "
                         + ClipPlan((args["find"] ?? "").ToString()) + " → "
                         + ClipPlan((args["replace"] ?? "").ToString());

                case "transform_entities":
                    return "transform_entities: " + (args["op"] ?? "?") + " "
                         + Num(result, "succeeded") + " 个实体"
                         + (args["layer"] != null ? "（图层 " + args["layer"] + "）" : "");

                case "draw_entities":
                    return "draw_entities: 新建 " + Num(result, "created") + " 个实体（图层 "
                         + (args["layer"] == null ? "0" : args["layer"].ToString()) + "）";

                case "delete_entity":
                    return "delete_entity: 删除 " + Num(result, "deleted") + " 个实体";

                case "set_layer_state":
                    var touched = result["layers_changed"] as JArray;
                    return "set_layer_state: 命中 " + Num(result, "matched") + " 个图层，改动 "
                         + (touched == null ? "?" : touched.Count.ToString()) + " 个";

                case "set_style_font":
                    return "set_style_font: " + Num(result, "changed") + " 个样式 → "
                         + (args["font"] == null ? "?" : args["font"].ToString());

                default:
                    return tool;
            }
        }

        private static string Num(JObject o, string key)
        {
            var t = o[key];
            return t == null ? "?" : t.ToString();
        }

        private static string ClipPlan(string s)
        {
            if (string.IsNullOrEmpty(s)) return "(空)";
            s = s.Replace("\r", " ").Replace("\n", " ");
            return s.Length <= 40 ? s : s.Substring(0, 40) + "…";
        }
    }
}
