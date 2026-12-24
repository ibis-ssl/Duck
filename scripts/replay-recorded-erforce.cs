#:property PublishAot=false
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length != 2)
{
    Console.Error.WriteLine("Usage: dotnet replay-recorded-erforce.cs -- <vision.log.gz> <output prefix>");
    return 2;
}

// Run only in the dedicated internal container namespace, with no default route.
// Require a single non-loopback interface and an explicit route for the multicast group.
if (!OperatingSystem.IsLinux()) throw new InvalidOperationException("Use an isolated Linux container.");
var interfaces = NetworkInterface.GetAllNetworkInterfaces()
    .Where(n => n.NetworkInterfaceType != NetworkInterfaceType.Loopback).ToArray();
if (interfaces.Length != 1 || interfaces[0].Name != "eth0")
    throw new InvalidOperationException("The isolated namespace must have only eth0.");
var routes = File.ReadLines("/proc/net/route").Skip(1)
    .Select(line => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToArray();
if (routes.Any(route => route[1] == "00000000")
    || !routes.Any(route => route[0] == "eth0" && route[1] == "021705E0" && route[7] == "FFFFFFFF"))
    throw new InvalidOperationException("Require the dedicated multicast route and no default route.");
foreach (string suffix in new[]{".frames.csv", ".robots.csv", ".sends.csv"})
    if (File.Exists(args[1] + suffix)) throw new IOException("Output already exists.");

var packets = new List<Packet>();
using (var input = new GZipStream(File.OpenRead(args[0]), CompressionMode.Decompress))
{
    byte[] magic = new byte[16];
    input.ReadExactly(magic);
    if (!magic.AsSpan(0, 12).SequenceEqual("SSL_LOG_FILE"u8)
        || BinaryPrimitives.ReadInt32BigEndian(magic.AsSpan(12)) != 1)
        throw new InvalidDataException("Unsupported SSL log.");
    byte[] header = new byte[16];
    while (input.ReadByte() is var first && first >= 0)
    {
        header[0] = (byte)first;
        input.ReadExactly(header.AsSpan(1));
        long time = BinaryPrimitives.ReadInt64BigEndian(header);
        int type = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(8));
        int size = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(12));
        if (size < 0 || size > 16_777_216) throw new InvalidDataException("SSL record size.");
        byte[] data = new byte[size];
        input.ReadExactly(data);
        if (type == 4) packets.Add(new(time, data));
    }
}
if (packets.Count == 0) throw new InvalidDataException("Vision packets=0.");

var group = IPAddress.Parse("224.5.23.2");
var ip = interfaces[0].GetIPProperties().UnicastAddresses
    .Single(x => x.Address.AddressFamily == AddressFamily.InterNetwork).Address;
using var receiverSocket = new UdpClient(AddressFamily.InterNetwork);
receiverSocket.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
receiverSocket.Client.Bind(new IPEndPoint(IPAddress.Any, 11010));
receiverSocket.JoinMulticastGroup(group, ip);
using var sender = new UdpClient(AddressFamily.InterNetwork);
sender.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, ip.GetAddressBytes());
sender.MulticastLoopback = true;
var endpoint = new IPEndPoint(group, 10020);
using var cts = new CancellationTokenSource();
using var frames = new StreamWriter(args[1] + ".frames.csv");
using var robots = new StreamWriter(args[1] + ".robots.csv");
using var sends = new StreamWriter(args[1] + ".sends.csv");
frames.WriteLine("replay_rx_ns,tracker_timestamp_s,frame,source,uuid,robot_count");
robots.WriteLine("replay_rx_ns,tracker_timestamp_s,frame,source,uuid,team,id,x_m,y_m,vx_mps,vy_mps,visibility");
sends.WriteLine("original_receipt_ns,replay_send_ns,source_capture_s,source_sent_s,camera,geometry,sha256");

