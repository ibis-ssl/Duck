using Tracker.Core.Robots;

namespace Tracker.Core;

public sealed partial class TrackerEngine
{
    private sealed record RobotKey(TrackerTeam Team, uint RobotId);
    private readonly RobotTrackingSession robotSession;
    private RobotTrackingSession? lastCameraRobots;
    private CameraRobotCommands? cameraCommands;

    // 比較時だけ、出力候補が今回実際に採用した撮影を通知する。
    internal Action<RobotSample>? OnRobotObservation { get; init; }

    // 試合比較では出力した候補の主カメラを、出力値とは別に受け取る。
    internal Action<RobotCameraOutput>? OnRobotOutputCamera { get; init; }

    internal readonly record struct RobotCameraOutput(TrackerTeam Team, uint RobotId, long At,
        int Camera, long PrimaryNs, long CorrectionNs);

    /// <summary>ER 方式の観測、予測、補正、出力を本家の雑音設定で使う。</summary>
    public TrackerEngine() : this(RobotTrackingParts.ErForce, alignNoise: false, comparison: false) { }

    /// <summary>指定した自チームだけ、撮影時刻と同期した並進速度の指令を予測に利用できるようにする。</summary>
    /// <param name="ownTeam">指令の送信先として確認済みの自チーム色。</param>
    public TrackerEngine(TrackerTeam ownTeam)
        : this(RobotTrackingParts.ErForce, alignNoise: false, comparison: false, ownTeam)
    {
        if (ownTeam is not (TrackerTeam.Blue or TrackerTeam.Yellow))
        {
            throw new ArgumentOutOfRangeException(nameof(ownTeam));
        }
    }

    private TrackerEngine(RobotTrackingParts parts, bool alignNoise, bool comparison, TrackerTeam ownTeam = TrackerTeam.Unknown)
    {
        robotSession = new RobotTrackingSession(RobotTrackingBlocks.Create(parts, alignNoise), comparison, ownTeam);
    }

    /// <summary>
    /// 追跡中の自チーム機へ届く速度指令を記録する。観測やフレームは生成しない。
    /// 同じスレッドから、指令が効く区間を確定する Update より先に呼び出す。
    /// </summary>
    /// <param name="team">指令の送信先の色。</param>
    /// <param name="robotId">指令の送信先の機体番号。</param>
    /// <param name="effectiveNs">撮影と同じ時計に換算した指令の適用開始時刻（ナノ秒）。</param>
    /// <param name="vxMmPerS">SSL フィールド座標での目標 X 速度（mm/s）。</param>
    /// <param name="vyMmPerS">SSL フィールド座標での目標 Y 速度（mm/s）。</param>
    /// <param name="accelerationLimitMmPerS2">機体の加速度上限（mm/s²）。0 はシミュレーターの既定値を使う。</param>
    /// <returns>対象が有効で、未確定の時間帯に新しい指令として登録できた場合だけ真。</returns>
    public bool TryQueueRobotVelocity(TrackerTeam team, uint robotId, long effectiveNs, double vxMmPerS, double vyMmPerS,
        double accelerationLimitMmPerS2 = 0)
        => QueueRobotGoal(team, robotId, effectiveNs, new(vxMmPerS, vyMmPerS, accelerationLimitMmPerS2));

    // シミュレーターの非常停止時は速度目標をゼロとみなさず、直前の指令の適用区間だけを閉じる。
    internal void EndRobotVelocity(TrackerTeam team, uint robotId, long effectiveNs)
        => QueueRobotGoal(team, robotId, effectiveNs, null);

