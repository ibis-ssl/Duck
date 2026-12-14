namespace Tracker.CaptureReplay;

[Flags]
internal enum RobotParts
{
    Control = 0,
    Observation = 1,
    Prediction = 2,
    Velocity = 4,
    Variance = 8,
    Output = 16,
    Er = Observation | Prediction | Velocity | Variance | Output,
}

internal readonly record struct RobotComparisonMode(RobotParts Parts, bool Aligned)
{
    internal bool Uses(RobotParts part) => (Parts & part) != 0;

    internal string Label => Parts.ToString().Replace(", ", ",").ToLowerInvariant();

    internal static RobotParts Parse(string value)
    {
        if (value is "er" or "control")
        {
            return value == "er" ? RobotParts.Er : RobotParts.Control;
        }

        var parts = RobotParts.Control;
        foreach (var token in value.Split(','))
        {
            var part = token switch
            {
                "observation" => RobotParts.Observation,
                "prediction" => RobotParts.Prediction,
                "velocity" => RobotParts.Velocity,
                "variance" => RobotParts.Variance,
                "output" => RobotParts.Output,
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
