namespace Tracker.Core.Balls;

/// <summary>校正済み受信パケットの機体照会結果。</summary>
/// <param name="SourceNs">観測時刻（ns）。</param>
/// <param name="CameraId">希望カメラ。</param>
/// <param name="Robots">この観測の最寄り機体を選ぶときに参照する候補。</param>
/// <param name="CaptureNs">Visionの元撮影時刻（ns）。不明時はnull。</param>
internal sealed record WorldObservationQuery(long SourceNs, int CameraId, IReadOnlyList<WorldRobotObservation> Robots, long? CaptureNs = null);

/// <summary>一受信周期の球・機体比較結果と比較境界の診断。</summary>
/// <param name="QueryNs">復元受信時計の世界照会時刻（ns）。</param>
/// <param name="Ball">比較内部の主球と候補状態。非有限な原版挙動も保持する。</param>
/// <param name="Robots">世界照会時刻に選んだ同一候補の機体状態。</param>
/// <param name="ObservationQueries">校正済みパケットごとの観測時照会の結果（受信順）。</param>
/// <param name="Packets">今周期に取り込んだパケット数。</param>
/// <param name="RobotObservations">今周期に関連付けた機体検出数。</param>
/// <param name="UncalibratedPackets">カメラ校正がなく、球側の機体照会を省いた数。</param>
/// <param name="BackwardsRobotObservations">同カメラ受理時計が逆行または別パケットと同時刻のため比較から棄却した機体検出数。</param>
/// <param name="BackwardsRobotQueries">候補の確定時計より古い照会のため比較から分離した機体数。</param>
/// <param name="BackwardsBallPackets">候補の時計境界により一部を比較から分離した球パケット数。</param>
/// <param name="InvalidRobotObservations">必要な識別・姿勢がないため比較から分離した機体検出数。</param>
/// <param name="RejectedWrappers">比較世界で必須項目不足により棄却したwrapperの累計数。</param>
/// <param name="BackwardsBallCandidates">逆行のため関連付けの比較外となった球候補数。</param>
/// <param name="SuppressedClockObservations">部分比較のため候補生成・継承を保留した生球観測数。</param>
/// <param name="AcceptedReferenceBackwardsRobotObservations">候補の確定・待機観測より古くても固定元の到着順に従って受理した機体検出数。</param>
internal sealed record BallWorldComparisonSnapshot(long QueryNs, GroundBallWorldSnapshot Ball, IReadOnlyList<WorldRobotObservation> Robots, IReadOnlyList<WorldObservationQuery> ObservationQueries,
    int Packets, int RobotObservations, int UncalibratedPackets, int BackwardsRobotObservations,
    int BackwardsRobotQueries, int BackwardsBallPackets, int InvalidRobotObservations, int RejectedWrappers = 0,
    int BackwardsBallCandidates = 0, int SuppressedClockObservations = 0, int AcceptedReferenceBackwardsRobotObservations = 0);

/// <summary>比較主球の外部境界における状態分類。</summary>
internal enum ComparisonBallOutputKind
{
    /// <summary>主球なし。</summary>
    Absent,
    /// <summary>有限な地上球。</summary>
    Ground,
    /// <summary>有限かつ非負高さの飛行球。</summary>
    Flight,
    /// <summary>出力候補の位置・速度・着地点に非有限値を含む。</summary>
    Nonfinite,
    /// <summary>元の飛行照会が有限の負高さを返した。</summary>
    NegativeHeight
}

/// <summary>隔離した比較用出力。球の有無と隔離理由を区別する。</summary>
/// <param name="Kind">比較境界での分類。</param>
/// <param name="Ball">有限・非負高さの変換結果。隔離または主球なしはnull。</param>
internal sealed record ComparisonBallOutput(ComparisonBallOutputKind Kind, TrackedBall? Ball);

/// <summary>比較主球を原版のSSL座標へ変換する。</summary>
internal static class ErForceBallComparisonOutput
{
    /// <summary>主球の状態を分類し、外部で比較可能な単球データを値として生成する。</summary>
    internal static ComparisonBallOutput Convert(GroundBallWorldSnapshot snapshot)
    {
        if (snapshot.PrimaryFlight is { } flight)
            return Create(ComparisonBallOutputKind.Flight, flight.Position, flight.Height,
                flight.Velocity, flight.VerticalVelocity, flight.Touchdown);
        if (snapshot.Primary is { } ground)
            return Create(ComparisonBallOutputKind.Ground, ground.Position, 0, ground.Velocity, 0, null);
        return new(ComparisonBallOutputKind.Absent, null);
    }

