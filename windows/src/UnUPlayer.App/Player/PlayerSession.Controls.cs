using System.Globalization;
using System.Runtime.InteropServices;
using UnUPlayer.App.Services;

namespace UnUPlayer.App.Player;

/// <summary>播放器交互控制：音量/静音/倍速/音轨/字幕/截图/续播定位与轨道信息。</summary>
public sealed partial class PlayerSession
{
    private double _volume = 100;
    private bool _muted;
    private double _speed = 1.0;
    private string _mediaTitle = string.Empty;
    private IReadOnlyList<PlayerTrackInfo> _tracks = Array.Empty<PlayerTrackInfo>();
    private string _lastTrackSignature = string.Empty;
    private int? _preferredSubtitleStreamIndex;
    private long _preferredSubtitleHandledGeneration;
    private string _defaultAudioPattern = string.Empty;
    private string _defaultSubtitlePattern = string.Empty;
    private long _defaultAudioHandledGeneration;
    private long _defaultSubtitleHandledGeneration;
    // 仅事件线程访问：关联服务器外挂字幕流序号与 mpv 外挂字幕轨 ID。
    private readonly PlayerServerSubtitleTracker _serverSubtitleTracker = new();

    public IReadOnlyList<PlayerTrackInfo> CurrentTracks => _tracks;
    public double CurrentVolume => _volume;
    public bool CurrentMuted => _muted;
    public double CurrentSpeed => _speed;
    public string MediaTitle => _mediaTitle;

    public event Action<IReadOnlyList<PlayerTrackInfo>>? TracksChanged;
    public event Action<double>? VolumeChanged;
    public event Action<bool>? MuteChanged;
    public event Action<double>? SpeedChanged;
    internal event Action<bool, long>? BufferingChanged;

    internal void SetVideoZoom(int percent) =>
        SetPictureProperty("video-zoom", PlaybackViewPolicy.ZoomArgument(percent));

    internal void SetVideoBrightness(int value) =>
        SetPictureProperty("brightness", PlaybackViewPolicy.BrightnessArgument(value));

    private void SetPictureProperty(string name, string value)
    {
        var generation = LoadGeneration;
        QueueCommand(mpv =>
        {
            if (generation != LoadGeneration) return;
            var result = MpvNative.mpv_set_property_string(mpv, name, value);
            if (result < 0) AppLog.Warn($"调整画面失败 ({name}): {MpvNative.ErrorString(result)}");
        });
    }

    /// <summary>加载文件并可选从 startSeconds 处开始（用于续播）。</summary>
    public long LoadFileWithStart(string path, double startSeconds) =>
        RequestLoad(path, startSeconds, testPattern: false, BuildDefaultHttpOptions());

    public void SetVolume(double volume)
    {
        var clamped = Math.Clamp(volume, 0, 100);
        var text = clamped.ToString("0.##", CultureInfo.InvariantCulture);
        QueueCommand(mpv => MpvNative.mpv_set_property_string(mpv, "volume", text));
    }

    public void SetMuted(bool muted)
    {
        QueueCommand(mpv => MpvNative.mpv_set_property_string(mpv, "mute", muted ? "yes" : "no"));
    }

    public void ToggleMute()
    {
        QueueCommand(mpv =>
        {
            var result = MpvNative.mpv_command_string(mpv, "cycle mute");
            if (result < 0) AppLog.Warn($"切换静音失败: {MpvNative.ErrorString(result)}");
        });
    }

    public void SetSpeed(double speed)
    {
        var clamped = Math.Clamp(speed, 0.25, 4.0);
        var text = clamped.ToString("0.##", CultureInfo.InvariantCulture);
        QueueCommand(mpv => MpvNative.mpv_set_property_string(mpv, "speed", text));
    }

