namespace Tracker.Core.Balls;

/// <summary>一周期で確定した個別候補の比較状態。</summary>
/// <param name="Id">候補識別子。</param>
/// <param name="LineageId">継承元の初回候補識別子。</param>
/// <param name="CameraId">担当カメラ番号。</param>
/// <param name="InitialNs">候補生成時刻（ns）。</param>
/// <param name="LastNs">候補寿命の判定時刻（ns）。</param>
/// <param name="LastAppliedNs">適用済み最終観測時刻（ns）。</param>
/// <param name="LastQueryNs">最終候補照会時刻（ns）。</param>
/// <param name="ObservationCount">受理済み観測数。</param>
/// <param name="PendingCount">未適用の観測数。</param>
/// <param name="Confidence">候補信頼度。</param>
/// <param name="FeasiblyInvisible">地上候補の主カメラで不可視の可能性。飛行区間があるときは偽。</param>
/// <param name="EmptyUpdates">連続空更新回数。</param>
/// <param name="ObservationDeviation">観測標準偏差（m）。</param>
/// <param name="Estimate">地上予測キャッシュ。</param>
/// <param name="Contact">接触と最高速度の診断状態。</param>
/// <param name="Flight">飛行再構成の診断状態。</param>
internal sealed record BallCandidateSnapshot(int Id, int LineageId, int CameraId, long InitialNs, long LastNs,
    long LastAppliedNs, long LastQueryNs, int ObservationCount, int PendingCount, double Confidence,
    bool FeasiblyInvisible, int EmptyUpdates, float ObservationDeviation, BallGroundEstimate Estimate, GroundContactSnapshot Contact, FlightSnapshot Flight);

/// <summary>一周期の主球選択と個別候補を保持する比較結果。</summary>
/// <param name="QueryNs">世界照会時刻（ns）。</param>
/// <param name="PrimaryId">選択された主候補識別子。選択なしは null。</param>
/// <param name="DesiredRobotCamera">機体照会の希望カメラ番号。初回選択前は null。</param>
/// <param name="Primary">主球の地上予測。飛行中または主球なしは null。</param>
/// <param name="Candidates">候補ごとの確定スナップショット。</param>
/// <param name="PrimaryFlight">主球の飛行予測。地上または主球なしは null。</param>
internal sealed record GroundBallWorldSnapshot(long QueryNs, int? PrimaryId, int? DesiredRobotCamera,
    BallGroundEstimate? Primary, IReadOnlyList<BallCandidateSnapshot> Candidates, BallFlightEstimate? PrimaryFlight);

/// <summary>
/// ER-Force の地上・飛行球比較専用セッション。現行 TrackerEngine の公開経路からは未接続。
/// 地上接触と飛行を含み、比較Worldからも呼び出す。
/// </summary>
/// <param name="rollingDeceleration">共有する転がり減速度の大きさ（m/s²）。</param>
/// <param name="xyDamping">跳ね返り後の平面速度倍率（比較既定0.60）。</param>
/// <param name="zDamping">跳ね返り後の垂直速度倍率（比較既定0.70）。</param>
internal sealed class ErForceGroundBallSession(float rollingDeceleration, float xyDamping = .60f, float zDamping = .70f)
{
    private readonly BallCameraRegistry cameras = new();
    private readonly BallMotionModel model = new(rollingDeceleration) { XyDamping = xyDamping, ZDamping = zDamping };
    private readonly Queue<BallPacket> received = new();
    private readonly Dictionary<int, long> lastCameraTimes = [];
    private readonly List<ErForceBallGroundCandidate> candidates = [];
    private int nextId;
    private ErForceBallGroundCandidate? current;
    private int? desiredRobotCamera;
    private GroundBallWorldSnapshot? lastWorld;

    /// <summary>候補を保持したまま地上減速度を設定する。境界時刻は球の内部時計を使う。</summary>
    internal GroundRollingDecelerationApplication? SetRollingDeceleration(float value, long? cutoffNs = null,
        CancellationToken receiverStopping = default, CancellationToken restorationRevoked = default) =>
        model.SetRollingDeceleration(value, cutoffNs, receiverStopping, restorationRevoked);

    /// <summary>今周期に候補の時計境界で一部関連付けを比較対象外とした球パケット数。</summary>
    internal int SkippedBackwardsPackets { get; private set; }
    /// <summary>今周期に確定・生成時刻の逆行または同カメラへの逆行追記のため比較外とした候補数。</summary>
    internal int SkippedBackwardsCandidates { get; private set; }
    /// <summary>候補の一部が比較外のため、新規候補・継承を保留した生球観測数。</summary>
    internal int SuppressedClockObservations { get; private set; }

    /// <summary>観測時の球処理に必要なカメラ校正が登録済みかを返す。</summary>
    internal bool IsCalibrated(int cameraId) => cameras.TryGet(cameraId, out _);