    /// <summary>元版の単球・青黄順・可視性欠落と飛行検知能力を保つ公式パケットを作る。</summary>
    internal static TrackerWrapperPacket CreatePacket(BallWorldComparisonSnapshot snapshot, uint frameNumber, string sourceName, string uuid, bool selectedWorld = false)
    {
        var frame = new TrackedFrame { FrameNumber = frameNumber, Timestamp = snapshot.QueryNs / 1e9 };
        var ball = Convert(snapshot.Ball);
        if (ball.Ball is { } visible) frame.Balls.Add(visible);
        foreach (var robot in snapshot.Robots.Where(r => r.Pose.Identity.HasValue).OrderBy(r => r.Pose.Identity!.Value.Team == TrackerTeam.Blue ? 0 : 1)
                     .ThenBy(r => r.Pose.Identity!.Value.RobotId))
        {
            var pose = robot.Pose;
            if (pose.Identity is not { } identity || (selectedWorld && identity.RobotId >= 16) || !Finite(pose.Position) || !Finite(pose.Velocity) ||
                !float.IsFinite(robot.Orientation) || !float.IsFinite(pose.AngularVelocity)) continue;
            frame.Robots.Add(new TrackedRobot
            {
                RobotId = new RobotId { Id = identity.RobotId, Team = identity.Team == TrackerTeam.Blue ? Team.Blue : Team.Yellow },
                Pos = new Vector2 { X = pose.Position.Y, Y = -pose.Position.X },
                Vel = new Vector2 { X = pose.Velocity.Y, Y = -pose.Velocity.X },
                Orientation = robot.Orientation,
                VelAngular = pose.AngularVelocity
            });
        }
        frame.Capabilities.Add(Capability.DetectFlyingBalls);
        return new TrackerWrapperPacket { TrackedFrame = frame, SourceName = sourceName, Uuid = uuid };
    }

    /// <summary>全出力成分の有限性と高さを分類し、正しい原点も維持してSSL座標へ変換する。</summary>
    private static ComparisonBallOutput Create(ComparisonBallOutputKind kind, BallVector position, float height,
        BallVector velocity, float verticalVelocity, BallVector? touchdown)
    {
        if (!Finite(position) || !Finite(velocity) || !float.IsFinite(height) || !float.IsFinite(verticalVelocity) ||
            touchdown is { } end && !Finite(end)) return new(ComparisonBallOutputKind.Nonfinite, null);
        if (height < 0) return new(ComparisonBallOutputKind.NegativeHeight, null);
        return new(kind, new TrackedBall
        {
            Pos = new Vector3 { X = position.Y, Y = -position.X, Z = height },
            Vel = new Vector3 { X = velocity.Y, Y = -velocity.X, Z = verticalVelocity }
        });
    }

    /// <summary>内部座標の平面二成分がともに有限か確認する。</summary>
    private static bool Finite(BallVector value) => float.IsFinite(value.X) && float.IsFinite(value.Y);
}

/// <summary>受信周期を共用する独立比較世界。既存公開世界とは状態を共有しない。</summary>
internal sealed class ErForceWorldComparison(float rollingDeceleration, float xyDamping, float zDamping)
{
    private readonly ErForceGroundBallSession balls = new(rollingDeceleration, xyDamping, zDamping);
    private ErForceWorldRobotTracking robots = new();
    private readonly Dictionary<(int Camera, long SourceNs), SSL_DetectionFrame> packets = [];
    private readonly Dictionary<int, long> acceptedCameraTimes = [];
    private long? clockOriginNs;
    private long? firstCycleElapsedNs;

    /// <summary>最後に確定した一周期の比較値。初回照会前はnull。</summary>
    internal BallWorldComparisonSnapshot? Latest { get; private set; }
    /// <summary>比較世界の処理が停止した場合の理由。現行配信は継続する。</summary>
    internal string? Failure { get; private set; }
    /// <summary>必須フィールドが欠けたwrapperの累計棄却数。</summary>
    internal int RejectedWrappers { get; private set; }

    /// <summary>比較世界の受信境界で必須フィールドが不足したwrapperを記録する。</summary>
    internal void RejectWrapper() => RejectedWrappers++;

    /// <summary>正常wrapperから独立時計の原点を決め、復元時刻で受理したか返す。</summary>
    internal bool EnqueueReceived(SSL_DetectionFrame frame, long elapsedNs, long visionNs, long processingNs, TrackerObservationRegion? region)
    {
        if (Failure is not null) return false;
        try
        {
            clockOriginNs ??= checked(visionNs - elapsedNs);
            var sourceNs = checked(elapsedNs + clockOriginNs.Value - processingNs);
            return Enqueue(frame, sourceNs, processingNs, region);
        }
        catch (OverflowException ex)
        {
            Failure = ex.Message;
            return false;
        }
    }

    /// <summary>正常wrapperに基づく復元時計で比較周期を進める。</summary>
    internal void AdvanceReceivedCycle(long elapsedNs)
    {
        RememberCycle(elapsedNs);
        if (clockOriginNs is not { } origin || Failure is not null) return;
        try
        {
            Advance(checked(elapsedNs + origin), origin);
        }
        catch (OverflowException ex)
        {
            Failure = ex.Message;
        }
    }

