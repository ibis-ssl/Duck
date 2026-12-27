namespace Tracker.Core.Balls;

/// <summary>地上球・接触・飛行状態を保持する比較用のカメラ別候補。</summary>
internal sealed class ErForceBallGroundCandidate
{
    private readonly BallCameraRegistry cameras;
    private readonly Queue<BallObservation> pending = new();
    private readonly ErForceBallGroundMotion motion;
    private readonly ErForceBallContact contact = new();
    private readonly ErForceBallFlight flight;
    private BallObservation lastObservation;
    private BallGroundEstimate pastBall;
    private long lastCameraUpdateNs;
    private int emptyUpdates;
    private int confidenceUpdates;

    /// <summary>初回観測を基点として地上・飛行運動と候補時計を作る。</summary>
    /// <param name="id">新しい候補識別子。</param>
    /// <param name="first">候補の初回観測。</param>
    /// <param name="cameras">共有するカメラ校正。</param>
    /// <param name="model">共有する球運動モデル。</param>
    internal ErForceBallGroundCandidate(int id, BallObservation first, BallCameraRegistry cameras, BallMotionModel model)
    {
        Id = LineageId = id;
        PrimaryCamera = first.CameraId;
        InitialNs = LastNs = LastQueryNs = first.SourceNs;
        this.cameras = cameras;
        motion = new ErForceBallGroundMotion(first.SourceNs, first.Position, model);
        flight = new ErForceBallFlight(first.SourceNs, cameras, model);
        lastObservation = first;
    }

    /// <summary>他カメラへの候補継承に必要な状態を複製し、観測数と待ち行列を新規にする。</summary>
    private ErForceBallGroundCandidate(int id, int camera, ErForceBallGroundCandidate previous)
    {
        Id = id;
        LineageId = previous.LineageId;
        PrimaryCamera = camera;
        InitialNs = previous.InitialNs;
        LastNs = previous.LastNs;
        LastQueryNs = previous.LastQueryNs;
        LastAppliedPosition = previous.LastAppliedPosition;
        LastAppliedNs = previous.LastAppliedNs;
        cameras = previous.cameras;
        motion = previous.motion.Duplicate();
        contact = previous.contact.Duplicate();
        flight = previous.flight.Duplicate();
        lastObservation = previous.lastObservation;
        pastBall = previous.pastBall;
        lastCameraUpdateNs = previous.lastCameraUpdateNs;
        emptyUpdates = previous.emptyUpdates;
        LastReported = previous.LastReported;
        ObservationDeviation = previous.ObservationDeviation;
        groundInvisible = previous.groundInvisible;
        Confidence = previous.Confidence;
        confidenceUpdates = previous.confidenceUpdates;
    }

    /// <summary>このカメラ別候補の識別子。</summary>
    internal int Id { get; }
    /// <summary>カメラ間で継承される初回候補の識別子。</summary>
    internal int LineageId { get; }
    /// <summary>候補の観測と空フレーム照会を担当するカメラ番号。</summary>
    internal int PrimaryCamera { get; }
    /// <summary>最初の候補の生成時刻（ns）。カメラ継承後も同値を保つ。</summary>
    internal long InitialNs { get; }
    /// <summary>候補寿命の判定基準時刻（ns）。受理または適用処理で更新する。</summary>
    internal long LastNs { get; private set; }
    /// <summary>候補キューを最後に照会した時刻（ns）。</summary>
    internal long LastQueryNs { get; private set; }
    /// <summary>最後に適用した観測の時刻（ns）。未適用時は 0。</summary>
    internal long LastAppliedNs { get; private set; }
    /// <summary>最後に適用した生球位置（m）。未適用時は null。</summary>
    internal BallVector? LastAppliedPosition { get; private set; }
    /// <summary>このカメラ候補が受理した観測数。</summary>
    internal int ObservationCount { get; private set; }
    /// <summary>受理済みで適用時刻を待つ観測数。</summary>
    internal int PendingCount => pending.Count;
    /// <summary>受理頻度を平滑化した候補選択用の信頼度。</summary>
    internal double Confidence { get; private set; }
    /// <summary>順位更新時のカメラ平面距離または飛行開始位置差（m）。位置が未確定なら null。</summary>
    internal float? CameraDistance { get; private set; }
    /// <summary>地上球が主カメラで遮られ得るという判定。飛行区間があるときは偽。</summary>
    internal bool FeasiblyInvisible => !flight.Active && groundInvisible;
    private bool groundInvisible;
    /// <summary>再構成済みの飛行区間の有無を取得する。</summary>
    internal bool IsFlying => flight.Active;
    /// <summary>飛行履歴の確定診断値。</summary>
    internal FlightSnapshot Flight => flight.Snapshot;
    /// <summary>観測補正の標準偏差（m）。通常は 3 mm、影近傍では 20 mm。</summary>
    internal float ObservationDeviation { get; private set; } = 0.003f;
    /// <summary>最後に地上照会結果として報告した球位置（m）。未報告時は遠方の番兵値。</summary>
    internal BallVector LastReported { get; private set; } = new(10_000_000, 0);
    /// <summary>最後の実観測適用後に進めた主カメラ空更新の回数。</summary>
    internal int EmptyUpdates => emptyUpdates;
    /// <summary>地上状態を実観測または自カメラ空更新で進めた最終時刻（ns）。</summary>
    internal long LastCameraUpdateNs => lastCameraUpdateNs;
    /// <summary>地上運動の最後の予測キャッシュ。</summary>
    internal BallGroundEstimate Estimate => motion.Estimate;
    /// <summary>最後に更新した過去球の地上状態。</summary>
    internal BallGroundEstimate PastBall => pastBall;
    /// <summary>接触と最高速度の診断状態。</summary>
    internal GroundContactSnapshot Contact => contact.Snapshot;
    /// <summary>補正と予測を区別した X・Y・Z 軸の診断状態。</summary>
    internal (BallAxisState X, BallAxisState Y, BallAxisState Z) MotionState => motion.State;

