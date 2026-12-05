using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace HuaweiShare;

/// <summary>按行收发 UTF-8 JSON 的管道封装，读写互不阻塞。</summary>
internal sealed class LineChannel
{
    private readonly Stream _stream;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private byte[] _buffer = new byte[8192];
    private int _start;
    private int _end;

    public LineChannel(Stream stream) => _stream = stream;

    public async Task<string?> ReadLineAsync(CancellationToken token)
    {
        while (true)
        {
            for (var i = _start; i < _end; i++)
            {
                if (_buffer[i] != (byte)'\n') continue;
                var line = Encoding.UTF8.GetString(_buffer, _start, i - _start).TrimEnd('\r');
                _start = i + 1;
                return line;
            }

            if (_start > 0)
            {
                Buffer.BlockCopy(_buffer, _start, _buffer, 0, _end - _start);
                _end -= _start;
                _start = 0;
            }
            if (_end == _buffer.Length)
            {
                var bigger = new byte[_buffer.Length * 2];
                Buffer.BlockCopy(_buffer, 0, bigger, 0, _end);
                _buffer = bigger;
            }

            var read = await _stream.ReadAsync(_buffer.AsMemory(_end), token).ConfigureAwait(false);
            if (read <= 0) return null;
            _end += read;
        }
    }

    public async Task WriteLineAsync(string line, CancellationToken token = default)
    {
        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        await _writeLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await _stream.WriteAsync(bytes, token).ConfigureAwait(false);
            await _stream.FlushAsync(token).ConfigureAwait(false);
        }
        finally { _writeLock.Release(); }
    }

    /// <summary>同步写一行，用于消息泵线程上的广播（管道缓冲足够，一般不会阻塞）。</summary>
    public void WriteLine(string line)
    {
        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        lock (_writeLock)
        {
            _stream.Write(bytes, 0, bytes.Length);
            _stream.Flush();
        }
    }
}

/// <summary>后台 daemon 侧的一个界面连接。</summary>
public sealed class HubClient
{
    private readonly LineChannel _channel;

    public string Id { get; } = Guid.NewGuid().ToString("N");
    public bool IsUi { get; set; }

    internal HubClient(Stream stream) => _channel = new LineChannel(stream);

    public void Send(string json)
    {
        try { _channel.WriteLine(json); } catch { }
    }

    internal LineChannel Channel => _channel;
}

/// <summary>daemon 广播给所有界面进程的命名管道服务。</summary>
public sealed class EventHub : IDisposable
{
    public const string PipeName = "HuaweiShare.Desktop.Events";

    private readonly List<HubClient> _clients = new();
    private readonly object _gate = new();
    private readonly CancellationTokenSource _cancellation = new();

    public event Action<HubClient, JsonElement>? CommandReceived;
    public event Action<HubClient>? ClientConnected;

    public EventHub() => _ = AcceptAsync();

    public bool HasUi
    {
        get { lock (_gate) return _clients.Any(c => c.IsUi); }
    }

    private async Task AcceptAsync()
    {
        while (!_cancellation.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = new NamedPipeServerStream(PipeName, PipeDirection.InOut, 8,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                await server.WaitForConnectionAsync(_cancellation.Token);
                var client = new HubClient(server);
                lock (_gate) _clients.Add(client);
                try { ClientConnected?.Invoke(client); } catch { }
                _ = Task.Run(() => ReadAsync(client, server));
                server = null; // 连接已交给读取循环管理
            }
            catch (OperationCanceledException) { break; }
            catch { await Task.Delay(300); }
            finally { server?.Dispose(); }
        }
    }

    private async Task ReadAsync(HubClient client, NamedPipeServerStream server)
    {
        try
        {
            while (!_cancellation.IsCancellationRequested)
            {
                var line = await client.Channel.ReadLineAsync(_cancellation.Token);
                if (line is null) break;
                if (string.IsNullOrWhiteSpace(line)) continue;
                JsonElement element;
                try { element = JsonDocument.Parse(line).RootElement; }
                catch { continue; }
                try { CommandReceived?.Invoke(client, element); } catch { }
            }
        }
        catch { }
        finally
        {
            lock (_gate) _clients.Remove(client);
            try { server.Dispose(); } catch { }
        }
    }

    public void Broadcast(string json)
    {
        HubClient[] copy;
        lock (_gate) copy = _clients.ToArray();
        foreach (var client in copy) client.Send(json);
    }

    public void SendTo(HubClient client, string json) => client.Send(json);

    public void Dispose()
    {
        Broadcast("{\"event\":\"closing\"}");
        _cancellation.Cancel();
    }
}
