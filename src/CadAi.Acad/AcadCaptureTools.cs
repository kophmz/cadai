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
    /// 注意：视图范围决定内容。想截指定区域，先 zoom_to 再调用。
    /// 出图在事务外执行（RenderView 走 Execute 的 pre-transaction 分支），
    /// 避免 1~3 秒的出图过程一直占着数据库事务。
    /// </summary>
    internal sealed partial class AcadToolHost
    {
        private const string CaptureDevice = "PublishToWeb PNG.pc3";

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

        private JObject CaptureView(Document doc, JObject a)
        {
            int maxDim = a["max_size"] != null ? a["max_size"].Value<int>() : MaxImageDimension;
            maxDim = Math.Max(600, Math.Min(maxDim, 2400));

            var lm = LayoutManager.Current;
            var layoutId = lm.GetLayoutId(lm.CurrentLayout);
            if (layoutId.IsNull) return ErrObj("取不到当前布局，无法截图");

            // 当前视图的 DCS 窗口。必须显式取窗口，不能用 PlotType.Display：
            // 栅格设备 + Display 在没有任何窗口的情况下校验会直接抛 eInvalidInput。
            double viewW = 0, viewH = 0;
            double cx = 0, cy = 0;
            var viewJson = new JObject();
            try
            {
                var view = doc.Editor.GetCurrentView();
                viewW = Math.Abs(view.Width);
                viewH = Math.Abs(view.Height);
                cx = view.CenterPoint.X;
                cy = view.CenterPoint.Y;

                viewJson["center"] = new JArray(Math.Round(cx, 3), Math.Round(cy, 3));
                viewJson["height"] = Math.Round(viewH, 3);
                viewJson["width"] = Math.Round(viewW, 3);
            }
            catch { }

            if (viewW < 1e-6 || viewH < 1e-6)
                return ErrObj("当前视图尺寸无效（可能没有打开图纸或视图尚未初始化）");

            var window = new Extents2d(cx - viewW / 2, cy - viewH / 2, cx + viewW / 2, cy + viewH / 2);
            double ratio = viewH / viewW;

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
                    ["view"] = viewJson,
                    ["note"] = "这是当前视图的截图，已附在下一轮消息中。视图外的内容看不到，需要别的位置请先 zoom_to。"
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
