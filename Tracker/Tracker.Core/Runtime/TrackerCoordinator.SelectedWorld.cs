namespace Tracker.Core;

/// <summary>選択世界の受信登録、周期確定と公開を調停する。</summary>
public sealed partial class TrackerCoordinator
{
    private long selectedPeriod;
    private long? lastSelectedElapsed;
    private PublishedTrackerOutput? preparedSelectedOutput;
    private (long Generation, DateTimeOffset ReceivedAt)? lastRegisteredDetection;
    private DateTimeOffset? preparedDetectionReceivedAt;

    /// <summary>起動設定がER-Force世界かを示す。</summary>
    internal bool UsesSelectedWorld => appliedOptions.SelectedWorld is not null;

    /// <summary>単調時計のプロセス起点timestamp。録画開始の相対時刻に使う。</summary>
    internal long SelectedProcessOriginTimestamp => clockOrigin;

    /// <summary>録画開始時の選択世界世代。</summary>
    internal long SelectedWorldGeneration { get { lock (gate) return UsesSelectedWorld ? ((TrackerEngine)engine).SelectedGeneration : 0; } }

    /// <summary>選択計算障害を保持し、旧公開値を無効化する。</summary>
    internal void FaultSelectedWorld(string reason)
    {
        lock (gate)
        {
            ((TrackerEngine)engine).FaultSelectedWorld(reason);
            snapshotStore.UpdateSelectedOutput(null, clock.GetUtcNow());
        }
    }

    /// <summary>選択世界の世代を初期化し、旧公開値を無効にする。</summary>
    internal void ResetSelectedWorld(string reason)
    {
        lock (gate)
        {
            if (!UsesSelectedWorld) return;
            ((TrackerEngine)engine).ResetSelectedWorld(reason, true);
            snapshotStore.UpdateSelectedOutput(null, clock.GetUtcNow());
        }
    }

    /// <summary>録画制御境界で未記録の世代初期化を一度だけ回収する。</summary>
    internal IReadOnlyList<SelectedWorldReset> TakeSelectedResets()
    {
        lock (gate)
            return UsesSelectedWorld ? ((TrackerEngine)engine).TakeSelectedResets() : [];
    }

    /// <summary>受信登録のみを実施し、通常世界のframeを生成しない。</summary>
    private TrackerUpdateResult ProcessSelectedPacket(SSL_WrapperPacket? packet, DateTimeOffset receivedAt, long receiveTimestamp)
    {
        var tracker = (TrackerEngine)engine;
        var generation = tracker.SelectedGeneration;
        var result = tracker.ReceiveSelectedWorld(packet, SelectedMonotonicClock.ElapsedNs(clock, clockOrigin, receiveTimestamp), currentSettings);
        if (generation != tracker.SelectedGeneration) snapshotStore.UpdateSelectedOutput(null, receivedAt);
        try
        {
            DispatchResult(result, receivedAt);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArithmeticException or NotSupportedException or ArgumentException or KeyNotFoundException)
        {
            // 登録済みGeometryと初期化通知の記録は、後段の通知障害でも保持する。
            FaultSelectedWorld("erforce-world-fault: " + ex.GetType().Name);
            return new TrackerUpdateResult
            {
                EmittedEvents = result.EmittedEvents,
                Diagnostics = new TrackerEngineDiagnostics
                {
                    SelectedInput = result.Diagnostics.SelectedInput! with { Reason = "erforce-world-fault" }
                }
            };
        }
        if (result.Diagnostics.SelectedInput?.DetectionRegistered == true)
            lastRegisteredDetection = (tracker.SelectedGeneration, receivedAt);
        return result;
    }

    /// <summary>周期の同じ単調時刻から一回だけ公開候補を確定する。送信は呼出側の世代境界でコミットする。</summary>
    internal PublishedTrackerOutput? PrepareSelectedPeriodic(long queryTimestamp, long receiveGeneration)
    {
        lock (gate)
        {
            if (!UsesSelectedWorld) return null;
            var elapsed = SelectedMonotonicClock.ElapsedNs(clock, clockOrigin, queryTimestamp);
            if (lastSelectedElapsed is long prior && elapsed <= prior) return null;
            if (preparedSelectedOutput is not null)
                throw new InvalidOperationException("選択周期確定結果が未処理です。");
            lastSelectedElapsed = elapsed;
            var output = ((TrackerEngine)engine).PrepareSelectedWorld(elapsed, ++selectedPeriod,
                receiveGeneration, checked(periodicFrameNumber + 1), currentSettings, currentPublisherOptions);
            preparedDetectionReceivedAt = lastRegisteredDetection is { } detection && detection.Generation == output.WorldGeneration
                ? detection.ReceivedAt : null;
            preparedSelectedOutput = output;
            return output;
        }
    }

    /// <summary>受信世代の検査と同じ外側の同期境界で、確定値の送信成否と公開状態を確定する。</summary>
    internal PublishedTrackerOutput CommitSelectedPeriodic(PublishedTrackerOutput prepared, bool currentGeneration, DateTimeOffset recordedAt)
    {
        lock (gate)
        {
            if (!ReferenceEquals(preparedSelectedOutput, prepared))
                throw new InvalidOperationException("選択周期確定結果が一致しません。");
            preparedSelectedOutput = null;
            var output = prepared;
            if (!currentGeneration)
                output = output with { Payload = null, FrameNumber = null, InternalQueryNs = null, PublicQueryNs = null,
                    Outcome = SelectedPublicationOutcome.SuppressedByReset, Reason = "erforce-receive-generation-changed" };
            else if (prepared.ReadPacket() is { } packet)
            {
                periodicFrameNumber = prepared.FrameNumber!.Value;
                if (!currentPublisherOptions.PublishUdp)
                    output = output with { Outcome = SelectedPublicationOutcome.UdpDisabled };
                else
                {
                    try
                    {
                        publisher.Publish(packet);
                        output = output with { Outcome = SelectedPublicationOutcome.Sent, LastAcceptedDetectionReceivedAt = preparedDetectionReceivedAt };
                    }
                    catch (Exception ex)
                    {
                        output = output with { Outcome = SelectedPublicationOutcome.SendFailed, Reason = ex.Message };
                    }
                }
            }
            snapshotStore.UpdateSelectedOutput(output, recordedAt,
                output.Outcome == SelectedPublicationOutcome.Sent ? clock.GetUtcNow() : null);
            return output;
        }
    }
}
