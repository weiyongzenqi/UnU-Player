using UnUPlayer.App.MediaServer;

namespace UnUPlayer.App.Data;

/// <summary>将媒体服务器连接持久化委托给 SourcesStore 的 library.db 实现。</summary>
public sealed class SourcesStoreMediaServerConnectionStore : IMediaServerConnectionStore
{
    public IReadOnlyList<MediaServerConnection> LoadAll() => SourcesStore.ListMediaServerConnections();

    public void Add(MediaServerConnection connection, bool allowCleartext) =>
        SourcesStore.AddMediaServerConnection(connection, allowCleartext);

    public void Update(MediaServerConnection connection, bool allowCleartext) =>
        SourcesStore.UpdateMediaServerConnection(connection, allowCleartext);

    public void Remove(string id) => SourcesStore.RemoveMediaServerConnection(id);
}
