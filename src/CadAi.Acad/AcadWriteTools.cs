using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CadAi.Acad
{
    /// <summary>
    /// 写入类工具：变换、绘制、删除、撤销、缩放。
    /// 每个工具只做一个动作，全部包在一个 Transaction 里批量提交。
    /// </summary>
    internal sealed partial class AcadToolHost
    {
        // ---------- 变换 ----------

        private JObject Transform(Transaction tr, Document doc, JObject a)
        {
            var handlesArr = a["handles"] as JArray;
            if (handlesArr == null || handlesArr.Count == 0)
                return ErrObj("ARGS_REQUIRED", "handles 不能为空",
                    "从 find_entities / get_selected_entities 取 handle 数组；批量删除建议走 apply_ops 一次提交。");

            var op = (a["op"] ?? "").ToString().Trim().ToLowerInvariant();
            var db = doc.Database;

            // ---------- 第一层预检：参数 ----------
            // 参数错了每一项都会失败，所以只报一条，不在下面刷出 N 条同样的错。
            string paramError = null;
            try
            {
                switch (op)
                {
                    case "move":
                    case "copy":
                        PointArg(a, "base_point");
                        PointArg(a, "target_point");
                        break;
                    case "rotate":
                        PointArg(a, "base_point");
                        if (a["angle_deg"] == null) throw new Exception("rotate 需要 angle_deg");
                        break;
                    case "scale":
                        PointArg(a, "base_point");
                        if (a["scale_factor"] == null) throw new Exception("scale 需要 scale_factor");
                        if (a["scale_factor"].Value<double>() <= 0) throw new Exception("scale_factor 必须大于 0");
                        break;
                    case "set_layer":
                        if ((a["layer"] ?? "").ToString().Trim().Length == 0) throw new Exception("缺少 layer 参数");
                        break;
                    case "set_color":
                    {
                        int ci = a["color"] != null ? a["color"].Value<int>() : 256;
                        if (ci < 0 || ci > 256) throw new Exception("color 需在 0-256 之间");
                        break;
                    }
                    case "set_linetype":
                    {
                        var ltRaw = (a["linetype"] ?? "").ToString().Trim();
                        if (ltRaw.Length == 0)
                            throw new Exception("缺少 linetype 参数（如 虚线 / 点划线 / DASHED / ByLayer）");
                        string ltName, ltErr;
                        if (!TryResolveLinetype(tr, db, ltRaw, out ltName, out ltErr)) throw new Exception(ltErr);
                        if (a["linetype_scale"] != null && a["linetype_scale"].Type != JTokenType.Null
                            && a["linetype_scale"].Value<double>() <= 0)
                            throw new Exception("linetype_scale 必须大于 0");
                        break;
                    }
                    case "mirror":
                    {
                        // 两种给法：mirror_line 直接给轴线；或 axis + base_point 走正交轴
                        var ml = a["mirror_line"] as JArray;
                        if (ml != null)
                        {
                            if (ml.Count < 2) throw new Exception("mirror_line 需要两个点 [p1, p2]");
                            var p1 = Pt(ml[0]);
                            var p2 = Pt(ml[1]);
                            if (p1.DistanceTo(p2) < 1e-9) throw new Exception("mirror_line 两个点重合，定不出轴线");
                        }
                        else
                        {
                            PointArg(a, "base_point");
                            var ax = (a["axis"] ?? "y").ToString().Trim().ToLowerInvariant();
                            if (ax != "x" && ax != "y") throw new Exception("axis 只能是 x 或 y（不过 base_point 的水平/竖直轴）");
                        }
                        break;
                    }
                    case "offset":
                    {
                        if (a["distance"] == null) throw new Exception("offset 需要 distance（图纸单位，正负决定往哪一侧）");
                        if (Math.Abs(a["distance"].Value<double>()) < 1e-9) throw new Exception("distance 不能为 0");
                        break;
                    }
                    default:
                        throw new Exception("不支持的 op：" + op
                            + "（可用：move / copy / rotate / scale / mirror / offset / set_layer / set_color / set_linetype）");
                }
            }
            catch (Exception ex) { paramError = ex.Message; }

            if (paramError != null)
                return ErrObj("INVALID_ARGS", paramError,
                    "参数问题换多少个 handle 都一样会失败，先把参数改对再重试。");

            // ---------- 第二层预检：目标 ----------
            // 这些检查彼此正交（一个 handle 的问题不影响另一个），所以一次报全，
            // 不要让调用方「改一个、提交一次、再报下一个」。
            // 去重：同一个 handle 传两次会让这个目标被移动/复制两次
            // （测试实测过：move 一次本该 y=50，重复传变成了 y=100，返回还说 succeeded=2）。
            int dupRemoved;
            var handleList = BatchWrite.DedupeHandles(handlesArr.Select(t => t.ToString()), out dupRemoved);

            var items = BatchWrite.PrecheckHandles(tr, db, handleList);

            if (BatchWrite.AnyFailed(items))
            {
                BatchWrite.MarkRestSkipped(items, "未执行：同批有其他目标预检未通过，整批不做");
                return BatchWrite.Result(op, items, true,
                    "预检没通过，图纸没有任何改动。按 items 里 status=failed 的 error 修正后重试。");
            }

            // ---------- 执行 ----------
            // 不再逐条吞异常：任何一项失败都往外抛，由外层事务 Abort 整批。
            // 半改的状态比不改更难收拾，而 apply_ops 已经是这么做的，语义要一致。
            var newHandles = new JArray();
            BlockTableRecord cs = null;
            bool mirrorCopy = op == "mirror" && a["copy"] != null && a["copy"].Value<bool>();
            if (op == "copy" || op == "offset" || mirrorCopy)
                cs = (BlockTableRecord)tr.GetObject(db.CurrentSpaceId, OpenMode.ForWrite);

            for (int i = 0; i < handleList.Count; i++)
            {
                var h = handleList[i];
                try
                {
                    var id = Dxf.HandleToId(db, h);
                    var ent = tr.GetObject(id, OpenMode.ForRead, false) as Entity;
                    if (ent == null) throw new Exception("取不到实体");

                    // 预检阶段已经以只读打开过它，同一事务里再 GetObject(ForWrite) 拿到的
                    // 还是只读副本（不会自动升级），直接改会触发 AutoCAD 原生断言
                    // dbobji.cpp eNotOpenForWrite、把 CAD 崩掉。显式升级。
                    if (!ent.IsWriteEnabled) ent.UpgradeOpen();

                    switch (op)
                    {
                        case "move":
                        {
                            var b = PointArg(a, "base_point");
                            var t = PointArg(a, "target_point");
                            ent.TransformBy(Matrix3d.Displacement(t - b));
                            break;
                        }
                        case "copy":
                        {
                            var b = PointArg(a, "base_point");
                            var t = PointArg(a, "target_point");
                            var clone = ent.Clone() as Entity;
                            if (clone == null) throw new Exception("克隆失败");
                            clone.TransformBy(Matrix3d.Displacement(t - b));

                            cs.AppendEntity(clone);
                            tr.AddNewlyCreatedDBObject(clone, true);
                            newHandles.Add(clone.Handle.ToString());
                            break;
                        }
                        case "rotate":
                        {
                            var c = PointArg(a, "base_point");
                            double deg = a["angle_deg"] != null ? a["angle_deg"].Value<double>() : 0;
                            ent.TransformBy(Matrix3d.Rotation(deg * Math.PI / 180.0, Vector3d.ZAxis, c));
                            break;
                        }
                        case "scale":
                        {
                            var c = PointArg(a, "base_point");
                            double f = a["scale_factor"] != null ? a["scale_factor"].Value<double>() : 1;
                            if (f <= 0) throw new Exception("scale_factor 必须大于 0");
                            ent.TransformBy(Matrix3d.Scaling(f, c));
                            break;
                        }
                        case "set_layer":
                        {
                            var layer = (a["layer"] ?? "").ToString().Trim();
                            if (layer.Length == 0) throw new Exception("缺少 layer 参数");
                            EnsureLayer(tr, db, layer);
                            ent.Layer = layer;
                            break;
                        }
                        case "set_color":
                        {
                            int ci = a["color"] != null ? a["color"].Value<int>() : 256;
                            if (ci < 0 || ci > 256) throw new Exception("color 需在 0-256 之间");
                            ent.ColorIndex = ci;
                            break;
                        }
                        case "set_linetype":
                        {
                            var ltRaw = (a["linetype"] ?? "").ToString().Trim();
                            if (ltRaw.Length == 0) throw new Exception("缺少 linetype 参数（如 虚线 / 点划线 / DASHED / ByLayer）");

                            string ltName, ltErr;
                            if (!TryResolveLinetype(tr, db, ltRaw, out ltName, out ltErr))
                                throw new Exception(ltErr);
                            ent.Linetype = ltName;

                            if (a["linetype_scale"] != null && a["linetype_scale"].Type != JTokenType.Null)
                            {
                                double sc = a["linetype_scale"].Value<double>();
                                if (sc <= 0) throw new Exception("linetype_scale 必须大于 0");
                                ent.LinetypeScale = sc;
                            }
                            break;
                        }
                        case "mirror":
                        {
                            Matrix3d m;
                            var ml = a["mirror_line"] as JArray;
                            if (ml != null)
                            {
                                m = Matrix3d.Mirroring(new Line3d(Pt(ml[0]), Pt(ml[1])));
                            }
                            else
                            {
                                var c0 = PointArg(a, "base_point");
                                var ax = (a["axis"] ?? "y").ToString().Trim().ToLowerInvariant();
                                // axis=x 绕水平轴镜像；axis=y 绕竖直线镜像
                                var dir = ax == "x" ? Vector3d.XAxis : Vector3d.YAxis;
                                m = Matrix3d.Mirroring(new Line3d(c0, c0 + dir));
                            }

                            if (mirrorCopy)
                            {
                                var clone = ent.Clone() as Entity;
                                if (clone == null) throw new Exception("克隆失败");
                                clone.TransformBy(m);
                                cs.AppendEntity(clone);
                                tr.AddNewlyCreatedDBObject(clone, true);
                                newHandles.Add(clone.Handle.ToString());
                            }
                            else
                            {
                                // 走 Matrix3d.Mirroring，不用负 scale —— 负 scale 被 :81 的校验拦死，
                                // 而且那样做文字会真的翻转成镜像字。
                                ent.TransformBy(m);
                            }
                            break;
                        }
                        case "offset":
                        {
                            var curve = ent as Curve;
                            if (curve == null)
                                throw new Exception("不是曲线（LINE/ARC/CIRCLE/POLYLINE/SPLINE/ELLIPSE 才能偏移）");

                            double dist = a["distance"].Value<double>();
                            DBObjectCollection outs;
                            try { outs = curve.GetOffsetCurves(dist); }
                            catch (Exception ex) { throw new Exception("偏移失败：" + ex.Message); }

                            if (outs == null || outs.Count == 0)
                                throw new Exception("这个距离偏移不出结果（试小一点，或换正负改方向）");

                            int made = 0;
                            foreach (DBObject o in outs)
                            {
                                var oe = o as Entity;
                                if (oe == null) { try { o.Dispose(); } catch { } continue; }
                                cs.AppendEntity(oe);
                                tr.AddNewlyCreatedDBObject(oe, true);
                                newHandles.Add(oe.Handle.ToString());
                                made++;
                            }
                            if (made == 0) throw new Exception("偏移没有产生有效曲线");
                            break;
                        }
                        default:
                            throw new Exception("不支持的 op：" + op);
                    }
                }
                catch (Exception ex)
                {
                    // 整批由外层事务回滚；这里补上"第几项"，否则调用方只知道有个异常、不知道是谁
                    throw new Exception("第 " + (i + 1) + " 个目标（handle " + h + "）执行失败：" + ex.Message
                        + "。整批已回滚，图纸没有任何改动。", ex);
                }
            }

            var result = BatchWrite.Result(op, items, false, "已完成 " + items.Count + " 个对象的 " + op + "。");
            result["succeeded"] = items.Count;   // 向后兼容：外部脚本还在读这个字段
            result["failed"] = 0;
            if (dupRemoved > 0)
            {
                result["duplicates_removed"] = dupRemoved;
                result["note"] = (result["note"] ?? "").ToString()
                    + "（句柄有 " + dupRemoved + " 个重复，已按一个处理，所以只做了 " + items.Count + " 次）";
            }
            if (newHandles.Count > 0) result["new_handles"] = newHandles;
            return result;
        }

        // ---------- 绘制 ----------

        private JObject Draw(Transaction tr, Document doc, JObject a)
        {
            var db = doc.Database;
            var ms = (BlockTableRecord)tr.GetObject(db.CurrentSpaceId, OpenMode.ForWrite);

            var layer = (a["layer"] ?? "0").ToString().Trim();
            if (layer.Length == 0) layer = "0";
            EnsureLayer(tr, db, layer);

            // 工具级默认线型；单个实体给 linetype 时以实体为准。空 = 不动（实体默认 ByLayer）
            var defaultLinetype = (a["linetype"] ?? "").ToString().Trim();

            var specs = a["entities"] as JArray;
            if (specs == null || specs.Count == 0) return ErrObj("entities 不能为空");

            var created = new JArray();
            var notes = new JArray();

            // 先把每个 spec 都 Build 出来，但不入库；全成功再一次性入库。
            // 这样「画到第 5 个才发现第 3 个定义有问题」不会留下半批实体。
            var built = new List<Entity>();
            var items = new List<BatchWrite.Item>();

            for (int i = 0; i < specs.Count; i++)
            {
                var spec = specs[i];
                try
                {
                    var s = spec as JObject;
                    if (s == null) throw new Exception("实体定义不是对象");

                    var kind = (s["kind"] ?? "").ToString().ToLowerInvariant();
                    Entity ent = Build(kind, s, db, tr);
                    if (ent == null) throw new Exception("未知 kind：" + kind);

                    ent.Layer = layer;
                    if (s["color"] != null) ent.ColorIndex = s["color"].Value<int>();

                    var ltRaw = s["linetype"] != null
                        ? (s["linetype"] ?? "").ToString().Trim()
                        : defaultLinetype;
                    if (ltRaw.Length > 0)
                    {
                        ApplyLinetype(tr, db, ent, ltRaw, s["linetype_scale"], notes);
                    }
                    else if (s["linetype_scale"] != null)
                    {
                        double sc = s["linetype_scale"].Value<double>();
                        if (sc <= 0) throw new Exception("linetype_scale 必须大于 0");
                        ent.LinetypeScale = sc;
                    }

                    built.Add(ent);
                    items.Add(BatchWrite.Item.Ok("#" + (i + 1) + " " + kind));
                }
                catch (Exception ex)
                {
                    items.Add(BatchWrite.Item.Fail("#" + (i + 1), ex.Message));
                }
            }

            if (BatchWrite.AnyFailed(items))
            {
                foreach (var e in built) { try { e.Dispose(); } catch { } }
                BatchWrite.MarkRestSkipped(items, "未执行：同批有其他实体定义不合法，整批不画");
                var bad = BatchWrite.Result("draw_entities", items, true,
                    "有实体定义不合法，一个都没画（游离对象已释放）。按 items 里 status=failed 的 error 修正后重试。");
                bad["created"] = 0;
                return bad;
            }

            foreach (var ent in built)
            {
                ms.AppendEntity(ent);
                tr.AddNewlyCreatedDBObject(ent, true);
                created.Add(ent.Handle.ToString());
            }

            var res = BatchWrite.Result("draw_entities", items, false, "已绘制 " + built.Count + " 个实体。");
            res["created"] = built.Count;   // 向后兼容
            res["failed"] = 0;
            res["handles"] = created;
            if (notes.Count > 0) res["notes"] = notes;
            return res;
        }

        private Entity Build(string kind, JObject s, Database db, Transaction tr)
        {
            switch (kind)
            {
                case "line":
                {
                    var pts = Points(s);
                    if (pts.Count < 2) throw new Exception("line 需要两个点");
                    return new Line(pts[0], pts[1]);
                }
                case "polyline":
                {
                    var pts = Points(s);
                    if (pts.Count < 2) throw new Exception("polyline 至少需要两个点");
                    // 凸度 = tan(包角/4)：正逆时针鼓出，0 为直段。第 i 个凸度作用于 i -> i+1 段，
                    // 闭合时最后一个作用于末点 -> 首点。
                    var bulges = s["bulges"] as JArray;
                    var pl = new Polyline();
                    for (int i = 0; i < pts.Count; i++)
                    {
                        double b = 0;
                        if (bulges != null && i < bulges.Count && bulges[i].Type != JTokenType.Null)
                        {
                            b = bulges[i].Value<double>();
                            if (Math.Abs(b) > 1e6) throw new Exception("第 " + i + " 个凸度过大：" + b);
                        }
                        pl.AddVertexAt(i, new Point2d(pts[i].X, pts[i].Y), b, 0, 0);
                    }
                    if (s["closed"] != null) pl.Closed = s["closed"].Value<bool>();
                    return pl;
                }
                case "circle":
                {
                    var c = FirstPoint(s);
                    double r = s["radius"] != null ? s["radius"].Value<double>() : 1.0;
                    if (r <= 0) throw new Exception("radius 必须大于 0");
                    return new Circle(c, Vector3d.ZAxis, r);
                }
                case "arc":
                {
                    var c = FirstPoint(s);
                    double r = s["radius"] != null ? s["radius"].Value<double>() : 1.0;
                    if (r <= 0) throw new Exception("radius 必须大于 0");
                    double a1 = (s["start_angle_deg"] != null ? s["start_angle_deg"].Value<double>() : 0) * Math.PI / 180.0;
                    double a2 = (s["end_angle_deg"] != null ? s["end_angle_deg"].Value<double>() : 180) * Math.PI / 180.0;
                    return new Arc(c, r, a1, a2);
                }
                case "text":
                {
                    double h = s["height"] != null ? s["height"].Value<double>() : 0;
                    if (h <= 0) h = SafeTextSize(db);
                    var t = new DBText
                    {
                        TextString = (s["text"] ?? "").ToString(),
                        Height = h,
                        Position = TextPoint(s),
                        Rotation = (s["rotation_deg"] != null ? s["rotation_deg"].Value<double>() : 0) * Math.PI / 180.0
                    };
                    return t;
                }
                case "mtext":
                {
                    double h = s["height"] != null ? s["height"].Value<double>() : 0;
                    if (h <= 0) h = SafeTextSize(db);
                    return new MText
                    {
                        Contents = (s["text"] ?? "").ToString(),
                        TextHeight = h,
                        Location = TextPoint(s),
                        Rotation = (s["rotation_deg"] != null ? s["rotation_deg"].Value<double>() : 0) * Math.PI / 180.0
                    };
                }
                case "point":
                {
                    var pts = Points(s);
                    if (pts.Count < 1) throw new Exception("point 缺少坐标");
                    return new DBPoint(pts[0]);
                }
                case "ellipse":
                {
                    var c = FirstPoint(s);
                    double maj = s["major_radius"] != null ? s["major_radius"].Value<double>() : 0;
                    double min = s["minor_radius"] != null ? s["minor_radius"].Value<double>() : 0;
                    if (maj <= 0) throw new Exception("ellipse 需要 major_radius 且大于 0");
                    if (min <= 0) throw new Exception("ellipse 需要 minor_radius 且大于 0");
                    if (min > maj) throw new Exception("minor_radius(" + min + ") 不能大于 major_radius(" + maj + ")，长短轴反了");
                    double rot = (s["rotation_deg"] != null ? s["rotation_deg"].Value<double>() : 0) * Math.PI / 180.0;
                    // 长轴是带长度的向量（长度 = 长半轴），不是单位方向
                    var axis = new Vector3d(Math.Cos(rot) * maj, Math.Sin(rot) * maj, 0);
                    // 6 参版本：0 ~ 2π 才是完整椭圆，少了角度参数画不出
                    return new Ellipse(c, Vector3d.ZAxis, axis, min / maj, 0, 2 * Math.PI);
                }
                case "spline":
                {
                    var pts = Points(s);
                    if (pts.Count < 2) throw new Exception("spline 至少需要两个拟合点");
                    var col = new Point3dCollection();
                    foreach (var p in pts) col.Add(p);
                    double tol = s["fit_tolerance"] != null ? s["fit_tolerance"].Value<double>() : 0;
                    if (tol < 0) throw new Exception("fit_tolerance 不能为负");
                    // order=3 即三次样条；拟合点版本（不是控制点版本），曲线过每一点。
                    // Curve.Closed 只读，闭合只能靠 isPeriodic 构造参数。
                    bool closedSp = s["closed"] != null && s["closed"].Value<bool>();
                    if (closedSp) return new Spline(col, true, KnotParameterizationEnum.Chord, 3, tol);
                    return new Spline(col, 3, tol);
                }
                case "hatch":
                {
                    var pts = Points(s);
                    if (pts.Count < 3) throw new Exception("hatch 边界至少需要 3 个点");
                    var pattern = (s["pattern"] ?? "SOLID").ToString().Trim().ToUpperInvariant();
                    if (pattern.Length == 0) pattern = "SOLID";

                    var loop = new Point2dCollection();
                    foreach (var p in pts) loop.Add(new Point2d(p.X, p.Y));

                    var h = new Hatch();
                    h.SetDatabaseDefaults(db);
                    try { h.SetHatchPattern(HatchPatternType.PreDefined, pattern); }
                    catch (Exception)
                    {
                        throw new Exception("填充图案不存在：" + pattern
                            + "（用 SOLID 实心，或 acad.pat 里的名字如 ANSI31 / ANSI37 / LINE / NET）");
                    }
                    double ps = s["pattern_scale"] != null ? s["pattern_scale"].Value<double>() : 0;
                    if (ps > 0) h.PatternScale = ps;
                    double pa = s["pattern_angle_deg"] != null ? s["pattern_angle_deg"].Value<double>() : 0;
                    if (pa != 0) h.PatternAngle = pa * Math.PI / 180.0;

                    // 三参版本必须带凸度集合（与顶点一一对应），传空集合会按段数越界
                    var bulgesOut = new DoubleCollection();
                    for (int i = 0; i < pts.Count; i++) bulgesOut.Add(0);
                    h.AppendLoop(HatchLoopTypes.External, loop, bulgesOut);
                    // 不 Evaluate 的填充只存边界、不显示，是最常见的"画了但看不见"
                    h.EvaluateHatch(true);
                    return h;
                }
                case "block":
                case "insert":
                {
                    var name = (s["block"] ?? "").ToString().Trim();
                    if (name.Length == 0) throw new Exception("block 需要一个块名");

                    var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                    if (!bt.Has(name)) throw new Exception("块定义不存在：" + name + "（现有：" + BlockNames(bt, tr) + "）");
                    var btr = (BlockTableRecord)tr.GetObject(bt[name], OpenMode.ForRead);
                    if (btr.IsLayout) throw new Exception("不能插入布局块：" + name);

                    var br = new BlockReference(FirstPoint(s), btr.ObjectId);
                    if (s["scale_xyz"] != null)
                    {
                        var arr = s["scale_xyz"] as JArray;
                        if (arr == null || arr.Count < 2) throw new Exception("scale_xyz 需要 [x, y] 或 [x, y, z]");
                        double sx = arr[0].Value<double>();
                        double sy = arr[1].Value<double>();
                        double sz = arr.Count > 2 ? arr[2].Value<double>() : sx;
                        if (sx <= 0 || sy <= 0 || sz <= 0) throw new Exception("scale_xyz 各分量必须大于 0");
                        br.ScaleFactors = new Scale3d(sx, sy, sz);
                    }
                    else if (s["scale"] != null)
                    {
                        double sc = s["scale"].Value<double>();
                        if (sc <= 0) throw new Exception("scale 必须大于 0");
                        br.ScaleFactors = new Scale3d(sc, sc, sc);
                    }
                    if (s["rotation_deg"] != null)
                        br.Rotation = s["rotation_deg"].Value<double>() * Math.PI / 180.0;
                    return br;
                }
                case "dimension":
                {
                    var pts = Points(s);
                    if (pts.Count < 3)
                        throw new Exception("dimension 需要 3 个点：两条尺寸界线的起点 + 尺寸线位置点");

                    var typ = (s["dim_type"] ?? "aligned").ToString().Trim().ToLowerInvariant();
                    var style = (s["dim_style"] ?? "").ToString().Trim();
                    // 构造函数要的是样式 ObjectId 而不是名字；空 = 用当前标注样式
                    ObjectId styleId = db.Dimstyle;
                    if (style.Length > 0)
                    {
                        var dst = (DimStyleTable)tr.GetObject(db.DimStyleTableId, OpenMode.ForRead);
                        if (!dst.Has(style)) throw new Exception("标注样式不存在：" + style);
                        styleId = dst[style];
                    }
                    var text = (s["dim_text"] ?? "").ToString();

                    if (typ == "aligned")
                        return new AlignedDimension(pts[0], pts[1], pts[2], text, styleId);
                    if (typ == "linear" || typ == "rotated")
                    {
                        double rot = (s["dim_rotation_deg"] != null ? s["dim_rotation_deg"].Value<double>() : 0)
                                     * Math.PI / 180.0;
                        return new RotatedDimension(rot, pts[0], pts[1], pts[2], text, styleId);
                    }
                    throw new Exception("dim_type 只支持 aligned / linear：" + typ);
                }
                case "table":
                    return BuildTable(s, db);
                default:
                    return null;
            }
        }

        /// <summary>列出可插入的块名（跳过布局块、匿名块、* 开头的内部块），最多 15 个。</summary>
        private static string BlockNames(BlockTable bt, Transaction tr)
        {
            var names = new List<string>();
            foreach (ObjectId bid in bt)
            {
                var btr = (BlockTableRecord)tr.GetObject(bid, OpenMode.ForRead);
                if (btr.IsLayout || btr.IsAnonymous || btr.Name.StartsWith("*")) continue;
                names.Add(btr.Name);
                if (names.Count >= 15) { names.Add("…"); break; }
            }
            return names.Count == 0 ? "无可用块定义" : string.Join("、", names);
        }

        private Entity BuildTable(JObject s, Database db)
        {
            var rows = s["rows"] as JArray;
            if (rows == null || rows.Count == 0) throw new Exception("table 缺少 rows");

            int rc = rows.Count;
            int cc = rows[0].Count();
            if (cc == 0) throw new Exception("table 列数为 0");

            var tb = new Table();
            try { if (!db.Tablestyle.IsNull) tb.TableStyle = db.Tablestyle; } catch { }

            tb.SetSize(rc, cc);

            double rowH = s["row_height"] != null ? s["row_height"].Value<double>() : 8.0;
            if (rowH <= 0) rowH = 8.0;
            tb.SetRowHeight(rowH);

            var widths = s["column_widths"] as JArray;
            for (int c = 0; c < cc; c++)
            {
                double w = widths != null && c < widths.Count ? widths[c].Value<double>() : 30.0;
                if (w <= 0) w = 30.0;
                tb.Columns[c].Width = w;
            }

            for (int r = 0; r < rc; r++)
            {
                var row = rows[r] as JArray;
                for (int c = 0; c < cc; c++)
                {
                    tb.Cells[r, c].TextString = row != null && c < row.Count && row[c] != null
                        ? row[c].ToString()
                        : "";
                }
            }

            // 表格位置：优先 position，其次 points[0]
            if (s["position"] != null) tb.Position = TextPoint(s);
            else if (s["points"] != null) tb.Position = FirstPoint(s);

            return tb;
        }

        // ---------- 删除 ----------

        private JObject Delete(Transaction tr, Document doc, JObject a)
        {
            bool confirm = a["confirm"] != null && a["confirm"].Value<bool>();
            if (!confirm)
                return ErrObj("CONFIRM_REQUIRED",
                    "拒绝删除：这是破坏性操作。",
                    "先向用户说明要删除哪些对象（handle + 类型 + 图层），用户明确同意后再以 confirm=true 调用。");

            var handlesArr = a["handles"] as JArray;
            if (handlesArr == null || handlesArr.Count == 0) return ErrObj("handles 不能为空");

            int dupRemoved;
            var handleList = BatchWrite.DedupeHandles(handlesArr.Select(t => t.ToString()), out dupRemoved);

            var items = BatchWrite.PrecheckHandles(tr, doc.Database, handleList);

            if (BatchWrite.AnyFailed(items))
            {
                BatchWrite.MarkRestSkipped(items, "未执行：同批有其他目标预检未通过，整批不做");
                var bad = BatchWrite.Result("delete", items, true,
                    "预检没通过，一个对象都没删。按 items 里 status=failed 的 error 修正后重试。");
                bad["deleted"] = 0;
                return bad;
            }

            for (int i = 0; i < handleList.Count; i++)
            {
                var h = handleList[i];
                try
                {
                    var id = Dxf.HandleToId(doc.Database, h);
                    var ent = tr.GetObject(id, OpenMode.ForRead, false) as Entity;
                    if (ent == null) throw new Exception("取不到实体");
                    // 预检已只读打开过；升级而不是重新 GetObject(ForWrite)（那拿到的是只读副本）
                    if (!ent.IsWriteEnabled) ent.UpgradeOpen();
                    ent.Erase();
                }
                catch (Exception ex)
                {
                    throw new Exception("第 " + (i + 1) + " 个目标（handle " + h + "）删除失败：" + ex.Message
                        + "。整批已回滚，一个对象都没删。", ex);
                }
            }

            var res = BatchWrite.Result("delete", items, false, "已删除 " + items.Count + " 个对象。");
            res["deleted"] = items.Count;   // 向后兼容
            res["failed"] = 0;
            if (dupRemoved > 0)
            {
                res["duplicates_removed"] = dupRemoved;
                res["note"] = (res["note"] ?? "").ToString()
                    + "（句柄有 " + dupRemoved + " 个重复，已按一个处理）";
            }
            return res;
        }

        // ---------- 撤销 / 缩放 ----------

        /// <summary>
        /// 撤销 CadAI 自己做过的写入。
        /// 走账簿回放，不发 CAD 命令：工具调用跑在应用上下文，命令通道不可靠（见 AcadJournal 注释）。
        /// </summary>
        private JObject DoUndo(Document doc, JObject a)
        {
            return AcadJournal.Undo(doc, a);
        }


        private JObject DoZoom(Document doc, JObject a)
        {
            var ed = doc.Editor;
            var handle = (a["handle"] ?? "").ToString();

            try
            {
                if (handle.Length > 0)
                {
                    using (var tr = doc.Database.TransactionManager.StartTransaction())
                    {
                        var id = Dxf.HandleToId(doc.Database, handle);
                        if (id.IsNull) return ErrObj("handle 不存在：" + handle);
                        var ent = tr.GetObject(id, OpenMode.ForRead, false) as Entity;
                        var ex = ent == null ? (Extents3d?)null : Dxf.ExtentsOf(ent);
                        tr.Commit();

                        if (!ex.HasValue) return ErrObj("该实体没有有效范围，无法缩放");
                        ZoomToBox(ed, ex.Value);
                        return new JObject { ["zoomed"] = "entity", ["handle"] = handle };
                    }
                }

                if (a["extents"] != null)
                {
                    var min = a["extents"]["min"] as JArray;
                    var max = a["extents"]["max"] as JArray;
                    if (min == null || max == null) return ErrObj("extents 需要 min/max");
                    ZoomToBox(ed, new Extents3d(ToPoint(min), ToPoint(max)));
                    return new JObject { ["zoomed"] = "extents" };
                }

                if (a["center"] != null)
                {
                    var c = a["center"] as JArray;
                    double h = a["height"] != null ? a["height"].Value<double>() : 0;
                    if (c == null || c.Count < 2) return ErrObj("center 需要 [x,y]");
                    if (h <= 0) return ErrObj("center 模式需要正的 height");

                    var cur = ed.GetCurrentView();
                    using (var vtr = new ViewTableRecord())
                    {
                        vtr.CenterPoint = new Point2d(c[0].Value<double>(), c[1].Value<double>());
                        vtr.Height = h;
                        vtr.Width = h * (cur.Height > 1e-9 ? cur.Width / cur.Height : 1.5);
                        ed.SetCurrentView(vtr);
                    }
                    return new JObject { ["zoomed"] = "center" };
                }

                var dbEx = SafeDbExtents(doc.Database);
                if (!dbEx.HasValue) return ErrObj("图纸为空，没有可缩放的范围");
                ZoomToBox(ed, dbEx.Value);
                return new JObject { ["zoomed"] = "extents_all" };
            }
            catch (Exception ex)
            {
                return ErrObj("缩放失败：" + ex.Message);
            }
        }

        /// <summary>
        /// 用 ViewTableRecord 设置视图。
        /// 不用 Editor.ZoomWindow / ZoomExtents —— 这两个 API 在 AutoCAD .NET 里不存在；
        /// 也不往命令行塞坐标串，避免受 UCS / DIMZIN 等系统变量影响。
        /// </summary>
        private static void ZoomToBox(Editor ed, Extents3d ex)
        {
            double w = Math.Abs(ex.MaxPoint.X - ex.MinPoint.X);
            double h = Math.Abs(ex.MaxPoint.Y - ex.MinPoint.Y);
            if (w < 1e-9) w = 1;
            if (h < 1e-9) h = 1;

            var center = new Point2d((ex.MinPoint.X + ex.MaxPoint.X) / 2.0, (ex.MinPoint.Y + ex.MaxPoint.Y) / 2.0);
            var cur = ed.GetCurrentView();
            double aspect = cur.Height > 1e-9 ? cur.Width / cur.Height : 1.5;

            if (w / h > aspect) h = w / aspect;
            else w = h * aspect;

            w *= 1.06;
            h *= 1.06;

            using (var vtr = new ViewTableRecord())
            {
                vtr.CenterPoint = center;
                vtr.Width = w;
                vtr.Height = h;
                ed.SetCurrentView(vtr);
            }
        }

        // ---------- 小工具 ----------

        private static void EnsureLayer(Transaction tr, Database db, string name)
        {
            var lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
            if (lt.Has(name)) return;

            lt.UpgradeOpen();
            var ltr = new LayerTableRecord { Name = name };
            lt.Add(ltr);
            tr.AddNewlyCreatedDBObject(ltr, true);
        }

        private static Point3d PointArg(JObject a, string key)
        {
            var arr = a[key] as JArray;
            if (arr == null || arr.Count < 2) throw new Exception("缺少坐标参数 " + key);
            double x = arr[0].Value<double>();
            double y = arr[1].Value<double>();
            double z = arr.Count > 2 ? arr[2].Value<double>() : 0;
            return new Point3d(x, y, z);
        }

        /// <summary>把裸的 [x, y] / [x, y, z] 解析成点（mirror_line 这类数组参数用）。</summary>
        private static Point3d Pt(JToken t)
        {
            var arr = t as JArray;
            if (arr == null || arr.Count < 2) throw new Exception("点格式应为 [x, y]");
            double x = arr[0].Value<double>();
            double y = arr[1].Value<double>();
            double z = arr.Count > 2 ? arr[2].Value<double>() : 0;
            return new Point3d(x, y, z);
        }

        private static List<Point3d> Points(JObject s)
        {
            var list = new List<Point3d>();
            var arr = s["points"] as JArray;
            if (arr == null) return list;
            foreach (var t in arr)
            {
                var p = t as JArray;
                if (p == null || p.Count < 2) continue;
                double z = p.Count > 2 ? p[2].Value<double>() : 0;
                list.Add(new Point3d(p[0].Value<double>(), p[1].Value<double>(), z));
            }
            return list;
        }

        private static Point3d FirstPoint(JObject s)
        {
            var pts = Points(s);
            if (pts.Count == 0) throw new Exception("缺少 points");
            return pts[0];
        }

        private static Point3d TextPoint(JObject s)
        {
            if (s["position"] != null)
            {
                var p = s["position"] as JArray;
                if (p != null && p.Count >= 2)
                {
                    double z = p.Count > 2 ? p[2].Value<double>() : 0;
                    return new Point3d(p[0].Value<double>(), p[1].Value<double>(), z);
                }
            }
            return FirstPoint(s);
        }

        private static Point3d ToPoint(JArray arr)
        {
            double z = arr.Count > 2 ? arr[2].Value<double>() : 0;
            return new Point3d(arr[0].Value<double>(), arr[1].Value<double>(), z);
        }

        private static double SafeTextSize(Database db)
        {
            try
            {
                double h = db.Textsize;
                return h > 1e-9 ? h : 2.5;
            }
            catch { return 2.5; }
        }
    }
}
