using System;
using System.IO;
using System.IO.Compression;

namespace CadAi.Acad
{
    /// <summary>
    /// xlsx / docx 的解压保护。
    ///
    /// 为什么需要：这两种格式都是 zip，`read_file` 的 30MB 上限只管压缩包本身。
    /// 实测一个 149KB 的包能声明解压出 30.9MB（压缩比 212:1），原来 2 秒照读不误；
    /// 按这个比例，5MB 的包能解出 1GB+，`XDocument.Load` 全量进 DOM → CAD 进程 OOM，
    /// **图上未保存的工作全丢**。
    ///
    /// 界值取自业界通行口径：压缩比 >100:1 即需审查；单条解压上限 100MB；
    /// 且**必须在解压前判断**（解压后再查，内存已经爆了）。
    ///
    /// 两层的理由：中央目录里的 `Length` 可以伪造，所以光看声明值不够，
    /// 真正读的时候再用 <see cref="CappedStream"/> 数一遍字节。
    /// </summary>
    internal static class ZipGuard
    {
        /// <summary>单条 entry 解压后的字节上限。</summary>
        internal const long MaxEntryBytes = 100L * 1024 * 1024;

        /// <summary>整包解压后的字节上限。</summary>
        internal const long MaxTotalBytes = 300L * 1024 * 1024;

        /// <summary>压缩比上限（解压 / 压缩）。</summary>
        internal const double MaxRatio = 100.0;

        internal static string Mb(long bytes)
        {
            return Math.Round(bytes / 1048576.0, 1).ToString("0.0");
        }

        /// <summary>
        /// 解压前检查：只读中央目录里声明的解压大小，不真解压。
        /// 返回 null = 放行；否则返回给用户看的原因。
        /// </summary>
        internal static string Check(ZipArchive zip, long fileBytes, out long total, out long biggest, out string biggestName)
        {
            total = 0;
            biggest = 0;
            biggestName = "";

            try
            {
                foreach (var e in zip.Entries)
                {
                    long len;
                    try { len = e.Length; } catch { continue; }
                    if (len <= 0) continue;

                    total += len;
                    if (len > biggest) { biggest = len; biggestName = e.FullName; }
                }
            }
            catch (Exception ex)
            {
                return "读不了压缩包目录：" + ex.Message;
            }

            if (biggest > MaxEntryBytes)
                return "包里有一条解压后 " + Mb(biggest) + " MB（" + biggestName + "），超过单条上限 "
                     + Mb(MaxEntryBytes) + " MB";

            if (total > MaxTotalBytes)
                return "解压后总计 " + Mb(total) + " MB，超过上限 " + Mb(MaxTotalBytes) + " MB";

            if (fileBytes > 0)
            {
                double ratio = total / (double)fileBytes;
                if (ratio > MaxRatio)
                    return "压缩比 " + Math.Round(ratio, 0) + ":1，超过 " + MaxRatio.ToString("0")
                         + ":1（正常表格远低于此值，多半是压缩炸弹）";
            }

            return null;
        }

        /// <summary>读 entry 时包一层，真实字节数超上限就中止（兜住伪造 Length 的包）。</summary>
        internal static Stream Capped(Stream inner, long cap)
        {
            return new CappedStream(inner, cap);
        }

        internal static Stream Capped(ZipArchiveEntry entry)
        {
            long cap = MaxEntryBytes;
            try { if (entry.Length > 0 && entry.Length < cap) cap = entry.Length; } catch { }
            // 留一点余量：XML 解析器可能比声明的多读几个字节的缓冲
            return new CappedStream(entry.Open(), cap + 4096);
        }

        private sealed class CappedStream : Stream
        {
            private readonly Stream _inner;
            private readonly long _cap;
            private long _read;

            internal CappedStream(Stream inner, long cap)
            {
                _inner = inner;
                _cap = cap;
            }

            public override bool CanRead { get { return true; } }
            public override bool CanSeek { get { return false; } }
            public override bool CanWrite { get { return false; } }
            public override long Length { get { throw new NotSupportedException(); } }

            public override long Position
            {
                get { return _read; }
                set { throw new NotSupportedException(); }
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                int n = _inner.Read(buffer, offset, count);
                _read += n;
                if (_read > _cap)
                    throw new InvalidDataException("解压后读到的字节数超过上限 " + Mb(_cap)
                        + " MB，已中止。压缩包声明的解压大小可能被伪造（解压炸弹）。");
                return n;
            }

            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
            public override void SetLength(long value) { throw new NotSupportedException(); }
            public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    try { _inner.Dispose(); } catch { }
                }
                base.Dispose(disposing);
            }
        }
    }
}
