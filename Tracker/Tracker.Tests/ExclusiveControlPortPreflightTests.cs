using System.Net;
using System.Net.Sockets;
using Duck.Testing.AppHost;

namespace Tracker.Tests;

/// <summary>起動前に確認する排他的な制御ポートの選択と、重複または占有の判定を検証します。</summary>
public sealed class ExclusiveControlPortPreflightTests
{
    /// <summary>基本構成の確認対象が、制御APIのデュアルスタックTCPと2種類の指令入力UDPに限られ、10020と11010を含まないことを確認します。</summary>
    [Fact]
    public void BaseConfigurationChecksOnlyItsExclusiveControlEndpoints()
    {
        var ports = ExclusiveControlPortPreflight.CreateBaseConfigurationPorts(12346);
        Assert.Equal(
        [
            new ExclusiveControlPort("game-controller control API", ProtocolType.Tcp, 8082, AddressFamily.InterNetworkV6, DualMode: true),
            new ExclusiveControlPort("cm4-sim Crane-command input", ProtocolType.Udp, 12345),
            new ExclusiveControlPort("simulator Ibis-command input", ProtocolType.Udp, 12346),
        ],
        ports);
        Assert.DoesNotContain(ports, port => port.Port is 10020 or 11010);
    }

    /// <summary>Ibisの指令を受け取るシミュレーターのUDPポートには、設定した22346が使われることを確認します。</summary>
    [Fact]
    public void BaseConfigurationUsesConfiguredSimulatorIbisPort()
    {
        var ports = ExclusiveControlPortPreflight.CreateBaseConfigurationPorts(22346);
        Assert.Contains(new ExclusiveControlPort("simulator Ibis-command input", ProtocolType.Udp, 22346), ports);
    }

    /// <summary>CM4シミュレーターを使わない構成では、CM4入力を確認対象から外し、Ibis指令用のUDPポートは残すことを確認します。</summary>
    [Fact]
    public void NonVisibilityConfigurationOmitsUnusedCm4InputPort()
    {
        var ports = ExclusiveControlPortPreflight.CreateBaseConfigurationPorts(22346, useCm4Simulator: false);
        Assert.DoesNotContain(ports, port => port.Port == 12345);
        Assert.Contains(ports, port => port.Port == 22346 && port.Protocol == ProtocolType.Udp);
    }

    /// <summary>CM4指令入力とシミュレーターのIbis指令入力に同じUDPポートを選ぶと、両方の入力名とポート番号を示して拒否することを確認します。</summary>
    [Fact]
    public void BaseConfigurationRejectsTheSameUdpPortForCm4AndSimulator()
    {
        var exception = Assert.Throws<InvalidOperationException>(() =>
            ExclusiveControlPortPreflight.CreateBaseConfigurationPorts(12345));

        Assert.Contains("cm4-sim Crane-command input", exception.Message, StringComparison.Ordinal);
        Assert.Contains("simulator Ibis-command input", exception.Message, StringComparison.Ordinal);
        Assert.Contains("UDP", exception.Message, StringComparison.Ordinal);
        Assert.Contains("12345", exception.Message, StringComparison.Ordinal);
    }

