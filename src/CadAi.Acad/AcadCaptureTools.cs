using System;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.PlottingServices;
using Newtonsoft.Json.Linq;
using AcApp = Autodesk.AutoCAD.ApplicationServices.Application;

namespace CadAi.Acad
{
    /// <summary>
    /// 视图截图：用虚拟打印机 PublishToWeb PNG.pc3 把「当前视图」出一张 PNG，
    /// 交给视觉模型。相比 show_raster_image 的优势：
    ///   - 不管图片是嵌入的、被裁剪/旋转的，还是根本不是光栅（纯矢量图），都能看到最终呈现
    ///   - 得到的是"用户眼前的画面"，与图纸观感一致
    ///
    /// 截哪块由 window 决定：默认取当前视图，给了 target 就取目标包围盒。
    /// target 模式**不移动用户视图**——直接把出图窗口设成目标矩形，
    /// 这样"截某个块/某片区域"一次调用就够，不必先 zoom_to 再截（两步 + 一次视图副作用）。
    /// 出图在事务外执行（RenderView 走 Execute 的 pre-transaction 分支），
    /// 避免 1~3 秒的出图过程一直占着数据库事务。
    /// </summary>
    internal sealed partial class AcadToolHost
    {
        private const string CaptureDevice = "PublishToWeb PNG.pc3";

        /// <summary>target 里一次最多接受多少个 handle，防止拿整张图当目标。</summary>
        private const int MaxCaptureTargets = 200;

        /// <summary>
        /// 命令行诊断用：在主线程直接截图并落盘，返回摘要 JSON（不含 base64）。
        /// 供 AICAP 命令和 accoreconsole 验证使用，不经过 CadDispatcher。
        /// </summary>
        internal static string CaptureToFile(Document doc, int maxSize, string path)
        {
            var result = new AcadToolHost().CaptureView(doc, new JObject { ["max_size"] = maxSize });

            var imgs = result["_images"] as JArray;
            if (imgs == null || imgs.Count == 0)
                return result.ToString(Newtonsoft.Json.Formatting.None);

            var url = imgs[0].ToString();
            var comma = url.IndexOf(',');
            var bytes = Convert.FromBase64String(url.Substring(comma + 1));
            File.WriteAllBytes(path, bytes);

            result.Remove("_images");
            result["saved_to"] = path;
            result["saved_bytes"] = bytes.Length;
            return result.ToString(Newtonsoft.Json.Formatting.None);
        }

        /// <summary>
        /// 从当前设备的介质列表里挑比例最接近、尺寸接近目标的纸张。
        ///
        /// 不能用 SetClosestMediaName(ps, w, h, PlotPaperUnit.Pixels, false)：
        /// 栅格设备上这个重载会直接抛 eInvalidInput（AutoCAD 只接受毫米/英寸做匹配单位）。
        /// 所以这里自己枚举介质名，从 "(1600.00 x 1280.00 Pixels)" 这类名字里解析尺寸。
        /// </summary>
        private static void SelectRasterMedia(PlotSettingsValidator psv, PlotSettings ps,
            int targetLong, double viewRatio, out bool mediaLandscape, out string chosenName)
        {
            mediaLandscape = true;
            chosenName = null;

            try
            {
                string best = null;
                double bestScore = double.MaxValue;
                bool bestLandscape = true;

                double normalizedView = Math.Min(viewRatio, 1.0 / viewRatio);   // 0~1

                foreach (string name in psv.GetCanonicalMediaNameList(ps))
                {
                    if (string.IsNullOrEmpty(name)) continue;

                    var m = Regex.Match(name, @"([\d.]+)\s*[xX×]\s*([\d.]+)");
                    if (!m.Success) continue;

                    double w, h;
                    if (!double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out w)) continue;
                    if (!double.TryParse(m.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out h)) continue;
                    if (w <= 0 || h <= 0) continue;

                    double longEdge = Math.Max(w, h);
                    double normalizedMedia = Math.Min(w, h) / longEdge;

                    // 比例偏差优先，尺寸偏差其次（差一倍记 0.6 分）
                    double score = Math.Abs(normalizedMedia - normalizedView) * 10
                                 + Math.Abs(Math.Log(longEdge / targetLong, 2)) * 0.6;

                    if (score < bestScore)
                    {
                        bestScore = score;
                        best = name;
                        bestLandscape = w >= h;
                    }
                }

                if (best != null)
                {
                    psv.SetCanonicalMediaName(ps, best);
                    chosenName = best;
                    mediaLandscape = bestLandscape;
                }
            }
            catch
            {
                // 挑不出来就用设备默认介质，ScaleToFit 仍能出图，只是可能带白边
            }
        }

