#if DUCK_CAPTURE_XY_TRIAL
using Tracker.Tests.Comparison;

namespace Tracker.Core;

public sealed partial class TrackerEngine
{
    /// <summary>比較ビルド内で同一入力の対照を作る場合だけ無効化する。</summary>
    internal bool UseCaptureXyTrial { get; init; } = true;

    private bool reportedTrial;

    private sealed record XyTrack(long TimestampNs, CaptureTimeXyEstimator Estimator);

    /// <summary>現行と同じ採用観測から別の状態を更新する。現行の再初期化は比較側には伝播しない。</summary>
    private static RobotTrackState UpdateTrial(RobotTrackState next, RobotTrackState? previous, RobotObservation observation)
    {
        var t = observation.EventTimestampNs;
        var old = previous?.Comparison;
        var x = (float)observation.XMm;
        var y = (float)observation.YMm;
        if (t < 0 || !float.IsFinite(x) || !float.IsFinite(y) || (old is not null && t <= old.TimestampNs))
        {
            return next with { Comparison = old };
        }

        var estimator = old?.Estimator ?? new CaptureTimeXyEstimator(t, x, y);
        if (old is not null)
        {
            estimator.Observe(t, x, y);
        }

        return next with { Comparison = new XyTrack(t, estimator) };
    }

    /// <summary>欠測時も現行と同じ予測時刻を使う。統合対象、重み、向き、可視性は変えない。</summary>
    private static RobotTrackState ProjectTrial(RobotTrackState state)
    {
        if (state.Comparison is not { } track || state.LastUpdateTimestampNs < track.TimestampNs)
        {
            return state;
        }

        var xy = track.Estimator.Predict(state.LastUpdateTimestampNs);
        return state with
        {
            XAxis = state.XAxis with { Position = xy.XMm, Velocity = xy.VXMmPerS },
            YAxis = state.YAxis with { Position = xy.YMm, Velocity = xy.VYMmPerS },
        };
    }

    /// <summary>既存の統合処理を再利用し、最初に差が出たときだけ比較出力を記録する。</summary>
    private void ApplyTrialOutput(List<TrackedRobotState> robots, Dictionary<RobotKey, List<RobotTrackState>> merged)
    {
        for (var i = 0; i < robots.Count; i++)
        {
            var original = robots[i];
            var key = new RobotKey(original.Team, original.RobotId);
            var trial = CreateTrackedRobot(key, merged[key].Select(ProjectTrial).ToList());
            robots[i] = trial;
            if (!reportedTrial && (original.XMm != trial.XMm || original.YMm != trial.YMm))
            {
                Console.WriteLine(FormattableString.Invariant(
                    $"DuckCaptureXyTrial=active team={key.Team} id={key.RobotId} baseMm=({original.XMm:F6},{original.YMm:F6}) trialMm=({trial.XMm:F6},{trial.YMm:F6})"));
                reportedTrial = true;
            }
        }
    }
}
#endif
