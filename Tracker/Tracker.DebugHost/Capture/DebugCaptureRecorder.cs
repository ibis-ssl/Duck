using System.Net;
using System.Text.Json;
using Fizzy.McapSharp;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Tracker.Core;
using Tracker.DebugHost.Tracking;
using Tracker.DebugHost.Vision;

namespace Tracker.DebugHost.Capture;

/// <summary>解析前の視覚パケットを書き込む記録先。</summary>
public interface IVisionCaptureInput
{
    /// <summary>不正なパケットも含め、到着順のバイト列を保存します。</summary>
    /// <param name="payload">解析前のUDPデータグラム全体。</param>
    /// <param name="remoteEndpoint">このデータグラムの送信元。</param>
    /// <param name="receivedAt">データグラムを受信した時刻。</param>
    /// <param name="receiverChanged">このデータグラムを受けたソケットの設定変更通知。旧設定の入力は記録しません。</param>
    void Capture(ReadOnlySpan<byte> payload, EndPoint remoteEndpoint, DateTimeOffset receivedAt, CancellationToken receiverChanged);
}

/// <summary>比較用の追跡パケットを書き込む記録先。</summary>
public interface ITrackerCaptureInput
{
    /// <summary>送信元、受信時刻、追跡時刻を持つパケットを保存します。</summary>
    /// <param name="packet">フレームと送信元情報を含む追跡パケット。</param>
    /// <param name="receivedAt">パケットを受信した時刻。フレームの追跡時刻とは別です。</param>
    /// <param name="remoteEndpoint">送信元のアドレスとポート。不明なら <see langword="null"/>。</param>
    /// <param name="sourceRole">比較元の区分（自チーム、外部など）。</param>
    /// <param name="sourceLabel">比較元を識別する表示名。指定しない場合は <see langword="null"/>。</param>
    void CapturePacket(TrackerWrapperPacket packet, DateTimeOffset receivedAt, string? remoteEndpoint, string sourceRole, string? sourceLabel);
}

/// <summary>同一の表示標本に属する追跡結果と比較元を書き込む記録先。</summary>
public interface ISampleCaptureInput
{
    /// <summary>診断標本の採取処理を受け取り、記録先の条件に従って標本を保存します。</summary>
    /// <param name="acquire">同じ表示時点の生観測と追跡結果を一組取得する処理。</param>
    /// <remarks>採取の実施条件と、採取中に録画が切り替わった場合の扱いは記録先によって異なります。</remarks>
    void CaptureSample(Func<VisionLiveDisplayRenderSnapshot> acquire);
    /// <summary>録画が無効な期間の通知です。録画全体の確定は行いません。</summary>
    void CaptureOff();
}

/// <summary>設定固定から排他的な記録、明示停止時の確定までを一回の録画として扱います。</summary>
internal sealed class DebugCaptureRecorder : IVisionCaptureInput, ITrackerCaptureInput, ISampleCaptureInput, IDisposable
{
    private readonly object lifecycleGate = new();
    private readonly object writerGate = new();
    private readonly Func<(long Revision, JsonElement Value)> settings;
    private readonly string directory;
    private readonly string prefix;
    private readonly Func<IChangeToken>? getReloadToken;
    private ActiveRecording? active;
    // 録画の書き込みは再開しない。検証後の同じファイルのみ公開を再試行できる。
    private DebugCaptureArchive.SealedCapture? pendingPublication;
    private InvalidDataException? invalidCapture;

    /// <summary>現在の録画と開始時点の設定を保持します。</summary>
    /// <param name="Archive">記録先。</param>
    /// <param name="AppliedRevision">開始時に取得した設定世代。</param>
    /// <param name="ReloadToken">録画中の設定変更を検知する通知。</param>
    private sealed record ActiveRecording(DebugCaptureArchive Archive, long AppliedRevision, IChangeToken? ReloadToken);

    /// <summary>Viewer が実際に使用する受信・標本採取・表示の設定を記録します。</summary>
    /// <param name="tracker">外部トラッカーの起動時受信設定。</param>
    /// <param name="vision">録画名と標本採取間隔の起動時設定。</param>
    /// <param name="receiver">現在の Vision 受信先。</param>
    /// <param name="initialPublisher">受信先の既定値と自チーム配信元の識別情報。</param>
    /// <param name="configuration">表示側のボール比較距離。</param>
    public DebugCaptureRecorder(IOptions<TrackerOptions> tracker, IOptions<VisionReceiverOptions> vision,
        VisionReceiverRuntimeOptionsStore receiver, TrackerPublisherOptions initialPublisher, IConfiguration configuration)
        : this(VisionPacketCaptureFile.ResolveDirectoryPath(vision.Value.PacketCapture.DirectoryPath),
            vision.Value.PacketCapture.FilePrefix, () => (0, JsonSerializer.SerializeToElement(new
            {
                settingsScope = "viewer",
                appliedProfile = tracker.Value.ActiveProfileName,
                visionReceive = receiver.GetSnapshot().Options,
                trackerReceive = TrackerReceiveEndpointResolver.Resolve(tracker.Value.Receive, initialPublisher),
                trackerReceiveEnabled = tracker.Value.Receive.Enabled,
                ownSource = new { uuid = initialPublisher.Uuid, sourceName = initialPublisher.SourceName },
                filePrefix = vision.Value.PacketCapture.FilePrefix,
                sampleIntervalMilliseconds = DiagnosticsSampleHostedService.ResolveSampleInterval(vision.Value.PacketCapture).TotalMilliseconds,
                ballDistanceGateMeters = configuration.GetValue<double>("TrackerComparison:BallDistanceGateMeters", 0.5),
                externalTrackerSettings = (object?)null
            }, DebugCaptureArchive.Json)), () => new CompositeChangeToken([
                configuration.GetReloadToken(), new CancellationChangeToken(receiver.GetSnapshot().ChangeToken)])) { }