        /// <summary>
        /// 把 target 解析成一个出图矩形（WCS）。handle / handles / extents 可混用，取并集。
        ///
        /// 两个刻意的处理：
        /// 1) 极端扁的包围盒（只有一条水平线时高度为 0）会让 h/w 退化成 0，
        ///    介质按比例挑不出来、ScaleToFit 也会算出离谱的缩放。按长边的 2% 补足最小边。
        /// 2) 留白默认 4%。裁白边逻辑会去掉多余的部分，但少了这层，线恰好压在纸边会被裁掉半边。
        /// </summary>
        private Extents2d? ResolveTargetWindow(Document doc, JObject target, out int count, out JObject error)
        {
            count = 0;
            error = null;

            double padding = target["padding"] != null ? target["padding"].Value<double>() : 0.04;
            if (padding < 0) padding = 0;
            if (padding > 0.5) padding = 0.5;

            bool hasBox = false;
            double minX = 0, minY = 0, maxX = 0, maxY = 0;

            var ext = target["extents"] as JObject;
            if (ext != null)
            {
                var min = ext["min"] as JArray;
                var max = ext["max"] as JArray;
                if (min == null || max == null || min.Count < 2 || max.Count < 2)
                {
                    error = ErrObj("INVALID_ARGS", "target.extents 需要 min 与 max，各含两个数",
                        "写法是 {\"extents\":{\"min\":[x,y],\"max\":[x,y]}}；不给 target 就是截当前视图。");
                    return null;
                }
                minX = Math.Min(min[0].Value<double>(), max[0].Value<double>());
                minY = Math.Min(min[1].Value<double>(), max[1].Value<double>());
                maxX = Math.Max(min[0].Value<double>(), max[0].Value<double>());
                maxY = Math.Max(min[1].Value<double>(), max[1].Value<double>());
                hasBox = true;
            }

            var handles = new System.Collections.Generic.List<string>();
            var one = (target["handle"] ?? "").ToString();
            if (one.Length > 0) handles.Add(one);
            var many = target["handles"] as JArray;
            if (many != null)
            {
                foreach (var hnd in many)
                {
                    var s = (hnd ?? "").ToString();
                    if (s.Length > 0 && !handles.Contains(s)) handles.Add(s);
                }
            }

            if (handles.Count > MaxCaptureTargets)
            {
                error = ErrObj("TOO_MANY_TARGETS",
                    "target 一次最多 " + MaxCaptureTargets + " 个 handle，给了 " + handles.Count + " 个",
                    "要截整片区域别逐个列 handle，直接给 target.extents 矩形范围。");
                return null;
            }

            if (handles.Count > 0)
            {
                using (var tr = doc.Database.TransactionManager.StartTransaction())
                {
                    foreach (var hnd in handles)
                    {
                        var id = Dxf.HandleToId(doc.Database, hnd);
                        if (id.IsNull)
                        {
                            error = ErrObj("HANDLE_NOT_FOUND", "handle 不存在：" + hnd,
                                "用 find_entities 或 query_entity 确认 handle；handle 只在当前图纸内有效，换图要重新查。");
                            return null;
                        }
                        var ent = tr.GetObject(id, OpenMode.ForRead, false) as Entity;
                        var ex = ent == null ? (Extents3d?)null : Dxf.ExtentsOf(ent);
                        if (!ex.HasValue) continue;   // 没有范围的实体（如空文字）跳过，不当作错误

                        if (!hasBox)
                        {
                            minX = ex.Value.MinPoint.X; minY = ex.Value.MinPoint.Y;
                            maxX = ex.Value.MaxPoint.X; maxY = ex.Value.MaxPoint.Y;
                            hasBox = true;
                        }
                        else
                        {
                            minX = Math.Min(minX, ex.Value.MinPoint.X);
                            minY = Math.Min(minY, ex.Value.MinPoint.Y);
                            maxX = Math.Max(maxX, ex.Value.MaxPoint.X);
                            maxY = Math.Max(maxY, ex.Value.MaxPoint.Y);
                        }
                        count++;
                    }
                    tr.Commit();
                }
            }

            if (!hasBox)
            {
                error = ErrObj("NO_TARGET_BOUNDS",
                    handles.Count > 0
                        ? "target 里的实体都没有有效包围盒（共 " + handles.Count + " 个）"
                        : "target 里没有可用范围",
                    handles.Count > 0
                        ? "空块、属性定义、纯 XDATA 这类对象没有几何范围。改用 target.extents 给矩形，或去掉 target 截当前视图。"
                        : "给 handle / handles / extents 之一；三者都不给时不要传 target。");
                return null;
            }

            // 退化边按长边 2% 补足，避免 h/w 变成 0 或极端值
            double w = maxX - minX, h = maxY - minY;
            double major = Math.Max(w, h);
            if (major < 1e-9)
            {
                error = ErrObj("EMPTY_TARGET", "目标范围尺寸为 0，无法出图",
                    "检查坐标是否全同一点或 min/max 传重了。");
                return null;
            }
            if (w < major * 0.02)
            {
                double c = (minX + maxX) / 2.0;
                minX = c - major * 0.01;
                maxX = c + major * 0.01;
            }
            if (h < major * 0.02)
            {
                double c = (minY + maxY) / 2.0;
                minY = c - major * 0.01;
                maxY = c + major * 0.01;
            }

            if (padding > 0)
            {
                double dx = (maxX - minX) * padding, dy = (maxY - minY) * padding;
                minX -= dx; maxX += dx; minY -= dy; maxY += dy;
            }

            return new Extents2d(minX, minY, maxX, maxY);
        }

