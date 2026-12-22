using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Google.Protobuf;
using Duck.Testing.Diagnostics;
using Microsoft.Extensions.Options;
using Tracker.Core;
using Tracker.DebugHost.Tracking;

using Tracker.Diagnostics.Mcap;

namespace Tracker.DebugHost.Vision;

/// <summary>
/// SSL-Vision UDP packet を受信し、raw store、capture writer、tracker coordinator へ順に渡す background service。
/// </summary>
/// <param name="receiverOptionsStore">現在の受信先とその変更通知を取得する先。</param>
/// <param name="trackerOptions">受信パケットを追跡処理に渡すかを決める設定。</param>
/// <param name="store">正常な観測と復号エラーを記録する先。</param>
/// <param name="trackerCoordinator">追跡が有効なときに復号済みのパケットを渡す先。</param>
/// <param name="packetCaptureWriter">復号前のデータグラムと受信時刻を渡す録画先。</param>
/// <param name="diagnostics">受信の成否と送信元を記録する診断先。</param>
/// <param name="logger">受信、再設定、通信エラーを記録するログ出力先。</param>
/// <param name="executionFailure">受信サービスで処理できなかった失敗をホストに伝える先。</param>
public sealed class VisionReceiverService(
    VisionReceiverRuntimeOptionsStore receiverOptionsStore,
    IOptions<TrackerOptions> trackerOptions,
    VisionPacketStore store,
    TrackerCoordinator trackerCoordinator,
    Tracker.DebugHost.Capture.IVisionCaptureInput packetCaptureWriter,
    ServiceReceiveDiagnostics diagnostics,
    ILogger<VisionReceiverService> logger,
    McapHostExecutionFailure executionFailure) : BackgroundService
{
    private readonly object diagnosticEpochGate = new();
    private ServiceReceiveDiagnostics.ReceiveEpoch? diagnosticEpoch;

    internal ServiceReceiveDiagnostics.ReceiveEpoch ApplyIdentity(ResourceDiagnosticIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        lock (diagnosticEpochGate)
        {
            diagnosticEpoch = diagnostics.ReplaceIdentityAndBeginEpoch(identity, "vision");
            return diagnosticEpoch;
        }
    }

    internal ServiceReceiveDiagnostics.ReceiveAttempt BeginDiagnosticReceive()
    {
        lock (diagnosticEpochGate)
        {
            if (diagnosticEpoch is null)
                throw new InvalidOperationException("The Vision diagnostics epoch has not started.");
            return diagnostics.BeginReceive(diagnosticEpoch);
        }
    }

    internal ServiceReceiveDiagnostics.ReceiveEpoch BeginDiagnosticEpoch()
    {
        lock (diagnosticEpochGate)
        {
            diagnosticEpoch = diagnostics.BeginEpoch("vision");
            return diagnosticEpoch;
        }
    }

    /// <summary>
    /// profile-aware receiver 設定に追従しながら UDP 受信 loop を実行する。
    /// </summary>
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        executionFailure.RunServiceAsync(RunAsync, stoppingToken);

    private async Task RunAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var snapshot = receiverOptionsStore.GetSnapshot();
            var receiverOptions = snapshot.Options;
            BeginDiagnosticEpoch();
            var endpointDescription = $"{receiverOptions.MulticastAddress}:{receiverOptions.Port}";
            UdpClient udpClient;
            MulticastJoinResult joinResult;

            try
            {
                (udpClient, joinResult) = CreateUdpClient(receiverOptions);
            }
            catch (Exception ex)
            {
                store.RecordDecodeError(ex);
                logger.LogError(ex, "Failed to initialize SSL-Vision receiver for {Endpoint}", endpointDescription);
                await WaitForConfigurationChangeAsync(snapshot.ChangeToken, stoppingToken);
                continue;
            }

            using (udpClient)
            using (var configurationScope = CancellationTokenSource.CreateLinkedTokenSource(
                       stoppingToken,
                       snapshot.ChangeToken))
            {
                if (joinResult.FailedInterfaces.Count > 0)
                {
                    logger.LogWarning(
                        "Joined SSL-Vision multicast group on {JoinedInterfaces}; failed on {FailedInterfaces}",
                        string.Join(", ", joinResult.JoinedInterfaces),
                        string.Join(", ", joinResult.FailedInterfaces));
                }

                if (joinResult.JoinedInterfaces.Count > 0)
                {
                    logger.LogInformation(
                        "Receiving SSL-Vision packets from {Endpoint} via {JoinedInterfaces}",
                        endpointDescription,
                        string.Join(", ", joinResult.JoinedInterfaces));
                }
                else
                {
                    logger.LogInformation("Receiving SSL-Vision packets from {Endpoint}", endpointDescription);
                }

                while (!configurationScope.IsCancellationRequested)
                {
                    try
                    {
                        var result = await udpClient.ReceiveAsync(configurationScope.Token);
                        var attempt = BeginDiagnosticReceive();
                        var receivedAt = DateTimeOffset.UtcNow;
                        packetCaptureWriter.Capture(result.Buffer, result.RemoteEndPoint, receivedAt, snapshot.ChangeToken);
                        var packet = DecodeDatagram(result.Buffer, result.RemoteEndPoint, receivedAt,
                            store, diagnostics, attempt);
                        if (packet is null)
                        {
                            logger.LogWarning("Failed to decode SSL-Vision packet");
                            continue;
                        }
                        if (trackerOptions.Value.Enabled)
                        {
                            trackerCoordinator.ProcessPacket(packet, receivedAt);
                        }
                    }
                    catch (OperationCanceledException) when (snapshot.ChangeToken.IsCancellationRequested && !stoppingToken.IsCancellationRequested)
                    {
                        logger.LogInformation(
                            "Reconfiguring SSL-Vision receiver to follow profile-specific settings");
                        break;
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        store.RecordDecodeError(ex);
                        diagnostics.RecordFailure(BeginDiagnosticReceive());
                        logger.LogWarning(ex, "Failed to receive or decode SSL-Vision packet");
                    }
                }
            }
        }
    }

    internal static SSL_WrapperPacket? DecodeDatagram(byte[] payload, IPEndPoint endpoint,
        DateTimeOffset receivedAt, VisionPacketStore store, ServiceReceiveDiagnostics diagnostics,
        ServiceReceiveDiagnostics.ReceiveAttempt attempt)
    {
        try
        {
            var packet = SSL_WrapperPacket.Parser.ParseFrom(payload);
            store.StorePacket(packet, endpoint, receivedAt);
            if (packet.Detection is not null)
                diagnostics.RecordSuccess(attempt, remoteEndpoint: endpoint.ToString());
            return packet;
        }
        catch (InvalidProtocolBufferException ex)
        {
            store.RecordDecodeError(ex);
            diagnostics.RecordFailure(attempt);
            return null;
        }
    }

    private static async Task WaitForConfigurationChangeAsync(
        CancellationToken changeToken,
        CancellationToken stoppingToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(changeToken, stoppingToken);

        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, linked.Token);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static (UdpClient Client, MulticastJoinResult JoinResult) CreateUdpClient(VisionReceiverResolvedOptions options)
    {
        if (!IPAddress.TryParse(options.MulticastAddress, out var groupAddress))
        {
            throw new InvalidOperationException($"Invalid VisionReceiver multicast address '{options.MulticastAddress}'.");
        }

        var udpClient = new UdpClient(AddressFamily.InterNetwork);
        udpClient.ExclusiveAddressUse = false;
        udpClient.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        udpClient.Client.Bind(new IPEndPoint(IPAddress.Any, options.Port));
        var joinResult = MulticastJoinResult.None;

        if (IsMulticast(groupAddress))
        {
            joinResult = JoinMulticastGroup(udpClient, groupAddress, options.InterfaceAddress);
        }

        return (udpClient, joinResult);
    }

    private static bool IsMulticast(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        return bytes.Length == 4 && bytes[0] >= 224 && bytes[0] <= 239;
    }

    private static MulticastJoinResult JoinMulticastGroup(
        UdpClient udpClient,
        IPAddress groupAddress,
        string? configuredInterfaceAddress)
    {
        var candidateAddresses = ResolveMulticastJoinAddresses(
            configuredInterfaceAddress,
            DiscoverMulticastJoinAddresses());

        if (candidateAddresses.Count == 0)
        {
            throw new InvalidOperationException(
                $"No IPv4 interface is available to join SSL-Vision multicast group '{groupAddress}'. " +
                "Set VisionReceiver:InterfaceAddress to a specific local IPv4 address.");
        }

        var joinedInterfaces = new List<IPAddress>(candidateAddresses.Count);
        var failedInterfaces = new List<string>();
        SocketException? firstSocketException = null;

        foreach (var candidateAddress in candidateAddresses)
        {
            try
            {
                udpClient.JoinMulticastGroup(groupAddress, candidateAddress);
                joinedInterfaces.Add(candidateAddress);
            }
            catch (SocketException ex)
            {
                firstSocketException ??= ex;
                failedInterfaces.Add($"{candidateAddress} ({ex.SocketErrorCode})");
            }
        }

        if (joinedInterfaces.Count == 0)
        {
            throw new InvalidOperationException(
                $"Failed to join SSL-Vision multicast group '{groupAddress}' on any local IPv4 interface. " +
                $"Tried: {string.Join(", ", failedInterfaces)}",
                firstSocketException);
        }

        return new MulticastJoinResult(joinedInterfaces, failedInterfaces);
    }

    /// <summary>
    /// 明示 interface address があればそれだけを、なければ multicast join 候補 IPv4 address を返す。
    /// </summary>
    internal static IReadOnlyList<IPAddress> ResolveMulticastJoinAddresses(
        string? configuredInterfaceAddress,
        IEnumerable<IPAddress> discoveredAddresses)
    {
        if (!string.IsNullOrWhiteSpace(configuredInterfaceAddress))
        {
            if (!IPAddress.TryParse(configuredInterfaceAddress, out var interfaceAddress) ||
                interfaceAddress.AddressFamily != AddressFamily.InterNetwork)
            {
                throw new InvalidOperationException(
                    $"Invalid VisionReceiver interface address '{configuredInterfaceAddress}'.");
            }

            return [interfaceAddress];
        }

        return discoveredAddresses
            .Where(address => address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.Any.Equals(address))
            .Distinct()
            .OrderBy(address => IPAddress.IsLoopback(address) ? 1 : 0)
            .ToArray();
    }

    private static IReadOnlyList<IPAddress> DiscoverMulticastJoinAddresses()
    {
        return NetworkInterface.GetAllNetworkInterfaces()
            .Where(networkInterface =>
                networkInterface.OperationalStatus == OperationalStatus.Up &&
                (networkInterface.SupportsMulticast ||
                 networkInterface.NetworkInterfaceType == NetworkInterfaceType.Loopback))
            .SelectMany(networkInterface => networkInterface.GetIPProperties().UnicastAddresses)
            .Select(unicastAddress => unicastAddress.Address)
            .ToArray();
    }

    private sealed record MulticastJoinResult(
        IReadOnlyList<IPAddress> JoinedInterfaces,
        IReadOnlyList<string> FailedInterfaces)
    {
        public static MulticastJoinResult None { get; } =
            new(Array.Empty<IPAddress>(), Array.Empty<string>());
    }
}
