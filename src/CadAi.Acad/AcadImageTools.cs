using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Newtonsoft.Json.Linq;
using GdiImage = System.Drawing.Image;

namespace CadAi.Acad
{
    /// <summary>
    /// 光栅图像（IMAGE / IMAGEATTACH 插入的图片）识别工具。
    ///
    /// CAD 本身不做 OCR，也不把像素给外部。这里做两件事：
    ///   1. list_raster_images —— 列出图里的光栅对象及其源文件路径（纯元数据，便宜）
    ///   2. show_raster_image  —— 读取源文件像素，压到 1600px，回传给多模态模型
    ///
    /// 图片通过返回 JSON 里的 "_images" 字段交给 ChatSession，
    /// 由它抽出来作为一条 user 多模态消息补进对话，base64 不进入 tool 消息。
    /// </summary>
    internal sealed partial class AcadToolHost
    {
        /// <summary>长边上限。超过这个尺寸对识别没有增益，只会涨 token。</summary>
        private const int MaxImageDimension = 1600;

        /// <summary>源文件上限。扫描图 / 航拍 TIFF 常见 20~60MB，卡太小会直接不可用。</summary>
        private const long MaxImageFileBytes = 100L * 1024 * 1024;

        /// <summary>解码后的像素上限。超过这个量，GDI+ 解一张就要几百 MB 内存，容易把 CAD 拖死。</summary>
        private const long MaxSourcePixels = 40L * 1000 * 1000;

        /// <summary>PNG 编码后小于 900KB 就用 PNG（线条更锐），否则退回 JPEG。</summary>
        private const int PngPreferBytes = 900 * 1024;

        // ---------- 列出光栅图像 ----------

        private JObject ListRasterImages(Transaction tr, Document doc, JObject a)
        {
            var arr = new JArray();
            int total = 0;

            foreach (var ent in AllEntities(tr, doc))
            {
                var img = ent as RasterImage;
                if (img == null) continue;

                total++;
                if (arr.Count >= 50) continue;

                string src = null, active = null;
                bool embedded = false;

                try
                {
                    var def = tr.GetObject(img.ImageDefId, OpenMode.ForRead, false) as RasterImageDef;
                    if (def != null)
                    {
                        src = SafeString(() => def.SourceFileName);
                        active = SafeString(() => def.ActiveFileName);
                        embedded = def.IsEmbedded;
                    }
                }
                catch { }

                var path = !string.IsNullOrEmpty(active) ? active : src;
                var ex = Dxf.ExtentsOf(img);

                var o = new JObject
                {
                    ["handle"] = img.Handle.ToString(),
                    ["name"] = SafeString(() => img.Name),
                    ["path"] = path ?? "",
                    ["source_path"] = src ?? "",
                    ["embedded"] = embedded,
                    ["file_exists"] = !string.IsNullOrEmpty(path) && File.Exists(path),
                    ["pixel_size"] = new JArray(Math.Round(img.ImageWidth), Math.Round(img.ImageHeight)),
                    ["rotation_deg"] = Math.Round(img.Rotation * 180.0 / Math.PI, 3),
                    ["scale_x"] = Math.Round(img.Scale.X, 6),
                    ["scale_y"] = Math.Round(img.Scale.Y, 6),
                    ["width_units"] = Math.Round(img.Width, 3),
                    ["height_units"] = Math.Round(img.Height, 3),
                    ["position"] = Pt(img.Position),
                    ["clipped"] = img.IsClipped,
                    ["transparent"] = img.ImageTransparency
                };
                if (ex.HasValue) o["extents"] = ExtentsJson(ex);

                arr.Add(o);
            }

            return new JObject
            {
                ["total"] = total,
                ["returned"] = arr.Count,
                ["truncated"] = total > arr.Count,
                ["images"] = arr,
                ["note"] = total == 0
                    ? "当前图纸没有光栅图像。"
                    : "这是元数据，看不到图片内容。要识别图像，用 show_raster_image 传 handle。"
            };
        }

        // ---------- 读取单张图片 ----------

