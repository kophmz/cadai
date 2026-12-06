using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using CadAi.Core;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using AcApp = Autodesk.AutoCAD.ApplicationServices.Application;

namespace CadAi.Acad
{
    /// <summary>
    /// 把 CAD 能力映射成 LLM 可调用的工具。
    /// 所有入口都经过 CadDispatcher，保证在主线程 + 文档锁内执行。
    /// </summary>
    internal sealed partial class AcadToolHost : IToolHost
    {
        /// <summary>
        /// apply_ops 每个子 op 的结果。对外的 plan 只有文字描述，
        /// 写入账簿要从这里拿新建的 handle 才能撤销批里的 draw / copy。
        /// </summary>
        internal readonly List<JObject> LastBatchResults = new List<JObject>();

        // ---------- 上下文 ----------

        public string ContextBrief()
        {
            return CadDispatcher.Run(() =>
            {
                var doc = AcApp.DocumentManager.MdiActiveDocument;
                if (doc == null) return "当前没有打开任何图纸。";

                var db = doc.Database;
                var sb = new StringBuilder();
                sb.Append("文件：").Append(string.IsNullOrEmpty(db.Filename) ? "(未保存)" : db.Filename);
                sb.Append("；单位：").Append(db.Insunits);
                sb.Append("；当前图层：").Append(CurrentLayerName(db));
                sb.Append("；当前选择集：").Append(SelectionCount(doc)).Append(" 个对象");
                return sb.ToString();
            }, 15000);
        }

        // ---------- 分发 ----------

        public string Invoke(string tool, JObject args)
        {
            args = args ?? new JObject();

            // 图纸级操作：不能在 Idle 里做，改走 CADAI_DOCOP（Session 命令）队列。
            // 这里也必须绕开 CadDispatcher —— 否则 HTTP 线程排队、主线程 Idle 等命令，
            // 而命令又要等这个 Idle 回调结束，三方互等。
            if (IsDocTool(tool))
            {
                if (!DocToolsEnabled)
                    return ErrorJson("DOC_TOOLS_DISABLED", "图纸级工具已被 CADAI_DOC_TOOLS=0 关闭。",
                        "去掉环境变量 CADAI_DOC_TOOLS=0 并重启 CAD；或改用不依赖图纸级操作的路径。");

                try
                {
                    return DocJobs.Run(tool, args, 180000);
                }
                catch (TimeoutException ex)
                {
                    return ErrorJson("DOC_TOOL_TIMEOUT", ex.Message,
                        "图纸操作没在期限内完成，可能被模态对话框占住。关掉对话框后先用 get_drawing_info 确认现状，不要盲目重发写操作。",
                        null, "unknown");   // 超时时任务可能已经改了一半，不能断言没改
                }
                catch (Exception ex)
                {
                    return ErrorJson("DOC_TOOL_FAILED", ex.Message,
                        "图纸操作本身失败。先 get_drawing_info 确认当前图是否正常，再决定是否重试。");
                }
            }

            try
            {
                var result = CadDispatcher.Run(() => Execute(tool, args), DispatchTimeoutMs);

                // 写工具「真有副作用」才标 applied。预览（dry_run）、只读分支（trace_boundary
                // write=false）、命中 0 次都不能算 applied，否则模型会以为图已经改了。
                var hasEffect = false;
                if (AcadJournal.IsWriteTool(tool))
                {
                    try { hasEffect = AcadJournal.HasEffect(JObject.Parse(result)); } catch { }
                }
                return hasEffect ? WithOutcome(result, "applied") : result;
            }
            catch (CadDispatcher.DispatchTimeoutException ex)
            {
                // Started 决定「有没有可能改过图」：没出队 = 一定没改，出队了 = 可能改了一半。
                return ErrorJson("DISPATCH_TIMEOUT", ex.Message,
                    ex.Started
                        ? "任务已开始执行但没在期限内结束，图上可能已有部分改动。先 check_drawing 或 get_drawing_info 确认现状，不要盲目重试。"
                        : "任务没轮到执行，图纸没有被这次调用改动，可以稍后重发。",
                    null,
                    ex.Started ? "unknown" : "not_applied");
            }
            catch (TimeoutException ex)
            {
                // 兜底：理论上不该走到（Run 抛的是 DispatchTimeoutException），
                // 但别的路径（比如文档队列）也可能抛普通 TimeoutException。
                return ErrorJson("DISPATCH_TIMEOUT", ex.Message,
                    "先 check_drawing 或 get_drawing_info 确认现状，不要盲目重试。",
                    null,
                    "unknown");
            }
            catch (Exception ex)
            {
                // 这里是 Invoke 的兜底：异常可能来自事务内（Execute 的 catch 已经 Abort 过），
                // 也可能来自事务外的工具（purge_unused / set_units 直接改库，Purge 多轮中途
                // 抛异常回不去）。所以不能断言「已回滚」，也不能给 outcome —— 让调用方自己查。
                return ErrorJson("TOOL_FAILED", ex.Message,
                    "工具执行失败。事务内的改动会回滚；purge_unused / set_units 这类在事务外改库的"
                    + "可能已部分生效。先用 get_drawing_info 确认现状，再决定是否重试。");
            }
        }

