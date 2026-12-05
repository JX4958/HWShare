using HuaweiShare;
using HuaweiShare.Protocol;

namespace ProtocolHarness;

internal static class Program
{
    private static string _folder = Path.Combine(Path.GetTempPath(), "hwshare-recv");
    private static bool _accept = true;

    private static async Task<int> Main(string[] args)
    {
        if (args.Contains("--gcm"))
        {
            var key = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
            var nonce = Enumerable.Range(100, 16).Select(i => (byte)i).ToArray();
            var plain = System.Text.Encoding.ASCII.GetBytes("anDrop GCM vector 0123456789");
            var aad = System.Text.Encoding.ASCII.GetBytes(new string('A', 64));
            Print(Convert.ToHexString(Gcm.Encrypt(key, nonce, plain, aad)));
            var sealedBytes = Gcm.Encrypt(key, nonce, plain, aad);
            Print("roundtrip=" + Convert.ToHexString(Gcm.Decrypt(key, nonce, sealedBytes[..^16], sealedBytes[^16..], aad, "bad"))
                .Equals(Convert.ToHexString(plain)));
            return 0;
        }
        if (args.Contains("--dfiletest"))
        {
            var key = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
            var frame = Dfile.EncryptControl(key, Dfile.Packet(6, 0, 1, new byte[] { 0, 1 }));
            File.WriteAllBytes(Argument(args, "--output") ?? "dfile-done.bin", frame);
            Print(Convert.ToHexString(frame));
            return 0;
        }
        var address = Argument(args, "--address") ?? "192.168.1.2";
        var prefix = int.TryParse(Argument(args, "--prefix"), out var p) ? p : 24;
        var name = Argument(args, "--name") ?? "HWShare-Test-PC";
        _folder = Argument(args, "--folder") ?? _folder;
        _accept = !args.Contains("--reject");
        Directory.CreateDirectory(_folder);
        var settings = new SettingsStore { Value = { DeviceName = name, DownloadFolder = _folder } };
        using var protocol = new HuaweiProtocol(settings, address, prefix, "test");
        protocol.PeerFound += item => Print($"peer {item.Id} {item.Name} {item.Model} port={item.Port}");
        protocol.PeerLost += id => Print($"peer_gone {id}");
        protocol.ReceiveAsked += request =>
        {
            Print($"asked {request.Id} {request.Sender} files={request.Count} bytes={request.Total}");
            _ = Task.Run(async () =>
            {
                await Task.Delay(300);
                protocol.Answer(request.Id, _accept);
            });
        };
        protocol.ReceiveChanged += update =>
            Print($"receive {update.Id} {update.State} {update.Done}/{update.Total} {update.Message} names={string.Join(",", update.Names ?? Array.Empty<string>())}");
        protocol.SendChanged += update =>
            Print($"send {update.Id} {update.State} {update.Done}/{update.Total} {update.Message}");
        protocol.Diagnostic += message => Print("diag " + message);

        await protocol.StartAsync();
        Print($"listening on port {protocol.ListenPort}");
        Print("ready");

        var send = Argument(args, "--send");
        if (send is not null)
        {
            var parts = send.Split('|');
            var peer = new LanPeer("huawei:test", parts[0], int.Parse(parts[1]), "Test Phone", "Huawei", "phone", DateTime.UtcNow);
            var files = args.SkipWhile(a => a != "--send").Skip(2).ToArray();
            var session = new SendSession(protocol, protocol.TestIdentity, protocol.TestNetwork, peer, files);
            session.Progress += (done, total) => Print($"progress {done}/{total}");
            session.Log += message => Print("send " + message);
            try
            {
                await session.RunAsync(CancellationToken.None);
                Print("send complete");
            }
            catch (Exception ex)
            {
                Print("send failed: " + ex.Message);
                return 1;
            }
            return 0;
        }

        var lifetime = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; lifetime.Cancel(); };
        try { await Task.Delay(Timeout.Infinite, lifetime.Token); }
        catch (OperationCanceledException) { }
        await protocol.StopAsync();
        return 0;
    }

    private static string? Argument(string[] args, string name)
    {
        var index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }

    private static void Print(string message) => Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {message}");
}


