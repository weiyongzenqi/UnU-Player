using System.Net;
using System.Net.Sockets;
using System.Text;

namespace UnUPlayer.App.Tests;

internal sealed record TestRequest(
    string Method,
    string Path,
    Dictionary<string, string> Headers,
    string Body);

internal sealed record TestResponse(
    int StatusCode,
    string Reason,
    string Body = "",
    Dictionary<string, string>? Headers = null,
    bool OmitContentLength = false,
    int BodyStallMs = 0)
{
    public IReadOnlyDictionary<string, string> ResponseHeaders =>
        Headers ?? new Dictionary<string, string>();
}

internal sealed class LocalHttpServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cts = new();
    private readonly Func<TestRequest, TestResponse> _handler;
    private readonly Task _loop;

    public LocalHttpServer(Func<TestRequest, TestResponse> handler)
    {
        _handler = handler;
        _listener.Start();
        var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        Origin = $"http://127.0.0.1:{port}";
        _loop = Task.Run(AcceptLoopAsync);
    }

    public string Origin { get; }

    public List<TestRequest> Requests { get; } = [];

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            try
            {
                await HandleClientAsync(client, _cts.Token);
            }
            catch
            {
                try { client.Close(); } catch { }
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            var stream = client.GetStream();
            var headerBytes = new List<byte>();
            var one = new byte[1];
            while (true)
            {
                var read = await stream.ReadAsync(one.AsMemory(0, 1), ct);
                if (read <= 0) return;
                headerBytes.Add(one[0]);
                var count = headerBytes.Count;
                if (count >= 4 &&
                    headerBytes[count - 4] == (byte)'\r' &&
                    headerBytes[count - 3] == (byte)'\n' &&
                    headerBytes[count - 2] == (byte)'\r' &&
                    headerBytes[count - 1] == (byte)'\n')
                {
                    break;
                }
            }

            var headerText = Encoding.ASCII.GetString(headerBytes.ToArray());
            var lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0) return;
            var parts = lines[0].Split(' ', 3);
            if (parts.Length < 2) return;
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in lines.Skip(1))
            {
                var separator = line.IndexOf(':');
                if (separator > 0)
                {
                    headers[line[..separator].Trim()] = line[(separator + 1)..].Trim();
                }
            }
            var bodyLength = headers.TryGetValue("Content-Length", out var lengthText) &&
                             int.TryParse(lengthText, out var parsedLength)
                ? parsedLength
                : 0;
            var bodyBytes = new byte[bodyLength];
            var offset = 0;
            while (offset < bodyLength)
            {
                var read = await stream.ReadAsync(bodyBytes.AsMemory(offset, bodyLength - offset), ct);
                if (read <= 0) break;
                offset += read;
            }
            var request = new TestRequest(
                parts[0],
                parts[1],
                headers,
                Encoding.UTF8.GetString(bodyBytes, 0, offset));
            lock (Requests) Requests.Add(request);
            var response = _handler(request);
            var responseBody = Encoding.UTF8.GetBytes(response.Body);
            var builder = new StringBuilder();
            builder.Append($"HTTP/1.1 {response.StatusCode} {response.Reason}\r\n");
            if (!response.OmitContentLength)
            {
                builder.Append($"Content-Length: {responseBody.Length}\r\n");
            }
            builder.Append("Connection: close\r\n");
            foreach (var (name, value) in response.ResponseHeaders)
            {
                builder.Append($"{name}: {value}\r\n");
            }
            builder.Append("\r\n");
            await stream.WriteAsync(Encoding.ASCII.GetBytes(builder.ToString()), ct);
            if (response.BodyStallMs > 0)
            {
                await Task.Delay(response.BodyStallMs, ct);
            }
            if (responseBody.Length > 0) await stream.WriteAsync(responseBody, ct);
            await stream.FlushAsync(ct);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        try { await _loop; } catch { }
        _cts.Dispose();
    }
}
