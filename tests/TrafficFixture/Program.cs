using System.Net;
using System.Net.Sockets;

// No remote-address, port, path, credential, service or ETW options.
if (args.Length>1 || (args.Length==1 && args[0]!="--observe"))
{
    Console.Error.WriteLine("Usage: TrafficFixture [--observe]");
    return 2;
}
bool observe=args.Length==1;
const int chunk=1024, packets=1024;
long totalSent=0,totalRead=0;
Console.WriteLine($"Loopback only | PID {Environment.ProcessId} | {DateTime.UtcNow:O}");
if(observe)await Task.Delay(4000);
int failed=0;
foreach(var ip in new[]{IPAddress.Loopback,IPAddress.IPv6Loopback})
foreach(var proto in new[]{ProtocolType.Tcp,ProtocolType.Udp})
{
    long sent=0,received=0;
    try
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(20));
        CancellationToken ct=timeout.Token;
        using var sink=Bind(ip,proto);
        using var source=Bind(ip,proto);
        if(proto==ProtocolType.Tcp)sink.Listen(1);
        else sink.Connect(source.LocalEndPoint!);
        await source.ConnectAsync(sink.LocalEndPoint!,ct);
        using var accepted=proto==ProtocolType.Tcp ? await sink.AcceptAsync(ct) : null;
        var reader=accepted??sink;
        if (!source.LocalEndPoint!.Equals(reader.RemoteEndPoint) || !source.RemoteEndPoint!.Equals(reader.LocalEndPoint))
            throw new IOException("unexpected endpoint");
        var payload=new byte[chunk];
        var actual=new byte[chunk];
        new Random(17).NextBytes(payload);
        for(int i=0;i<packets;i++)
        {
            BitConverter.TryWriteBytes(payload.AsSpan(),i);
            int offset=0;
            while(offset<chunk)
            {
                int n=await source.SendAsync(payload.AsMemory(offset),SocketFlags.None,ct);
                sent+=n;
                if(n<=0 || (proto==ProtocolType.Udp&&n!=chunk))throw new IOException("incomplete send");
                offset+=n;
            }
            offset=0;
            while(offset<chunk)
            {
                int n=await reader.ReceiveAsync(actual.AsMemory(offset),SocketFlags.None,ct);
                received+=n;
                if(n<=0 || (proto==ProtocolType.Udp&&n!=chunk))throw new IOException("incomplete receive");
                offset+=n;
            }
            if(!actual.AsSpan().SequenceEqual(payload))throw new IOException("payload mismatch");
            if(observe && i%32==31)await Task.Delay(125,ct);
        }
        Console.WriteLine($"PASS {ip} {proto} sent={sent} received={received} verified={packets} chunks");
    }
    catch(Exception ex)
    {
        failed++;
        Console.WriteLine($"FAIL {ip} {proto} sent={sent} received={received} {ex.Message}");
    }
    totalSent+=sent;totalRead+=received;
}
Console.WriteLine($"Total sent={totalSent} received={totalRead} failed={failed}");
if(observe)await Task.Delay(5000);
return failed==0 ? 0 : 1;

static Socket Bind(IPAddress ip,ProtocolType protocol)
{
    if(!IPAddress.IsLoopback(ip))throw new ArgumentException("loopback only");
    var s=new Socket(ip.AddressFamily, protocol==ProtocolType.Tcp?SocketType.Stream:SocketType.Dgram,protocol);
    try
    {
        if(ip.AddressFamily==AddressFamily.InterNetworkV6)s.DualMode=false;
        if(protocol==ProtocolType.Tcp)s.NoDelay=true;
        s.ExclusiveAddressUse=true;
        s.Bind(new IPEndPoint(ip,0));
        return s;
    }
    catch{ s.Dispose(); throw; }
}