    /// <summary>既に占有されたUDPポートが設定にも重複している場合、ソケットの確保を試すより先に、両サービス名とポートを示す重複エラーになることを確認します。</summary>
    [Fact]
    public void EnsureAvailableRejectsDuplicateEndpointsBeforeBinding()
    {
        using var occupiedSocket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        occupiedSocket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)occupiedSocket.LocalEndPoint!).Port;

        var exception = Assert.Throws<InvalidOperationException>(() =>
            ExclusiveControlPortPreflight.EnsureAvailable(
            [
                new ExclusiveControlPort("first UDP service", ProtocolType.Udp, port),
                new ExclusiveControlPort("second UDP service", ProtocolType.Udp, port),
            ]));

        Assert.Contains("first UDP service", exception.Message, StringComparison.Ordinal);
        Assert.Contains("second UDP service", exception.Message, StringComparison.Ordinal);
        Assert.Contains("UDP", exception.Message, StringComparison.Ordinal);
        Assert.Contains(port.ToString(), exception.Message, StringComparison.Ordinal);
        Assert.Null(exception.InnerException);
    }

    /// <summary>使おうとするUDPポートが既に占有されている場合、サービス名とポート番号を示し、元のソケット例外も保持することを確認します。</summary>
    [Fact]
    public void EnsureAvailable_ReportsOccupiedUdpEndpoint()
    {
        using var occupiedSocket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        occupiedSocket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)occupiedSocket.LocalEndPoint!).Port;
        var exception = Assert.Throws<InvalidOperationException>(() =>
            ExclusiveControlPortPreflight.EnsureAvailable([new ExclusiveControlPort("test UDP listener", ProtocolType.Udp, port)]));
        Assert.Contains("UDP", exception.Message, StringComparison.Ordinal);
        Assert.Contains(port.ToString(), exception.Message, StringComparison.Ordinal);
        Assert.Contains("test UDP listener", exception.Message, StringComparison.Ordinal);
        Assert.IsType<SocketException>(exception.InnerException);
    }

    /// <summary>使おうとするTCPポートが既に占有されている場合、サービス名とポート番号を示し、元のソケット例外も保持することを確認します。</summary>
    [Fact]
    public void EnsureAvailable_ReportsOccupiedTcpEndpoint()
    {
        using var occupiedListener = new TcpListener(IPAddress.Loopback, 0);
        occupiedListener.Start();
        var port = ((IPEndPoint)occupiedListener.LocalEndpoint).Port;
        var exception = Assert.Throws<InvalidOperationException>(() =>
            ExclusiveControlPortPreflight.EnsureAvailable([new ExclusiveControlPort("test TCP control API", ProtocolType.Tcp, port)]));
        Assert.Contains("TCP", exception.Message, StringComparison.Ordinal);
        Assert.Contains(port.ToString(), exception.Message, StringComparison.Ordinal);
        Assert.Contains("test TCP control API", exception.Message, StringComparison.Ordinal);
        Assert.IsType<SocketException>(exception.InnerException);
    }

    /// <summary>IPv6で占有されたTCPポートをデュアルスタックの制御APIに使おうとすると、制御API名とポート番号を含むエラーになることを確認します。</summary>
    [Fact]
    public void EnsureAvailable_ReportsOccupiedIpv6DualStackTcpEndpoint()
    {
        if (!Socket.OSSupportsIPv6)
        {
            throw Xunit.Sdk.SkipException.ForSkip("IPv6 is not supported by this operating system.");
        }

        using var occupiedListener = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp)
        {
            DualMode = false,
        };
        try
        {
            occupiedListener.Bind(new IPEndPoint(IPAddress.IPv6Loopback, 0));
            occupiedListener.Listen(1);
        }
        catch (SocketException socketException) when (IsIpv6Unavailable(socketException.SocketErrorCode))
        {
            throw Xunit.Sdk.SkipException.ForSkip($"IPv6 loopback is unavailable: {socketException.SocketErrorCode}.");
        }

        var port = ((IPEndPoint)occupiedListener.LocalEndPoint!).Port;
        var controlApi = ExclusiveControlPortPreflight.CreateBaseConfigurationPorts(12346)
            .Single(endpoint => endpoint.Service == "game-controller control API") with { Port = port };
        var exception = Assert.Throws<InvalidOperationException>(() =>
            ExclusiveControlPortPreflight.EnsureAvailable([controlApi]));

        Assert.Contains("game-controller control API", exception.Message, StringComparison.Ordinal);
        Assert.Contains("TCP", exception.Message, StringComparison.Ordinal);
        Assert.Contains(port.ToString(), exception.Message, StringComparison.Ordinal);
        Assert.IsType<SocketException>(exception.InnerException);
    }

    /// <summary>IPv6専用ソケットでUDPポートを占有しても、同じ番号のIPv4専用サービスは占有と判定されないことを確認します。</summary>
    [Fact]
    public void EnsureAvailable_DoesNotTreatIpv6OnlyUdpEndpointAsOccupiedForIpv4Service()
    {
        if (!Socket.OSSupportsIPv6)
        {
            throw Xunit.Sdk.SkipException.ForSkip("IPv6 is not supported by this operating system.");
        }

        using var occupiedSocket = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp)
        {
            DualMode = false,
        };
        try
        {
            occupiedSocket.Bind(new IPEndPoint(IPAddress.IPv6Loopback, 0));
        }
        catch (SocketException socketException) when (IsIpv6Unavailable(socketException.SocketErrorCode))
        {
            throw Xunit.Sdk.SkipException.ForSkip($"IPv6 loopback is unavailable: {socketException.SocketErrorCode}.");
        }

        var port = ((IPEndPoint)occupiedSocket.LocalEndPoint!).Port;

        var exception = Record.Exception(() => ExclusiveControlPortPreflight.EnsureAvailable(
            [new ExclusiveControlPort("IPv4-only UDP service", ProtocolType.Udp, port)]));

        Assert.Null(exception);
    }

    private static bool IsIpv6Unavailable(SocketError error) =>
        error is SocketError.AddressFamilyNotSupported or SocketError.ProtocolNotSupported or SocketError.AddressNotAvailable or SocketError.OperationNotSupported;
}