    /// <summary>録画ごとに適用済み設定を採取する記録先を構成します。</summary>
    /// <param name="directory">録画を保存するディレクトリ。</param>
    /// <param name="prefix">録画名の接頭辞。</param>
    /// <param name="settings">適用済み設定の世代と保存値を取得する処理。</param>
    /// <param name="getReloadToken">構成の再読込みを監視する通知の取得先。未指定なら設定世代のみ照合します。</param>
    internal DebugCaptureRecorder(string directory, string prefix, Func<(long Revision, JsonElement Value)> settings,
        Func<IChangeToken>? getReloadToken = null)
    {
        this.directory = directory;
        this.prefix = prefix;
        this.settings = settings;
        this.getReloadToken = getReloadToken;
    }

    /// <summary>設定を固定して録画を開始するか、入力を締め切り、検査済みのファイルを公開します。</summary>
    /// <param name="on">開始は真、停止または保留中の公開の再試行は偽。</param>
    /// <remarks>
    /// 封印後に一時ファイル（<c>.partial</c>）を入出力エラーやアクセス拒否で読めない場合や、完成名へ移動できない場合は、
    /// 偽を指定すると同じ一時ファイルを再検査してから公開を再試行します。録画への追記は再開しません。
    /// 書き込みの失敗、録画中の設定変更、または記録内容の不整合がある場合は、その録画を再試行できません。
    /// これらの録画の失敗では <see cref="EndWithoutSaving"/> で未保存のまま終了できます。
    /// </remarks>
    /// <exception cref="InvalidDataException">開始時の設定が不正か、録画の書き込み・設定・内容を確定できません。</exception>
    /// <exception cref="IOException">開始時にファイルを作成できないか前回の公開が保留中、または封印後の読み取り・移動に失敗しました。</exception>
    /// <exception cref="UnauthorizedAccessException">開始時のファイル作成か、封印後の読み取り・移動に必要なアクセス権がありません。</exception>
    /// <exception cref="McapException">封印後、録画の検査中に読み取りの入出力エラーが発生しました。</exception>
    /// <exception cref="InvalidOperationException">停止する録画がありません。</exception>
    internal void SetRecording(bool on)
    {
        lock (lifecycleGate)
        {
            if (on)
            {
                lock (writerGate)
                {
                    if (active is not null) return;
                    if (pendingPublication is not null)
                        throw new IOException("前回の公開を再試行するか、未保存のまま終了してください。");
                    var token = getReloadToken?.Invoke();
                    var initial = settings();
                    DebugCaptureValidation.CheckSettings(initial.Value);
                    active = new ActiveRecording(new DebugCaptureArchive(directory, prefix, DateTimeOffset.UtcNow, initial.Value),
                        initial.Revision, token);
                    invalidCapture = null;
                }
                return;
            }

            // 受け付け済みの書き込みを待って録画を切り離し、確定中は受信側を待たせない。
            if (invalidCapture is not null)
                throw new InvalidDataException(invalidCapture.Message, invalidCapture);
            if (pendingPublication is null)
            {
                var recording = DetachRecording()
                    ?? throw new InvalidOperationException("確定対象の録画はありません。");
                try
                {
                    using (recording.Archive)
                    {
                        var final = settings();
                        if (final.Revision != recording.AppliedRevision || recording.ReloadToken?.HasChanged == true)
                            throw new InvalidDataException("録画中に設定が変わったか、再読み込みされたため確定しません。");
                        pendingPublication = recording.Archive.Seal(DateTimeOffset.UtcNow, final.Value);
                    }
                }
                catch(Exception ex) when (ex is not OutOfMemoryException)
                {
                    throw MarkInvalid(ex);
                }
            }
            // 読み取れないことと、読み取った結果が不正なことを区別する。
            // 読取り・移動の失敗は封印済みのまま保留し、次回も内容検査からやり直す。
            try { pendingPublication.Verify(); }
            catch (Exception ex) when (ex is not OutOfMemoryException && !IsReadAccessFailure(ex)) { throw MarkInvalid(ex); }
            pendingPublication.Publish();
            pendingPublication = null;
        }
    }