        private JObject ShowRasterImage(Transaction tr, Document doc, JObject a)
        {
            var handle = (a["handle"] ?? "").ToString().Trim();
            if (handle.Length == 0) return ErrObj("handle 不能为空，先用 list_raster_images 查到 handle");

            var id = Dxf.HandleToId(doc.Database, handle);
            if (id.IsNull) return ErrObj("handle 不存在：" + handle);

            var img = tr.GetObject(id, OpenMode.ForRead, false) as RasterImage;
            if (img == null) return ErrObj("该 handle 不是光栅图像：" + handle);

            string path = null;
            bool embedded = false;

            try
            {
                var def = tr.GetObject(img.ImageDefId, OpenMode.ForRead, false) as RasterImageDef;
                if (def != null)
                {
                    path = SafeString(() => def.ActiveFileName);
                    if (string.IsNullOrEmpty(path)) path = SafeString(() => def.SourceFileName);
                    embedded = def.IsEmbedded;
                }
            }
            catch { }

            if (string.IsNullOrEmpty(path)) path = SafeString(() => img.Path);

            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                return ErrObj("找不到图片源文件（embedded=" + embedded + "，path=" + (path ?? "") + "）。"
                    + "嵌入型或路径丢失的图片，托管 API 取不到原始像素；请改用 capture_view 截取当前视图。");
            }

            var fi = new FileInfo(path);
            if (fi.Length > MaxImageFileBytes)
            {
                return ErrObj("图片文件 " + Math.Round(fi.Length / 1048576.0, 1) + " MB，超过 "
                    + (MaxImageFileBytes / 1048576) + " MB 上限，请先压缩或裁剪。");
            }