        private string Execute(string tool, JObject a)
        {
            // skill 两个工具只读文件、不碰 Database，所以排在"没有图纸"判断之前：
            // 用户哪怕没开图，也应该能先问"有哪些流程"。
            if (tool == "list_skills") return ListSkillsTool(a).ToString(Formatting.None);
            if (tool == "load_skill") return LoadSkillTool(a).ToString(Formatting.None);

            var doc = AcApp.DocumentManager.MdiActiveDocument;
            if (doc == null)
                return ErrorJson("NO_DOCUMENT", "当前没有打开的图纸，请先打开一个 DWG",
                    "用 new_drawing 或 open_drawing 建/开一张，再重试；批量场景先跑 open_drawing。");

            using (doc.LockDocument())
            {
                // 写工具执行前先拍快照：必须在任何写事务开始之前，且已经持锁（读实体也要锁）。
                // 拍不到快照不影响执行，只是那一步撤不了，不会静默谎报。
                var journal = AcadJournal.TryCapture(doc, tool, a);

                // undo 走纯托管记账、自己开事务，所以排在事务外
                if (tool == "undo") return DoUndo(doc, a).ToString(Formatting.None);
                // 这几个必须脱离事务执行
                if (tool == "zoom_to") return DoZoom(doc, a).ToString(Formatting.None);
                if (tool == "capture_view") return CaptureView(doc, a).ToString(Formatting.None);
                // 单位与清理：Purge 要求没有打开的对象，所以也在事务外做
                if (tool == "set_units") return SetUnitsTool(doc, a).ToString(Formatting.None);
                if (tool == "purge_unused") return PurgeUnusedTool(doc, a).ToString(Formatting.None);
                // 原子批：自己开事务、自己决定 Commit 还是 Abort，必须排在事务外
                if (tool == "apply_ops")
                {
                    var raw = ApplyOps(doc, a);
                    AcadJournal.PushBatch(doc, journal, raw, LastBatchResults);
                    return raw;
                }
                // 拾取：GetPoint / GetSelection / GetCorner 是阻塞的，会一直等用户操作，
                // 绝不能带着事务挂在这儿（事务开那么久，后面读实体全是旧状态）
                if (tool == "pick") return Pick(doc, a).ToString(Formatting.None);
                // 差异对比：自己开事务（要遍历全图，且落盘必须在事务外做文件 IO）
                if (tool == "inspect") return InspectTool(doc, a);

                using (var tr = doc.Database.TransactionManager.StartTransaction())
                {
                    try
                    {
                        JObject result;
                        switch (tool)
                        {
                            case "get_drawing_info": result = GetDrawingInfo(tr, doc); break;
                            case "get_layouts": result = GetLayoutsTool(tr, doc, a); break;
                            case "list_system_variables": result = ListSystemVariables(tr, doc, a); break;
                            case "get_layer_inventory": result = GetLayerInventory(tr, doc, a); break;
                            case "get_block_inventory": result = GetBlockInventory(tr, doc, a); break;
                            case "find_gaps": result = FindGaps(tr, doc, a); break;
                            case "trace_boundary": result = TraceBoundaryTool(tr, doc, a); break;
                            case "get_selected_entities": result = GetSelected(tr, doc); break;
                            case "find_entities": result = FindEntities(tr, doc, a); break;
                            case "query_entity": result = QueryEntity(tr, doc, a); break;
                            case "annotate_coordinate": result = AnnotateCoordinate(tr, doc, a); break;
                            case "compute_points": result = ComputePoints(tr, doc, a); break;
                            case "get_entities_stats": result = Stats(tr, doc, a); break;
                            case "measure": result = Measure(tr, doc, a); break;
                            case "set_layer_state": result = SetLayerStateTool(tr, doc, a); break;
                            case "list_raster_images": result = ListRasterImages(tr, doc, a); break;
                            case "show_raster_image": result = ShowRasterImage(tr, doc, a); break;
                            case "read_file": result = ReadFile(tr, doc, a); break;
                            case "write_file": result = WriteFile(tr, doc, a); break;
                            case "list_files": result = ListFiles(tr, doc, a); break;
                            case "transform_entities": result = Transform(tr, doc, a); break;
                            case "draw_entities": result = Draw(tr, doc, a); break;
                            case "replace_text": result = ReplaceText(tr, doc, a); break;
                            case "delete_entity": result = Delete(tr, doc, a); break;
                            case "check_drawing": result = CheckDrawing(tr, doc, a); break;
                            case "get_text_styles": result = GetTextStylesTool(tr, doc, a); break;
                            case "set_style_font": result = SetStyleFontTool(tr, doc, a); break;
                            default:
                                return ErrorJson("UNKNOWN_TOOL",
                                    "未知工具：" + tool,
                                    "用 /api/tools 或【可用工具】里的名字重试。",
                                    DetailAvailable(ToolCatalog.Names));
                        }
                        tr.Commit();
                        AcadJournal.Push(doc, journal, result);

                        // 快照/记账失败时那一步撤不了，必须让人知道——以前只写 LastError，没人看得到
                        if (!string.IsNullOrEmpty(AcadJournal.LastError))
                        {
                            result["undo_note"] = "这一步可能无法撤销：" + AcadJournal.LastError;
                        }
                        return result.ToString(Formatting.None);
                    }
                    catch (Exception ex)
                    {
                        // 半截修改绝不能留在数据库里
                        try { tr.Abort(); } catch { }
                        return ErrorJson("TOOL_FAILED_ROLLED_BACK", tool + " 执行失败：" + ex.Message,
                            "事务已回滚，图纸没有留下半截改动，可以修正参数后重发。",
                            null, "not_applied");
                    }
                }
            }
        }

