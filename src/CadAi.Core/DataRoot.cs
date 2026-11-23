using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace CadAi.Core
{
    /// <summary>
    /// 数据根：config.json / memory.md / skills\ 的统一落点。
    ///
    /// 只有一个真正的家：**包根的 users\ 目录**。
    ///
    ///   包根 = CadAi.Core.dll 所在版本目录（net472-acad2015-2024 / net8-acad2025-2027）的上一级
    ///   数据 = 包根\users\{config.json, memory.md, skills\, runtime.json}
    ///
    /// 判定顺序（每一步都能单独解释，别合并）：
    ///
    ///   ① CADAI_DATA_DIR 环境变量        -> 用它（测试 / 多实例 / 网盘同步）
    ///   ② 包内已有 users\ 且可写         -> 用它
    ///   ③ 包内没有 users\，包根可写      -> 建出来，用它   ← 默认行为，不再看任何标记
    ///   ④ 包根不可写（装在 Program Files、只读介质）-> 退回 %LOCALAPPDATA%\CadAI
    ///   ⑤ 不是 CadAI 包（开发态裸 dll、Harness）     -> %LOCALAPPDATA%\CadAI
    ///
    /// ④⑤ 是"物理上没别的可写地方"，不是"兼容模式"。正常情况下永远不会走到，
    /// 一旦走到，面板「设置」里那行数据目录会明确写出来，不会让用户猜。
    ///
    /// 历史包袱已全部拆掉（2026-10-26）：
    ///   - 不再看 portable.flag / use-appdata.flag，两个文件都已失效，删不删无所谓；
    ///   - 不再因为"本机已有 %APPDATA%\CadAI\config.json"就拒绝建 users\。
    ///     上一版这条规则是为了保护老用户不被搬家，但它让 %APPDATA% 永远有
    ///     可能成为生效目录 —— 这就是要切断的东西。现在一律建、一律用 users\。
    ///   - 老数据只在**首次创建 users\ 的那一刻**从 %APPDATA%\CadAI 导入一次
    ///     （config / memory / skills，只补缺不覆盖），之后再也不读那边。
    ///     用户已经存在的 Key 不用重填；而 users\ 一旦存在，就再也不会回灌，
    ///     所以删掉 users\config.json 想重来，不会又被旧文件复活。
    ///   - **%APPDATA%\CadAI 已彻底废弃**：它现在只是"迁移来源"（只读，不存在就跳过），
    ///     再也不会有任何代码往里**写**或往那**建目录**。兜底也改到 %LOCALAPPDATA%\CadAI，
    ///     所以在用户删掉老目录之后，它不会因为跑一次开发态构建又长回来。
    ///
    /// 为什么用 Assembly.Location 而不是 AppDomain.BaseDirectory：
    ///   NETLOAD 进 AutoCAD 后，宿主是 acad.exe，BaseDirectory 指向 **AutoCAD 安装目录**，
    ///   不是插件目录。只有加载的程序集自己的 Location 才是可靠锚点。
    /// </summary>
    public static class DataRoot
    {
        /// <summary>数据目录名（包根下）</summary>
        public const string UsersDirName = "users";

        /// <summary>强制指定数据目录的环境变量</summary>
        public const string EnvOverride = "CADAI_DATA_DIR";

        private static readonly object Sync = new object();
        private static bool _done;
        private static string _dir;
        private static string _real;
        private static string _mode = "fallback";
        private static string _why = "";

        /// <summary>实际使用的数据目录（绝对路径）</summary>
        public static string Dir { get { Ensure(); return _dir; } }

        /// <summary>
        /// 物理真实路径：穿透过目录联接/符号链接。
        /// 用途只有一个 —— 显示。用 install-autoload.bat（联接安装）的机器，Dir 会是
        /// %APPDATA%\...\CadAI.bundle\users 这个联接名，用户在面板上看到会以为
        /// 数据还在 C 盘；RealDir 给出它真正指向的盘符（比如 E:\...\release\CADAI\users）。
        /// 读写仍然走 Dir：联接是稳定的，解析失败时也不会影响功能。
        /// </summary>
        public static string RealDir { get { Ensure(); return string.IsNullOrEmpty(_real) ? _dir : _real; } }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateFileW(string name, uint access, uint share,
            IntPtr sa, uint disposition, uint flags, IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern uint GetFinalPathNameByHandleW(IntPtr handle, StringBuilder buffer,
            uint bufferLength, uint flags);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        /// <summary>解析路径的真实物理位置；不是联接、或解析失败时原样返回。</summary>
        public static string Real(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return path;
            try
            {
                var full = Path.GetFullPath(path);
                // 目录要用 FILE_FLAG_BACKUP_SEMANTICS 才打得开；共享位全给，避免占用
                var h = CreateFileW(full, 0x80u /*FILE_READ_ATTRIBUTES*/, 7u /*share all*/,
                    IntPtr.Zero, 3u /*OPEN_EXISTING*/, 0x02000000u /*BACKUP_SEMANTICS*/, IntPtr.Zero);
                if (h == IntPtr.Zero || h == new IntPtr(-1)) return full;
                try
                {
                    var sb = new StringBuilder(600);
                    var n = GetFinalPathNameByHandleW(h, sb, (uint)sb.Capacity, 0);
                    if (n == 0 || n >= sb.Capacity) return full;
                    var r = sb.ToString();
                    if (r.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) r = @"\\" + r.Substring(8);
                    else if (r.StartsWith(@"\\?\", StringComparison.Ordinal)) r = r.Substring(4);
                    return r.Length > 0 ? r : full;
                }
                finally { CloseHandle(h); }
            }
            catch { return path; }
        }

        /// <summary>portable / appdata / env</summary>
        public static string Mode { get { Ensure(); return _mode; } }

        /// <summary>为什么选了这个目录（面板和日志里给用户看）</summary>
        public static string Why { get { Ensure(); return _why; } }

        public static bool IsPortable { get { Ensure(); return _mode == "portable"; } }

        public static string SkillsDir { get { return Path.Combine(Dir, "skills"); } }
        public static string ConfigPath { get { return Path.Combine(Dir, "config.json"); } }
        public static string MemoryPath { get { return Path.Combine(Dir, "memory.md"); } }
        public static string RuntimePath { get { return Path.Combine(Dir, "runtime.json"); } }

        /// <summary>
        /// 迁移来源 %APPDATA%\CadAI。**只读**，唯一用途是首次创建 users\ 时一次性导入旧数据。
        /// 这个目录已经从数据链路上摘掉：不再往它里面建目录、不再往它里面写文件。
        /// </summary>
        public static string LegacyDir
        {
            get
            {
                var root = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                if (string.IsNullOrWhiteSpace(root))
                    root = Environment.GetEnvironmentVariable("APPDATA");
                if (string.IsNullOrWhiteSpace(root)) return null;
                return Path.Combine(root, "CadAI");
            }
        }

        /// <summary>
        /// 兜底数据目录 %LOCALAPPDATA%\CadAI（仅当包目录物理不可写、或压根不是包时用）。
        /// 和旧的 %APPDATA%\CadAI 故意分开：老目录已废弃，不能让兜底把它复活，
        /// 也不能让"删了老目录"这件事被一次开发态运行推翻。
        /// </summary>
        public static string FallbackDir
        {
            get
            {
                var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (string.IsNullOrWhiteSpace(root))
                    root = Environment.GetEnvironmentVariable("LOCALAPPDATA");
                if (string.IsNullOrWhiteSpace(root))
                {
                    var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                    if (string.IsNullOrWhiteSpace(roaming))
                        roaming = Environment.GetEnvironmentVariable("APPDATA");
                    if (string.IsNullOrWhiteSpace(roaming)) return null;
                    root = Path.Combine(roaming, "Local");
                }
                return Path.Combine(root, "CadAI");
            }
        }

        /// <summary>当前生效位置的简短说明，给面板「设置」和 runtime.json 用。</summary>
        public static string Describe()
        {
            Ensure();
            var tag = _mode == "portable" ? "随包目录"
                    : _mode == "env" ? "环境变量指定"
                    : "兜底：本机用户目录 %LOCALAPPDATA%（包目录不可写）";
            var real = RealDir;
            if (string.Equals(real, _dir, StringComparison.OrdinalIgnoreCase))
                return tag + "：" + _dir;
            return tag + "：" + real + "（经目录联接 " + _dir + "）";
        }

        /// <summary>包根：两个版本目录的共同上一级。不是 CadAI 包时返回 null。</summary>
        public static string PackageRoot()
        {
            try
            {
                var asm = typeof(DataRoot).Assembly.Location;
                if (string.IsNullOrWhiteSpace(asm)) return null;
                var asmDir = Path.GetDirectoryName(asm);
                if (string.IsNullOrEmpty(asmDir)) return null;

                var name = Path.GetFileName(asmDir.TrimEnd(Path.DirectorySeparatorChar));
                var parent = Path.GetDirectoryName(asmDir.TrimEnd(Path.DirectorySeparatorChar));
                if (string.IsNullOrEmpty(parent)) return null;

                // 开发态（bin\Release\net8.0-windows、dist\net8-acad…）不认，
                // 避免把源码树或编译产物目录当成数据目录 —— 那会在 dist\ 里
                // 悄悄长出一个 users\，让人分不清哪份配置在生效。
                // 判据只用 PackageContents.xml：那是 AutoCAD 认这个包的标志，
                // 真包（release 目录、ApplicationPlugins 里的 bundle、联接目标）
                // 一定有；dist 和 bin 一定没有。
                if (!File.Exists(Path.Combine(parent, "PackageContents.xml"))) return null;

                // 再确认程序集确实落在版本子目录里（bundle\net8-acad2025-2027\CadAi.Core.dll）
                if (name != null && (name.StartsWith("net472-acad", StringComparison.OrdinalIgnoreCase)
                                  || name.StartsWith("net8-acad", StringComparison.OrdinalIgnoreCase)
                                  || name.IndexOf("acad", StringComparison.OrdinalIgnoreCase) >= 0))
                    return parent;

                return null;
            }
            catch { return null; }
        }

        private static void Ensure()
        {
            if (_done) return;
            lock (Sync)
            {
                if (_done) return;

                string dir = null, mode = "fallback", why = "";
                bool freshCreate = false;

                // ① 环境变量优先
                var env = Environment.GetEnvironmentVariable(EnvOverride);
                if (!string.IsNullOrWhiteSpace(env))
                {
                    try
                    {
                        var p = Path.GetFullPath(env.Trim().Trim('"'));
                        Directory.CreateDirectory(p);
                        dir = p; mode = "env"; why = "环境变量 " + EnvOverride;
                    }
                    catch (Exception ex)
                    {
                        why = "环境变量 " + EnvOverride + " 不可用（" + ex.Message + "），已忽略";
                    }
                }

                // ②③ 包内 users\ —— 唯一正常的家
                if (dir == null)
                {
                    var pkg = PackageRoot();
                    if (pkg != null)
                    {
                        var cand = Path.Combine(pkg, UsersDirName);
                        if (Directory.Exists(cand))
                        {
                            if (IsWritable(cand))
                            {
                                dir = cand; mode = "portable"; why = "包内 users 目录";
                            }
                            else why = "包内 users 目录不可写（可能装在 Program Files），只能退回用户目录";
                        }
                        else if (IsWritable(pkg))
                        {
                            // 默认行为，不再看任何标记文件：没有就建。
                            // 分发包因此不带 users\，否则会把发布者的 Key 一起发出去。
                            try
                            {
                                Directory.CreateDirectory(cand);
                                if (IsWritable(cand))
                                {
                                    dir = cand; mode = "portable"; freshCreate = true;
                                    why = "已在包内创建 users 目录（首次运行）";
                                }
                                else why = "自动创建的 users 目录不可写，只能退回用户目录";
                            }
                            catch (Exception ex)
                            {
                                why = "自动创建 users 目录失败（" + ex.Message + "），只能退回用户目录";
                            }
                        }
                        else why = "包目录只读（可能装在 Program Files），只能退回用户目录";
                    }
                    else why = "不是 CadAI 包目录（开发态或裸 dll），退回用户目录";
                }

                // ④⑤ 物理上没别的可写地方时的兜底：%LOCALAPPDATA%\CadAI
                //     刻意不用 %APPDATA%\CadAI —— 那个目录已废弃，不能借兜底还魂。
                if (dir == null)
                {
                    var fallback = FallbackDir;
                    if (!string.IsNullOrEmpty(fallback))
                    {
                        try { Directory.CreateDirectory(fallback); } catch { }
                        dir = fallback;
                        mode = "fallback";
                    }
                    else
                    {
                        // 连 LOCALAPPDATA 都拿不到（受限令牌），落到程序集目录旁边，总比没有强
                        try
                        {
                            var asmDir = Path.GetDirectoryName(typeof(DataRoot).Assembly.Location);
                            if (!string.IsNullOrEmpty(asmDir))
                            {
                                var p = Path.Combine(asmDir, UsersDirName);
                                Directory.CreateDirectory(p);
                                dir = p; mode = "portable"; why = "LOCALAPPDATA 不可用，落在程序集目录";
                            }
                        }
                        catch { }
                    }
                }

                _dir = dir;
                _mode = mode;
                _why = why;
                _real = Real(dir);
                _done = true;

                // 只在"刚建出来"的那一次导入老数据。users\ 已存在就不再碰 %APPDATA%，
                // 否则用户删掉 config.json 想重填时会被旧文件悄悄复活。
                if (freshCreate) MigrateFromLegacy(dir);
            }
        }

        /// <summary>
        /// 首次创建 users\ 时，把老的 %APPDATA%\CadAI 里的配置和 skill 拷过来。
        /// 只补缺，不覆盖 —— 只为了不让用户重填一遍 Key。
        /// 成功与否静默处理：拷不过来也要能用，最多是让用户填一次 Key。
        /// </summary>
        private static void MigrateFromLegacy(string target)
        {
            try
            {
                var legacy = LegacyDir;
                if (string.IsNullOrEmpty(legacy)) return;
                if (string.Equals(Path.GetFullPath(legacy), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase)) return;
                if (!Directory.Exists(legacy)) return;

                CopyIfMissing(Path.Combine(legacy, "config.json"), Path.Combine(target, "config.json"));
                CopyIfMissing(Path.Combine(legacy, "memory.md"), Path.Combine(target, "memory.md"));

                var srcSkills = Path.Combine(legacy, "skills");
                if (Directory.Exists(srcSkills))
                {
                    var dstSkills = Path.Combine(target, "skills");
                    if (!Directory.Exists(dstSkills)) Directory.CreateDirectory(dstSkills);
                    foreach (var f in Directory.GetFiles(srcSkills, "*.md", SearchOption.TopDirectoryOnly))
                        CopyIfMissing(f, Path.Combine(dstSkills, Path.GetFileName(f)));
                }
            }
            catch { /* 迁移失败不影响启动 */ }
        }

        private static void CopyIfMissing(string from, string to)
        {
            try
            {
                if (!File.Exists(from) || File.Exists(to)) return;
                File.Copy(from, to, false);
            }
            catch { }
        }

        /// <summary>真的写一下再删，比检查 ACL 可靠（网盘、只读介质、UAC 虚拟化都能识破）。</summary>
        private static bool IsWritable(string dir)
        {
            try
            {
                var probe = Path.Combine(dir, ".cadai_write_test_" + Guid.NewGuid().ToString("N").Substring(0, 8));
                using (var fs = new FileStream(probe, FileMode.CreateNew, FileAccess.Write))
                    fs.WriteByte(0);
                File.Delete(probe);
                return true;
            }
            catch { return false; }
        }
    }
}