long firstTime = packets[0].Time;
long startTicks = Stopwatch.GetTimestamp();
long wallStart = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000L;
long NowOriginal() => firstTime + (long)(Stopwatch.GetElapsedTime(startTicks).TotalSeconds * 1e9);
int outputs = 0, rows = 0;
var receiver = Task.Run(async () =>
{
    try
    {
        while (!cts.IsCancellationRequested)
        {
            var result = await receiverSocket.ReceiveAsync(cts.Token);
            long time = NowOriginal();
            var wrapper = Fields(result.Buffer);
            string uuid = Str(wrapper, 1), source = Str(wrapper, 2);
            var frame = wrapper.FirstOrDefault(x => x.Number == 3 && x.Wire == 2);
            if (frame.Data is null) continue;
            if (source != "ER-FORCE")
                throw new InvalidDataException("Unexpected tracker source: " + source);
            var fields = Fields(frame.Data);
            double timestamp = Dbl(fields, 2);
            uint number = (uint)Int(fields, 1);
            var bots = fields.Where(x => x.Number == 4 && x.Wire == 2).ToArray();
            frames.WriteLine(string.Join(",", time, timestamp, number, source, uuid, bots.Length));
            outputs++;
            foreach (var bot in bots)
            {
                var fieldsBot = Fields(bot.Data!);
                var id = Fields(Blob(fieldsBot, 1));
                var pos = Fields(Blob(fieldsBot, 2));
                var vel = Fields(Blob(fieldsBot, 4));
                robots.WriteLine(string.Join(",", time, timestamp, number, source, uuid,
                    Int(id, 2), Int(id, 1), Float(pos, 1), Float(pos, 2),
                    Float(vel, 1), Float(vel, 2), Float(fieldsBot, 6)));
                rows++;
            }
        }
    }
    catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
});

long previous = firstTime, regressions = 0, maxLate = 0;
foreach (var packet in packets)
{
    if (packet.Time < previous) regressions++;
    previous = packet.Time;
    while (true)
    {
        var remaining = packet.Time - NowOriginal();
        if (remaining <= 0) break;
        if (remaining > 2_000_000) await Task.Delay(TimeSpan.FromMilliseconds(remaining / 1e6 - 1));
        else Thread.SpinWait(32);
    }
    long sendTime = NowOriginal();
    maxLate = Math.Max(maxLate, sendTime - packet.Time);
    sender.Send(packet.Data, packet.Data.Length, endpoint);
    var fields = Fields(packet.Data);
    var detection = Fields(Blob(fields, 1));
    bool geometry = fields.Any(x => x.Number == 2 && x.Wire == 2);
    sends.WriteLine(string.Join(",", packet.Time, sendTime, Dbl(detection, 2), Dbl(detection, 3),
        Int(detection, 4), geometry, Convert.ToHexString(SHA256.HashData(packet.Data))));
}
await Task.Delay(1500);
cts.Cancel();
await receiver;
if (outputs == 0) throw new InvalidOperationException("No official tracker output.");
Console.WriteLine($"sent={packets.Count} outputFrames={outputs} outputRobots={rows} captureAnchorOriginalNs={firstTime} replayWallStartNs={wallStart} maxSendLateNs={maxLate} recordedRegressions={regressions}");
return 0;

static ulong Var(BinaryReader reader)
{
    ulong value = 0;
    for (int i = 0; i < 10; i++)
    {
        byte next = reader.ReadByte();
        value |= (ulong)(next & 127) << (7 * i);
        if ((next & 128) == 0) return value;
    }
    throw new InvalidDataException("Invalid protobuf varint.");
}

static List<Field> Fields(byte[] bytes)
{
    var list = new List<Field>();
    using var reader = new BinaryReader(new MemoryStream(bytes));
    while (reader.BaseStream.Position < reader.BaseStream.Length)
    {
        ulong key = Var(reader);
        int number = (int)(key >> 3), wire = (int)(key & 7);
        ulong value = 0;
        byte[]? data = null;
        switch (wire)
        {
            case 0: value = Var(reader); break;
            case 1: value = reader.ReadUInt64(); break;
            case 2:
                int size = checked((int)Var(reader));
                data = reader.ReadBytes(size);
                if (data.Length != size) throw new EndOfStreamException();
                break;
            case 5: value = reader.ReadUInt32(); break;
            default: throw new InvalidDataException("Unsupported protobuf wire type.");
        }
        list.Add(new(number, wire, value, data));
    }
    return list;
}

static byte[] Blob(List<Field> fields, int n) =>
    fields.FirstOrDefault(x => x.Number == n && x.Wire == 2).Data ?? [];
static string Str(List<Field> fields, int n) => Encoding.UTF8.GetString(Blob(fields, n));
static ulong Int(List<Field> fields, int n) =>
    fields.FirstOrDefault(x => x.Number == n && x.Wire == 0).Value;
static double Dbl(List<Field> fields, int n) =>
    fields.Any(x => x.Number == n && x.Wire == 1)
        ? BitConverter.UInt64BitsToDouble(fields.First(x => x.Number == n && x.Wire == 1).Value)
        : double.NaN;
static float Float(List<Field> fields, int n) =>
    fields.Any(x => x.Number == n && x.Wire == 5)
        ? BitConverter.UInt32BitsToSingle((uint)fields.First(x => x.Number == n && x.Wire == 5).Value)
        : float.NaN;

record Packet(long Time, byte[] Data);
readonly record struct Field(int Number, int Wire, ulong Value, byte[]? Data);