        // ---------- 读取类工具 ----------

        private JObject GetDrawingInfo(Transaction tr, Document doc)
        {
            var db = doc.Database;
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);

            var byType = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var byLayer = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            int total = 0;

            foreach (ObjectId id in ms)
            {
                if (id.IsErased) continue;
                var e = tr.GetObject(id, OpenMode.ForRead, false) as Entity;
                if (e == null) continue;
                total++;
                var t = Dxf.TypeName(e);
                byType[t] = (byType.ContainsKey(t) ? byType[t] : 0) + 1;
                var l = e.Layer ?? "0";
                byLayer[l] = (byLayer.ContainsKey(l) ? byLayer[l] : 0) + 1;
            }

            var layers = new JArray();
            var lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
            foreach (ObjectId id in lt)
            {
                var ltr = tr.GetObject(id, OpenMode.ForRead, false) as LayerTableRecord;
                if (ltr == null) continue;
                int cnt;
                byLayer.TryGetValue(ltr.Name, out cnt);
                layers.Add(new JObject
                {
                    ["name"] = ltr.Name,
                    ["color"] = SafeColor(ltr),
                    ["on"] = !ltr.IsOff,
                    ["frozen"] = ltr.IsFrozen,
                    ["locked"] = ltr.IsLocked,
                    ["entities"] = cnt
                });
            }

            var blocks = new JArray();
            foreach (ObjectId id in bt)
            {
                if (id.IsErased) continue;
                var btr = tr.GetObject(id, OpenMode.ForRead, false) as BlockTableRecord;
                if (btr == null) continue;
                if (btr.IsLayout) continue;
                blocks.Add(btr.Name);
            }

            return new JObject
            {
                ["file"] = string.IsNullOrEmpty(db.Filename) ? "(未保存)" : db.Filename,
                ["units"] = db.Insunits.ToString(),
                ["modelspace_total"] = total,
                ["by_type"] = ToCountArray(byType, "type"),
                ["layers"] = layers,
                // 以前只算 blocks_truncated 却没真截断，字段名不副实
                ["blocks"] = blocks.Count > 100 ? new JArray(blocks.Take(100).ToArray()) : blocks,
                ["blocks_truncated"] = blocks.Count > 100,
                ["current_layer"] = CurrentLayerName(db),
                ["selection_count"] = SelectionCount(doc),
                ["extents"] = ExtentsJson(SafeDbExtents(db))
            };
        }

        private JObject GetSelected(Transaction tr, Document doc)
        {
            var arr = new JArray();
            var ed = doc.Editor;
            PromptSelectionResult psr;
            try { psr = ed.SelectImplied(); }
            catch (Exception ex) { return ErrObj("读取选择集失败：" + ex.Message); }

            if (psr.Status != PromptStatus.OK || psr.Value == null)
                return new JObject { ["count"] = 0, ["matches"] = arr, ["note"] = "当前没有选中任何对象" };

            foreach (SelectedObject so in psr.Value)
            {
                if (so == null) continue;
                var e = tr.GetObject(so.ObjectId, OpenMode.ForRead, false) as Entity;
                if (e == null) continue;
                arr.Add(Brief(e, tr));
            }

            return new JObject { ["count"] = arr.Count, ["matches"] = arr };
        }