    /// <summary>原点のない初期値か、確定済みの内部周期時刻でのみ地上減速度を設定する。</summary>
    internal GroundRollingDecelerationApplication? TrySetRollingDeceleration(float value, long? cutoffNs,
        CancellationToken receiverStopping, CancellationToken restorationRevoked = default)
    {
        if (Failure is not null) return null;
        if (clockOriginNs is null) return balls.SetRollingDeceleration(value, receiverStopping: receiverStopping, restorationRevoked: restorationRevoked);
        return cutoffNs is long cutoff && Latest?.QueryNs == cutoff ? balls.SetRollingDeceleration(value, cutoff, receiverStopping, restorationRevoked) : null;
    }

    /// <summary>受信時に校正を反映する。球側の世界射影はこの最新校正を使う。</summary>
    internal void UpdateGeometry(SSL_GeometryData geometry) => balls.UpdateGeometry(geometry);

    /// <summary>比較のカメラ別受理時刻を進め、原球・機体観測を受信順で値として保存する。</summary>
    internal bool Enqueue(SSL_DetectionFrame frame, long sourceNs, long processingNs, TrackerObservationRegion? region)
    {
        if (Failure is not null) return false;
        var camera = checked((int)frame.CameraId);
        if (sourceNs <= acceptedCameraTimes.GetValueOrDefault(camera)) return false;
        acceptedCameraTimes[camera] = sourceNs;
        var clone = frame.Clone();
        packets.Add((checked((int)frame.CameraId), sourceNs), clone);
        balls.Enqueue(new SSL_WrapperPacket { Detection = clone }, sourceNs, processingNs, region);
        return true;
    }

    /// <summary>最初の周期時計を保存する。Vision時計原点がまだ不明でも初回周期を記憶する。</summary>
    internal void RememberCycle(long elapsedNs) => firstCycleElapsedNs ??= elapsedNs;

    /// <summary>独立候補・校正・待ち行列・比較結果を初期化する。原点初期化は明示指定し、棄却累計を保持する。</summary>
    internal void Reset(bool resetClockOrigin = false)
    {
        balls.Reset();
        robots = new ErForceWorldRobotTracking();
        packets.Clear();
        acceptedCameraTimes.Clear();
        Latest = null;
        Failure = null;
        firstCycleElapsedNs = null;
        if (resetClockOrigin) clockOriginNs = null;
    }

    /// <summary>同一周期の機体・球を一度だけ進め、世界結果を保存する。比較エラーは診断に残して公開世界を維持する。</summary>
    internal void Advance(long queryNs, long clockOriginNs)
    {
        if (Failure is not null || Latest?.QueryNs == queryNs) return;
        int packetCount = 0, robotObservations = 0, uncalibrated = 0, backwardsObservations = 0, backwardsQueries = 0, invalid = 0, acceptedReferenceBackwards = 0;
        IReadOnlyList<WorldRobotObservation> world = [];
        var observationQueries = new List<WorldObservationQuery>();
        try
        {
            robots.BeginCycle(queryNs, firstCycleElapsedNs is { } initialElapsed ? checked(clockOriginNs + initialElapsed) : queryNs);
            var result = balls.Advance(queryNs, Observe, QueryWorld, guardCrossCameraClock: true);
            Latest = new BallWorldComparisonSnapshot(queryNs, result, world, Array.AsReadOnly(observationQueries.ToArray()), packetCount, robotObservations,
                uncalibrated, backwardsObservations, backwardsQueries, balls.SkippedBackwardsPackets, invalid, RejectedWrappers, balls.SkippedBackwardsCandidates, balls.SuppressedClockObservations, acceptedReferenceBackwards);
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or ArithmeticException or KeyNotFoundException)
        {
            Failure = ex.Message;
            packets.Clear();
        }

        IReadOnlyList<BallRobotPose> Observe(BallPacket packet)
        {
            var raw = packets[(packet.CameraId, packet.SourceNs)];
            packets.Remove((packet.CameraId, packet.SourceNs));
            packetCount++;
            var count = robots.Observe(raw, packet.SourceNs, packet.Region);
            robotObservations += count.Accepted;
            backwardsObservations += count.Reversed;
            acceptedReferenceBackwards += count.ReferenceReversed;
            invalid += count.Invalid;
            // 校正なしでも機体は取り込む。校正済みカメラだけが球側の機体候補選択を行う。
            if (!balls.IsCalibrated(packet.CameraId))
            {
                uncalibrated++;
                return [];
            }
            var observed = robots.Query(packet.SourceNs, packet.CameraId, publish: false);
            observationQueries.Add(new WorldObservationQuery(packet.SourceNs, packet.CameraId, observed.Robots, packet.CaptureNs));
            backwardsQueries += observed.Reversed;
            return Array.AsReadOnly(observed.Robots.Select(robot => robot.Pose).ToArray());
        }

        IReadOnlyList<BallRobotPose> QueryWorld(int? camera)
        {
            var observed = robots.Query(queryNs, camera, publish: true);
            world = observed.Robots;
            backwardsQueries += observed.Reversed;
            return Array.AsReadOnly(world.Select(robot => robot.Pose).ToArray());
        }
    }
}
