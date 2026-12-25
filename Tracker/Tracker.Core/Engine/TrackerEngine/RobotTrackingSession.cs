using Tracker.Core.Robots;

namespace Tracker.Core;

public sealed partial class TrackerEngine
{
    private sealed record RobotKey(TrackerTeam Team, uint RobotId);
    private readonly RobotTrackingSession robotSession;

    // 比較時だけ、出力候補が今回実際に採用した撮影を通知する。
    internal Action<RobotSample>? OnRobotObservation { get; init; }

    /// <summary>ER 方式の観測、予測、補正、出力を本家の雑音設定で使う。</summary>
    public TrackerEngine() : this(RobotTrackingParts.ErForce, alignNoise: false, comparison: false) { }

    private TrackerEngine(RobotTrackingParts parts, bool alignNoise, bool comparison)
    {
        robotSession = new RobotTrackingSession(RobotTrackingBlocks.Create(parts, alignNoise), comparison);
    }

    /// <summary>
    /// ロボットの処理を部分ごとに選んで比較するエンジンを作る。
    /// 本体では引数なしで生成し、全処理を ER 方式で実行する。
    /// </summary>
    /// <param name="erForceParts">ER-Force 方式で処理する箇所。それ以外は比較用の対照方式を使う。</param>
    /// <param name="alignNoise">全カメラの観測誤差をそろえ、切替時の追加雑音を無効にする。</param>
    /// <returns>各機体の比較状態を独立して保持するトラッカー。</returns>
    public static TrackerEngine ForRobotComparison(RobotTrackingParts erForceParts, bool alignNoise = false)
    {
        return new TrackerEngine(erForceParts, alignNoise, comparison: true);
    }

    // 記録の直接照合と違い、TrackerEngine では通常の領域指定・並べ替え・フレーム確定を先に適用する。
    private sealed class RobotTrackingSession(RobotTrackingBlocks blocks, bool comparison, bool receiveOrdered = false)
    {
        private readonly Dictionary<RobotKey, RobotTrackingPipeline> tracks = [];
        private readonly Dictionary<RobotKey, long>? observedAt = receiveOrdered ? [] : null;
        private bool rejectNearbyIds;
        private long firstQueryNs;
        private long arrivals;

        internal RobotTrackingSession ForReceivedFrames() => new(blocks, comparison, receiveOrdered: true);

        internal RobotTrackingSession CopyForReplay()
        {
            var copy = new RobotTrackingSession(blocks, comparison, receiveOrdered)
            {
                rejectNearbyIds = rejectNearbyIds,
                firstQueryNs = firstQueryNs,
                arrivals = arrivals,
            };
            if (observedAt is not null)
                foreach (var (key, ns) in observedAt)
                    copy.observedAt!.Add(key, ns);
            foreach (var (key, track) in tracks)
            {
                copy.tracks.Add(key, track.CopyForReplay());
            }
            return copy;
        }

        internal List<TrackedRobotState> Project(long timeNs, TrackerEngineSettings settings, int? desiredCamera = null)
        {
            var robots = new List<TrackedRobotState>(tracks.Count);
            if (PassesOutputVisibility(1, GetRobotOutputVisibilityThreshold(settings)))
                foreach (var (key, track) in tracks)
                    if (track.Project(timeNs, desiredCamera) is { } state) robots.Add(ToRobot(key, state, 1, 1));
            robots.Sort(TrackedRobotComparer.Instance);
            return robots;
        }

        internal long NextArrival() => ++arrivals;

        internal void Expire(long currentNs)
        {
            foreach (var (key, track) in tracks.ToArray())
            {
                track.Expire(currentNs);
                if (track.HasCandidates) continue;
                tracks.Remove(key);
                observedAt?.Remove(key);
            }
        }

        internal void Clear()
        {
            firstQueryNs = 0;
            arrivals = 0;
            tracks.Clear();
            observedAt?.Clear();
        }