    /// <summary>候補の状態を別カメラへ複製し、観測数と待ち行列を新規にする。</summary>
    /// <param name="id">複製先の候補識別子。</param>
    /// <param name="camera">複製先のカメラ番号。</param>
    /// <returns>運動状態が独立した継承候補。</returns>
    internal ErForceBallGroundCandidate Duplicate(int id, int camera) => new(id, camera, this);

    /// <summary>受理観測を受理順の待ち行列に加え、寿命と受理回数を更新する。</summary>
    /// <param name="observation">候補が受理した観測。</param>
    internal void Enqueue(BallObservation observation)
    {
        LastNs = observation.SourceNs;
        pending.Enqueue(observation);
        ObservationCount++;
        confidenceUpdates++;
    }

    /// <summary>確定済みまたは待機中の観測に指定時刻より新しいものがあるかを確認する。</summary>
    internal bool HasObservationAfter(long timeNs) => LastAppliedNs > timeNs || pending.Count > 0 && pending.Last().SourceNs > timeNs;
    /// <summary>確定・生成時刻が未来、または自カメラ待ち行列への逆行追記になる関連付けを識別する。</summary>
    internal bool BlocksClockAssociation(long timeNs, int incomingCamera) =>
        InitialNs > timeNs || LastAppliedNs > timeNs || motion.LastObservationNs > timeNs ||
        PrimaryCamera == incomingCamera && HasObservationAfter(timeNs);

    /// <summary>照会時刻までの受理観測を順に適用する。</summary>
    /// <param name="queryNs">候補の更新時刻（ns）。</param>
    internal void Apply(long queryNs)
    {
        while (pending.TryPeek(out var raw) && raw.SourceNs <= queryNs)
        {
            pending.Dequeue();
            flight.Observe(raw);
            ApplyObservation(raw);
            LastNs = queryNs;
            LastAppliedPosition = raw.Position;
            LastAppliedNs = raw.SourceNs;
        }
        LastQueryNs = queryNs;
    }

    /// <summary>現在の受理回数を信頼度に反映し、周期内カウンターを初期化する。</summary>
    internal void RefreshConfidence()
    {
        Confidence = 0.98 * Confidence + 0.02 * confidenceUpdates;
        confidenceUpdates = 0;
    }

    /// <summary>地上予測と接触中の直前報告位置から 450 mm 未満の最も近い観測を選ぶ。</summary>
    /// <param name="observations">パケット内の候補観測列。</param>
    /// <returns>選択した観測の添字。受理なしは -1。</returns>
    internal int ChooseGroundObservation(IReadOnlyList<BallObservation> observations)
    {
        var minimum = 0.45f;
        var best = -1;
        for (var i = 0; i < observations.Count; i++)
        {
            var observed = observations[i].Position;
            var fromGround = motion.DistanceTo(observed);
            var fromReport = contact.UsesReportedPosition ? (LastReported - observed).Length() : float.MaxValue;
            var distance = fromGround < fromReport ? fromGround : fromReport;
            if (!(distance < minimum)) continue;
            best = i;
            minimum = distance;
        }
        return best;
    }

