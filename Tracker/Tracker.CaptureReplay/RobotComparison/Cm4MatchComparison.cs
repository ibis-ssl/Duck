using System.Text.Json;
using System.Text.Json.Nodes;
using Tracker.Core;
using static Tracker.CaptureReplay.Cm4MatchTape;

namespace Tracker.CaptureReplay;

// Linux 短縮試合の固定条件（None・黄）のみ。通常録画・実機にはこの時刻換算を使わない。
internal sealed class Cm4MatchComparison
{
    private const TrackerTeam Team = TrackerTeam.Yellow;
    // 指令の採点は同じ撮影組・時刻の二系統を比べる。製品のカメラ先行配信とは独立した固定条件。
    private static readonly TrackerEngineSettings MatchSettings = ProductRobotTrace.CreateSettings(publishOnArrival: false);
    private const long CameraLeadNs = 30_000_000; // t_capture = 物理更新時刻 + (35 - 5) ms
    private readonly uint? scoredRobot;
    private readonly TrackerEngine baseline;
    private readonly Cm4MatchCameraGaps? cameraGaps;
    private readonly TrackerEngine controlled = new(Team);
    private readonly Cm4MatchScores scores;
    private readonly Player[] players = Enumerable.Range(0, Cm4VelocitySlot.Robots).Select(_ => new Player()).ToArray();
    private long wireMinusCaptureNs;
    private int commandPackets;
    private int registered;
    private int late;
    private int onlyBaseline;
    private int onlyControlled;
    private int changed;
    private int outputs;
    private int groupedOutputs;
    private long totalOffsetNs;

    private Cm4MatchComparison(bool cameraCoverage, uint? scoredRobot)
    {
        this.scoredRobot = scoredRobot;
        cameraGaps = cameraCoverage ? new Cm4MatchCameraGaps() : null;
        scores = new Cm4MatchScores(cameraCoverage);
        baseline = cameraGaps is { } gaps ? new() { OnRobotOutputCamera = gaps.CaptureOutput } : new();
    }

    internal static int Run(string path, TextWriter output, bool cameraCoverage = false, uint? scoredRobot = null)
    {
        var match = new Cm4MatchComparison(cameraCoverage, scoredRobot);
        match.Compare(path, output);
        return 0;
    }

