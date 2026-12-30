using System.IO;

namespace UnUPlayer.App.Services;

public sealed class LaunchOptions
{
    public List<string> Files { get; } = [];
    public List<string> MpvOptions { get; } = [];
    public string? Renderer { get; set; }
    public string? DataDir { get; set; }
    public bool EnableLogs { get; set; }
    public bool MpvLog { get; set; }
    public bool Smoke { get; set; }
    public bool SmokeExercise { get; set; }
    internal bool SmokeDense { get; set; }
    internal bool SmokeMatch { get; set; }
    internal bool SmokeSchedule { get; set; }
    internal bool DiagnosticScheduleEnabled => SmokeSchedule && ExplicitSmoke && ExplicitDataDir &&
        !SmokeExercise && !SmokePackage && !SmokeLibrary && Files.Count == 0;
    // 匹配会使用已配置的服务。离线包验证、普通冒烟和合成压测均不触发此路径。
    internal bool DiagnosticMatchEnabled => SmokeMatch && ExplicitSmoke && ExplicitDataDir &&
        !SmokeExercise && !SmokePackage && !SmokeLibrary && Files.Count == 1 &&
        Path.IsPathFullyQualified(Files[0]) && Path.GetPathRoot(Files[0]) is { Length: 3 };
    public bool SmokeLibrary { get; set; }
    public bool SmokePackage { get; set; }
    internal bool ExplicitSmoke { get; set; }
    internal bool ExplicitDataDir { get; set; }
    public int SmokeMs { get; set; } = 6000;
    public bool Minimized { get; set; }
    public bool PresentNoWait { get; set; }
    public bool Portable { get; set; }

    // 直接播放只创建托盘所需的窗口句柄。首次启动必须先显示免责声明。
    internal bool ShouldDeferShell(bool accepted) =>
        !SmokeLibrary && !SmokePackage && !DiagnosticScheduleEnabled && (Smoke || (accepted && Files.Count > 0));
}

public static class AppPaths
{
    public const string AppDisplayName = "UnU-Player";
    public const string AppId = "A720D50A-E10E-4C63-BDE2-B4D37D10E606";

    public static LaunchOptions Options { get; private set; } = new();
    public static string DataRoot { get; private set; } = string.Empty;
    public static bool IsPortable { get; private set; }