        internal Dictionary<RobotKey, uint> Update(TrackerEngine? engine, TrackerEngineSettings settings,
            IReadOnlyList<BufferedDetection> detections, long timestampNs, List<TrackedRobotState>? robots)
        {
            if (rejectNearbyIds != settings.ErForceNearbyIdRejection)
            {
                // 切替前の出力履歴を新しい方式の判定に流用しない。
                tracks.Clear();
                observedAt?.Clear();
                firstQueryNs = 0;
                rejectNearbyIds = settings.ErForceNearbyIdRejection;
            }
            if (firstQueryNs == 0)
            {
                firstQueryNs = timestampNs;
            }

            var fresh = new Dictionary<RobotKey, uint>();
            // 同じ撮影時刻のカメラは先に届いたものが主になる。球と保存用のカメラ順には手を触れない。
            detections = detections.OrderBy(d => d.EventTimestampNs).ThenBy(d => d.ArrivalOrder).ToArray();
            // ER 方式では、1 枚の撮影を 1 照会とする。グループ末尾に見えている機体だけを出力する。
            for (var i = 0; i < detections.Count; i++)
            {
                var frame = detections[i];
                var samples = new Dictionary<RobotKey, RobotSample?>();
                Read(frame.RobotsBlue, TrackerTeam.Blue);
                Read(frame.RobotsYellow, TrackerTeam.Yellow);
                // 今回の出力で位置を更新する前に、全機体の判定を終える。列挙順で結果を変えない。
                if (!receiveOrdered)
                    foreach (var track in tracks.Values)
                        track.Expire(frame.EventTimestampNs);
                if (rejectNearbyIds)
                {
                    foreach (var (key, sample) in samples)
                    {
                        if (sample is { } incoming && IsNearAnotherNumber(key.RobotId, incoming))
                        {
                            samples[key] = null;
                        }
                    }
                }
                foreach (var (key, track) in tracks.ToArray())
                {
                    var incoming = samples.GetValueOrDefault(key);
                    // 同一機体の別カメラで処理時間が長いと、復元した時刻が逆行する。
                    // 確定履歴を巻き戻さず、同じフレームの別機体はそれぞれ判定する。
                    if (observedAt is not null)
                    {
                        if (frame.EventTimestampNs < observedAt.GetValueOrDefault(key)) continue;
                        if (incoming.HasValue) observedAt[key] = frame.EventTimestampNs;
                    }
                    // 比較用の単一候補に渡すのは、確定した撮影で検出した機体だけ。
                    var (result, updates) = track.Step(frame.EventTimestampNs, incoming,
                        !blocks.UsesCandidates && incoming is { } detected ? [detected] : []);
                    if (!track.HasCandidates)
                    {
                        tracks.Remove(key);
                        observedAt?.Remove(key);
                    }
                    if (engine is not null && incoming is { } seen && updates.Any(update => update.Observation.SourceNs == seen.SourceNs
                        && update.Observation.Camera == seen.Camera))
                    {
                        fresh[key] = frame.CameraId;
                        // 先行出力では、履歴の確定・再計算時に既に伝えた観測を重ねて通知しない。
                        if (!engine.cameraUpdates || frame.ArrivalOrder == engine.replayArrivalOrder)
                        {
                            engine.OnRobotObservation?.Invoke(seen);
                        }
                    }
                    if (robots is not null && i == detections.Count - 1)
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
                robots!.Add(ToRobot(key, state, visibility, quality));
            }
        }

        private static TrackedRobotState ToRobot(RobotKey key, Kinematics state, float visibility, double quality) => new()
        {
            Team = key.Team, RobotId = key.RobotId, XMm = state.X, YMm = state.Y,
            OrientationRad = state.Angle, VXMmPerS = state.Vx, VYMmPerS = state.Vy,
            AngularVelocityRadPerS = state.Omega, Visibility = visibility, Quality = quality
        };

        private bool IsNearAnotherNumber(uint number, RobotSample sample)
        {
            // チームをまたいで比較するが、相手の同じ番号は比較対象外。
            foreach (var (key, track) in tracks)
            {
                if (key.RobotId != number && track.IsNearPublishedPosition(sample))
                {
                    return true;
                }
            }
            return false;
        }

        private RobotTrackingPipeline Track(RobotKey key)
        {
            if (!tracks.TryGetValue(key, out var track))
            {
                track = new RobotTrackingPipeline(blocks, firstQueryNs: firstQueryNs, keepHistory: false,
                    preferFreshCamera: !comparison, rememberPublishedPositions: rejectNearbyIds);
                tracks[key] = track;
            }
            return track;
        }
    }
}
