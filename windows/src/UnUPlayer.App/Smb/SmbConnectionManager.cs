using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using UnUPlayer.App.Services;

namespace UnUPlayer.App.Smb;

/// <summary>
/// 进程级 SMB 临时连接管理（WNetAddConnection2W + CONNECT_TEMPORARY）。
/// 同一共享根复用活动连接并按引用计数释放；连接建立/取消等阻塞 Win32 调用仅在后台线程执行，
/// 且状态锁内不进行任何 UI 阻塞。密码只在建立连接时短暂传入，不保存在管理器内。
/// </summary>
public static class SmbConnectionManager
{
    private sealed class ActiveConnection
    {
        public required string Root { get; init; }
        public required string Username { get; init; }
        public required string CredentialFingerprint { get; init; }
        public int RefCount { get; set; }
    }

    internal sealed class SmbConnectionLease : IDisposable
    {
        private readonly string _root;
        private readonly object _entry;
        private int _disposed;

        internal SmbConnectionLease(string root, object entry)
        {
            _root = root;
            _entry = entry;
        }

        public string ShareRoot => _root;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            SmbConnectionManager.Release(_root, (ActiveConnection)_entry);
        }
    }

    private static readonly object Gate = new();
    private static readonly SemaphoreSlim OperationGate = new(1, 1);
    private static readonly Dictionary<string, ActiveConnection> Active = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> OrphanRoots = new(StringComparer.OrdinalIgnoreCase);
    private static bool _shuttingDown;

    /// <summary>建立或复用共享根的临时连接；必须在后台线程运行，返回的租约释放后递减引用计数。</summary>
    internal static Task<SmbConnectionLease> AcquireAsync(
        string shareRoot,
        string? username,
        string? password,
        CancellationToken ct = default)
    {
        var rootValidation = SmbPathPolicy.ValidateShareRoot(shareRoot);
        if (!rootValidation.IsValid)
        {
            throw new ArgumentException(rootValidation.ErrorMessage ?? "共享地址无效", nameof(shareRoot));
        }
        var usernameError = SmbPathPolicy.ValidateUsername(username, out var normalizedUsername);
        if (usernameError is not null)
        {
            throw new ArgumentException(usernameError, nameof(username));
        }
        var passwordError = SmbPathPolicy.ValidatePassword(password, out var normalizedPassword);
        if (passwordError is not null)
        {
            throw new ArgumentException(passwordError, nameof(password));
        }
        ct.ThrowIfCancellationRequested();
        var normalizedRoot = rootValidation.NormalizedRoot!;
        return Task.Run(
            () => AcquireCore(normalizedRoot, normalizedUsername, normalizedPassword, ct),
            ct);
    }

    private static SmbConnectionLease AcquireCore(
        string root,
        string username,
        string password,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (Gate)
        {
            ThrowIfShuttingDownLocked();
        }
        // WNet 调用可能阻塞数秒；只与其它 SMB 连接操作串行，不持有状态锁，避免退出清理被长时间阻塞。
        OperationGate.Wait(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            var fingerprint = ComputeCredentialFingerprint(root, username, password);
            var needPreCancel = false;
            lock (Gate)
            {
                ThrowIfShuttingDownLocked();
                if (Active.TryGetValue(root, out var existing))
                {
                    if (string.Equals(existing.CredentialFingerprint, fingerprint, StringComparison.Ordinal))
                    {
                        existing.RefCount++;
                        return new SmbConnectionLease(root, existing);
                    }
                    if (existing.RefCount > 0)
                    {
                        throw new SmbException("该共享当前正使用其他凭据播放，请先停止播放并关闭已打开的来源后重试", 1219);
                    }
                    // 引用计数已归零但凭据不同（例如编辑或测试新密码）：取消旧连接后按新凭据重连。
                    needPreCancel = true;
                }
            }
            if (needPreCancel)
            {
                var preCancel = SmbNative.WNetCancelConnection2W(root, 0, force: false);
                if (preCancel != SmbNative.NoError && preCancel != 2250)
                {
                    AppLog.Warn($"SMB 切换凭据前取消旧连接失败: error={preCancel}");
                    throw new SmbException(DescribeError(preCancel), preCancel);
                }
                lock (Gate)
                {
                    if (Active.TryGetValue(root, out var existing) && existing.RefCount <= 0)
                    {
                        Active.Remove(root);
                    }
                }
            }

            ct.ThrowIfCancellationRequested();
            lock (Gate)
            {
                ThrowIfShuttingDownLocked();
            }
            var resource = new SmbNative.NetResource
            {
                Type = SmbNative.ResourceTypeDisk,
                RemoteName = root,
            };
            var code = SmbNative.WNetAddConnection2W(
                ref resource,
                password.Length == 0 ? null : password,
                username.Length == 0 ? null : username,
                SmbNative.ConnectTemporary);
            if (code != SmbNative.NoError)
            {
                AppLog.Warn($"SMB 建立临时连接失败: error={code}");
                throw new SmbException(DescribeError(code), code);
            }
            var entry = new ActiveConnection
            {
                Root = root,
                Username = username,
                CredentialFingerprint = fingerprint,
                RefCount = 1,
            };
            var discard = false;
            lock (Gate)
            {
                // WNet 调用期间应用可能已进入退出或请求已取消：不登记新连接，回收刚建立的临时连接。
                discard = _shuttingDown || ct.IsCancellationRequested;
                if (!discard)
                {
                    Active[root] = entry;
                    OrphanRoots.Remove(root);
                }
            }
            if (discard)
            {
                var cancel = SmbNative.WNetCancelConnection2W(root, 0, force: true);
                if (cancel != SmbNative.NoError && cancel != 2250)
                {
                    AppLog.Warn($"回收退出期间建立的 SMB 连接失败: error={cancel}");
                }
                ct.ThrowIfCancellationRequested();
                throw new OperationCanceledException("应用正在退出，无法建立 SMB 连接");
            }
            AppLog.Info($"SMB 临时连接已建立: root={root}");
            return new SmbConnectionLease(root, entry);
        }
        finally
        {
            OperationGate.Release();
        }
    }

    private static void ThrowIfShuttingDownLocked()
    {
        if (_shuttingDown) throw new OperationCanceledException("应用正在退出，无法建立 SMB 连接");
    }

    internal static string ComputeCredentialFingerprint(string root, string username, string password)
    {
        // 长度前缀编码消除分隔符歧义（用户名允许任意非控制字符，密码允许除 NUL 外任意字符）。
        var rootBytes = Encoding.UTF8.GetBytes(root.ToLowerInvariant());
        var usernameBytes = Encoding.UTF8.GetBytes(username.ToLowerInvariant());
        var passwordBytes = Encoding.UTF8.GetBytes(password);
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            AppendField(hash, rootBytes);
            AppendField(hash, usernameBytes);
            AppendField(hash, passwordBytes);
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        finally
        {
            CryptographicOperations.ZeroMemory(rootBytes);
            CryptographicOperations.ZeroMemory(usernameBytes);
            CryptographicOperations.ZeroMemory(passwordBytes);
        }
    }

    private static void AppendField(IncrementalHash hash, byte[] field)
    {
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(length, field.Length);
        hash.AppendData(length);
        hash.AppendData(field);
    }

    /// <summary>
    /// 来源租约释放只递减引用计数，不立即取消系统连接：
    /// 播放器可能已拿到 UNC 路径但尚未打开文件，提前 WNetCancel 会导致播放失败；
    /// 连接保持到进程退出前由 ShutdownAsync 统一取消（CONNECT_TEMPORARY 不落注册表）。
    /// </summary>
    private static void Release(string root, ActiveConnection entry)
    {
        if (Monitor.TryEnter(Gate))
        {
            try
            {
                ReleaseCoreLocked(root, entry);
            }
            finally
            {
                Monitor.Exit(Gate);
            }
            return;
        }
        _ = Task.Run(() =>
        {
            lock (Gate)
            {
                ReleaseCoreLocked(root, entry);
            }
        });
    }

    private static void ReleaseCoreLocked(string root, ActiveConnection entry)
    {
        if (!Active.TryGetValue(root, out var current) || !ReferenceEquals(current, entry)) return;
        if (entry.RefCount <= 0) return;
        entry.RefCount--;
    }

    /// <summary>
    /// 来源配置被编辑或移除后尝试取消旧的临时连接并禁止复用旧凭据；有播放器占用时取消会失败，
    /// 此时记录到孤儿集合，进程退出时强制清理。
    /// </summary>
    public static Task DisconnectShareAsync(string? shareRoot)
    {
        var validation = SmbPathPolicy.ValidateShareRoot(shareRoot);
        if (!validation.IsValid) return Task.CompletedTask;
        var root = validation.NormalizedRoot!;
        return Task.Run(() =>
        {
            OperationGate.Wait();
            try
            {
                bool shuttingDown;
                lock (Gate)
                {
                    shuttingDown = _shuttingDown;
                    Active.Remove(root);
                    // 取消前先登记为待清理：若此时与应用退出并发，Shutdown 通过快照仍能捕获该共享。
                    if (!shuttingDown) OrphanRoots.Add(root);
                }
                var code = SmbNative.WNetCancelConnection2W(root, 0, force: shuttingDown);
                lock (Gate)
                {
                    if (code == SmbNative.NoError || code == 2250)
                    {
                        OrphanRoots.Remove(root);
                        AppLog.Info($"SMB 临时连接已取消: root={root}");
                    }
                    else
                    {
                        AppLog.Warn($"SMB 临时连接取消失败: error={code}");
                    }
                }
            }
            finally
            {
                OperationGate.Release();
            }
        });
    }

    /// <summary>退出阶段强制取消仍记录在案的 SMB 临时连接（全部在后台执行，调用线程不获取任何锁）。</summary>
    public static Task ShutdownAsync()
    {
        return Task.Run(() =>
        {
            List<string> roots;
            lock (Gate)
            {
                _shuttingDown = true;
                roots = Active.Keys.Concat(OrphanRoots).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                Active.Clear();
                OrphanRoots.Clear();
            }
            // 与在途 Disconnect/建立操作串行，确保等待期间新登记的待清理共享也纳入本次退出清理。
            OperationGate.Wait();
            try
            {
                lock (Gate)
                {
                    foreach (var root in OrphanRoots)
                    {
                        if (!roots.Contains(root, StringComparer.OrdinalIgnoreCase)) roots.Add(root);
                    }
                    OrphanRoots.Clear();
                }
                foreach (var root in roots)
                {
                    try
                    {
                        var code = SmbNative.WNetCancelConnection2W(root, 0, force: true);
                        if (code != SmbNative.NoError && code != 2250)
                        {
                            AppLog.Warn($"退出时取消 SMB 临时连接失败: error={code}");
                        }
                    }
                    catch (Exception ex)
                    {
                        AppLog.Warn($"退出时取消 SMB 临时连接异常: {ex.GetType().Name}");
                    }
                }
            }
            finally
            {
                OperationGate.Release();
            }
        });
    }

    internal static void ResetForTests()
    {
        lock (Gate)
        {
            Active.Clear();
            OrphanRoots.Clear();
            _shuttingDown = false;
        }
    }

    internal static string DescribeError(int code) => code switch
    {
        5 or 86 or 1326 => "SMB 身份验证失败或无权访问，请检查用户名、密码与共享权限",
        53 => "找不到网络共享或无法连接服务器",
        64 => "网络连接已中断，请检查网络后重试",
        67 => "找不到指定的共享名，请检查 \\\\server\\share 地址",
        121 => "连接 SMB 共享超时，请检查网络后重试",
        1203 => "网络路径无效或当前网络不可用",
        1219 => "该服务器已使用其他凭据连接，请先关闭已打开的来源或重新启动应用后重试",
        1231 => "网络不可达，请检查网络连接",
        2250 => "尚未连接到 SMB 共享",
        _ => $"无法连接 SMB 共享（错误码 {code}）",
    };
}
