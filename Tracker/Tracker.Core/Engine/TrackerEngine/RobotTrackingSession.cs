using Tracker.Core.Robots;

namespace Tracker.Core;

public sealed partial class TrackerEngine
{
    private RobotTrackingSession? robotSession;

    private void SelectRobotTracking(RobotTrackingMode mode)
    {
        // 比較用ファクトリは選択したブロックを固定し、実行時の方式設定では上書きしない。
        if (robotSession is { IsComparison: true })
        {
            return;
        }
        switch (mode)
        {
            case RobotTrackingMode.ErForce:
                if (robotSession is null)
                {
                    cameraRobotTrackStates.Clear();
                    robotMergeContributors.Clear();
                    robotSession = new RobotTrackingSession(
                        RobotTrackingBlocks.Create(RobotTrackingParts.ErForce, alignNoise: false), comparison: false);
                }
                break;
            case RobotTrackingMode.Duck:
                robotSession = null;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(mode));
        }
    }

    /// <summary>
    /// ロボットの処理を部分ごとに選んで比較するエンジンを作る。
    /// 本体では引数なしで生成し、設定に指定した方式を使う。
    /// </summary>
    /// <param name="erForceParts">ER-Force 方式で処理する箇所。それ以外は比較用の対照方式を使う。</param>
    /// <param name="alignNoise">全カメラの観測誤差をそろえ、切替時の追加雑音を無効にする。</param>
    /// <returns>各機体の比較状態を独立して保持するトラッカー。</returns>
    public static TrackerEngine ForRobotComparison(RobotTrackingParts erForceParts, bool alignNoise = false)
    {
        var comparison = new RobotTrackingSession(RobotTrackingBlocks.Create(erForceParts, alignNoise), comparison: true);
        return new TrackerEngine { robotSession = comparison, OnRobotObservation = comparison.Accept };
    }

    // 記録の直接照合と違い、TrackerEngine では通常の領域指定・並べ替え・フレーム確定を先に適用する。
    private sealed class RobotTrackingSession(RobotTrackingBlocks blocks, bool comparison)
    {
        private readonly Dictionary<RobotKey, RobotTrackingPipeline> tracks = [];
        private readonly Dictionary<RobotKey, List<RobotSample>> accepted = [];
        private long firstQueryNs;
        private long arrivals;

        internal bool IsComparison => comparison;
        internal long NextArrival() => ++arrivals;

        internal void Clear()
        {
            firstQueryNs = 0;
            arrivals = 0;
            tracks.Clear();
            accepted.Clear();
        }

        internal void Accept(TrackerTeam team, uint id, uint camera, long sourceNs, double x, double y, double angle)
        {
            var key = new RobotKey(team, id);
            if (!accepted.TryGetValue(key, out var samples))
            {
                samples = [];
                accepted[key] = samples;
            }
            samples.Add(new RobotSample(sourceNs, checked((int)camera), new(x, y, 0, 0, angle, 0)));
        }

        internal HashSet<RobotKey> Update(TrackerEngine engine, TrackerEngineSettings settings,
            IReadOnlyList<BufferedDetection> detections, long timestampNs, List<TrackedRobotState> robots)
        {
            if (firstQueryNs == 0)
            {
                firstQueryNs = timestampNs;
            }

            var fresh = new HashSet<RobotKey>();
            if (!blocks.UsesCandidates)
            {
                // 従来方式が実際に選んだ観測を、その順序で使う。
                accepted.Clear();
                var observed = engine.UpdateCameraRobotTrackStates(settings, detections, timestampNs);
                var live = engine.CollectMergedRobotStates(observed);
                foreach (var expired in tracks.Keys.Where(key => !live.ContainsKey(key)).ToArray())
                {
                    tracks.Remove(expired);
                }

                foreach (var (key, states) in live)
                {
                    var samples = accepted.GetValueOrDefault(key);
                    var result = Track(key).Step(detections[^1].EventTimestampNs, null, samples ?? []);
                    if (samples is not null)
                    {
                        fresh.Add(key);
                    }
                    Publish(key, result.Result, states.Average(s => s.Visibility), states.Average(s => s.Quality));
                }
                return fresh;
            }

            // 同じ撮影時刻のカメラは先に届いたものが主になる。球と保存用のカメラ順には手を触れない。
            detections = detections.OrderBy(d => d.EventTimestampNs).ThenBy(d => d.ArrivalOrder).ToArray();
            // ER 方式では、1 枚の撮影を 1 照会とする。グループ末尾に見えている機体だけを出力する。
            for (var i = 0; i < detections.Count; i++)
            {
                var frame = detections[i];
                var samples = new Dictionary<RobotKey, RobotSample?>();
                Read(frame.RobotsBlue, TrackerTeam.Blue);
                Read(frame.RobotsYellow, TrackerTeam.Yellow);
                foreach (var (key, track) in tracks.ToArray())
                {
                    var incoming = samples.GetValueOrDefault(key);
                    var (result, updates) = track.Step(frame.EventTimestampNs, incoming, []);
                    if (!track.HasCandidates)
                    {
                        tracks.Remove(key);
                    }
                    if (incoming is { } seen && updates.Any(update => update.Observation.SourceNs == seen.SourceNs
                        && update.Observation.Camera == seen.Camera))
                    {
                        fresh.Add(key);
                    }
                    if (i == detections.Count - 1)
                    {
                        Publish(key, result, 1, 1);
                    }
                }

                void Read(IReadOnlyList<SSL_DetectionRobot> robotsInFrame, TrackerTeam team)
                {
                    foreach (var robot in robotsInFrame)
                    {
                        var key = new RobotKey(team, robot.RobotId);
                        if (!robot.HasRobotId || !robot.HasX || !robot.HasY || !robot.HasOrientation
                            || !float.IsFinite(robot.X) || !float.IsFinite(robot.Y) || !float.IsFinite(robot.Orientation)
                            || frame.CameraId > int.MaxValue)
                        {
                            if (comparison)
                            {
                                throw new InvalidDataException("比較用の観測にはカメラ番号、機体番号、座標、向きが必要です。");
                            }
                            continue;
                        }

                        var sample = new RobotSample(frame.EventTimestampNs, (int)frame.CameraId,
                            new(robot.X, robot.Y, 0, 0, robot.Orientation, 0));
                        if (!samples.TryAdd(key, sample))
                        {
                            if (comparison)
                            {
                                throw new InvalidDataException("比較用の観測には 1 台 1 件の検出が必要です。");
                            }
                            // 同一の撮影で同じ機体が複数見えた場合、先着を正解とせずその機体だけ欠測とする。
                            samples[key] = null;
                            continue;
                        }
                        Track(key);
                    }
                }
            }
            return fresh;

            void Publish(RobotKey key, Kinematics? result, float visibility, double quality)
            {
                if (result is not { } state || !PassesOutputVisibility(visibility, GetRobotOutputVisibilityThreshold(settings)))
                {
                    return;
                }
                robots.Add(new TrackedRobotState
                {
                    Team = key.Team,
                    RobotId = key.RobotId,
                    XMm = state.X,
                    YMm = state.Y,
                    OrientationRad = state.Angle,
                    VXMmPerS = state.Vx,
                    VYMmPerS = state.Vy,
                    AngularVelocityRadPerS = state.Omega,
                    Visibility = visibility,
                    Quality = quality,
                });
            }
        }

        private RobotTrackingPipeline Track(RobotKey key)
        {
            if (!tracks.TryGetValue(key, out var track))
            {
                track = new RobotTrackingPipeline(blocks, firstQueryNs: firstQueryNs, keepHistory: false);
                tracks[key] = track;
            }
            return track;
        }
    }
}