    private void Compare(string path, TextWriter output)
    {
        // 1 周目：時計と採点用の物理位置。Vision の送信予定と実際の出力の差の中央値で、
        // 単調時計を同一名前空間の記録時計へ換算する。追従の良し悪しから時差を選ばない。
        var offsets = new List<long>();
        var cameras = new SortedDictionary<uint, int>();
        foreach (var packet in Read(path))
        {
            if (packet.Port >= FeedbackBase)
            {
                var id = (uint)(packet.Port - FeedbackBase);
                if (ScoreId(id)) players[id].Scores.Reference.Add(packet.WireNs, packet.Data.Span);
            }
            else if (packet.Port == VisionPort && SSL_WrapperPacket.Parser.ParseFrom(packet.Data.Span).Detection is { } frame)
            {
                var sent = Nanoseconds(frame.TSent);
                if (!frame.HasCameraId || Math.Abs(sent - Nanoseconds(frame.TCapture) - 5_000_000) > 1000)
                {
                    throw new InvalidDataException("None のカメラ時刻（処理 5 ms）が必要です。");
                }
                offsets.Add(packet.WireNs - sent);
                cameras[frame.CameraId] = cameras.GetValueOrDefault(frame.CameraId) + 1;
            }
        }
        if (offsets.Count == 0)
        {
            throw new InvalidDataException("撮影データがありません。");
        }
        offsets.Sort();
        var median = offsets[offsets.Count / 2];
        wireMinusCaptureNs = median - CameraLeadNs;
        var jitter = offsets.Select(offset => Math.Abs(offset - median)).Order().ToArray();
        var p95 = jitter[(jitter.Length - 1) * 95 / 100];
        if (p95 > 10_000_000)
        {
            throw new InvalidDataException("Vision 送信時刻のばらつきが 10 ms を超えるため比較できません。");
        }

        if (cameraGaps is not null)
        {
            foreach (var player in players)
            {
                player.PrepareOnsets();
            }
        }

        // 2 周目：届いた順に同じ撮影を両方に渡す。物理位置は推定には渡さない。
        foreach (var packet in Read(path))
        {
            if (packet.Port == CommandPort)
            {
                var t = checked(packet.WireNs - wireMinusCaptureNs);
                commandPackets++;
                for (uint id = 0; id < players.Length; id++)
                {
                    var player = players[id];
                    if (player.LastVision is { } seen && t - player.LastVisionNs is >= 0 and <= 500_000_000
                        && player.Slot.Queue(controlled, Team, id, t, (seen.X, seen.Y), packet.Data.Span) is { } goal)
                    {
                        if (goal.Speed.HasValue && ScoreId(id)) registered++;
                        player.Keep(goal);
                    }
                }
            }
            else if (packet.Port == VisionPort)
            {
                Track(SSL_WrapperPacket.Parser.ParseFrom(packet.Data.Span));
            }
        }
        var commandScored = scoredRobot.HasValue ? scores.HasPairedCommand : scores.HasScoredCommandEffect;
        var comparable = registered > 0 && scores.HasMotion && commandScored;
        var summary = new
        {
            comparable, frames = offsets.Count, cameras = cameras.Count,
            wireJitterP95Ms = Math.Round(p95 / 1e6, 3), cameraLeadMs = CameraLeadNs / 1_000_000,
            outputs, groupedOutputs,
            meanOutputOffsetMs = outputs == 0 ? (double?)null : Math.Round(totalOffsetNs / 1e6 / outputs, 3),
            commandPackets, registered, changed, late, onlyBaseline, onlyControlled,
            feedback = players.Sum(p => p.Scores.Reference.Count),
            breaks = players.Sum(p => p.Scores.Reference.Breaks),
            results = scores.Result(),
        };
        if (cameraGaps is null)
        {
            output.WriteLine(JsonSerializer.Serialize(summary));
        }
        else
        {
            var withCamera = JsonSerializer.SerializeToNode(summary)!.AsObject();
            if (scoredRobot is { } id)
            {
                withCamera["scoredRobotId"] = id;
                withCamera["framesPerCamera"] = JsonSerializer.SerializeToNode(cameras);
            }
            withCamera["cameraCoverage"] = JsonSerializer.SerializeToNode(scores.CameraResult());
            output.WriteLine(withCamera.ToJsonString());
        }
        if (!comparable)
        {
            throw new InvalidDataException(scoredRobot.HasValue
                ? "対象機の指令に対応する採点、または撮影と物理位置の時刻対応を確認できません。"
                : "採点できた指令の効果、または撮影と物理位置の時刻対応を確認できません。");
        }
    }

    private void Track(SSL_WrapperPacket packet)
    {
        if (packet.Detection is { } frame)
        {
            var time = Nanoseconds(frame.TCapture);
            foreach (var robot in frame.RobotsYellow)
            {
                if (robot.HasRobotId && robot.RobotId < players.Length && robot.HasX && robot.HasY
                    && float.IsFinite(robot.X) && float.IsFinite(robot.Y))
                {
                    var player = players[robot.RobotId];
                    if (time > player.LastVisionNs) (player.LastVision, player.LastVisionNs) = (robot, time);
                }
            }
        }
        cameraGaps?.BeginUpdate();
        var a = baseline.Update(packet, MatchSettings);
        var b = controlled.Update(packet, MatchSettings);
        late += a.Diagnostics.LatePacketDropCount;
        if (a.CommittedFrames.Count != b.CommittedFrames.Count)
        {
            throw new InvalidDataException("比較するフレーム数が一致しません。");
        }
        foreach (var (left, right) in a.CommittedFrames.Zip(b.CommittedFrames))
        {
            // フレームのラベルは先頭だが、RobotTrackingSession が出力する状態は最後の撮影時点。
            var at = left.SourceDetections.Max(d => d.EventTimestampNs);
            if (left.DataTimestampNs != right.DataTimestampNs || at != right.SourceDetections.Max(d => d.EventTimestampNs))
            {
                throw new InvalidDataException("比較するフレームの撮影時刻が一致しません。");
            }
            cameraGaps?.CaptureVision(left.SourceDetections);
            outputs++;
            if (at != left.DataTimestampNs) groupedOutputs++;
            totalOffsetNs += at - left.DataTimestampNs;
            foreach (var x in left.Robots.Where(IsOwn))
            {
                var evidence = cameraGaps?.Read(x.RobotId, at) ?? default;
                var player = players[x.RobotId];
                var wireAt = checked(at + wireMinusCaptureNs);
                var onset = cameraGaps is { } gaps ? player.ReadOnsets(gaps, x.RobotId, wireAt, wireMinusCaptureNs) : default;
                scores.CountOnsets(onset);
                var y = right.Robots.SingleOrDefault(r => r.Team == Team && r.RobotId == x.RobotId);
                if (y is null)
                {
                    onlyBaseline++;
                    scores.CountMissingControlled(evidence);
                    continue;
                }
                if (x.VXMmPerS != y.VXMmPerS || x.VYMmPerS != y.VYMmPerS) changed++;
                var raw = left.SourceDetections.Where(d => d.EventTimestampNs == at)
                    .SelectMany(d => d.RobotsYellow).FirstOrDefault(r => r.HasRobotId && r.RobotId == x.RobotId);
                var speed = player.SpeedAt(at, out var commandBetweenOutputs);
                scores.Add(player.Scores, wireAt, speed, x, y, raw, evidence, onset, commandBetweenOutputs);
            }
            var missingBase = right.Robots.Count(r => IsOwn(r)
                && !left.Robots.Any(p => p.Team == Team && p.RobotId == r.RobotId));
            onlyControlled += missingBase;
            scores.CountMissingBaseline(missingBase);
        }

        bool IsOwn(TrackedRobotState robot) =>
            robot.Team == Team && robot.RobotId < Cm4VelocitySlot.Robots && ScoreId(robot.RobotId);
    }