    public void SeekAbsolute(double seconds)
    {
        var text = Math.Max(0, seconds).ToString("0.###", CultureInfo.InvariantCulture);
        QueueCommand(mpv =>
        {
            var result = MpvNative.Command(mpv, "seek", text, "absolute");
            if (result < 0) AppLog.Warn($"seek absolute 失败: {MpvNative.ErrorString(result)}");
        });
    }

    public void SelectAudioTrack(long? id)
    {
        var value = id.HasValue ? id.Value.ToString(CultureInfo.InvariantCulture) : "auto";
        QueueCommand(mpv =>
        {
            MarkDefaultAudioHandled();
            var result = MpvNative.mpv_set_property_string(mpv, "aid", value);
            if (result < 0) AppLog.Warn($"切换音轨失败: {MpvNative.ErrorString(result)}");
        });
    }

    public void SelectSubtitleTrack(long? id)
    {
        var value = id.HasValue ? id.Value.ToString(CultureInfo.InvariantCulture) : "no";
        QueueCommand(mpv =>
        {
            MarkPreferredSubtitleHandled();
            var result = MpvNative.mpv_set_property_string(mpv, "sid", value);
            if (result < 0) AppLog.Warn($"切换字幕失败: {MpvNative.ErrorString(result)}");
        });
    }

    public void AddSubtitleFile(
        string path,
        string? title = null,
        string? language = null,
        bool select = false,
        int? serverStreamIndex = null)
    {
        var args = PlayerSubtitleCommand.BuildAddArgs(path, title, language, select);
        QueueCommand(mpv =>
        {
            var before = ReadTrackList(mpv);
            if (select) MarkPreferredSubtitleHandled();
            var result = MpvNative.Command(mpv, args);
            AppLog.Info($"mpv sub-add: {Path.GetFileName(path)} -> {(result >= 0 ? "ok" : MpvNative.ErrorString(result))}");
            if (result < 0)
            {
                RaiseError($"加载字幕失败: {MpvNative.ErrorString(result)}", kind: PlayerErrorKind.NonFatal);
            }
            else
            {
                var after = ReadTrackList(mpv);
                if (serverStreamIndex is int streamIndex)
                    _serverSubtitleTracker.RecordServerAdded(streamIndex, title, language, before, after, path);
                else
                    _serverSubtitleTracker.RecordLocalAdded(before, after, title, language, path);
                RefreshTracksAndInfo();
            }
        });
    }

    private static List<PlayerTrackInfo> ReadTrackList(IntPtr mpv) =>
        PlayerTrackListParser.Parse(MpvNodeReader.GetProperty(mpv, "track-list"));

    private void ResetServerSubtitleTracking() => _serverSubtitleTracker.Reset();

    private IReadOnlyList<PlayerTrackInfo> AttachServerSubtitleIndices(IReadOnlyList<PlayerTrackInfo> tracks)
    {
        if (_serverSubtitleTracker.TrackCount == 0) return tracks;
        List<PlayerTrackInfo>? enriched = null;
        for (var i = 0; i < tracks.Count; i++)
        {
            var track = tracks[i];
            if (track.Type != "sub" || !track.IsExternal || track.ServerStreamIndex is not null ||
                !_serverSubtitleTracker.TryGetStreamIndex(track.Id, out var streamIndex)) continue;
            enriched ??= [.. tracks];
            enriched[i] = track with { ServerStreamIndex = streamIndex };
        }
        return enriched ?? tracks;
    }

    public void Screenshot(string path)
    {
        QueueCommand(mpv =>
        {
            var result = MpvNative.Command(mpv, "screenshot-to-file", path);
            AppLog.Info($"mpv screenshot-to-file: {path} -> {(result >= 0 ? "ok" : MpvNative.ErrorString(result))}");
            if (result < 0)
            {
                RaiseError($"截图失败: {MpvNative.ErrorString(result)}", kind: PlayerErrorKind.NonFatal);
            }
        });
    }

