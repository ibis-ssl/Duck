namespace Tracker.Core;

/// <summary>
/// 追跡に使う SSL-Vision 座標上の軸平行な観測領域。境界を含む。
/// </summary>
public sealed record TrackerObservationRegion
{
    public TrackerObservationRegion(double minXMm, double maxXMm, double minYMm, double maxYMm)
    {
        if (!double.IsFinite(minXMm) || !double.IsFinite(maxXMm)
            || !double.IsFinite(minYMm) || !double.IsFinite(maxYMm))
        {
            throw new ArgumentOutOfRangeException(nameof(minXMm), "観測領域の座標は有限値でなければなりません。");
        }

        if (minXMm >= maxXMm || minYMm >= maxYMm)
        {
            throw new ArgumentException("観測領域の最小値は各軸の最大値を下回る必要があります。");
        }

        MinXMm = minXMm;
        MaxXMm = maxXMm;
        MinYMm = minYMm;
        MaxYMm = maxYMm;
    }

    public double MinXMm { get; }

    public double MaxXMm { get; }

    public double MinYMm { get; }

    public double MaxYMm { get; }

    /// <summary>
    /// 観測中心が四辺を含む矩形内にあるか判定する。
    /// </summary>
    public bool Contains(double xMm, double yMm)
    {
        return xMm >= MinXMm && xMm <= MaxXMm && yMm >= MinYMm && yMm <= MaxYMm;
    }
}