    /// <summary>受信した完全なカメラ校正を比較状態へ反映する。</summary>
    /// <param name="geometry">Vision の Geometry。</param>
    internal void UpdateGeometry(SSL_GeometryData geometry) => cameras.Update(geometry);

    /// <summary>校正を受信時に反映し、球の観測を値で複製して周期処理の待ち行列へ加える。</summary>
    /// <param name="packet">受信した Vision パケット。</param>
    /// <param name="sourceNs">復元観測時刻（ns）。</param>
    /// <param name="processingDelayNs">Vision 内の処理遅延（ns）。</param>
    /// <param name="region">受信時の観測領域。null は全領域。</param>
    internal void Enqueue(SSL_WrapperPacket packet, long sourceNs, long processingDelayNs, TrackerObservationRegion? region = null)
    {
        if (packet.Geometry is { } geometry) UpdateGeometry(geometry);
        if (packet.Detection is { } frame)
            received.Enqueue(BallInput.Capture(frame, sourceNs, processingDelayNs) with { Region = region });
    }

    /// <summary>比較候補、校正、待ち行列、カメラ時計と確定結果を初期化する。</summary>
    internal void Reset()
    {
        model.ResetCutoffs();
        cameras.Clear();
        received.Clear();
        lastCameraTimes.Clear();
        candidates.Clear();
        nextId = 0;
        current = null;
        desiredRobotCamera = null;
        lastWorld = null;
        SkippedBackwardsPackets = 0;
        SkippedBackwardsCandidates = 0;
        SuppressedClockObservations = 0;
    }

    /// <summary>
    /// 一周期につき一度だけ候補を進める。観測時の機体状態と世界照会時の機体状態を別々に供給する。
    /// </summary>
    /// <param name="queryNs">世界の周期照会時刻（ns）。</param>
    /// <param name="observationRobots">受信パケットの観測時に対応する機体列を返す関数。</param>
    /// <param name="worldRobots">希望カメラに対応する世界照会時の機体列を返す関数。</param>
    /// <param name="inRegion">観測領域の条件。null は全領域。</param>
    /// <param name="guardCrossCameraClock">候補の逆行を比較外として部分関連付けを診断する比較世界の境界。</param>
    /// <returns>同一周期で一度確定した主球と候補の比較結果。</returns>
    internal GroundBallWorldSnapshot Advance(long queryNs,
        Func<BallPacket, IReadOnlyList<BallRobotPose>> observationRobots,
        Func<int?, IReadOnlyList<BallRobotPose>> worldRobots,
        Predicate<BallDetection>? inRegion = null, bool guardCrossCameraClock = false)
    {
        if (lastWorld?.QueryNs == queryNs) return lastWorld;
        if (lastWorld is { } previous && queryNs < previous.QueryNs)
            throw new InvalidOperationException("比較周期時計の逆行時はセッションを初期化します。");
        if (received.Any(packet => packet.SourceNs > queryNs))
            throw new InvalidOperationException("比較周期より未来の観測は別途受信時刻を確認します。");

        SkippedBackwardsPackets = 0;
        SkippedBackwardsCandidates = 0;
        SuppressedClockObservations = 0;
        Expire(queryNs);
        while (received.TryDequeue(out var packet))
        {
            if (packet.SourceNs <= lastCameraTimes.GetValueOrDefault(packet.CameraId)) continue;
            var robots = observationRobots(packet);
            if (cameras.TryGet(packet.CameraId, out _))
            {
                var observations = BallInput.Observations(packet, robots, detection =>
                    (packet.Region?.Contains(detection.RawXmm, detection.RawYmm) ?? true) && (inRegion?.Invoke(detection) ?? true));
                Associate(packet, observations, guardCrossCameraClock);
            }
            foreach (var candidate in candidates) candidate.RefreshConfidence();
            lastCameraTimes[packet.CameraId] = packet.SourceNs;
        }

        var best = Select();
        if (best is not null) desiredRobotCamera = best.PrimaryCamera;
        var world = worldRobots(desiredRobotCamera);
        best = Select();
        BallGroundEstimate? primary = null;
        BallFlightEstimate? primaryFlight = null;
        if (best is not null)
        {
            best.Apply(queryNs);
            primaryFlight = best.QueryFlight(queryNs);
            if (primaryFlight is null)
                primary = best.QueryWorld(queryNs, lastCameraTimes.GetValueOrDefault(best.PrimaryCamera), world);
        }
        lastWorld = new GroundBallWorldSnapshot(queryNs, best?.Id, desiredRobotCamera, primary,
            Array.AsReadOnly(candidates.Select(candidate => new BallCandidateSnapshot(candidate.Id,
                candidate.LineageId, candidate.PrimaryCamera, candidate.InitialNs, candidate.LastNs,
                candidate.LastAppliedNs, candidate.LastQueryNs, candidate.ObservationCount, candidate.PendingCount,
                candidate.Confidence, candidate.FeasiblyInvisible, candidate.EmptyUpdates,
                candidate.ObservationDeviation, candidate.Estimate, candidate.Contact, candidate.Flight)).ToArray()), primaryFlight);
        return lastWorld;
    }