    /// <summary>飛行優先の受理選択を行い、飛行で受理できない観測は地上側へ委ねる。</summary>
    internal int ChooseObservation(IReadOnlyList<BallObservation> observations)
    {
        var airborne = flight.Choose(observations);
        return airborne >= 0 ? airborne : ChooseGroundObservation(observations);
    }

    /// <summary>飛行区間がある場合に照会し、地上空更新には進まない。</summary>
    internal BallFlightEstimate? QueryFlight(long queryNs) => flight.Active ? flight.Query(queryNs) : null;

    /// <summary>主球が飛行中なら飛行初期位置の残差、それ以外は最終適用位置と主カメラとの距離を順位用に保存する。</summary>
    /// <param name="primaryFlying">現在の主球の飛行状態。</param>
    internal void CacheCameraDistance(bool primaryFlying = false)
    {
        if (primaryFlying && flight.Active)
        {
            CameraDistance = flight.StartDistance;
            return;
        }
        if (LastAppliedPosition is not { } position)
        {
            CameraDistance = null;
            return;
        }
        var camera = cameras.Get(PrimaryCamera);
        CameraDistance = (position - new BallVector(camera.X, camera.Y)).Length();
    }

    /// <summary>自カメラの空更新と不可視評価を進め、指定時刻の地上球を照会する。</summary>
    /// <param name="queryNs">世界の照会時刻（ns）。</param>
    /// <param name="lastCameraNs">主カメラの最後のフレーム時刻（ns）。</param>
    /// <param name="robots">世界照会時の機体列。</param>
    /// <returns>地上運動と接触位置を反映した比較結果。</returns>
    internal BallGroundEstimate QueryWorld(long queryNs, long lastCameraNs, IReadOnlyList<BallRobotPose> robots)
    {
        if (lastCameraUpdateNs > 0 && lastCameraNs > lastCameraUpdateNs)
        {
            AdvanceEmpty(lastCameraNs, robots);
            groundInvisible = contact.FeasiblyInvisible(pastBall.Position, robots, cameras.Get(PrimaryCamera));
        }
        motion.Query(queryNs);
        var result = contact.CorrectWorld(motion.Estimate, pastBall, queryNs - lastObservation.SourceNs,
            robots, cameras.Get(PrimaryCamera));
        LastReported = result.Position;
        return result;
    }

    /// <summary>実観測を地上運動に適用し、影による観測偏差と過去球状態を更新する。</summary>
    private void ApplyObservation(BallObservation raw)
    {
        contact.BeginObservation(raw, emptyUpdates, motion);
        var robot = raw.NearestRobot ?? BallRobotPose.NoNearestRobot;
        var shadow = ErForceBallGeometry.NearShadow(raw.Position, robot, cameras.Get(PrimaryCamera));
        groundInvisible = false;
        lastCameraUpdateNs = raw.SourceNs;
        lastObservation = raw;
        emptyUpdates = 0;
        ObservationDeviation = shadow ? 0.02f : 0.003f;
        motion.SetObservationDeviation(ObservationDeviation);
        motion.Observe(raw.SourceNs, raw.Position);
        motion.Query(checked(raw.SourceNs + 1));
        pastBall = contact.CompleteObservation(raw, pastBall, motion, out var reset);
        if (reset) ObservationDeviation = 0.003f;
    }

    /// <summary>主カメラの新しい空フレームから不可視時の地上予測を進める。</summary>
    private void AdvanceEmpty(long cameraNs, IReadOnlyList<BallRobotPose> robots)
    {
        emptyUpdates++;
        lastCameraUpdateNs = cameraNs;
        var oldSpeed = pastBall.Velocity.Length();
        var nearest = lastObservation.NearestRobot ?? BallRobotPose.NoNearestRobot;
        if (emptyUpdates == 3 && oldSpeed < 0.05f && !contact.UsesReportedPosition &&
            ErForceBallGeometry.NearShadow(lastObservation.Position, nearest, cameras.Get(PrimaryCamera)))
        {
            contact.ResetMotion(motion, lastObservation.SourceNs, pastBall.Position);
            ObservationDeviation = 0.003f;
            motion.Query(checked(lastObservation.SourceNs + 1));
            pastBall = motion.Estimate;
        }
        var previous = pastBall;
        motion.Query(cameraNs);
        pastBall = motion.Estimate;
        contact.AdvanceEmpty(previous, pastBall, robots, cameras.Get(PrimaryCamera));
    }
}
