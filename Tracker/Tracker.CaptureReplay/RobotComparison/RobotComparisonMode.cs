using Tracker.Core;
using Tracker.Core.Robots;

namespace Tracker.CaptureReplay;

internal readonly record struct RobotComparisonMode(RobotTrackingParts Parts, bool Aligned)
{
    internal RobotTrackingBlocks Compose() => RobotTrackingBlocks.Create(Parts, Aligned);

    internal string Label => Parts == RobotTrackingParts.ErForce ? "er" : Parts.ToString().Replace(", ", ",").ToLowerInvariant();

    internal static RobotTrackingParts Parse(string value)
    {
        if (value is "er" or "control")
        {
            return value == "er" ? RobotTrackingParts.ErForce : RobotTrackingParts.Control;
        }

        var parts = RobotTrackingParts.Control;
        foreach (var token in value.Split(','))
        {
            var part = token switch
            {
                "observation" => RobotTrackingParts.Observation,
                "prediction" => RobotTrackingParts.Prediction,
                "position" => RobotTrackingParts.Position,
                "velocity" => RobotTrackingParts.Velocity,
                "variance" => RobotTrackingParts.Variance,
                "output" => RobotTrackingParts.Output,
                _ => throw new InvalidDataException($"比較する処理が不正です: {token}"),
            };
            if ((parts & part) != 0)
            {
                throw new InvalidDataException($"比較する処理が重複しています: {token}");
            }
            parts |= part;
        }

        return parts;
    }
}