    private bool QueueRobotGoal(TrackerTeam team, uint id, long effectiveNs, RobotCommandHistory.Velocity? goal)
    {
        var visible = cameraUpdates ? lastCameraRobots : robotSession;
        if (visible is null || !visible.TryQueue(team, id, effectiveNs, goal))
        {
            return false;
        }
        if (lastCameraRobots is not null)
        {
            (cameraCommands ??= new()).Remember(visible.LastFrameNs, id, visible.LatestInput(id));
        }
        return true;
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
    private sealed class RobotTrackingSession(RobotTrackingBlocks blocks, bool comparison, TrackerTeam ownTeam)
    {
        private readonly Dictionary<RobotKey, RobotTrackingPipeline> tracks = [];
        private readonly Dictionary<uint, RobotCommandHistory> controls = [];
        private long lastFrameNs;
        private bool rejectNearbyIds;
        private long firstQueryNs;
        private long arrivals;

        internal RobotTrackingSession CopyForReplay()
        {
            var copy = new RobotTrackingSession(blocks, comparison, ownTeam)
            {
                rejectNearbyIds = rejectNearbyIds,
                lastFrameNs = lastFrameNs,
                firstQueryNs = firstQueryNs,
                arrivals = arrivals,
            };
            foreach (var (key, track) in tracks)
            {
                if (key.Team == ownTeam)
                {
                    var history = controls[key.RobotId].CopyForReplay();
                    copy.controls.Add(key.RobotId, history);
                    copy.tracks.Add(key, track.CopyForReplay(WithCommands(history)));
                }
                else
                {
                    copy.tracks.Add(key, track.CopyForReplay());
                }
            }
            return copy;
        }

        internal long NextArrival() => ++arrivals;
        internal long LastFrameNs => lastFrameNs;
        internal bool UsesCommands => ownTeam != TrackerTeam.Unknown;
        internal bool RejectsNearbyIds => rejectNearbyIds;
        internal RobotCommandHistory.Input LatestInput(uint id) => controls[id].LatestInput;
        internal void RestoreInputs(uint id, List<RobotCommandHistory.Input> inputs)
        {
            if (controls.TryGetValue(id, out var history))
            {
                foreach (var input in inputs) history.RestoreInput(input);
            }
        }

        internal bool TryQueue(TrackerTeam team, uint robotId, long effectiveNs, RobotCommandHistory.Velocity? goal) =>
            team == ownTeam && effectiveNs >= lastFrameNs && effectiveNs - lastFrameNs <= 1_000_000_000
                && controls.TryGetValue(robotId, out var history) && history.TryAdd(effectiveNs, goal);

        internal void Clear()
        {
            firstQueryNs = 0;
            arrivals = 0;
            tracks.Clear();
            controls.Clear();
            lastFrameNs = 0;
        }

        internal Dictionary<RobotKey, uint> Update(TrackerEngine engine, TrackerEngineSettings settings,
            IReadOnlyList<BufferedDetection> detections, long timestampNs, List<TrackedRobotState> robots, bool announceOutput)
        {
            if (rejectNearbyIds != settings.ErForceNearbyIdRejection)
            {
                // 切替前の出力履歴を新しい方式の判定に流用しない。
                tracks.Clear();
                controls.Clear();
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
                lastFrameNs = frame.EventTimestampNs;
                var samples = new Dictionary<RobotKey, RobotSample?>();
                Read(frame.RobotsBlue, TrackerTeam.Blue);
                Read(frame.RobotsYellow, TrackerTeam.Yellow);
                // 今回の出力で位置を更新する前に、全機体の判定を終える。列挙順で結果を変えない。
                foreach (var (key, track) in tracks)
                {
                    track.Expire(frame.EventTimestampNs);
                    if (key.Team == ownTeam && !track.HasCandidates)
                    {
                        // 同じ撮影ですぐに再検出しても、失効した機体の指令は引き継がない。
                        controls[key.RobotId].Clear();
                    }
                }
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
                    // 比較用の単一候補に渡すのは、確定した撮影で検出した機体だけ。
                    var (result, updates) = track.Step(frame.EventTimestampNs, incoming,
                        !blocks.UsesCandidates && incoming is { } detected ? [detected] : []);
                    if (!track.HasCandidates)
                    {
                        tracks.Remove(key);
                        if (key.Team == ownTeam)
                        {
                            controls.Remove(key.RobotId);
                        }
                    }
                    if (incoming is { } seen && updates.Any(update => update.Observation.SourceNs == seen.SourceNs
                        && update.Observation.Camera == seen.Camera))
                    {
                        if (key.Team == ownTeam)
                        {
                            controls[key.RobotId].Observe(seen);
                        }
                        fresh[key] = frame.CameraId;
                        // 先行出力では、履歴の確定・再計算時に既に伝えた観測を重ねて通知しない。
                        if (!engine.cameraUpdates || frame.ArrivalOrder == engine.replayArrivalOrder)
                        {
                            engine.OnRobotObservation?.Invoke(seen);
                        }
                    }
                    if (i == detections.Count - 1)
                    {
                        Publish(key, track, result, 1, 1);
                    }
                }

                // 指令受付時に既に表示していた撮影までは、指令を後付けしない。
                engine.cameraCommands?.RestoreAfter(frame.EventTimestampNs, this);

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

            void Publish(RobotKey key, RobotTrackingPipeline track, Kinematics? result, float visibility, double quality)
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
                if (announceOutput && engine.OnRobotOutputCamera is { } report && track.OutputCamera is { } origin)
                {
                    report(new(key.Team, key.RobotId, lastFrameNs, origin.Camera, origin.PrimaryNs, origin.CorrectionNs));
                }
            }
        }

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

        private RobotTrackingBlocks WithCommands(RobotCommandHistory commands) => blocks with
        {
            Prediction = new ErForcePrediction(alignNoise: false, commands),
            Output = new ErForceOutput(commands),
        };

        private RobotTrackingPipeline Track(RobotKey key)
        {
            if (!tracks.TryGetValue(key, out var track))
            {
                var selected = blocks;
                if (key.Team == ownTeam)
                {
                    var commands = new RobotCommandHistory();
                    controls.Add(key.RobotId, commands);
                    selected = WithCommands(commands);
                }
                track = new RobotTrackingPipeline(selected, firstQueryNs: firstQueryNs, keepHistory: false,
                    preferFreshCamera: !comparison, rememberPublishedPositions: rejectNearbyIds);
                tracks[key] = track;
            }
            return track;
        }
    }
}