        private JObject FindEntities(Transaction tr, Document doc, JObject a)
        {
            var f = Filter.From(a);

            // space：model（默认）/ layout / all。布局里的实体以前完全够不到。
            var space = (a["space"] ?? "model").ToString().Trim().ToLowerInvariant();
            if (space != "layout" && space != "all") space = "model";

            // 全图返回没意义，也容易把上下文撑爆
            if (!f.HasAny)
                return ErrObj("FILTER_REQUIRED",
                    "至少需要一个过滤条件，避免全图返回。想看全貌请用 get_drawing_info。",
                    "给其中一个条件再试：layer / type / color / text_contains / block_name / xdata_app / xdata_contains。",
                    DetailAvailable("layer", "type", "color", "text_contains", "block_name", "xdata_app", "xdata_contains"));

            var limit = Math.Max(1, Math.Min(f.Limit <= 0 ? 50 : f.Limit, 200));
            var arr = new JArray();
            int matched = 0;
            bool truncated = false;

            foreach (var kv in EntitiesIn(tr, doc, space))
            {
                var e = kv.Key;
                if (!f.Match(e, tr)) continue;
                matched++;
                if (arr.Count >= limit) { truncated = true; continue; }
                var item = Brief(e, tr);
                if (space != "model") item["space"] = kv.Value;
                arr.Add(item);
            }

            return new JObject
            {
                ["total_matches"] = matched,
                ["returned"] = arr.Count,
                ["truncated"] = truncated,
                ["space"] = space,
                ["matches"] = arr
            };
        }

        private JObject QueryEntity(Transaction tr, Document doc, JObject a)
        {
            var handle = (a["handle"] ?? "").ToString();
            var id = Dxf.HandleToId(doc.Database, handle);
            if (id.IsNull)
                return ErrObj("HANDLE_NOT_FOUND", "handle 不存在：" + handle,
                    "handle 必须来自 get_selected_entities / find_entities / draw_entities；"
                    + "跨图纸或撤销后旧 handle 会失效，重新查一次。");

            var ent = tr.GetObject(id, OpenMode.ForRead, false) as Entity;
            if (ent == null)
                return ErrObj("NOT_AN_ENTITY", "该 handle 不是图形实体：" + handle,
                    "块定义/图层表记录也有 handle，但不是实体；用 find_entities 取图形实体。");

            var o = Brief(ent, tr);
            o["linetype"] = SafeString(() => ent.Linetype);

            var area = Dxf.AreaOf(ent);
            if (area.HasValue) o["area"] = Math.Round(area.Value, 4);
            var len = Dxf.LengthOf(ent);
            if (len.HasValue) o["length"] = Math.Round(len.Value, 4);

            var t = ent as DBText;
            if (t != null)
            {
                o["text"] = t.TextString;
                o["height"] = t.Height;
                o["position"] = Pt(t.Position);
                o["rotation_deg"] = Rad2Deg(t.Rotation);
            }

            var mt = ent as MText;
            if (mt != null)
            {
                o["text"] = mt.Text;
                o["height"] = mt.TextHeight;
                o["position"] = Pt(mt.Location);
            }

            // 标注：dimension_text 是手改文字（默认标注为空串），measurement 是测量值。
            // 两个都给，模型才能判断「文字和尺寸有没有脱钩」。
            var dim = ent as Dimension;
            if (dim != null)
            {
                var dt = "";
                try { dt = dim.DimensionText ?? ""; } catch { }
                o["dimension_text"] = dt;
                try { o["measurement"] = Math.Round(dim.Measurement, 4); } catch { }
            }

            var line = ent as Line;
            if (line != null)
            {
                o["start"] = Pt(line.StartPoint);
                o["end"] = Pt(line.EndPoint);
            }

            var circ = ent as Circle;
            if (circ != null)
            {
                o["center"] = Pt(circ.Center);
                o["radius"] = circ.Radius;
            }

            var arc = ent as Arc;
            if (arc != null)
            {
                o["center"] = Pt(arc.Center);
                o["radius"] = arc.Radius;
                o["start_angle_deg"] = Rad2Deg(arc.StartAngle);
                o["end_angle_deg"] = Rad2Deg(arc.EndAngle);
            }

            var pl = ent as Polyline;
            if (pl != null)
            {
                var verts = new JArray();
                for (int i = 0; i < pl.NumberOfVertices; i++)
                {
                    var p = pl.GetPoint2dAt(i);
                    verts.Add(new JArray(Math.Round(p.X, 4), Math.Round(p.Y, 4)));
                }
                o["vertices"] = verts;
                o["closed"] = pl.Closed;
            }

            // 真表格（AcDbTable）：Brief 里的 text 只取前 5 个单元格、且行列结构丢失，
            // 所以这里单独给 cells 二维数组。读出来才能导出到 Excel / csv。
            var tbl = ent as Table;
            if (tbl != null)
            {
                var nr = tbl.Rows.Count;
                var nc = tbl.Columns.Count;
                var maxR = Math.Min(nr, 500);
                var maxC = Math.Min(nc, 40);
                var rowsArr = new JArray();
                for (var r = 0; r < maxR; r++)
                {
                    var row = new JArray();
                    for (var c = 0; c < maxC; c++)
                    {
                        string cellText = "";
                        try { cellText = tbl.Cells[r, c].TextString ?? ""; }
                        catch { }
                        row.Add(cellText);
                    }
                    rowsArr.Add(row);
                }
                o["rows"] = nr;
                o["columns"] = nc;
                o["cells"] = rowsArr;
                if (nr > maxR || nc > maxC) o["cells_truncated"] = true;

                // 数据链接（Excel 等）：只有真正链接过的表格才有这个字段
                try
                {
                    // Cell.DataLink 返回的是 ObjectId，要再打开一次拿 DataLink 对象
                    var dlId = tbl.Cells[0, 0].DataLink;
                    if (!dlId.IsNull)
                    {
                        var dl = tr.GetObject(dlId, OpenMode.ForRead, false) as DataLink;
                        if (dl != null)
                        {
                            // 源路径在 ConnectionString 里（格式：文件路径!工作表名）
                            o["datalink"] = new JObject
                            {
                                ["name"] = dl.Name ?? "",
                                ["source"] = dl.ConnectionString ?? ""
                            };
                        }
                    }
                }
                catch { }
            }

            var br = ent as BlockReference;
            if (br != null)
            {
                o["block_name"] = Dxf.BlockNameOf(br, tr);
                o["insert"] = Pt(br.Position);
                o["scale"] = new JArray(br.ScaleFactors.X, br.ScaleFactors.Y, br.ScaleFactors.Z);
                o["rotation_deg"] = Rad2Deg(br.Rotation);

                var attrs = new JObject();
                foreach (ObjectId attId in br.AttributeCollection)
                {
                    var att = tr.GetObject(attId, OpenMode.ForRead, false) as AttributeReference;
                    if (att != null) attrs[att.Tag] = att.TextString;
                }
                if (attrs.Count > 0) o["attributes"] = attrs;
            }

            var hatch = ent as Hatch;
            if (hatch != null) o["pattern"] = SafeString(() => hatch.PatternName);

            var xd = XDataJson(ent, null);
            if (xd.Count > 0) o["xdata"] = xd;

            return o;
        }