        private JObject CaptureView(Document doc, JObject a)
        {
            int maxDim = a["max_size"] != null ? a["max_size"].Value<int>() : MaxImageDimension;
            maxDim = Math.Max(600, Math.Min(maxDim, 2400));

            var lm = LayoutManager.Current;
            var layoutId = lm.GetLayoutId(lm.CurrentLayout);
            if (layoutId.IsNull) return ErrObj("取不到当前布局，无法截图");

            // 截哪块：给了 target 就用目标包围盒，否则用当前视图。
            // 必须先算 window 再谈 ratio —— 介质挑选、纸张方向、裁边全依赖它。
            double viewW, viewH;
            var viewJson = new JObject();
            Extents2d window;
            string source = "current_view";
            int targetCount = 0;

            var target = a["target"] as JObject;
            if (target != null)
            {
                JObject perr;
                var tgt = ResolveTargetWindow(doc, target, out targetCount, out perr);
                if (!tgt.HasValue) return perr ?? ErrObj("NO_TARGET_BOUNDS", "target 解析失败");

                window = tgt.Value;
                viewW = Math.Abs(window.MaxPoint.X - window.MinPoint.X);
                viewH = Math.Abs(window.MaxPoint.Y - window.MinPoint.Y);

                source = targetCount > 0 ? "entities" : "extents";
                viewJson["source"] = source;
                viewJson["entities"] = targetCount;
                viewJson["min"] = new JArray(Math.Round(window.MinPoint.X, 3), Math.Round(window.MinPoint.Y, 3));
                viewJson["max"] = new JArray(Math.Round(window.MaxPoint.X, 3), Math.Round(window.MaxPoint.Y, 3));
            }
            else
            {
                // 当前视图的 DCS 窗口。必须显式取窗口，不能用 PlotType.Display：
                // 栅格设备 + Display 在没有任何窗口的情况下校验会直接抛 eInvalidInput。
                double cx = 0, cy = 0;
                viewW = 0; viewH = 0;
                try
                {
                    var view = doc.Editor.GetCurrentView();
                    viewW = Math.Abs(view.Width);
                    viewH = Math.Abs(view.Height);
                    cx = view.CenterPoint.X;
                    cy = view.CenterPoint.Y;

                    viewJson["source"] = "current_view";
                    viewJson["center"] = new JArray(Math.Round(cx, 3), Math.Round(cy, 3));
                    viewJson["height"] = Math.Round(viewH, 3);
                    viewJson["width"] = Math.Round(viewW, 3);
                }
                catch { }

                if (viewW < 1e-6 || viewH < 1e-6)
                    return ErrObj("当前视图尺寸无效（可能没有打开图纸或视图尚未初始化）");

                window = new Extents2d(cx - viewW / 2, cy - viewH / 2, cx + viewW / 2, cy + viewH / 2);
            }

            double ratio = viewH / viewW;
            if (viewW < 1e-6 || viewH < 1e-6 || ratio <= 0)
                return ErrObj("目标范围尺寸无效，无法出图");

            var output = Path.Combine(Path.GetTempPath(), "cadai_cap_" + Guid.NewGuid().ToString("N") + ".png");

            PlotSettings ps = null;
            object oldBgPlot = null;

            try
            {
                using (var tr = doc.Database.TransactionManager.StartTransaction())
                {
                    var layout = (Layout)tr.GetObject(layoutId, OpenMode.ForRead);
                    ps = new PlotSettings(layout.ModelType);
                    ps.CopyFrom(layout);          // 以布局为底，避免空设置导致栅格退化
                    tr.Commit();
                }

                var psv = PlotSettingsValidator.Current;
                psv.SetPlotConfigurationName(ps, CaptureDevice, null);
                psv.RefreshLists(ps);             // 换设备后必须刷新，否则介质列表还是上一个设备的

                // 栅格设备只接受 Pixels，设成毫米会直接 eInvalidInput
                psv.SetPlotPaperUnits(ps, PlotPaperUnit.Pixels);

                bool mediaLandscape;
                string mediaName;
                // 目标尺寸放大到 2 倍（上限 3200）：后面要按内容裁边，
                // 若刚好按 maxDim 出图，裁完往往只剩几百像素。多出来的像素不额外花 token。
                SelectRasterMedia(psv, ps, Math.Min(maxDim * 2, 3200), ratio, out mediaLandscape, out mediaName);

                // 顺序不能反：先写窗口，再切 Window 类型
                psv.SetPlotWindowArea(ps, window);
                psv.SetPlotType(ps, Autodesk.AutoCAD.DatabaseServices.PlotType.Window);
                psv.SetStdScaleType(ps, StdScaleType.ScaleToFit);
                psv.SetPlotCentered(ps, true);

                // 纸张方向与视图方向不一致时旋转 90°，否则 ScaleToFit 会留出大半张白边
                bool viewLandscape = viewW >= viewH;
                var rotation = mediaLandscape == viewLandscape
                    ? PlotRotation.Degrees000
                    : PlotRotation.Degrees090;
                psv.SetPlotRotation(ps, rotation);

                var info = new PlotInfo
                {
                    Layout = layoutId,
                    OverrideSettings = ps
                };
                new PlotInfoValidator { MediaMatchingPolicy = MatchingPolicy.MatchEnabled }.Validate(info);

                // 后台打印会让文件在 EndDocument 之后仍未写完
                oldBgPlot = AcApp.GetSystemVariable("BACKGROUNDPLOT");
                AcApp.SetSystemVariable("BACKGROUNDPLOT", 0);

                using (var engine = PlotFactory.CreatePublishEngine())
                {
                    engine.BeginPlot(null, null);
                    try
                    {
                        engine.BeginDocument(info, doc.Name, null, 1, true, output);
                        using (var page = new PlotPageInfo())
                        {
                            engine.BeginPage(page, info, true, null);
                            engine.BeginGenerateGraphics(null);
                            engine.EndGenerateGraphics(null);
                            engine.EndPage(null);
                        }
                        engine.EndDocument(null);
                    }
                    finally
                    {
                        engine.EndPlot(null);
                    }
                }

                if (!File.Exists(output))
                    return ErrObj("出图完成但没有生成 PNG。可能原因：当前视图为空，或设备 " + CaptureDevice + " 不可用。");

                var payload = BuildImagePayload(File.ReadAllBytes(output), maxDim, true);   // 裁掉打印白边

                var result = new JObject
                {
                    ["layout"] = lm.CurrentLayout,
                    ["device"] = CaptureDevice,
                    ["media"] = mediaName ?? "",
                    ["rotation_deg"] = rotation == PlotRotation.Degrees090 ? 90 : 0,
                    ["requested_pixels"] = new JArray(maxDim, Math.Max(200, (int)Math.Round(maxDim * ratio))),
                    ["window_source"] = source,
                    ["view"] = viewJson,
                    ["note"] = source == "current_view"
                        ? "这是当前视图的截图，已附在下一轮消息中。视图外的内容看不到，需要别的位置请先 zoom_to 或给 target。"
                        : "这是 target 指定范围的截图（用户当前视图未改动），已附在下一轮消息中。范围外看不到，换区域再截一次即可。"
                };
                foreach (var p in payload.Properties()) result[p.Name] = p.Value;
                return result;
            }
            catch (Exception ex)
            {
                return ErrObj("截图失败：" + ex.Message
                    + "（若提示设备不存在，请在 PLOTTERMANAGER 里确认「" + CaptureDevice + "」已部署）");
            }
            finally
            {
                if (ps != null) { try { ps.Dispose(); } catch { } }

                if (oldBgPlot != null)
                {
                    try { AcApp.SetSystemVariable("BACKGROUNDPLOT", oldBgPlot); } catch { }
                }

                try { if (File.Exists(output)) File.Delete(output); } catch { }
            }
        }
    }
}