    /// <summary>既存候補の受理選択を観測ごとに分類し、同一カメラの更新または他カメラからの継承を決める。</summary>
    private void Associate(BallPacket packet, BallObservation[] raw, bool guardCrossCameraClock)
    {
        if (raw.Length == 0) return;

        // 既存候補は観測一件にだけ対応する。観測側から同じカメラの受理と継承元を選ぶ。
        var matched = new List<ErForceBallGroundCandidate>?[raw.Length];
        var partial = false;
        foreach (var candidate in candidates)
        {
            if (guardCrossCameraClock && candidate.BlocksClockAssociation(packet.SourceNs, packet.CameraId))
            {
                partial = true;
                SkippedBackwardsCandidates++;
                continue;
            }
            candidate.Apply(packet.SourceNs);
            var observation = candidate.ChooseObservation(raw);
            if (observation >= 0)
                (matched[observation] ??= []).Add(candidate);
        }

        if (partial) SkippedBackwardsPackets++;
        var localAccepted = false;
        for (var i = 0; i < raw.Length; i++)
        {
            var matches = matched[i];
            var local = matches?.Where(candidate => candidate.PrimaryCamera == packet.CameraId).ToArray() ?? [];
            if (local.Length > 0)
            {
                foreach (var candidate in local) candidate.Enqueue(raw[i]);
                localAccepted = true;
                continue;
            }

            // 比較外の候補が本来受理したかは不明。正常な同カメラ更新以外の生成と継承は保留する。
            if (partial)
            {
                SuppressedClockObservations++;
                continue;
            }

            var predecessor = matches?.LastOrDefault();
            var added = predecessor is null
                ? new ErForceBallGroundCandidate(++nextId, raw[i], cameras, model)
                : predecessor.Duplicate(++nextId, packet.CameraId);
            added.Enqueue(raw[i]);
            candidates.Add(added);
        }

        if (localAccepted) SortByCameraDistance();
    }

    /// <summary>距離が確定した候補だけを、その候補が占める位置の間で距離順に並べる。</summary>
    private void SortByCameraDistance()
    {
        var primaryFlying = current is { IsFlying: true } && candidates.Contains(current);
        bool allRanked = true;
        foreach (var candidate in candidates)
        {
            candidate.CacheCameraDistance(primaryFlying);
            allRanked &= candidate.CameraDistance.HasValue;
        }

        var ranked = allRanked ? candidates : candidates.FindAll(c => c.CameraDistance.HasValue);
        ranked.Sort(static (a, b) => Nullable.Compare(a.CameraDistance, b.CameraDistance));
        if (allRanked) return;

        // 初回観測が未適用の候補の位置はそのまま。次の適用後から通常の距離順に参加する。
        int next = 0;
        for (int i = 0; i < candidates.Count; i++)
            if (candidates[i].CameraDistance.HasValue) candidates[i] = ranked[next++];
    }

    /// <summary>成熟した候補を生成時刻と信頼度で比較して主球を選ぶ。</summary>
    private ErForceBallGroundCandidate? Select()
    {
        ErForceBallGroundCandidate? best = null;
        var bestConfidence = double.NegativeInfinity;
        foreach (var candidate in candidates)
        {
            if (candidate.ObservationCount < 3) continue;
            var confidence = candidate.Confidence + (ReferenceEquals(current, candidate) ? 0.15 : 0);
            if (best is not null && (candidate.InitialNs > best.InitialNs ||
                candidate.InitialNs == best.InitialNs && confidence <= bestConfidence)) continue;
            best = candidate;
            bestConfidence = confidence;
        }
        current = best;
        return best;
    }

    /// <summary>候補数、成熟度、不可視状態と寿命時刻から残す候補を決める。</summary>
    private void Expire(long queryNs)
    {
        var mature = candidates.Count(candidate => candidate.ObservationCount >= 3);
        var expired = new List<ErForceBallGroundCandidate>();
        foreach (var candidate in candidates.ToArray())
        {
            var timeout = candidate.ObservationCount < 5 || mature > 1 ? 100_000_000L
                : mature == 1 && candidate.FeasiblyInvisible ? 10_000_000_000L : 1_000_000_000L;
            if (candidate.LastNs + timeout >= queryNs) continue;
            candidates.Remove(candidate);
            if (candidate.ObservationCount >= 3) expired.Add(candidate);
        }
        expired.Sort((a, b) => a.FeasiblyInvisible != b.FeasiblyInvisible
            ? b.FeasiblyInvisible.CompareTo(a.FeasiblyInvisible) : a.InitialNs.CompareTo(b.InitialNs));
        // 元実装は期限超過の成熟候補を最大5件に収めた後、必ず末尾の1件を削除する。
        candidates.AddRange(expired.Take(Math.Max(0, Math.Min(5, expired.Count) - 1)));
    }
}