    /// <summary>事件线程处理控制类属性观察；返回 true 表示已消费。</summary>
    private bool TryHandleControlProperty(string name, MpvNative.MpvEventProperty property)
    {
        switch (name)
        {
            case "volume":
                if (property.Format == MpvNative.MPV_FORMAT_DOUBLE && property.Data != IntPtr.Zero)
                {
                    _volume = Marshal.PtrToStructure<double>(property.Data);
                    var volume = _volume;
                    RaiseOnUi(() => VolumeChanged?.Invoke(volume));
                }
                return true;
            case "mute":
                if (property.Format == MpvNative.MPV_FORMAT_FLAG && property.Data != IntPtr.Zero)
                {
                    _muted = Marshal.ReadInt32(property.Data) != 0;
                    var muted = _muted;
                    RaiseOnUi(() => MuteChanged?.Invoke(muted));
                }
                return true;
            case "speed":
                if (property.Format == MpvNative.MPV_FORMAT_DOUBLE && property.Data != IntPtr.Zero)
                {
                    _speed = Marshal.PtrToStructure<double>(property.Data);
                    UpdateDanmakuSpeed(_speed);
                    var speed = _speed;
                    RaiseOnUi(() => SpeedChanged?.Invoke(speed));
                }
                return true;
            case "track-list":
                RefreshTracksAndInfo();
                return true;
            case "chapter-list":
                RefreshChaptersAndInfo();
                return true;
            default:
                return false;
        }
    }

    /// <summary>事件线程读取轨道/标题信息并通知 UI。</summary>
    private void RefreshTracksAndInfo()
    {
        var node = MpvNodeReader.GetProperty(_mpv, "track-list");
        var parsed = PlayerTrackListParser.Parse(node);
        _serverSubtitleTracker.ObserveTracks(parsed);
        var tracks = AttachServerSubtitleIndices(parsed);
        _tracks = tracks;
        _mediaTitle = MpvNative.GetPropertyString(_mpv, "media-title") ?? string.Empty;
        var audio = tracks.Where(t => t.Type == "audio").Select(t => $"{t.Id}:{t.Language}/{t.Codec}{(t.IsSelected ? "*" : string.Empty)}");
        var subs = tracks.Where(t => t.Type == "sub").Select(t =>
            $"{t.Id}:{t.Language}/{t.Codec}{(t.IsSelected ? "*" : string.Empty)}" +
            $"{(t.ServerStreamIndex is int streamIndex ? $"/s{streamIndex}" : string.Empty)}");
        var signature = string.Join("|", tracks.Select(t =>
            $"{t.Id}:{t.Type}:{t.Title}:{t.Language}:{t.Codec}:{t.IsDefault}:{t.IsSelected}:{t.IsExternal}:{t.IsAlbumArt}:{t.ServerStreamIndex}"));
        var detail = $"audio=[{string.Join("; ", audio)}] sub=[{string.Join("; ", subs)}] title={_mediaTitle} sig={signature}";
        if (detail != _lastTrackSignature)
        {
            _lastTrackSignature = detail;
            AppLog.Info($"轨道: {detail}");
            RaiseOnUi(() => TracksChanged?.Invoke(tracks));
        }
        ApplyPreferredSubtitleIfNeeded(tracks);
        ApplyDefaultAudioIfNeeded(tracks);
        ApplyDefaultSubtitleIfNeeded(tracks);
    }

    private void MarkPreferredSubtitleHandled()
    {
        var generation = Interlocked.Read(ref _loadGeneration);
        if (generation <= 0) return;
        Interlocked.Exchange(ref _preferredSubtitleHandledGeneration, generation);
        Interlocked.Exchange(ref _defaultSubtitleHandledGeneration, generation);
    }

    private void MarkDefaultAudioHandled()
    {
        var generation = Interlocked.Read(ref _loadGeneration);
        if (generation > 0) Interlocked.Exchange(ref _defaultAudioHandledGeneration, generation);
    }

