namespace HuaweiShare;

/// <summary>界面层使用的互传接口；常驻后台由 TransferService 实现，界面进程由 DaemonClient 实现。</summary>
public interface ITransferApi
{
    event Action<DeviceItem>? PeerFound;
    event Action<string>? PeerLost;
    event Action<ReceiveRequest>? ReceiveAsked;
    event Action<ReceiveUpdate>? ReceiveChanged;
    event Action<SendUpdate>? SendChanged;
    event Action<string>? StatusChanged;
    event Action<string>? Diagnostic;

    bool IsRunning { get; }
    string NetworkText { get; }
    IReadOnlyList<DeviceItem> Peers { get; }

    Task ApplySettingsAsync();
    Task BeginDiscoveryAsync();
    Task EndDiscoveryAsync();
    Task RespondAsync(string id, bool accept);
    Task CancelAsync(string id);
    Task SendAsync(string id, string peer, IReadOnlyList<string> files);
}
