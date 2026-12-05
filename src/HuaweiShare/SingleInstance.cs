using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace HuaweiShare;

public sealed record AppCommand(string Action, string[]? Files);

public sealed class SingleInstanceServer : IDisposable
{
    private readonly Mutex _mutex;
    private readonly CancellationTokenSource _cancellation = new();
    private bool _started;
    public bool IsPrimary { get; }
    public event Action<AppCommand>? CommandReceived;

    public SingleInstanceServer()
    {
        _mutex = new Mutex(true, @"Local\HuaweiShare.Desktop.SingleInstance", out var created);
        IsPrimary = created;
    }

    /// <summary>必须先挂好 CommandReceived，再开始监听，避免启动瞬间丢命令。</summary>
    public void Start()
    {
        if (!IsPrimary || _started) return;
        _started = true;
        _ = ListenAsync();
    }

    private async Task ListenAsync()
    {
        while (!_cancellation.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream("HuaweiShare.Desktop.Commands", PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                await server.WaitForConnectionAsync(_cancellation.Token);
                using var reader = new StreamReader(server, Encoding.UTF8);
                var text = await reader.ReadToEndAsync();
                var command = JsonSerializer.Deserialize<AppCommand>(text);
                if (command is not null) CommandReceived?.Invoke(command);
            }
            catch (OperationCanceledException) { break; }
            catch { await Task.Delay(300); }
        }
    }

    public static bool Send(AppCommand command)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", "HuaweiShare.Desktop.Commands", PipeDirection.Out);
            client.Connect(1200);
            using var writer = new StreamWriter(client, new UTF8Encoding(false)) { AutoFlush = true };
            writer.Write(JsonSerializer.Serialize(command));
            return true;
        }
        catch { return false; }
    }

    public void Dispose()
    {
        _cancellation.Cancel();
        if (IsPrimary) _mutex.ReleaseMutex();
        _mutex.Dispose();
        _cancellation.Dispose();
    }
}