            try
            {
                // 用流解码，不把整份文件读成 byte[]（几十 MB 的文件会白占一倍内存）
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    var payload = BuildImagePayload(fs, MaxImageDimension);

                    var result = new JObject
                    {
                        ["handle"] = handle,
                        ["path"] = path,
                        ["file_size"] = fi.Length,
                        ["note"] = "图片已附在下一轮消息中，可以直接读取其中的文字、图形和颜色。"
                    };
                    foreach (var p in payload.Properties()) result[p.Name] = p.Value;
                    return result;
                }
            }
            catch (Exception ex)
            {
                return ErrObj("解码图片失败：" + ex.Message);
            }
        }

        // ---------- 通用：字节 → 压缩后的 data URL ----------

        /// <summary>
        /// 把任意图片字节解码、等比缩放到长边 maxDim，再编码成 PNG（小图）或 JPEG（大图）。
        /// 返回的 JObject 里带 "_images"，ChatSession 会自动抽出。
        /// </summary>
        private static JObject BuildImagePayload(byte[] raw, int maxDim, bool cropBorders = false)
        {
            using (var ms = new MemoryStream(raw))
                return BuildImagePayload(ms, maxDim, cropBorders);
        }

        private static JObject BuildImagePayload(Stream stream, int maxDim, bool cropBorders = false)
        {
            int srcW, srcH, outW, outH;
            byte[] bytes;
            string format;
            bool didCrop = false;

            using (var src = GdiImage.FromStream(stream))
            {
                srcW = src.Width;
                srcH = src.Height;

                if ((long)srcW * srcH > MaxSourcePixels)
                    throw new Exception("源图 " + srcW + "×" + srcH + " 像素，超过 "
                        + (MaxSourcePixels / 1000000) + " 百万像素上限，请先裁剪或降低分辨率。");

                // 先在原始分辨率上裁白边，再缩放：顺序反过来会先丢掉细节，
                // 裁完只剩几百像素，等于白缩一次。
                Bitmap cropped = null;
                GdiImage basis = src;
                if (cropBorders)
                {
                    cropped = CropWhiteBorder(src);
                    if (cropped != null) { basis = cropped; didCrop = true; }
                }

                try
                {
                    double scale = Math.Min(1.0, maxDim / (double)Math.Max(basis.Width, basis.Height));
                    outW = Math.Max(1, (int)Math.Round(basis.Width * scale));
                    outH = Math.Max(1, (int)Math.Round(basis.Height * scale));

                    using (var bmp = new Bitmap(outW, outH, PixelFormat.Format24bppRgb))
                    {
                        using (var g = Graphics.FromImage(bmp))
                        {
                            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                            g.DrawImage(basis, 0, 0, outW, outH);
                        }

                        var png = Encode(bmp, ImageFormat.Png, 0);
                        if (png.Length <= PngPreferBytes)
                        {
                            bytes = png;
                            format = "png";
                        }
                        else
                        {
                            bytes = Encode(bmp, ImageFormat.Jpeg, 88);
                            format = "jpeg";
                        }
                    }
                }
                finally
                {
                    if (cropped != null) cropped.Dispose();
                }
            }

            return new JObject
            {
                ["original_pixels"] = new JArray(srcW, srcH),
                ["sent_pixels"] = new JArray(outW, outH),
                ["cropped"] = didCrop,
                ["format"] = format,
                ["bytes"] = bytes.Length,
                ["_images"] = new JArray("data:image/" + format + ";base64," + Convert.ToBase64String(bytes))
            };
        }

        // ---------- 编码辅助 ----------

        /// <summary>
        /// 裁掉四周的纯白边。虚拟打印时纸张比例和视图比例很难完全一致，
        /// ScaleToFit 会留下一大片空白，既浪费 token 又降低有效分辨率。
        /// 找不到内容、或内容本来就贴边时返回 null，调用方继续用原图。
        /// </summary>
        private static Bitmap CropWhiteBorder(GdiImage src)
        {
            // LockBits 只在 Bitmap 上；JPEG/PNG 解码出来就是 Bitmap，其他格式先转一份
            var bmp = src as Bitmap;
            if (bmp == null)
            {
                using (var copy = new Bitmap(src))
                    return CropWhiteBorder(copy);
            }

            int w = bmp.Width, h = bmp.Height;
            var rect = new Rectangle(0, 0, w, h);

            var data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            byte[] buf;
            int stride;
            try
            {
                stride = data.Stride;
                buf = new byte[stride * h];
                System.Runtime.InteropServices.Marshal.Copy(data.Scan0, buf, 0, buf.Length);
            }
            finally
            {
                bmp.UnlockBits(data);
            }

            int minX = w, minY = h, maxX = -1, maxY = -1;

            // PNG.pc3 的输出在页面最外圈会有一条细边框线，如果从 (0,0) 开始扫，
            // 这条线会被当成内容，导致永远不裁。往里让 1%（至少 6px）。
            int inset = Math.Max(6, (int)(Math.Min(w, h) * 0.01));
            int x0 = inset, x1 = w - inset - 1, y0 = inset, y1 = h - inset - 1;
            if (x1 <= x0 || y1 <= y0) return null;

            for (int y = y0; y <= y1; y++)
            {
                int row = y * stride;
                for (int x = x0; x <= x1; x++)
                {
                    int i = row + x * 3;
                    // BGR；三通道都接近 255 才算白底
                    if (buf[i] < 245 || buf[i + 1] < 245 || buf[i + 2] < 245)
                    {
                        if (x < minX) minX = x;
                        if (x > maxX) maxX = x;
                        if (y < minY) minY = y;
                        if (y > maxY) maxY = y;
                    }
                }
            }

            if (maxX < 0 || maxY < 0) return null;          // 全白，没内容

            int padX = Math.Max(6, (int)((maxX - minX) * 0.02));
            int padY = Math.Max(6, (int)((maxY - minY) * 0.02));

            int l = Math.Max(0, minX - padX);
            int t = Math.Max(0, minY - padY);
            int r = Math.Min(w - 1, maxX + padX);
            int b = Math.Min(h - 1, maxY + padY);

            int cw = r - l + 1;
            int ch = b - t + 1;

            // 已经贴边，或裁完太小（可能只抓到一个噪点），都不裁
            if (cw >= w - 4 && ch >= h - 4) return null;
            if (cw < 40 || ch < 40) return null;

            var dst = new Bitmap(cw, ch, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(dst))
            {
                g.DrawImage(src, new Rectangle(0, 0, cw, ch), new Rectangle(l, t, cw, ch), GraphicsUnit.Pixel);
            }
            return dst;
        }

        private static byte[] Encode(GdiImage img, ImageFormat format, long quality)
        {
            using (var ms = new MemoryStream())
            {
                if (quality > 0)
                {
                    var codec = GetEncoder(format);
                    if (codec != null)
                    {
                        using (var p = new EncoderParameters(1))
                        {
                            p.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
                            img.Save(ms, codec, p);
                        }
                    }
                    else
                    {
                        img.Save(ms, format);
                    }
                }
                else
                {
                    img.Save(ms, format);
                }
                return ms.ToArray();
            }
        }

        private static ImageCodecInfo GetEncoder(ImageFormat format)
        {
            foreach (var codec in ImageCodecInfo.GetImageEncoders())
            {
                if (codec.FormatID == format.Guid) return codec;
            }
            return null;
        }
    }
}
