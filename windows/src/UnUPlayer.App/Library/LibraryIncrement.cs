using UnUPlayer.App.Media;

namespace UnUPlayer.App.Library;

internal sealed record SourceNfoIdentity(long? TmdbId, string Title, int? Year)
{
    // 两份 NFO 都无可靠 ID 时，至少要求原始标题一致且年份不冲突。
    internal bool Matches(SourceNfoIdentity? other) => other is not null && TmdbId == other.TmdbId &&
        (TmdbId.HasValue || (string.Equals(Title, other.Title, StringComparison.OrdinalIgnoreCase) &&
        (Year is null || other.Year is null || Year == other.Year)));
}

/// <summary>增量只保存已占用的目录、文件路径、编号与记录身份，不载入剧情、图片或播放凭据。</summary>
internal sealed class LibraryIncrement(MediaSourceKind kind)
{
    private readonly StringComparer _paths = kind == MediaSourceKind.WebDav
        ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
    private readonly Dictionary<string, KnownShow> _shows = new(kind == MediaSourceKind.WebDav
        ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, KnownShow?> _seasonOwners = new(kind == MediaSourceKind.WebDav
        ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);

    private string Key(string path) => kind == MediaSourceKind.Local ? path : path.TrimEnd('/');

    internal KnownShow? Find(string path) => _shows.GetValueOrDefault(Key(path));

    // 季目录后来出现独立 tvshow.nfo 时不可将同一批视频再登记为另一部节目。
    internal bool HasOtherOwner(string path, KnownShow? owner) =>
        _seasonOwners.TryGetValue(Key(path), out var previous) && (previous is null || previous != owner);

    internal KnownShow Add(string id, string path, bool anchor, SourceNfoIdentity? identity)
    {
        var show = new KnownShow(id, path, _paths, anchor, identity);
        if (!_shows.TryAdd(Key(path), show)) throw new InvalidDataException("番剧路径冲突，请全量扫描");
        return show;
    }

    internal KnownSeason AddSeason(KnownShow show, string id, int number, string path)
    {
        var key = Key(path);
        if (!_seasonOwners.TryAdd(key, show) && _seasonOwners[key] != show) _seasonOwners[key] = null;
        var season = new KnownSeason(id, number, path, _paths);
        show.Seasons.Add(number, season);
        return season;
    }

    internal sealed class KnownShow(string id, string path, StringComparer comparer, bool anchor, SourceNfoIdentity? identity)
    {
        internal string Id { get; } = id;
        internal string Path { get; } = path;
        internal Dictionary<int, KnownSeason> Seasons { get; } = [];
        internal KnownSeason? At(string path) =>
            Seasons.Values.FirstOrDefault(item => comparer.Equals(item.Path.TrimEnd('/'), path.TrimEnd('/')));

        internal bool SameSource(LibraryScanMode? mode, SourceNfoIdentity? candidate) => mode switch
        {
            LibraryScanMode.Anchor => anchor,
            LibraryScanMode.Nfo => identity?.Matches(candidate) == true,
            _ => false,
        };

        // 同季换目录或同目录换季号需要完整重算。增量不得将两套编号拼在一起。
        internal bool Accepts(ScannedSeason season) =>
            At(season.SeasonPath) == Seasons.GetValueOrDefault(season.SeasonNumber);
    }

    internal sealed class KnownSeason(string id, int number, string path, StringComparer comparer)
    {
        internal string Id { get; } = id;
        internal int Number { get; } = number;
        internal string Path { get; } = path;
        internal Dictionary<string, int> Episodes { get; } = new(comparer);
    }
}
