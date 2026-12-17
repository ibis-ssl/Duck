using System.Text.Json.Serialization;

namespace Tracker.Core;

/// <summary>フレームを確定する際にロボットの位置と速度を求める方式。球の追跡方法は変更しない。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RobotTrackingMode>))]
public enum RobotTrackingMode
{
    /// <summary>旧録画の来歴を識別する値。新規の追跡や再計算には使用できない。</summary>
    Duck,
    /// <summary>ER-Force 由来の観測・予測・補正・出力を組み合わせた方式。指令値は使わない。</summary>
    ErForce,
}
