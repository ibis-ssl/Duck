using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using Duck.Testing.DevelopmentUdpTransfer;

const string trackerSenderEvidencePath = "/tmp/duck-tracker-relay-sender.txt";

if (!OperatingSystem.IsLinux())
    throw new PlatformNotSupportedException("The container entry point requires Linux.");

if (args.Length is 2 or 4 or 6 && args[0] == "--send-simulator-control" &&
    (args.Length == 2 || args[2] == "--expected-netns") &&
    (args.Length != 6 || args[4] == "--expected-pidns"))
{
    var encoded = args[1];
    byte[] datagram;
    try { datagram = Convert.FromBase64String(encoded); }
    catch (FormatException)
    {
        Console.Error.WriteLine("Simulator control payload must be base64.");
        return 2;
    }
    if (datagram.Length is 0 or > 65507)
    {
        Console.Error.WriteLine("Simulator control payload must be one IPv4 UDP datagram.");
        return 2;
    }

    // The guarded match path pins the transfer container and verifies the network namespace
    // inside the actual dispatch process before opening the socket.
    if (args.Length >= 4 && !UdpTransfer.MatchesNetworkNamespace(args[3], new FileInfo("/proc/self/ns/net").LinkTarget))
    {
        Console.Error.WriteLine("Simulator control namespace did not match the verified test namespace.");
        return 3;
    }
    // Linux terminates all members of the target PID namespace when its init dies.
    // A replacement Simulator cannot inherit the old transfer process's PID namespace.
    if (args.Length == 6 && !UdpTransfer.MatchesProcessNamespace(args[5], new FileInfo("/proc/self/ns/pid").LinkTarget))
    {
        Console.Error.WriteLine("Simulator control process namespace did not match the verified Simulator.");
        return 3;
    }
    using var sender = new UdpClient(AddressFamily.InterNetwork);
    await sender.SendAsync(datagram, new IPEndPoint(IPAddress.Loopback, 10300));
    return 0;
}

if (args is ["--observe-tracker-evidence"])
{
    var trackerInterface = NetworkInterface.GetAllNetworkInterfaces().Single(nic => nic.Name == "eth0");
    var trackerInterfaceAddress = trackerInterface.GetIPProperties().UnicastAddresses
        .Select(address => address.Address)
        .First(address => address.AddressFamily == AddressFamily.InterNetwork);
    using var observer = UdpTransfer.ListenMulticast(UdpTransfer.Tracker, trackerInterfaceAddress, UdpTransfer.Tracker.Address);
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
    try
    {
        var datagram = await observer.ReceiveAsync(timeout.Token);
        var receivedAtUtc = DateTimeOffset.UtcNow;
        var sender = datagram.RemoteEndPoint.ToString();
        var expectedSender = File.Exists(trackerSenderEvidencePath)
            ? File.ReadAllText(trackerSenderEvidencePath)
            : null;
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            datagramBase64 = Convert.ToBase64String(datagram.Buffer),
            receivedAtUtc,
            receiver = UdpTransfer.Tracker.ToString(),
            sender,
            expectedSender,
        }));
        return 0;
    }
    catch (OperationCanceledException) when (timeout.IsCancellationRequested)
    {
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            datagramBase64 = (string?)null,
            receivedAtUtc = (DateTimeOffset?)null,
            receiver = UdpTransfer.Tracker.ToString(),
            sender = (string?)null,
            expectedSender = File.Exists(trackerSenderEvidencePath)
                ? File.ReadAllText(trackerSenderEvidencePath)
                : null,
        }));
        return 0;
    }
}

IPEndPoint? probeEndpoint = args is ["--observe", var kind] ? kind switch
{
    "vision" => UdpTransfer.Vision,
    "tracker" => UdpTransfer.Tracker,
    "referee" => new(IPAddress.Parse("224.5.23.1"), 11003),
    _ => null,
} : null;
if (args.Length > 0 && probeEndpoint is null)
{
    Console.Error.WriteLine("Expected --observe vision|tracker|referee or --send-simulator-control <base64> [--expected-netns net:[inode] [--expected-pidns pid:[inode]]].");
    return 2;
}

var eth0 = NetworkInterface.GetAllNetworkInterfaces().Single(nic => nic.Name == "eth0");
var eth0Address = eth0.GetIPProperties().UnicastAddresses
    .Select(address => address.Address)
    .First(address => address.AddressFamily == AddressFamily.InterNetwork);
if (probeEndpoint is not null)
{
    using var observer = UdpTransfer.ListenMulticast(probeEndpoint, eth0Address, probeEndpoint.Address);
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
    try
    {
        var datagram = await observer.ReceiveAsync(timeout.Token);
        Console.WriteLine(Convert.ToBase64String(datagram.Buffer));
        return 0;
    }
    catch (OperationCanceledException) when (timeout.IsCancellationRequested)
    {
        Console.Error.WriteLine($"No UDP datagram received for {probeEndpoint} within two seconds.");
        return 1;
    }
}

var windowsAddress = (await Dns.GetHostAddressesAsync("host.docker.internal", AddressFamily.InterNetwork)).First();

using var stopping = new CancellationTokenSource();
using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
{
    context.Cancel = true;
    stopping.Cancel();
});
using var visionInput = UdpTransfer.ListenMulticast(UdpTransfer.Vision, eth0Address);
using var visionOutput = new UdpClient(AddressFamily.InterNetwork);
using var trackerInput = new UdpClient(new IPEndPoint(IPAddress.Any, UdpTransfer.LinuxTrackerTransportPort));
using var trackerOutput = UdpTransfer.SendMulticast(eth0Address);
File.Delete(trackerSenderEvidencePath);
var visionDestination = new IPEndPoint(windowsAddress, UdpTransfer.WindowsVisionTransportPort);
Console.WriteLine($"Listening for Vision on eth0 ({eth0Address}) and Tracker on UDP {UdpTransfer.LinuxTrackerTransportPort}.");
await UdpTransfer.RunAsync(
    visionInput, visionOutput, () => visionDestination,
    trackerInput, trackerOutput, () => UdpTransfer.Tracker,
    stream => Console.WriteLine($"Sent first {stream} datagram."), stopping.Token,
    localEndPoint =>
    {
        var sender = UdpTransfer.GetTrackerSenderEndpoint(eth0Address, localEndPoint);
        var temporaryPath = trackerSenderEvidencePath + ".tmp";
        File.WriteAllText(temporaryPath, sender.ToString());
        File.Move(temporaryPath, trackerSenderEvidencePath, overwrite: true);
    });
return 0;