    // 機体を絞るのは採点だけ。両推定器には他機を含む全撮影と、指令あり側には全機の指令を渡す。
    private bool ScoreId(uint id) => scoredRobot is null || id == scoredRobot;

    private static long Nanoseconds(double seconds) =>
        checked((long)Math.Round(seconds * 1e9, MidpointRounding.AwayFromZero));

    private sealed class Player
    {
        internal Cm4MatchScores.Robot Scores { get; } = new();
        internal Cm4VelocitySlot Slot { get; } = new();
        internal SSL_DetectionRobot? LastVision;
        internal long LastVisionNs;
        private readonly Queue<Cm4VelocitySlot.Applied> goals = new();
        private Cm4VelocitySlot.Applied current;
        private Queue<SimulatorReference.Onset>? onsets;
        private List<Cm4VelocitySlot.Applied>? applied;

        internal void PrepareOnsets()
        {
            onsets = new(Scores.Reference.FindOnsets());
            applied = [];
        }

        internal Cm4MatchScores.Onsets ReadOnsets(Cm4MatchCameraGaps gaps, uint id, long wireAt, long offsetNs)
        {
            if (onsets is not { } pending)
            {
                return default;
            }

            var count = 0;
            var supported = 0;
            while (pending.TryPeek(out var onset) && onset.ToNs <= wireAt)
            {
                pending.Dequeue();
                var from = checked(onset.FromNs - offsetNs);
                var to = checked(onset.ToNs - offsetNs);
                if (wireAt - onset.ToNs > 40_000_000 || !gaps.IsPrimaryMissingThroughout(id, from, to))
                {
                    continue;
                }
                count++;
                if (HadMovingCommand(from, to))
                {
                    supported++;
                }
            }
            return new(count, supported);
        }

        private bool HadMovingCommand(long from, long to)
        {
            var history = applied!;
            var index = history.FindLastIndex(goal => goal.TimeNs <= from);
            if (index < 0 || from - history[index].TimeNs >= 20_000_000 || history[index].Speed is not >= 400)
            {
                return false;
            }

            for (; index + 1 < history.Count && history[index + 1].TimeNs <= to; index++)
            {
                if (history[index + 1].TimeNs - history[index].TimeNs >= 20_000_000
                    || history[index + 1].Speed is not >= 400)
                {
                    return false;
                }
            }
            return to - history[index].TimeNs < 20_000_000;
        }

        internal void Keep(Cm4VelocitySlot.Applied goal)
        {
            if (goals.Count >= 2048) goals.Dequeue();
            goals.Enqueue(goal);
            applied?.Add(goal);
        }

        // 出力確定までに届いた、撮影時刻より先の目標を採点の条件に使わない。
        internal double? SpeedAt(long time, out bool commandBetweenOutputs)
        {
            commandBetweenOutputs = false;
            while (goals.TryPeek(out var next) && next.TimeNs <= time)
            {
                current = goals.Dequeue();
                commandBetweenOutputs |= current.Speed.HasValue;
            }
            return time - current.TimeNs is >= 0 and < 20_000_000 ? current.Speed : null;
        }
    }
}
