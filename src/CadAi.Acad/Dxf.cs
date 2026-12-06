using System;
using System.Collections.Generic;
using System.Globalization;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace CadAi.Acad
{
    /// <summary>
    /// 实体读取与序列化的公共工具。
    /// 全部做成「宁可返回 null 也不抛」——单个坏实体不能把整次工具调用带崩。
    /// </summary>
    internal static class Dxf
    {
        public static string TypeName(Entity e)
        {
            try
            {
                var rc = e.GetRXClass();
                if (rc != null && !string.IsNullOrEmpty(rc.DxfName)) return rc.DxfName.ToUpperInvariant();
            }
            catch { }
            return e.GetType().Name.ToUpperInvariant();
        }

        public static int ColorOf(Entity e)
        {
            try { return e.ColorIndex; } catch { return 256; }
        }

        public static Extents3d? ExtentsOf(Entity e)
        {
            try
            {
                var ex = e.GeometricExtents;
                if (ex.MinPoint.DistanceTo(ex.MaxPoint) < 1e-9) return null;
                return ex;
            }
            catch { return null; }
        }

        /// <summary>面积：开口曲线不算面积，Hatch / Region 直接取。</summary>
        public static double? AreaOf(Entity e)
        {
            try
            {
                var c = e as Curve;
                if (c != null) return c.Closed ? c.Area : (double?)null;
                var h = e as Hatch;
                if (h != null) return h.Area;
                var r = e as Region;
                if (r != null) return r.Area;
            }
            catch { }
            return null;
        }

        public static double? LengthOf(Entity e)
        {
            try
            {
                var line = e as Line;
                if (line != null) return line.Length;
                var c = e as Curve;
                if (c != null) return c.GetDistanceAtParameter(c.EndParam);
            }
            catch { }
            return null;
        }

        /// <summary>TEXT / MTEXT / 块属性 / 表格单元格 的文字，取不到返回 null。</summary>
        public static string TextOf(Entity ent, Transaction tr, int maxAttrs = 20)
        {
            var t = ent as DBText;
            if (t != null) return t.TextString;

            var mt = ent as MText;
            if (mt != null) return mt.Text;

            var br = ent as BlockReference;
            if (br != null)
            {
                try
                {
                    var parts = new List<string>();
                    foreach (ObjectId attId in br.AttributeCollection)
                    {
                        if (parts.Count >= maxAttrs) break;
                        var att = tr.GetObject(attId, OpenMode.ForRead, false) as AttributeReference;
                        if (att != null) parts.Add(att.Tag + "=" + att.TextString);
                    }
                    if (parts.Count > 0) return string.Join("; ", parts);
                }
                catch { }
                return null;
            }

            // 标注：验证序 1（2026-12-06 实测）——默认标注的 DimensionText 是空串，
            // 只读它会搜不到「100」这种默认文字；手改过才有值（如「手改 Ø150」）。
            // 所以手改优先，空则用 Measurement 兜底（图形单位原始值，未乘 DIMLFAC）。
            var dim = ent as Dimension;
            if (dim != null)
            {
                string dt = null;
                try { dt = dim.DimensionText; } catch { }
                if (!string.IsNullOrWhiteSpace(dt)) return dt;

                try { return dim.Measurement.ToString("0.####", CultureInfo.InvariantCulture); }
                catch { }
                return null;
            }

            var tbl = ent as Table;
            if (tbl != null)
            {
                try
                {
                    var parts = new List<string>();
                    for (int r = 0; r < tbl.Rows.Count && parts.Count < maxAttrs; r++)
                        for (int c = 0; c < tbl.Columns.Count && parts.Count < maxAttrs; c++)
                            parts.Add(tbl.Cells[r, c].TextString);
                    return parts.Count > 0 ? string.Join(" ", parts) : null;
                }
                catch { }
            }
            return null;
        }

        public static string BlockNameOf(BlockReference br, Transaction tr)
        {
            try
            {
                var btr = (BlockTableRecord)tr.GetObject(br.BlockTableRecord, OpenMode.ForRead, false);
                return btr.Name;
            }
            catch { return null; }
        }

        /// <summary>把实体全部 XData 按应用名分组。</summary>
        public static Dictionary<string, List<TypedValue>> ReadXData(Entity ent)
        {
            var map = new Dictionary<string, List<TypedValue>>(StringComparer.OrdinalIgnoreCase);
            ResultBuffer rb = null;
            try { rb = ent.XData; } catch { }
            if (rb == null) return map;

            string current = null;
            foreach (TypedValue tv in rb)
            {
                if (tv.TypeCode == 1001)
                {
                    current = tv.Value as string ?? "";
                    if (!map.ContainsKey(current)) map[current] = new List<TypedValue>();
                }
                else if (current != null)
                {
                    map[current].Add(tv);
                }
            }
            return map;
        }

        public static string ValueToString(TypedValue tv)
        {
            if (tv.Value == null) return "";
            try
            {
                switch (tv.TypeCode)
                {
                    case 10:
                    case 11:
                    case 12:
                    case 13:
                    {
                        var p = (Point3d)tv.Value;
                        return Round(p.X) + "," + Round(p.Y) + "," + Round(p.Z);
                    }
                    case 40:
                    case 41:
                    case 42:
                        return Round(Convert.ToDouble(tv.Value, CultureInfo.InvariantCulture));
                    case 70:
                    case 90:
                        return Convert.ToInt64(tv.Value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
                    default:
                        return tv.Value.ToString();
                }
            }
            catch { return ""; }
        }

        public static string Round(double v)
        {
            return Math.Round(v, 4).ToString("0.####", CultureInfo.InvariantCulture);
        }

        public static ObjectId HandleToId(Database db, string handle)
        {
            try
            {
                long v = long.Parse((handle ?? "").Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                ObjectId id;
                if (db.TryGetObjectId(new Handle(v), out id)) return id;
                return ObjectId.Null;
            }
            catch { return ObjectId.Null; }
        }

        /// <summary>通配符（* 和 ?）转正则；不带通配符时按子串处理。</summary>
        public static bool Like(string value, string pattern)
        {
            if (value == null) return false;
            if (string.IsNullOrEmpty(pattern)) return true;
            if (pattern.IndexOf('*') < 0 && pattern.IndexOf('?') < 0)
                return value.IndexOf(pattern, StringComparison.OrdinalIgnoreCase) >= 0;
            var rx = "^" + System.Text.RegularExpressions.Regex.Escape(pattern)
                .Replace("\\*", ".*").Replace("\\?", ".") + "$";
            return System.Text.RegularExpressions.Regex.IsMatch(
                value, rx, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        }
    }
}
