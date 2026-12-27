using SslGameLog;
using Tracker.Core;

namespace Tracker.CaptureReplay;

/// <summary>帰還を元の観測受信時刻で照合する。追跡計算は変更しない。</summary>
internal sealed class FeedbackReplayComparison
{
    private const long FreshnessNs = 50_000_000;
    private readonly record struct SourceKey(uint Frame, uint Camera, long EventTimestampNs);
    private readonly record struct FeedbackSample(long Time, double? Speed, string Bag);
    private readonly Dictionary<SourceKey, long> sourceTimes = [];
    private readonly Dictionary<(TrackerTeam Team, uint Robot), List<FeedbackSample>> history = [];
    private readonly List<double> speedErrors = [];
    private readonly List<double> rawPositionErrors = [];
    private readonly PriorityQueue<string, double> speedOutliers = new();
    private long previousVisionTime = -1;
    private bool visionClockRegression;
    private bool periodicComparison;

    /// <summary>周期照会時刻を比較基準として設定する。</summary>
    internal void UsePeriodicComparison() => periodicComparison = true;
    private long records, decoded, skipped, missingTrack, missingTrackWithRaw, matched, missingSpeed, unknownSourceTime;

    private FeedbackReplayComparison(string path)
    {
        using var stream = File.OpenRead(path);
        long previousTime = -1;
        foreach (var entry in SslFeedbackLogReader.ReadEntries(stream))
        {
            records++;
            if (entry.Record is not { } record)
            {
                skipped++;
                continue;
            }

            if (record.ReceiverTimestampNs < previousTime)
                throw new InvalidDataException("Feedback receive clock moved backward; automatic synchronization is ambiguous.");
            previousTime = record.ReceiverTimestampNs;
            if (!record.TryReadRosFeedback(out var ros) || ros is null)
            {
                skipped++;
                continue;
            }

            decoded++;
            if (ros.TeamColor is not (1 or 2) || ros.ReceivedTimestampNs <= 0) continue;
            var key = ((TrackerTeam)ros.TeamColor.Value, ros.RobotNumber);
            if (!history.TryGetValue(key, out var samples)) history[key] = samples = [];
            samples.Add(new(record.ReceiverTimestampNs, ros.OdomSpeedMps, ros.BagName));
        }
    }

