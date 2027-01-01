using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace Kvm.Core;

public sealed record DesktopInfo(string Name, string Address, int TcpPort, bool Paired);

public static class DiscoveryProtocol
{
    public static readonly byte[] Request = Encoding.ASCII.GetBytes("KVMDISC1");
    public static readonly byte[] ResponsePrefix = Encoding.ASCII.GetBytes("KVMRESP1");

    public static byte[] BuildResponse(string name, int tcpPort, bool paired)
    {
        var nameBytes = Encoding.UTF8.GetBytes(name ?? "");
        if (nameBytes.Length > 100) nameBytes = nameBytes[..100];
        var buf = new byte[8 + 2 + 1 + nameBytes.Length + 1];
        ResponsePrefix.CopyTo(buf, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(8), (ushort)tcpPort);
        buf[10] = (byte)nameBytes.Length;
        nameBytes.CopyTo(buf, 11);
        buf[11 + nameBytes.Length] = (byte)(paired ? 1 : 0);
        return buf;
    }

    public static bool TryParseResponse(ReadOnlySpan<byte> data, string address, out DesktopInfo info)
    {
        info = null!;
        if (data.Length < 12 || !data.Slice(0, 8).SequenceEqual(ResponsePrefix)) return false;
        int port = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(8));
        int nameLen = data[10];
        if (data.Length < 12 + nameLen) return false;
        var name = Encoding.UTF8.GetString(data.Slice(11, nameLen));
        bool paired = data[11 + nameLen] != 0;
        info = new DesktopInfo(name, address, port, paired);
        return true;
    }
}

/// <summary>被控端：回应局域网内的发现广播。</summary>
public sealed class DiscoveryResponder : IDisposable
{
    private readonly UdpClient _udp;
    private readonly string _name;
    private readonly int _tcpPort;
    private readonly Func<bool> _paired;
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;

    public DiscoveryResponder(int udpPort, string name, int tcpPort, Func<bool> paired)
    {
        _name = name;
        _tcpPort = tcpPort;
        _paired = paired;
        _udp = new UdpClient();
        _udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _udp.Client.Bind(new IPEndPoint(IPAddress.Any, udpPort));
        _udp.EnableBroadcast = true;
    }

    public void Start()
    {
        _loop ??= Task.Run(() => LoopAsync(_cts.Token));
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var result = await _udp.ReceiveAsync(ct).ConfigureAwait(false);
                if (result.Buffer.Length == DiscoveryProtocol.Request.Length &&
                    result.Buffer.AsSpan().SequenceEqual(DiscoveryProtocol.Request))
                {
                    var resp = DiscoveryProtocol.BuildResponse(_name, _tcpPort, _paired());
                    await _udp.SendAsync(resp.AsMemory(), result.RemoteEndPoint, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                if (ct.IsCancellationRequested) break;
                try { await Task.Delay(50, ct).ConfigureAwait(false); } catch { break; }
            }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _udp.Dispose(); } catch { }
        _cts.Dispose();
    }
}

/// <summary>控制端：广播发现局域网内的被控端。</summary>
public static class DiscoveryClient
{
    public static async Task<IReadOnlyList<DesktopInfo>> DiscoverAsync(
        int udpPort, TimeSpan timeout, CancellationToken ct = default)
    {
        var found = new Dictionary<string, DesktopInfo>();
        using var udp = new UdpClient();
        udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        udp.EnableBroadcast = true;
        udp.Client.Bind(new IPEndPoint(IPAddress.Any, 0));

        var targets = new List<IPEndPoint>
        {
            new(IPAddress.Broadcast, udpPort),
            new(IPAddress.Loopback, udpPort),
        };
        foreach (var bc in SubnetBroadcasts()) targets.Add(new IPEndPoint(bc, udpPort));

        foreach (var ep in targets)
        {
            try { await udp.SendAsync(DiscoveryProtocol.Request.AsMemory(), ep, ct).ConfigureAwait(false); }
            catch (SocketException) { }
        }

        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero) break;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(remaining);
            try
            {
                var res = await udp.ReceiveAsync(cts.Token).ConfigureAwait(false);
                var addr = res.RemoteEndPoint.Address.ToString();
                if (DiscoveryProtocol.TryParseResponse(res.Buffer, addr, out var info))
                    found[info.Address + ":" + info.TcpPort] = info;
            }
            catch (OperationCanceledException)
            {
                if (ct.IsCancellationRequested) throw;
                break; // 超时，返回已发现的
            }
            catch (SocketException)
            {
                break;
            }
        }

        return found.Values.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static IEnumerable<IPAddress> SubnetBroadcasts()
    {
        var list = new List<IPAddress>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    if (ua.IPv4Mask is null) continue;
                    var ip = ua.Address.GetAddressBytes();
                    var mask = ua.IPv4Mask.GetAddressBytes();
                    var bc = new byte[4];
                    for (int i = 0; i < 4; i++) bc[i] = (byte)(ip[i] | ~mask[i]);
                    list.Add(new IPAddress(bc));
                }
            }
        }
        catch
        {
            // 枚举网卡失败时只依赖全局广播
        }
        return list;
    }
}
