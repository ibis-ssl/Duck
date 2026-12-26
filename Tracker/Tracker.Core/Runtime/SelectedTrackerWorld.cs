using Google.Protobuf;

namespace Tracker.Core;

/// <summary>選択世界に明示する地上減速度（m/s²）と跳ね返り速度倍率（無次元）。</summary>
/// <param name="RollingDeceleration">地上減速度（m/s²）。</param>
/// <param name="XyDamping">跳ね返り後の水平速度倍率（無次元）。</param>
/// <param name="ZDamping">跳ね返り後の垂直速度倍率（無次元）。</param>
public sealed record ErForceBallModel(double RollingDeceleration, double XyDamping, double ZDamping)
{
    /// <summary>有限値、単精度の表現範囲と物理係数の範囲を検査する。</summary>
    public void Validate()
    {
        if (!double.IsFinite(RollingDeceleration) || RollingDeceleration < 0 || !float.IsFinite((float)RollingDeceleration)
            || !double.IsFinite(XyDamping) || XyDamping is < 0 or > 1
            || !double.IsFinite(ZDamping) || ZDamping is < 0 or > 1)
            throw new ArgumentException("ER-Forceの減速度は非負の有限値、速度倍率は0～1の有限値にしてください。");
    }
}

/// <summary>選択周期の公開状態とUDP送信結果。</summary>
public enum SelectedPublicationOutcome
{
    /// <summary>正常入力に基づく確定値を準備できていない。</summary>
    Waiting,
    /// <summary>同期UDP送信を実行した。</summary>
    Sent,
    /// <summary>設定によりUDP送信を省略した。</summary>
    UdpDisabled,
    /// <summary>確定値のUDP送信で例外が発生した。</summary>
    SendFailed,
    /// <summary>新しい受信世代により旧確定値を抑止した。</summary>
    SuppressedByReset,
    /// <summary>周期世界の計算障害により出力できない。</summary>
    Fault,
}

/// <summary>選択周期に生じた追跡世代の初期化。</summary>
/// <param name="PreviousGeneration">初期化直前の追跡世代。</param>
/// <param name="Generation">初期化後の追跡世代。</param>
/// <param name="Reason">初期化理由。</param>
public sealed record SelectedWorldReset(long PreviousGeneration, long Generation, string Reason);

/// <summary>一回の選択周期の凍結した公式payloadと公開結果。</summary>
/// <param name="PeriodSequence">選択周期連番。</param>
/// <param name="MonotonicNs">プロセス開始からの単調照会時刻（ns）。</param>
/// <param name="InternalQueryNs">選択世界の内部照会時刻（ns）。未確定ならnull。</param>
/// <param name="PublicQueryNs">固定公開原点の照会時刻（ns）。未確定ならnull。</param>
/// <param name="WorldGeneration">追跡世界の世代。</param>
/// <param name="ReceiveGeneration">受信待ち行列を確定した世代。</param>
/// <param name="FrameNumber">公式公開番号。出力無しならnull。</param>
/// <param name="ProfileName">実効プロファイル名。</param>
/// <param name="Payload">凍結した公式protobuf。未確定・抑止ならnull。</param>
/// <param name="Outcome">周期確定と送信結果。</param>
/// <param name="Reason">未確定・抑止・障害理由。成功時null。</param>
/// <param name="Resets">この周期で記録する初期化。</param>
public sealed record PublishedTrackerOutput(
    long PeriodSequence, long MonotonicNs, long? InternalQueryNs, long? PublicQueryNs,
    long WorldGeneration, long ReceiveGeneration, uint? FrameNumber, string ProfileName,
    ByteString? Payload, SelectedPublicationOutcome Outcome, string? Reason,
    IReadOnlyList<SelectedWorldReset> Resets)
{
    /// <summary>送信した周期の確定前に、同じ世界世代で最後に登録した Detection の受信時刻。</summary>
    internal DateTimeOffset? LastAcceptedDetectionReceivedAt { get; init; }

    /// <summary>凍結payloadから独立した公式パケットを読み出す。</summary>
    /// <returns>独立した公式パケット。payload無しならnull。</returns>
    public TrackerWrapperPacket? ReadPacket() => Payload is null ? null : TrackerWrapperPacket.Parser.ParseFrom(Payload);
}

/// <summary>選択受信登録の結果。正常Geometryと不正検出の同居も識別する。</summary>
/// <param name="Registered">検出またはGeometryが登録されたか。</param>
/// <param name="Reason">非採用・部分登録・通知障害の理由。正常時null。</param>
/// <param name="Resets">この入力による実初期化。</param>
public sealed record SelectedInputResult(bool Registered, string? Reason, IReadOnlyList<SelectedWorldReset> Resets)
{
    /// <summary>この受信で Detection の登録に成功したか。Geometry の登録は別に扱う。</summary>
    internal bool DetectionRegistered { get; init; }
}

/// <summary>選択世界で用いる単調時計の整数ns変換。</summary>
internal static class SelectedMonotonicClock
{
    /// <summary>元のtimestamp差をTimeProviderの周波数で整数nsに変換する。</summary>
    internal static long ElapsedNs(TimeProvider clock, long start, long end) =>
        checked((long)(((Int128)end - start) * 1_000_000_000 / clock.TimestampFrequency));
}