    /// <summary>指定済みまたは同じ共通名の帰還ログを開く。</summary>
    public static FeedbackReplayComparison? Open(string capturePath, string? feedbackPath)
    {
        var suffix = capturePath.EndsWith(".log.gz", StringComparison.OrdinalIgnoreCase) ? ".log.gz"
            : capturePath.EndsWith(".log", StringComparison.OrdinalIgnoreCase) ? ".log" : null;
        if (suffix is null)
        {
            if (feedbackPath is not null) throw new NotSupportedException("--feedback requires an SSL .log or .log.gz input.");
            return null;
        }

        if (feedbackPath is null)
        {
            var stem = capturePath[..^suffix.Length];
            var alternate = stem + (suffix == ".log.gz" ? ".log" : ".log.gz");
            if (File.Exists(alternate)) return null;
            feedbackPath = stem + ".feedback";
            if (!File.Exists(feedbackPath)) return null;
        }

        if (feedbackPath.EndsWith(".partial", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException("Incomplete feedback logs cannot be synchronized.");
        return new(feedbackPath);
    }

    /// <summary>確定時刻と区別するため、元のカメラ観測の受信時刻を記録する。</summary>
    public void RecordInput(VisionPacketCaptureRecord record, SSL_WrapperPacket packet)
    {
        var time = record.ReceiverTimestampNs ?? checked((record.ReceivedAt.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) * 100);
        if (time < previousVisionTime) visionClockRegression = true;
        previousVisionTime = time;
        if (packet.Detection is not { } detection) return;
        var seconds = detection.TCapture > 0 ? detection.TCapture : detection.TSent;
        var captureNs = (long)Math.Round(seconds * 1_000_000_000d, MidpointRounding.AwayFromZero);
        var key = new SourceKey(detection.FrameNumber, detection.CameraId, captureNs);
        if (!sourceTimes.TryAdd(key, time) && sourceTimes[key] != time)
            sourceTimes[key] = -1; // Duplicate identity with different receipt times is ambiguous.
    }

    /// <summary>確定したフレームを構成する全観測のうち、最新の元受信時刻で照合する。</summary>
    public void Observe(TrackerFrame frame)
    {
        if (visionClockRegression) return;
        if (frame.SourceDetections.Count == 0)
        {
            unknownSourceTime++;
            return;
        }

        long time = -1;
        foreach (var source in frame.SourceDetections)
        {
            if (!sourceTimes.TryGetValue(new(source.SourceFrameNumber, source.CameraId, source.EventTimestampNs), out var received) || received < 0)
            {
                unknownSourceTime++;
                return;
            }
            time = Math.Max(time, received);
        }

        foreach (var (key, samples) in history)
        {
            var index = LatestAtOrBefore(samples, time);
            if (index < 0) continue;
            var observation = samples[index];
            var age = time - observation.Time;
            if (age > FreshnessNs) continue;
            var robot = frame.Robots.FirstOrDefault(r => r.Team == key.Team && r.RobotId == key.Robot);
            if (robot is null)
            {
                missingTrack++;
                if (frame.SourceDetections.Any(d => (key.Team == TrackerTeam.Yellow ? d.RobotsYellow : d.RobotsBlue)
                    .Any(raw => raw.HasRobotId && raw.RobotId == key.Robot))) missingTrackWithRaw++;
                continue;
            }

            matched++;
            var trackSpeed = double.Hypot(robot.VXMmPerS, robot.VYMmPerS) / 1000;
            if (observation.Speed is { } speed && double.IsFinite(trackSpeed))
            {
                var error = Math.Abs(trackSpeed - speed);
                speedErrors.Add(error);
                speedOutliers.Enqueue(FormattableString.Invariant($"feedbackSpeedOutlier timeNs={time} bag={observation.Bag} team={key.Team} robot={key.Robot} trackerMps={trackSpeed:F4} odomMps={speed:F4} differenceMps={error:F4} feedbackAgeMs={age/1e6:F3}"), error);
                if (speedOutliers.Count > 10) speedOutliers.Dequeue();
            }
            else missingSpeed++;

            var minDistance = double.PositiveInfinity;
            foreach (var detection in frame.SourceDetections)
            {
                var rawRobots = key.Team == TrackerTeam.Yellow ? detection.RobotsYellow : detection.RobotsBlue;
                foreach (var raw in rawRobots)
                    if (raw.HasRobotId && raw.RobotId == key.Robot)
                        minDistance = Math.Min(minDistance, double.Hypot(robot.XMm - raw.X, robot.YMm - raw.Y));
            }
            if (double.IsFinite(minDistance)) rawPositionErrors.Add(minDistance);
        }
    }

    /// <summary>公式周期結果を同じ受信時計の照会時刻で帰還ログと比較する。観測元の帰属は推定しない。</summary>
    internal void ObservePeriodic(TrackedFrame frame, long timestampNs)
    {
        periodicComparison = true;
        if (visionClockRegression) return;
        foreach (var (key, samples) in history)
        {
            var index = LatestAtOrBefore(samples, timestampNs);
            if (index < 0) continue;
            var observation = samples[index];
            var age = timestampNs - observation.Time;
            if (age > FreshnessNs) continue;
            var robot = frame.Robots.FirstOrDefault(r => r.RobotId?.Id == key.Robot
                && r.RobotId.Team == (key.Team == TrackerTeam.Yellow ? Team.Yellow : Team.Blue));
            if (robot is null) { missingTrack++; continue; }
            matched++;
            if (observation.Speed is not { } speed || robot.Vel is null) { missingSpeed++; continue; }
            var trackSpeed = double.Hypot(robot.Vel.X, robot.Vel.Y);
            if (!double.IsFinite(trackSpeed)) { missingSpeed++; continue; }
            var error = Math.Abs(trackSpeed - speed);
            speedErrors.Add(error);
            speedOutliers.Enqueue(FormattableString.Invariant($"feedbackSpeedOutlier timeNs={timestampNs} bag={observation.Bag} team={key.Team} robot={key.Robot} trackerMps={trackSpeed:F4} odomMps={speed:F4} differenceMps={error:F4} feedbackAgeMs={age/1e6:F3}"), error);
            if (speedOutliers.Count > 10) speedOutliers.Dequeue();
        }
    }

    private static int LatestAtOrBefore(List<FeedbackSample> samples, long time)
    {
        int lo = 0, hi = samples.Count;
        while (lo < hi)
        {
            int middle = lo + (hi - lo) / 2;
            if (samples[middle].Time <= time) lo = middle + 1;
            else hi = middle;
        }
        return lo - 1;
    }

    /// <summary>照合の集計を出力する。</summary>
    public void WriteSummary(TextWriter output)
    {
        if (visionClockRegression)
        {
            output.WriteLine("feedbackComparisonSkipped=vision-clock-regression");
            return;
        }
        output.WriteLine(FormattableString.Invariant($"feedbackSummary records={records} rosDecoded={decoded} skipped={skipped} matchedRobotFrames={matched} freshFeedbackWithoutTrack={missingTrack} missingTrackWithRawVision={missingTrackWithRaw} missingSpeed={missingSpeed} framesWithoutCompleteSourceTime={unknownSourceTime} freshnessMs=50"));
        WriteStats(output, "feedbackSpeedDifferenceMps", speedErrors);
        WriteStats(output, "nearestRawPositionDifferenceMm", rawPositionErrors);
        foreach (var outlier in speedOutliers.UnorderedItems.OrderByDescending(item => item.Priority))
            output.WriteLine(outlier.Element);
        output.WriteLine(periodicComparison
            ? "feedbackUsedForCorrection=false comparisonTime=periodic-query-receive-clock rawProvenance=unavailable"
            : "feedbackUsedForCorrection=false comparisonTime=latest-source-vision-receipt-time");
    }

    private static void WriteStats(TextWriter output, string metric, List<double> values)
    {
        values.Sort();
        if (values.Count == 0)
        {
            output.WriteLine($"{metric} samples=0");
            return;
        }
        double P(double q) => values[(int)((values.Count - 1) * q)];
        output.WriteLine(FormattableString.Invariant($"{metric} samples={values.Count} median={P(.5):F4} p95={P(.95):F4} max={values[^1]:F4}"));
    }
}
