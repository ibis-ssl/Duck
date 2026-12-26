using Google.Protobuf;
using Tracker.Core;

namespace Tracker.CaptureReplay;

/// <summary>生 Vision を受信順と単調経過時刻で ER-Force 周期世界に入力する。</summary>
internal static class PeriodicCaptureReplayRunner
{
    private const long PeriodNs = 10_000_000;

    /// <summary>既定の製品周期と同じ世界で再計算し、凍結した公式結果を集計する。</summary>
    internal static ReplaySummary Run(string capturePath, TrackerEngineSettings settings, ErForceBallModel model,
        IReadOnlyList<Condition> detailFilters, int maxDetails, int maxDetailRobots, string? metadataPath,
        bool analyzeLatency, int maxLatencyFrames, bool includeTrackerSnapshots, FeedbackReplayComparison? feedback)
    {
        var engine = new TrackerEngine();
        engine.EnableSelectedWorld(model);
        var publisher = new TrackerPublisherOptions { PublishUdp = false };
        feedback?.UsePeriodicComparison();
        long? origin = null;
        long lastElapsed = 0, nextCycle = PeriodNs, sequence = 0;
        long? previousDetection = null;
        double detectionDelta = 0;
        int detectionIntervals = 0;
        uint frameNumber = 0;
        int packets = 0, detections = 0, geometries = 0, frames = 0, maxBalls = 0, maxRobots = 0;
        int maxRawBalls = 0, maxRawYellow = 0, maxRawBlue = 0, matching = 0;
        int rawBalls = 0, rawYellow = 0, rawBlue = 0;
        var details = new List<string>();
        var latency = new List<string>();

        foreach (var record in VisionPacketCaptureReader.ReadRecords(capturePath))
        {
            var receiverNs = record.ReceiverTimestampNs ??
                checked((record.ReceivedAt.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) * 100);
            origin ??= receiverNs;
            var elapsed = checked(receiverNs - origin.Value);
            if (elapsed < lastElapsed)
                throw new InvalidDataException("Vision の受信時刻が逆行しています。周期再生の時刻を確定できません。");
            while (nextCycle < elapsed)
                Publish();
            lastElapsed = elapsed;
            var packet = record.ParsePacket();
            packets++;
            if (packet.Detection is { } detection)
            {
                detections++;
                if (previousDetection is long previous)
                {
                    detectionDelta += (elapsed - previous) / 1_000_000d;
                    detectionIntervals++;
                }
                previousDetection = elapsed;
                rawBalls += detection.Balls.Count;
                rawYellow += detection.RobotsYellow.Count;
                rawBlue += detection.RobotsBlue.Count;
            }
            if (packet.Geometry is not null) geometries++;
            _ = engine.ReceiveSelectedWorld(packet, elapsed, settings);
        }
        if (origin.HasValue) Publish();
        if (analyzeLatency)
            latency.Insert(0, FormattableString.Invariant($"latencySummary mode=erforce-periodic rawDetections={detections} committedFrames={frames} rawAvgDeltaMs={(detectionIntervals == 0 ? 0 : detectionDelta / detectionIntervals):F3} intervalNs={PeriodNs} sourceCommitLag=unavailable"));
        return new ReplaySummary(packets, detections, geometries, frames,
            maxBalls, maxRobots, maxRawBalls, maxRawYellow, maxRawBlue, details, matching - details.Count,
            includeTrackerSnapshots ? TrackerSnapshotReplayLineFormatter.ReadLines(metadataPath) : [], latency);

        void Publish()
        {
            var elapsed = nextCycle;
            nextCycle = checked(nextCycle + PeriodNs);
            var output = engine.PrepareSelectedWorld(elapsed, ++sequence, 0, checked(frameNumber + 1), settings, publisher);
            if (output.Outcome == SelectedPublicationOutcome.Fault)
                throw new InvalidDataException($"ER-Force 周期世界の計算障害: {output.Reason}");
            maxRawBalls = Math.Max(maxRawBalls, rawBalls);
            maxRawYellow = Math.Max(maxRawYellow, rawYellow);
            maxRawBlue = Math.Max(maxRawBlue, rawBlue);
            if (output.ReadPacket() is { TrackedFrame: { } frame })
            {
                frameNumber = frame.FrameNumber;
                frames++;
                maxBalls = Math.Max(maxBalls, frame.Balls.Count);
                maxRobots = Math.Max(maxRobots, frame.Robots.Count);
                var receiverNs = checked(origin!.Value + elapsed);
                feedback?.ObservePeriodic(frame, receiverNs);
                if (analyzeLatency && latency.Count < maxLatencyFrames)
                    latency.Add(FormattableString.Invariant($"latencyPeriod sequence={sequence} elapsedNs={elapsed} internalQueryNs={output.InternalQueryNs} publicQueryNs={output.PublicQueryNs}"));
                if (detailFilters.Count > 0 && detailFilters.All(condition => condition.Evaluate(condition.Metric switch
                    {
                        "frame" => (int)Math.Min(int.MaxValue, frame.FrameNumber),
                        "balls" => frame.Balls.Count,
                        "robots" => frame.Robots.Count,
                        "raw-balls" => rawBalls,
                        "raw-yellow" => rawYellow,
                        "raw-blue" => rawBlue,
                        _ => throw new InvalidOperationException($"Unsupported detail metric '{condition.Metric}'.")
                    })))
                {
                    matching++;
                    if (details.Count < maxDetails)
                    {
                        var displayed = output.ReadPacket()!;
                        while (displayed.TrackedFrame.Robots.Count > Math.Max(0, maxDetailRobots))
                            displayed.TrackedFrame.Robots.RemoveAt(displayed.TrackedFrame.Robots.Count - 1);
                        details.Add(FormattableString.Invariant($"period={sequence} elapsedNs={elapsed} intervalRawBalls={rawBalls} intervalRawYellow={rawYellow} intervalRawBlue={rawBlue} committedFrame={frame.FrameNumber} balls={frame.Balls.Count} robots={frame.Robots.Count} official={JsonFormatter.Default.Format(displayed)}"));
                    }
                }
            }
            rawBalls = rawYellow = rawBlue = 0;
        }
    }
}
