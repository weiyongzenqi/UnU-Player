using System.IO;
using System.Text;
using System.Text.Json;
using UnUPlayer.App.Library;

namespace UnUPlayer.App.Services;

/// <summary>设置读写：内存快照 + 单后台写循环 + 临时文件原子替换，UI 线程不做阻塞写盘。</summary>
public static class SettingsStore
{
    private static readonly object Gate = new();
    private static readonly object WriteGate = new();
    private static string? _pendingJson;
    private static long _pendingJsonVersion;
    private static long _pendingVersion;
    private static long _writtenVersion;
    private static long _writerEpoch;
    private static bool _writing;
    private static bool _saveBlocked;
    private static bool _saveFailed;
    private static string _dataRoot = string.Empty;
    private static string _settingsPath = string.Empty;

    public static AppSettings Current { get; private set; } = new();

    internal static bool IsSaveBlocked
    {
        get { lock (Gate) return _saveBlocked; }
    }

    /// <summary>最近一次后台/同步保存是否失败；成功后自动清除，供全局重试提示使用。</summary>
    public static bool HasSaveFailure
    {
        get { lock (Gate) return _saveFailed; }
    }

    /// <summary>保存失败状态变化时触发（后台写线程或同步保存路径）。</summary>
    public static event Action? SaveStateChanged;

    /// <summary>设置变更后触发；即使本次禁止写盘，运行期订阅者仍会收到通知。</summary>
    public static event Action? SettingsChanged;

    /// <summary>字幕样式运行时预览变更（内存已更新、尚未落盘）时触发；用于高频滑块拖动实时刷新播放器。</summary>
    public static event Action? SubtitleStyleChanged;

    public static void Load() => LoadFrom(AppPaths.DataRoot);

    public static void LoadFrom(string dataRoot)
    {
        var settingsPath = Path.Combine(dataRoot, "settings.json");
        lock (WriteGate)
        {
            var settings = SnapshotFile.Load(settingsPath, "设置", static json =>
            {
                var value = json is null
                    ? new AppSettings()
                    : JsonSerializer.Deserialize(json, SettingsJsonContext.Default.AppSettings);
                if (value is not { Version: 1 }) throw new JsonException();
                value.Normalize();
                return value;
            }, out var saveBlocked);
            lock (Gate)
            {
                _dataRoot = dataRoot;
                _settingsPath = settingsPath;
                _saveBlocked = saveBlocked;
                _saveFailed = false;
                Current = settings;
                BangumiEndpointPolicy.ApplyFromSettings(settings.BangumiSource);
                _pendingJson = null;
                _pendingJsonVersion = 0;
                _pendingVersion = 0;
                _writtenVersion = 0;
                _writerEpoch++;
                _writing = false;
            }
        }
    }

    internal static void ResetForTests()
    {
        lock (WriteGate)
        {
            lock (Gate)
            {
                _dataRoot = string.Empty;
                _settingsPath = string.Empty;
                _saveBlocked = false;
                _saveFailed = false;
                Current = new AppSettings();
                BangumiEndpointPolicy.ResetForTests();
                _pendingJson = null;
                _pendingJsonVersion = 0;
                _pendingVersion = 0;
                _writtenVersion = 0;
                _writerEpoch++;
                _writing = false;
            }
        }
    }

    public static void RequestSave()
    {
        long? startEpoch = null;
        lock (Gate)
        {
            Current.Normalize();
            BangumiEndpointPolicy.ApplyFromSettings(Current.BangumiSource);
            if (!_saveBlocked && _settingsPath.Length != 0)
            {
                _pendingJson = JsonSerializer.Serialize(Current, SettingsJsonContext.Default.AppSettings);
                _pendingJsonVersion = ++_pendingVersion;
                if (!_writing)
                {
                    _writing = true;
                    startEpoch = _writerEpoch;
                }
            }
        }
        NotifySettingsChanged();
        if (startEpoch is long epoch) _ = Task.Run(() => WriteLoopAsync(epoch));
    }

    private static void MarkSaveFailed(Exception ex, string context)
    {
        bool changed;
        lock (Gate)
        {
            changed = !_saveFailed;
            _saveFailed = true;
        }
        AppLog.Warn($"{context}: {ex.GetType().Name}");
        if (changed) NotifySaveStateChanged();
    }

    private static void ClearSaveFailed()
    {
        bool changed;
        lock (Gate)
        {
            changed = _saveFailed;
            _saveFailed = false;
        }
        if (changed) NotifySaveStateChanged();
    }