        private JObject Stats(Transaction tr, Document doc, JObject a)
        {
            var f = Filter.From(a);

            var byType = new Dictionary<string, Group>(StringComparer.OrdinalIgnoreCase);
            var byValue = new Dictionary<string, Group>(StringComparer.OrdinalIgnoreCase);
            int total = 0;

            foreach (var e in AllEntities(tr, doc))
            {
                if (!f.Match(e, tr)) continue;

                total++;
                var area = Dxf.AreaOf(e);
                var len = Dxf.LengthOf(e);
                var t = Dxf.TypeName(e);
                Accumulate(byType, t, area, len);

                if (!string.IsNullOrEmpty(f.XDataApp))
                {
                    var xd = Dxf.ReadXData(e);
                    List<TypedValue> vals;
                    if (xd.TryGetValue(f.XDataApp, out vals))
                    {
                        var key = vals
                            .Where(v => (v.TypeCode >= 1 && v.TypeCode <= 9) || v.TypeCode == 1000 || v.TypeCode == 1001)
                            .Select(Dxf.ValueToString)
                            .FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
                        Accumulate(byValue, string.IsNullOrWhiteSpace(key) ? "(空)" : key, area, len);
                    }
                }
            }

            var result = new JObject
            {
                ["total_entities"] = total,
                ["by_type"] = GroupArray(byType, "type")
            };

            double sum = 0;
            foreach (var g in byType.Values) sum += g.AreaSum;
            result["total_area"] = Math.Round(sum, 4);

            if (!string.IsNullOrEmpty(f.XDataApp))
            {
                result["xdata_app"] = f.XDataApp;
                result["xdata_values"] = GroupArray(byValue, "value");
            }
            return result;
        }

        // ---------- 公共小工具 ----------