    /// <summary>録画ファイルの確認を再試行できる読み取り・アクセス障害かを判定します。</summary>
    /// <param name="error">検査で発生した例外。</param>
    /// <returns>再試行できる入出力障害なら真。</returns>
    private static bool IsReadAccessFailure(Exception error) => error switch
    {
        McapException mcap => mcap.Kind == McapErrorKind.Io,
        EndOfStreamException => false,
        IOException or UnauthorizedAccessException => true,
        _ => false
    };

    /// <summary>録画の公開を中止し、確定できない理由を保持します。</summary>
    /// <param name="cause">録画を確定できない原因。</param>
    /// <returns>操作側に通知する確定失敗。</returns>
    private InvalidDataException MarkInvalid(Exception cause)
    {
        pendingPublication = null;
        return invalidCapture = cause as InvalidDataException
            ?? new InvalidDataException("この録画は確定できません。一時ファイルを残して終了できます。", cause);
    }

    /// <summary>失敗した録画の確定を明示的に断念します。既存ファイルと一時ファイルは削除しません。</summary>
    /// <exception cref="InvalidOperationException">終了を選べる失敗状態ではありません。</exception>
    internal void EndWithoutSaving()
    {
        lock (lifecycleGate)
        {
            if (pendingPublication is null && invalidCapture is null)
                throw new InvalidOperationException("終了する未確定の録画はありません。");
            pendingPublication = null;
            invalidCapture = null;
        }
    }

    /// <summary>現在の受信設定に属するデータグラムだけを、復号前のまま録画に追記します。</summary>
    /// <param name="payload">受信したままのUDPデータグラム。</param>
    /// <param name="endpoint">データグラムの送信元。</param>
    /// <param name="time">受信した時刻。</param>
    /// <param name="receiverChanged">受信設定が切り替わったことを示す通知。書き込み時に確認します。</param>
    public void Capture(ReadOnlySpan<byte> payload, EndPoint endpoint, DateTimeOffset time, CancellationToken receiverChanged = default)
    {
        lock (writerGate)
        {
            if (receiverChanged.IsCancellationRequested || active?.Archive is not { } archive) return;
            try { archive.Vision(payload.ToArray(), endpoint.ToString(), time); }
            catch (Exception e) when (e is not OutOfMemoryException) { archive.RecordFailure(e); }
        }
    }

    /// <summary>録画中の比較元パケットを受信時刻とともに保存します。</summary>
    /// <param name="packet">受信した追跡パケット。</param>
    /// <param name="time">受信した時刻。</param>
    /// <param name="endpoint">送信元のアドレスとポート。不明なら <see langword="null"/>。</param>
    /// <param name="role">自チーム・外部などの比較元の区分。</param>
    /// <param name="label">比較元の表示名。未指定なら <see langword="null"/>。</param>
    public void CapturePacket(TrackerWrapperPacket packet, DateTimeOffset time, string? endpoint, string role, string? label) =>
        Record(a => a.Tracker(TrackerPacketSnapshotRecord.FromPacket(packet, time, endpoint, role, label)));

    /// <summary>録画中に限って標本を採取し、採取前に確認した録画に保存します。</summary>
    /// <param name="acquire">同じ表示時点の生観測と追跡結果を一組取得する処理。</param>
    /// <remarks>採取後に録画が停止しているか、別の録画に切り替わっていれば保存しません。</remarks>
    public void CaptureSample(Func<VisionLiveDisplayRenderSnapshot> acquire)
    {
        ActiveRecording? startedIn;
        lock (writerGate) startedIn = active;
        if (startedIn is null) return;

        // 採取中は書き込みや停止を待たせず、完了後も同じ録画のときだけ受け付ける。
        var snapshot = acquire();
        Record(a => a.Sample(snapshot), startedIn);
    }

    // 各入力の停止は録画全体の停止ではない。Capture Off の一箇所だけが確定する。
    /// <inheritdoc/>
    public void CaptureOff() { }

    /// <summary>現在受け付けている録画に追記し、書き込み障害を記録します。</summary>
    /// <param name="append">記録先へ追記する処理。</param>
    /// <param name="expected">採取を開始した録画。指定時は同じ録画への追記だけを許可します。</param>
    private void Record(Action<DebugCaptureArchive> append, ActiveRecording? expected = null)
    {
        lock (writerGate)
        {
            if (active?.Archive is not { } archive || (expected is not null && !ReferenceEquals(active, expected))) return;
            try { append(archive); }
            catch (Exception e) when (e is not OutOfMemoryException) { archive.RecordFailure(e); }
        }
    }

    /// <summary>新規の書き込みを締め切り、確定対象の録画を取り出します。</summary>
    /// <returns>締め切った録画。録画外では null。</returns>
    private ActiveRecording? DetachRecording()
    {
        lock (writerGate)
        {
            var recording = active;
            active = null;
            return recording;
        }
    }

    /// <summary>保持中の録画を閉じます。明示停止されていない録画は完成扱いにしません。</summary>
    public void Dispose()
    {
        lock (lifecycleGate)
        {
            DetachRecording()?.Archive.Dispose();
            pendingPublication = null; invalidCapture = null;
        }
    }
}
