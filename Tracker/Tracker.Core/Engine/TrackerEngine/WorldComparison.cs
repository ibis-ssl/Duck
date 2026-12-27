using Google.Protobuf;
using Tracker.Core.Balls;

namespace Tracker.Core;

/// <summary>周期世界の独立比較入口を提供するトラッカー。</summary>
public sealed partial class TrackerEngine
{
    private ErForceWorldComparison? worldComparison;
    private TrackerGeometrySnapshot? ballWorldGeometrySnapshot;

    /// <summary>比較が受理した幾何の寸法差だけで比較候補を初期化し、比較校正を更新する。</summary>
    private void UpdateBallWorldGeometry(SSL_GeometryData geometry, TrackerGeometrySnapshot updated, TrackerEngineSettings settings)
    {
        if (worldComparison is null) return;
        if (ShouldResetForGeometryChange(ballWorldGeometrySnapshot, updated, settings)) worldComparison.Reset();
        ballWorldGeometrySnapshot = updated;
        worldComparison.UpdateGeometry(geometry);
    }

    /// <summary>比較入力の必須フィールドを再帰的に確認する。</summary>
    private static bool IsBallWorldWrapperInitialized(SSL_WrapperPacket packet) => packet.IsInitialized();

    /// <summary>比較用入力で必須フィールド不足により棄却した累計パケット数。</summary>
    internal int RejectedBallWorldWrappers => worldComparison?.RejectedWrappers ?? 0;

    /// <summary>比較用の周期世界を観測開始前に有効化する。製品既定・公開経路は変更しない。</summary>
    internal void EnableBallWorldComparison(float rollingDeceleration, float xyDamping, float zDamping)
    {
        if (worldComparison is not null || robotClockOriginNs is not null || geometrySnapshot is not null)
            throw new InvalidOperationException("比較世界は観測開始前に設定します。");
        worldComparison = new ErForceWorldComparison(rollingDeceleration, xyDamping, zDamping);
    }

    /// <summary>直近の比較用周期世界を読み出す。既定ではnull。</summary>
    internal BallWorldComparisonSnapshot? LatestBallWorldComparison => worldComparison?.Latest;
    /// <summary>比較世界の中断理由。比較未使用時と正常時はnull。</summary>
    internal string? BallWorldComparisonFailure => worldComparison?.Failure;
}