    private bool CanApplyDefaultTrack(long handledGeneration, out long generation)
    {
        generation = _lastStartFileGeneration;
        var latest = Interlocked.Read(ref _loadGeneration);
        if (generation <= 0 || generation != latest || HasPendingLoad) return false;
        return Interlocked.Read(ref handledGeneration) != generation;
    }

    /// <summary>按设置中的默认音轨正则选择一次音轨；用户手动切换后不再覆盖。</summary>
    private void ApplyDefaultAudioIfNeeded(IReadOnlyList<PlayerTrackInfo> tracks)
    {
        if (string.IsNullOrWhiteSpace(_defaultAudioPattern)) return;
        if (!CanApplyDefaultTrack(_defaultAudioHandledGeneration, out var generation)) return;
        var track = PlayerTrackPattern.FindFirstMatch(tracks, "audio", _defaultAudioPattern);
        if (track is null) return;
        Interlocked.Exchange(ref _defaultAudioHandledGeneration, generation);
        var result = MpvNative.mpv_set_property_string(
            _mpv,
            "aid",
            track.Id.ToString(CultureInfo.InvariantCulture));
        if (result < 0)
        {
            AppLog.Warn($"应用默认音轨失败: track={track.Id} -> {MpvNative.ErrorString(result)}");
        }
        else
        {
            AppLog.Info($"已应用默认音轨: track={track.Id}");
        }
    }

    /// <summary>媒体服务器指定了内嵌默认字幕流时完全优先于正则，不回落；否则按默认字幕正则选择一次。</summary>
    private void ApplyDefaultSubtitleIfNeeded(IReadOnlyList<PlayerTrackInfo> tracks)
    {
        if (_preferredSubtitleStreamIndex is not null) return;
        if (string.IsNullOrWhiteSpace(_defaultSubtitlePattern)) return;
        if (!CanApplyDefaultTrack(_defaultSubtitleHandledGeneration, out var generation)) return;
        var track = PlayerTrackPattern.FindFirstMatch(tracks, "sub", _defaultSubtitlePattern);
        if (track is null) return;
        Interlocked.Exchange(ref _defaultSubtitleHandledGeneration, generation);
        var result = MpvNative.mpv_set_property_string(
            _mpv,
            "sid",
            track.Id.ToString(CultureInfo.InvariantCulture));
        if (result < 0)
        {
            AppLog.Warn($"应用默认字幕轨失败: track={track.Id} -> {MpvNative.ErrorString(result)}");
        }
        else
        {
            AppLog.Info($"已应用默认字幕轨: track={track.Id}");
        }
    }

    /// <summary>仅对当前已加载代次应用一次默认内嵌字幕轨；用户切换/默认外挂字幕加载后不再覆盖。</summary>
    private void ApplyPreferredSubtitleIfNeeded(IReadOnlyList<PlayerTrackInfo> tracks)
    {
        if (_preferredSubtitleStreamIndex is not int streamIndex) return;
        var generation = _lastStartFileGeneration;
        var latest = Interlocked.Read(ref _loadGeneration);
        if (generation <= 0 || generation != latest || HasPendingLoad) return;
        if (Interlocked.Read(ref _preferredSubtitleHandledGeneration) == generation) return;
        var track = PlayerTrackSelectionPolicy.FindInternalSubtitleByStreamIndex(tracks, streamIndex);
        if (track is null) return;
        Interlocked.Exchange(ref _preferredSubtitleHandledGeneration, generation);
        var result = MpvNative.mpv_set_property_string(
            _mpv,
            "sid",
            track.Id.ToString(CultureInfo.InvariantCulture));
        if (result < 0)
        {
            AppLog.Warn($"应用默认字幕轨失败: stream={streamIndex} track={track.Id} -> {MpvNative.ErrorString(result)}");
        }
        else
        {
            AppLog.Info($"已应用默认字幕轨: stream={streamIndex} -> track={track.Id}");
        }
    }
}