    private static void NotifySaveStateChanged()
    {
        var handlers = SaveStateChanged;
        if (handlers is null) return;
        foreach (var candidate in handlers.GetInvocationList())
        {
            try
            {
                ((Action)candidate)();
            }
            catch (Exception ex)
            {
                AppLog.Warn($"设置保存状态通知处理异常: {ex.GetType().Name}");
            }
        }
    }

    private static void NotifySettingsChanged()
    {
        var handlers = SettingsChanged;
        if (handlers is null) return;
        foreach (var candidate in handlers.GetInvocationList())
        {
            try
            {
                ((Action)candidate)();
            }
            catch (Exception ex)
            {
                AppLog.Warn($"设置变更通知处理异常: {ex.GetType().Name}");
            }
        }
    }

    /// <summary>仅通知字幕样式运行时预览变化，不触发整份设置的序列化与写盘。</summary>
    internal static void NotifySubtitleStyleChanged()
    {
        var handlers = SubtitleStyleChanged;
        if (handlers is null) return;
        foreach (var candidate in handlers.GetInvocationList())
        {
            try
            {
                ((Action)candidate)();
            }
            catch (Exception ex)
            {
                AppLog.Warn($"字幕样式预览通知处理异常: {ex.GetType().Name}");
            }
        }
    }

    public static void SaveNow()
    {
        string json;
        long version;
        long epoch;
        string dataRoot;
        string settingsPath;
        lock (Gate)
        {
            if (_saveBlocked || string.IsNullOrEmpty(_settingsPath)) return;
            Current.Normalize();
            BangumiEndpointPolicy.ApplyFromSettings(Current.BangumiSource);
            json = JsonSerializer.Serialize(Current, SettingsJsonContext.Default.AppSettings);
            version = ++_pendingVersion;
            _pendingJson = null;
            epoch = _writerEpoch;
            dataRoot = _dataRoot;
            settingsPath = _settingsPath;
        }
        try
        {
            WritePrepared(dataRoot, settingsPath, json, version, epoch);
        }
        catch (Exception ex)
        {
            MarkSaveFailed(ex, "同步保存设置失败");
        }
    }

    /// <summary>在调用线程抓取设置 JSON 快照，后台线程完成原子写盘（退出流程与失败重试使用）。</summary>
    public static Task<bool> SaveNowAsync()
    {
        string json;
        long version;
        long epoch;
        string dataRoot;
        string settingsPath;
        lock (Gate)
        {
            if (_saveBlocked || string.IsNullOrEmpty(_settingsPath)) return Task.FromResult(false);
            Current.Normalize();
            BangumiEndpointPolicy.ApplyFromSettings(Current.BangumiSource);
            json = JsonSerializer.Serialize(Current, SettingsJsonContext.Default.AppSettings);
            version = ++_pendingVersion;
            _pendingJson = null;
            epoch = _writerEpoch;
            dataRoot = _dataRoot;
            settingsPath = _settingsPath;
        }
        return Task.Run(() =>
        {
            try
            {
                var wrote = WritePrepared(dataRoot, settingsPath, json, version, epoch);
                return wrote || !HasSaveFailure;
            }
            catch (Exception ex)
            {
                MarkSaveFailed(ex, "后台保存设置失败");
                return false;
            }
        });
    }

    private static bool WritePrepared(
        string dataRoot, string settingsPath, string json, long version, long epoch)
    {
        var wrote = false;
        lock (WriteGate)
        {
            if (epoch == Interlocked.Read(ref _writerEpoch) && version >= _writtenVersion)
            {
                WriteAtomic(dataRoot, settingsPath, json);
                _writtenVersion = version;
                wrote = true;
            }
        }
        if (wrote) ClearSaveFailed();
        return wrote;
    }

    private static async Task WriteLoopAsync(long epoch)
    {
        while (true)
        {
            string? json;
            long version;
            lock (Gate)
            {
                if (epoch != _writerEpoch) return;
                json = _pendingJson;
                version = _pendingJsonVersion;
                _pendingJson = null;
                if (json is null)
                {
                    _writing = false;
                    return;
                }
            }
            try
            {
                WritePrepared(_dataRoot, _settingsPath, json, version, epoch);
            }
            catch (Exception ex)
            {
                MarkSaveFailed(ex, "保存设置失败");
            }
            await Task.Yield();
        }
    }

    private static void WriteAtomic(string dataRoot, string settingsPath, string json)
    {
        Directory.CreateDirectory(dataRoot);
        var temp = settingsPath + ".tmp";
        try
        {
            File.WriteAllText(temp, json, new UTF8Encoding(false));
            File.Move(temp, settingsPath, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
            catch
            {
                // 忽略清理失败
            }
            throw;
        }
    }
}
