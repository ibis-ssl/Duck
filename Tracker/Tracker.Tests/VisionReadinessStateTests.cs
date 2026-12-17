using Google.Protobuf;
using Duck.Testing.AppHost;

namespace Tracker.Tests;

/// <summary>Vision の準備完了に必要な受信データを検証します。</summary>
public sealed class VisionReadinessStateTests
{
    /// <summary>フィールド情報だけのパケットや不正なデータでは準備完了にならず、検出フレームを読み取ると準備完了になることを確認します。</summary>
    [Fact]
    public void ReadinessRequiresDecodedDetectionPacket()
    {
        var state = new VisionReadinessState();
        var geometryOnlyPacket = new SSL_WrapperPacket { Geometry = new SSL_GeometryData() };
        var detectionPacket = new SSL_WrapperPacket { Detection = new SSL_DetectionFrame() };

        Assert.False(state.IsReady);
        Assert.False(state.ObserveDatagram(geometryOnlyPacket.ToByteArray()));
        Assert.False(state.IsReady);
        Assert.False(state.ObserveDatagram([0xff]));
        Assert.False(state.IsReady);
        Assert.True(state.ObserveDatagram(detectionPacket.ToByteArray()));
        Assert.True(state.IsReady);
    }
}