    // 自包含宿主可以把托管入口和全部语言资源放在 app/。便携标志与用户数据始终跟随入口 exe。
    internal static string ExecutableDirectory(string? executable, string baseDirectory)
    {
        var runtime = Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDirectory));
        var parent = Path.GetDirectoryName(executable);
        if (parent is not null && Path.IsPathFullyQualified(parent) &&
            string.Equals(Path.Combine(parent, "app"), runtime, StringComparison.OrdinalIgnoreCase))
            return parent;
        return runtime;
    }

    /// <summary>默认用户数据根；安装器 AppMutex 与单实例默认根均以此路径为基准。</summary>
    public static string DefaultDataRoot { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        AppDisplayName);

    /// <summary>定位随包资源；兼容普通布局与紧凑布局下的 Assets 位置。</summary>
    public static string AssetPath(string fileName)
    {
        var runtime = Path.Combine(AppContext.BaseDirectory, "Assets", fileName);
        if (File.Exists(runtime)) return runtime;
        var root = ExecutableDirectory(Environment.ProcessPath, AppContext.BaseDirectory);
        var besideRoot = Path.Combine(root, "Assets", fileName);
        if (File.Exists(besideRoot)) return besideRoot;
        var compact = Path.Combine(root, "app", "Assets", fileName);
        return File.Exists(compact) ? compact : runtime;
    }

    public static string SettingsFile => Path.Combine(DataRoot, "settings.json");
    public static string LogsDir => Path.Combine(DataRoot, "logs");
    public static string TempDir => Path.Combine(DataRoot, "temp");
    public static string SubtitleTempDir => Path.Combine(TempDir, "subtitles");
    public static string SubtitleFontsDir => Path.Combine(DataRoot, "fonts");
    public static string CacheDir => Path.Combine(DataRoot, "cache");
    public static string MpvCacheDir => Path.Combine(CacheDir, "mpv");
    public static string LibraryPosterCacheDir => Path.Combine(CacheDir, "library", "posters");
    public static string DanmakuCacheDir => Path.Combine(CacheDir, "danmaku");
    public static string ScheduleCacheDir => Path.Combine(CacheDir, "schedule");

    /// <summary>
    /// 解析启动参数与数据根：--data-dir / UNU_DATA_DIR 显式覆盖优先；
    /// 否则若存在 --portable 或程序目录下 portable.flag，则使用程序目录 data/（便携模式）；
    /// 最后回落到 %LOCALAPPDATA%\UnU-Player。
    /// </summary>
    public static void Initialize(string[] rawArgs, string? appDirectory = null)
    {
        // 即使参数缺值吞掉后续开关，也不能把包验证误作普通启动。
        var options = new LaunchOptions
        {
            SmokePackage = rawArgs.Contains("--smoke-package", StringComparer.OrdinalIgnoreCase),
        };
        // .NET 的 Main(string[] args) 不包含进程路径，直接解析即可。
        var args = rawArgs;
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg.Equals("--portable", StringComparison.OrdinalIgnoreCase))
            {
                options.Portable = true;
            }
            else if (arg.Equals("--log", StringComparison.OrdinalIgnoreCase))
            {
                options.EnableLogs = true;
            }
            else if (arg.Equals("--mpv-log", StringComparison.OrdinalIgnoreCase))
            {
                options.MpvLog = true;
                options.EnableLogs = true;
            }
            else if (arg.Equals("--smoke", StringComparison.OrdinalIgnoreCase))
            {
                options.Smoke = true;
                options.ExplicitSmoke = true;
            }
            else if (arg.Equals("--smoke-exercise", StringComparison.OrdinalIgnoreCase))
            {
                options.Smoke = true;
                options.SmokeExercise = true;
            }
            else if (arg.Equals("--smoke-match", StringComparison.OrdinalIgnoreCase))
            {
                options.SmokeMatch = true;
            }
            else if (arg.Equals("--smoke-schedule", StringComparison.OrdinalIgnoreCase))
            {
                options.SmokeSchedule = true;
            }
            else if (arg.Equals("--smoke-dense", StringComparison.OrdinalIgnoreCase))
            {
                options.SmokeDense = true;
            }
            else if (arg.Equals("--smoke-library", StringComparison.OrdinalIgnoreCase))
            {
                options.SmokeLibrary = true;
            }
            else if (arg.Equals("--minimized", StringComparison.OrdinalIgnoreCase))
            {
                options.Minimized = true;
            }
            else if (arg.Equals("--present-nowait", StringComparison.OrdinalIgnoreCase))
            {
                options.PresentNoWait = true;
            }
            else if (arg.Equals("--data-dir", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                options.DataDir = args[++i];
            }
            else if (arg.StartsWith("--data-dir=", StringComparison.OrdinalIgnoreCase))
            {
                options.DataDir = arg["--data-dir=".Length..];
            }
            else if (arg.Equals("--mpv-opt", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                AddMpvOption(options, args[++i]);
            }
            else if (arg.StartsWith("--mpv-opt=", StringComparison.OrdinalIgnoreCase))
            {
                AddMpvOption(options, arg["--mpv-opt=".Length..]);
            }
            else if (arg.Equals("--renderer", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                options.Renderer = args[++i];
            }
            else if (arg.StartsWith("--renderer=", StringComparison.OrdinalIgnoreCase))
            {
                options.Renderer = arg["--renderer=".Length..];
            }
            else if (arg.Equals("--smoke-ms", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                if (int.TryParse(args[++i], out var ms) && ms > 0) options.SmokeMs = ms;
            }
            else if (arg.StartsWith("--smoke-ms=", StringComparison.OrdinalIgnoreCase))
            {
                if (int.TryParse(arg["--smoke-ms=".Length..], out var ms) && ms > 0) options.SmokeMs = ms;
            }
            else if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                options.Files.Add(arg);
            }
        }

        options.ExplicitDataDir = !string.IsNullOrWhiteSpace(options.DataDir) &&
            !options.DataDir.StartsWith("--", StringComparison.Ordinal);
        var envDataDir = Environment.GetEnvironmentVariable("UNU_DATA_DIR");
        var overrideDir = !string.IsNullOrWhiteSpace(options.DataDir)
            ? options.DataDir
            : !string.IsNullOrWhiteSpace(envDataDir) ? envDataDir : null;

        var baseDir = string.IsNullOrWhiteSpace(appDirectory)
            ? ExecutableDirectory(Environment.ProcessPath, AppContext.BaseDirectory)
            : Path.GetFullPath(appDirectory);
        var portableRequested = options.Portable ||
            File.Exists(Path.Combine(baseDir, "portable.flag"));

        options.DataDir = string.IsNullOrWhiteSpace(overrideDir) ? null : Path.GetFullPath(overrideDir);
        var usingPortableRoot = portableRequested && options.DataDir is null;
        // 仅当实际数据根来自 exe 同目录 data/ 时才标记便携模式；显式覆盖目录即使同时带 portable 标志也不误标。
        IsPortable = usingPortableRoot;
        Options = options;
        DataRoot = options.DataDir ?? (usingPortableRoot
            ? Path.GetFullPath(Path.Combine(baseDir, "data"))
            : DefaultDataRoot);
    }

    // 在单实例转发和日志初始化前拒绝不安全的诊断目录，避免触碰已有数据。
    internal static bool ValidatePackageSmoke(out string error)
    {
        error = string.Empty;
        if (!Options.SmokePackage) return true;
        if (!Options.ExplicitSmoke || !Options.ExplicitDataDir)
        {
            error = "包验证必须显式指定 --smoke --smoke-package --data-dir 和新的本地目录。";
            return false;
        }
        try
        {
            var path = Path.TrimEndingDirectorySeparator(DataRoot);
            var root = Path.GetPathRoot(path);
            if (root is not { Length: 3 } || root[1] != ':' ||
                new DriveInfo(root).DriveType is not (DriveType.Fixed or DriveType.Removable) ||
                path != path.TrimEnd() || path.EndsWith('.') ||
                string.Equals(path, Path.GetFullPath(DefaultDataRoot), StringComparison.OrdinalIgnoreCase))
            {
                error = "包验证只允许使用独立的本地数据目录。";
                return false;
            }
            // 从盘符向下逐层检查，不能通过父目录的联接点访问其他位置。
            var current = root;
            foreach (var segment in path[root.Length..].Split(Path.DirectorySeparatorChar))
            {
                current = Path.Combine(current, segment);
                FileAttributes attributes;
                try { attributes = File.GetAttributes(current); }
                catch (FileNotFoundException) { return true; }
                catch (DirectoryNotFoundException) { return true; }
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    error = "包验证目录或父目录包含重解析点。";
                    return false;
                }
                if ((attributes & FileAttributes.Directory) == 0) break;
            }
            error = "包验证需要尚不存在的新目录，不能使用已有目录或文件。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            error = $"无法检查包验证目录（{ex.GetType().Name}）。";
        }
        return false;
    }

    /// <summary>测试隔离用：恢复 AppPaths 静态状态。</summary>
    internal static void RestoreState(LaunchOptions options, string dataRoot, bool isPortable)
    {
        Options = options;
        DataRoot = dataRoot;
        IsPortable = isPortable;
    }

    private static void AddMpvOption(LaunchOptions options, string raw)
    {
        var eq = raw.IndexOf('=');
        if (eq <= 0 || eq == raw.Length - 1) return;
        options.MpvOptions.Add(raw);
    }

    public static void EnsureCreated()
    {
        Directory.CreateDirectory(DataRoot);
    }

    public static string EnsureLogsDir()
    {
        Directory.CreateDirectory(LogsDir);
        return LogsDir;
    }

    public static string EnsureTempDir()
    {
        Directory.CreateDirectory(TempDir);
        return TempDir;
    }

    public static string EnsureSubtitleTempDir()
    {
        Directory.CreateDirectory(SubtitleTempDir);
        return SubtitleTempDir;
    }

    public static string EnsureMpvCacheDir()
    {
        try
        {
            Directory.CreateDirectory(MpvCacheDir);
            SeedMpvShaderCache();
        }
        catch (Exception ex)
        {
            AppLog.Warn($"准备 mpv 着色器缓存目录失败: {ex.Message}");
        }
        return MpvCacheDir;
    }

    private static readonly object SeedGate = new();

    /// <summary>
    /// 将随包预置的 libplacebo DXBC 着色器种子写入应用自有缓存目录（仅缺失时写入），
    /// 让全新安装的首次播放也能命中缓存，避免冷启动首帧编译造成数百毫秒延迟与掉帧。
    /// 资源名形如 UnUPlayer.App.Assets.MpvShaderCache.shader_&lt;hash&gt;，缓存版本不匹配时 mpv 会自动忽略。
    /// </summary>
    private static void SeedMpvShaderCache()
    {
        const string prefix = "UnUPlayer.App.Assets.MpvShaderCache.";
        lock (SeedGate)
        {
            var assembly = typeof(AppPaths).Assembly;
            foreach (var resource in assembly.GetManifestResourceNames())
            {
                if (!resource.StartsWith(prefix, StringComparison.Ordinal)) continue;
                var fileName = resource[prefix.Length..];
                if (fileName.Length == 0 || fileName is "." or ".." ||
                    fileName.Contains('/') || fileName.Contains('\\'))
                {
                    continue;
                }
                var target = Path.Combine(MpvCacheDir, fileName);
                if (File.Exists(target)) continue;
                var temp = target + ".part";
                try
                {
                    using var stream = assembly.GetManifestResourceStream(resource);
                    if (stream is null) continue;
                    using (var file = File.Create(temp))
                    {
                        stream.CopyTo(file);
                    }
                    File.Move(temp, target, overwrite: true);
                }
                catch (Exception ex)
                {
                    AppLog.Warn($"写入 mpv 着色器种子失败({fileName}): {ex.Message}");
                    try
                    {
                        if (File.Exists(temp)) File.Delete(temp);
                    }
                    catch
                    {
                        // 忽略清理失败
                    }
                }
            }
        }
    }
}