        /// <summary>
        /// 按空间枚举实体。space = model / layout / all。
        /// 布局实体以前完全够不到（find_entities 只扫模型空间），这里补上。
        /// 返回值带空间名：模型是 "model"，布局是布局名。
        /// </summary>
        private static IEnumerable<KeyValuePair<Entity, string>> EntitiesIn(Transaction tr, Document doc, string space)
        {
            var db = doc.Database;
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);

            if (space != "layout")
            {
                var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
                foreach (ObjectId id in ms)
                {
                    if (id.IsErased) continue;
                    Entity e = null;
                    try { e = tr.GetObject(id, OpenMode.ForRead, false) as Entity; } catch { }
                    if (e != null) yield return new KeyValuePair<Entity, string>(e, "model");
                }
                if (space != "all") yield break;
            }

            if (db.LayoutDictionaryId.IsNull) yield break;
            var dict = (DBDictionary)tr.GetObject(db.LayoutDictionaryId, OpenMode.ForRead);
            foreach (DBDictionaryEntry entry in dict)
            {
                var lay = tr.GetObject(entry.Value, OpenMode.ForRead, false) as Layout;
                if (lay == null || lay.ModelType || lay.BlockTableRecordId.IsNull) continue;

                var btr = (BlockTableRecord)tr.GetObject(lay.BlockTableRecordId, OpenMode.ForRead);
                foreach (ObjectId id in btr)
                {
                    if (id.IsErased) continue;
                    Entity e = null;
                    try { e = tr.GetObject(id, OpenMode.ForRead, false) as Entity; } catch { }
                    if (e != null) yield return new KeyValuePair<Entity, string>(e, lay.LayoutName ?? entry.Key);
                }
            }
        }

        private static IEnumerable<Entity> AllEntities(Transaction tr, Document doc)
        {
            var db = doc.Database;
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);

            foreach (ObjectId id in ms)
            {
                if (id.IsErased) continue;
                Entity e = null;
                try { e = tr.GetObject(id, OpenMode.ForRead, false) as Entity; } catch { }
                if (e != null) yield return e;
            }
        }

        private static JObject Brief(Entity e, Transaction tr)
        {
            var o = new JObject
            {
                ["handle"] = e.Handle.ToString(),
                ["type"] = Dxf.TypeName(e),
                ["layer"] = e.Layer,
                ["color"] = Dxf.ColorOf(e)
            };

            var br = e as BlockReference;
            if (br != null) o["block_name"] = Dxf.BlockNameOf(br, tr);

            var text = Dxf.TextOf(e, tr, 5);
            if (text != null) o["text"] = text.Length > 120 ? text.Substring(0, 120) + "…" : text;

            var ex = Dxf.ExtentsOf(e);
            if (ex.HasValue) o["extents"] = ExtentsJson(ex);

            var area = Dxf.AreaOf(e);
            if (area.HasValue) o["area"] = Math.Round(area.Value, 4);

            return o;
        }

        private static JObject XDataJson(Entity ent, string onlyApp)
        {
            var o = new JObject();
            var map = Dxf.ReadXData(ent);
            foreach (var kv in map)
            {
                if (onlyApp != null && !string.Equals(kv.Key, onlyApp, StringComparison.OrdinalIgnoreCase)) continue;
                o[kv.Key] = string.Join(" | ", kv.Value.Select(Dxf.ValueToString).Where(s => !string.IsNullOrEmpty(s)));
            }
            return o;
        }

        private class Group
        {
            public int Count;
            public double AreaSum;
            public int AreaCount;
            public double AreaMin = double.MaxValue;
            public double AreaMax = double.MinValue;
            public double LengthSum;
            public int LengthCount;
        }

        private static void Accumulate(Dictionary<string, Group> map, string key, double? area, double? length = null)
        {
            Group g;
            if (!map.TryGetValue(key ?? "(空)", out g))
            {
                g = new Group();
                map[key ?? "(空)"] = g;
            }
            g.Count++;
            if (area.HasValue)
            {
                g.AreaSum += area.Value;
                g.AreaCount++;
                if (area.Value < g.AreaMin) g.AreaMin = area.Value;
                if (area.Value > g.AreaMax) g.AreaMax = area.Value;
            }
            if (length.HasValue)
            {
                g.LengthSum += length.Value;
                g.LengthCount++;
            }
        }

        private static JArray GroupArray(Dictionary<string, Group> map, string keyName)
        {
            var arr = new JArray();
            foreach (var kv in map.OrderByDescending(x => x.Value.Count))
            {
                var o = new JObject { [keyName] = kv.Key, ["count"] = kv.Value.Count };
                if (kv.Value.AreaCount > 0)
                {
                    o["area_sum"] = Math.Round(kv.Value.AreaSum, 4);
                    o["area_avg"] = Math.Round(kv.Value.AreaSum / kv.Value.AreaCount, 4);
                    o["area_min"] = Math.Round(kv.Value.AreaMin, 4);
                    o["area_max"] = Math.Round(kv.Value.AreaMax, 4);
                }
                if (kv.Value.LengthCount > 0)
                {
                    o["length_sum"] = Math.Round(kv.Value.LengthSum, 4);
                    o["length_count"] = kv.Value.LengthCount;
                }
                arr.Add(o);
            }
            return arr;
        }

        private static JArray ToCountArray(Dictionary<string, int> map, string keyName)
        {
            var arr = new JArray();
            foreach (var kv in map.OrderByDescending(x => x.Value))
                arr.Add(new JObject { [keyName] = kv.Key, ["count"] = kv.Value });
            return arr;
        }

        private static string CurrentLayerName(Database db)
        {
            try
            {
                using (var tr = db.TransactionManager.StartTransaction())
                {
                    var ltr = tr.GetObject(db.Clayer, OpenMode.ForRead, false) as LayerTableRecord;
                    var name = ltr == null ? "0" : ltr.Name;
                    tr.Commit();
                    return name;
                }
            }
            catch { return "0"; }
        }

        private static int SelectionCount(Document doc)
        {
            try
            {
                var psr = doc.Editor.SelectImplied();
                if (psr.Status == PromptStatus.OK && psr.Value != null) return psr.Value.Count;
            }
            catch { }
            return 0;
        }

        private static Extents3d? SafeDbExtents(Database db)
        {
            try
            {
                var min = db.Extmin;
                var max = db.Extmax;
                if (min.DistanceTo(max) < 1e-9) return null;
                return new Extents3d(min, max);
            }
            catch { return null; }
        }

        private static JObject ExtentsJson(Extents3d? ex)
        {
            if (!ex.HasValue) return null;
            return new JObject
            {
                ["min"] = new JArray(Math.Round(ex.Value.MinPoint.X, 4), Math.Round(ex.Value.MinPoint.Y, 4)),
                ["max"] = new JArray(Math.Round(ex.Value.MaxPoint.X, 4), Math.Round(ex.Value.MaxPoint.Y, 4))
            };
        }

        private static JArray Pt(Point3d p)
        {
            return new JArray(Math.Round(p.X, 4), Math.Round(p.Y, 4), Math.Round(p.Z, 4));
        }

        private static double Rad2Deg(double rad)
        {
            return Math.Round(rad * 180.0 / Math.PI, 4);
        }

        private static int SafeColor(LayerTableRecord ltr)
        {
            try { return ltr.Color.ColorIndex; } catch { return 7; }
        }

        private static string SafeString(Func<string> f)
        {
            try { return f(); } catch { return null; }
        }

        /// <summary>
        /// 错误协议。统一成四段，谁都能用得着：
        ///   error       给人/模型看的一句话（保留旧字段，不破坏已有调用方）
        ///   code        给程序判断的稳定标识，如 HANDLE_NOT_FOUND / CONFIRM_REQUIRED
        ///   suggestion  下一步该做什么（能直接照做的那种）
        ///   detail      结构化补充：available（可选值）、valid_range、failures 等
        /// </summary>
        private static string ErrorJson(string msg)
        {
            return ErrObj("UNKNOWN", msg, null, null).ToString(Formatting.None);
        }

        /// <summary>
        /// 调度期限。默认 180 秒；测试时用 CADAI_DISPATCH_TIMEOUT_MS 调短，
        /// 否则验一次超时要真等 3 分钟。
        /// </summary>
        private static readonly int DispatchTimeoutMs = ReadDispatchTimeout();

        private static int ReadDispatchTimeout()
        {
            var s = Environment.GetEnvironmentVariable("CADAI_DISPATCH_TIMEOUT_MS");
            int v;
            if (!string.IsNullOrEmpty(s) && int.TryParse(s, out v) && v >= 1000) return v;
            return 180000;
        }

        /// <summary>
        /// 给成功返回体补 outcome。解析失败、或已经带 error 时原样返回，不覆盖。
        /// </summary>
        private static string WithOutcome(string json, string outcome)
        {
            if (string.IsNullOrEmpty(json)) return json;
            var t = json.TrimStart();
            if (t.Length == 0 || t[0] != '{') return json;
            try
            {
                var o = JObject.Parse(json);
                if (o["error"] != null) return json;
                ApplyOutcome(o, outcome);
                return o.ToString(Formatting.None);
            }
            catch { return json; }
        }

        private static string ErrorJson(string code, string msg, string suggestion = null, JObject detail = null, string outcome = null)
        {
            var o = ErrObj(code, msg, suggestion, detail);
            ApplyOutcome(o, outcome);
            return o.ToString(Formatting.None);
        }

        /// <summary>
        /// outcome 与 retryable 一起写，保证两者不会自相矛盾：
        /// not_applied = 确定没写 → 可以重发；unknown / applied → 不要盲目重试。
        /// </summary>
        private static void ApplyOutcome(JObject o, string outcome)
        {
            if (o == null || string.IsNullOrEmpty(outcome)) return;
            o["outcome"] = outcome;
            if (outcome == "not_applied") o["retryable"] = true;
            else o["retryable"] = false;
        }

        /// <summary>兼容旧调用：只有一句话，code 记 UNKNOWN。</summary>
        private static JObject ErrObj(string msg)
        {
            return ErrObj("UNKNOWN", msg, null, null);
        }

        private static JObject ErrObj(string code, string msg, string suggestion = null, JObject detail = null)
        {
            var o = new JObject
            {
                ["error"] = msg ?? "",
                ["code"] = string.IsNullOrWhiteSpace(code) ? "UNKNOWN" : code
            };
            if (!string.IsNullOrWhiteSpace(suggestion)) o["suggestion"] = suggestion;
            if (detail != null) o["detail"] = detail;
            return o;
        }

        /// <summary>detail.available：把可选值直接摊开。</summary>
        private static JObject DetailAvailable(params string[] items)
        {
            return new JObject { ["available"] = new JArray(items ?? new string[0]) };
        }
    }

    /// <summary>查询过滤器：一次遍历完成所有 AND 条件。</summary>
    internal sealed class Filter
    {
        public string Layer;
        public string Type;
        public int? Color;
        public string TextContains;
        public string BlockName;
        public string XDataApp;
        public string XDataContains;
        public int Limit = 50;

        public bool HasAny
        {
            get
            {
                return Layer != null || Type != null || Color != null || TextContains != null
                    || BlockName != null || XDataApp != null || XDataContains != null;
            }
        }

        public static Filter From(Newtonsoft.Json.Linq.JObject a)
        {
            return new Filter
            {
                Layer = Str(a, "layer"),
                Type = Str(a, "type"),
                Color = a["color"] != null ? a["color"].Value<int>() : (int?)null,
                TextContains = Str(a, "text_contains"),
                BlockName = Str(a, "block_name"),
                XDataApp = Str(a, "xdata_app"),
                XDataContains = Str(a, "xdata_contains"),
                Limit = a["limit"] != null ? a["limit"].Value<int>() : 50
            };
        }

        private static string Str(Newtonsoft.Json.Linq.JObject a, string key)
        {
            if (a[key] == null) return null;
            var s = a[key].ToString();
            return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        }

        public bool Match(Entity e, Transaction tr)
        {
            if (Layer != null && !string.Equals(e.Layer, Layer, StringComparison.OrdinalIgnoreCase)) return false;

            if (Type != null)
            {
                var dxf = Dxf.TypeName(e);
                var cls = e.GetType().Name;
                if (dxf.IndexOf(Type, StringComparison.OrdinalIgnoreCase) < 0 &&
                    cls.IndexOf(Type, StringComparison.OrdinalIgnoreCase) < 0) return false;
            }

            if (Color.HasValue && Dxf.ColorOf(e) != Color.Value) return false;

            if (BlockName != null)
            {
                var br = e as BlockReference;
                if (br == null) return false;
                var name = Dxf.BlockNameOf(br, tr);
                if (name == null || !Dxf.Like(name, BlockName)) return false;
            }

            if (TextContains != null)
            {
                var text = Dxf.TextOf(e, tr, 10);
                if (text == null || text.IndexOf(TextContains, StringComparison.OrdinalIgnoreCase) < 0) return false;
            }

            if (XDataApp != null || XDataContains != null)
            {
                var map = Dxf.ReadXData(e);
                if (XDataApp != null)
                {
                    List<TypedValue> vals;
                    if (!map.TryGetValue(XDataApp, out vals)) return false;
                    if (XDataContains != null &&
                        !vals.Any(v => (Dxf.ValueToString(v) ?? "").IndexOf(XDataContains, StringComparison.OrdinalIgnoreCase) >= 0))
                        return false;
                }
                else
                {
                    var found = false;
                    foreach (var vals in map.Values)
                    {
                        if (vals.Any(v => (Dxf.ValueToString(v) ?? "").IndexOf(XDataContains, StringComparison.OrdinalIgnoreCase) >= 0))
                        {
                            found = true;
                            break;
                        }
                    }
                    if (!found) return false;
                }
            }

            return true;
        }
    }
}
