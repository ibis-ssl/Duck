namespace Tracker.Core;

/// <summary>
/// 比較用トラッカーで ER-Force 方式にする処理を選ぶ。通常の Duck は指定せずに TrackerEngine を生成する。
/// </summary>
[Flags]
public enum RobotTrackingParts
{
    /// <summary>全処理を比較対照にする。通常の Duck そのものではない。</summary>
    Control = 0,
    /// <summary>複数カメラから更新する候補を撮影ごとに選ぶ。</summary>
    Observation = 1,
    /// <summary>予測で位置と速度の誤差の相関を引き継ぐ。</summary>
    Prediction = 2,
    /// <summary>位置とは異なる重みで速度を補正する。</summary>
    Velocity = 4,
    /// <summary>位置と速度の相関から速度分散を更新する。</summary>
    Variance = 8,
    /// <summary>最後に補正した時刻から照会時刻まで進めて出力する。</summary>
    Output = 16,
    /// <summary>観測の重みが 1 に近くても、予測値を残して位置と向きを補正する。</summary>
    Position = 32,
    /// <summary>すべての処理を ER-Force 方式にする。</summary>
    ErForce = Observation | Prediction | Velocity | Variance | Output | Position,
}
