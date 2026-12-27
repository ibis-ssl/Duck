using System.Security.Cryptography;
using System.Text.Json;
using Google.Protobuf;
using Fizzy.McapSharp;
using Tracker.DebugHost.Tracking;
using Tracker.DebugHost.Vision;

namespace Tracker.DebugHost.Capture;

/// <summary>CaptureOn の一回分を記録する。検査を通るまでは一時名以外から開けない。</summary>
internal sealed class DebugCaptureArchive : IDisposable
{
    /// <summary>手動録画が使用するトピックの共通接頭辞。</summary>
    internal const string Prefix = "/duck/debughost/capture/";
    /// <summary>終了時に件数を照合する記録種別。開始・完了の管理記録は別に扱います。</summary>
    internal static readonly string[] DataKinds = ["settings", "vision", "sample", "render", "tracker", "alignment"];
    /// <summary>記録と再生が共用する JSON の項目名・値の表現。</summary>
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly Dictionary<string, ushort> channels = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> counts = DataKinds.ToDictionary(name => name, _ => 0);
    // 表示標本を採取してから同じ送信元の次パケットが届いても、採取時に選ばれた方を失わない。
    // パケット本体はファイルにだけ保存し、対応表には識別に必要な情報と通し番号だけ残す。
    private readonly Dictionary<SourcePacketId, uint> trackerSequences = new();
    private AlignmentSpool? deferredAlignments;
    /// <summary>追跡パケットの完全一致を照合する識別情報。</summary>
    /// <param name="Source">送信元を識別するキー。</param>
    /// <param name="UtcTicks">受信時刻のUTCティック。</param>
    /// <param name="Digest">パケット内容のハッシュ。</param>
    private readonly record struct SourcePacketId(string Source, long UtcTicks, string Digest);
    /// <summary>表示標本と配信元パケットとの対応情報。</summary>
    /// <param name="SampleSequence">表示標本の通し番号。</param>
    /// <param name="SampleIndex">採取順の標本番号。</param>
    /// <param name="SampledAt">標本の採取時刻。</param>
    /// <param name="SourceKey">配信元を識別するキー。</param>
    /// <param name="SourceRole">配信元の区分。</param>
    /// <param name="SourceLabel">比較元の表示名。</param>
    /// <param name="ExpectedPacket">標本が参照したパケットの識別子。</param>
    private readonly record struct Alignment(uint SampleSequence, int SampleIndex, DateTimeOffset SampledAt,
        string SourceKey, string SourceRole, string SourceLabel, SourcePacketId? ExpectedPacket);
    private readonly string id = Guid.NewGuid().ToString("N");
    private readonly DateTimeOffset started;
    private readonly string path;
    private McapWriter? writer;
    private uint next;
    private ulong lastLogTime;
    private Exception? failure;

    /// <summary>一時ファイルを新規作成し、開始時刻と適用済み設定を先頭に書き込みます。</summary>
    /// <param name="directory">保存先のディレクトリ。</param>
    /// <param name="prefix">録画名の接頭辞。</param>
    /// <param name="start">録画の開始時刻。</param>
    /// <param name="settings">開始時の適用済み設定。</param>
    internal DebugCaptureArchive(string directory, string prefix, DateTimeOffset start, JsonElement settings)
    {
        started = start.ToUniversalTime();
        Directory.CreateDirectory(directory);
        path = Path.Combine(directory, $"{Path.GetFileName(prefix)}-{started:yyyyMMddTHHmmssfffZ}-{id}.mcap");
        var stream = new FileStream(path + ".partial", FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
        try
        {
            writer = new McapWriter(stream, new McapWriterOptions
            {
                UseChunks = false, EmitSummaryRecords = true, CalculateDataSectionCrc = true, CalculateSummarySectionCrc = true,
            });
            foreach (var kind in DataKinds.Prepend("manifest"))
                channels.Add(kind, writer.RegisterChannel(Prefix + kind, "json", 0, null));
            Write("manifest", started, new { schemaVersion = 2, phase = "start", startedAt = started });
            Write("settings", started, settings);
        }
        catch
        {
            try { writer?.Dispose(); } finally { stream.Dispose(); }
            throw;
        }
    }

    /// <summary>復号に失敗したものも含め、受信したデータグラムをそのまま記録します。</summary>
    /// <param name="bytes">データグラムの全バイト。</param>
    /// <param name="source">送信元。取得できなければ null。</param>
    /// <param name="received">受信時刻。</param>
    internal void Vision(byte[] bytes, string? source, DateTimeOffset received) =>
        Write("vision", received, new { remoteEndpoint = source, payload = bytes });

    /// <summary>追跡パケットと表示標本から参照するための通し番号を記録します。</summary>
    /// <param name="packet">受信時刻・送信元・元のデータを含む追跡パケット。</param>
    internal void Tracker(TrackerPacketSnapshotRecord packet)
    {
        var seq = Write("tracker", packet.ReceivedAt, packet);
        var source = Key(packet.SourceRole, packet.SourceUuid, packet.SourceLabel, packet.SourceName, packet.RemoteEndpoint);
        trackerSequences[Identify(source, packet.ReceivedAt, Convert.FromBase64String(packet.PayloadBase64))] = seq;
    }

    /// <summary>採取時点の観測・描画・比較元の対応を記録します。</summary>
    /// <param name="snapshot">同一の表示時点で採取した標本。</param>
    internal void Sample(VisionLiveDisplayRenderSnapshot snapshot)
    {
        int index = counts["sample"];
        uint sample = Write("sample", snapshot.SampledAt, DiagnosticsSampleRecord.FromRenderSnapshot(index, snapshot));
        Write("render", snapshot.SampledAt, new
        {
            sampleSequence = sample, sampleIndex = index, snapshot.RenderTickId,
            geometry = snapshot.ComparisonSnapshot.Geometry,
            frame = snapshot.TrackedSnapshot.LatestFrame
        });
        bool deferRemainingSources = false;
        foreach (var source in snapshot.ExternalTrackerSnapshots)
        {
            var key = Key(source.SourceRole, source.SourceUuid, source.SourceLabel, source.SourceName, source.RemoteEndpoint);
            var expected = source.ReceivedAt is { } received
                ? Identify(key, received, source.Packet.ToByteArray()) : (SourcePacketId?)null;
            var alignment = new Alignment(sample, index, snapshot.SampledAt, key, source.SourceRole, source.SourceLabel, expected);
            var sequence = FindTrackerSequence(expected);
            // 未確定の表示元より後ろも遅らせ、同じ標本内では採取時の表示元の順を保つ。
            if (deferRemainingSources || (expected is not null && sequence is null))
            {
                deferRemainingSources = true;
                deferredAlignments ??= new AlignmentSpool(Path.Combine(Path.GetDirectoryName(path)!, $".duck-align-{id}.tmp"));
                deferredAlignments.Append(new DeferredAlignment(alignment, sequence));
            }
            else WriteAlignment(alignment, sequence);
        }
    }

    /// <summary>最初の書き込み失敗を保持し、録画の確定を禁止します。</summary>
    /// <param name="error">書き込み時に発生した例外。</param>
    internal void RecordFailure(Exception error) => failure ??= error;

    /// <summary>追記を終えて件数と完了時刻を確定します。ファイル名は一時名のままです。</summary>
    /// <param name="stopped">録画を停止した時刻。</param>
    /// <param name="expectedSettings">検査時に照合する適用済み設定。</param>
    /// <returns>検査と公開に使う封印済み録画。</returns>
    /// <exception cref="InvalidDataException">書き込み失敗または未確定の対応表に不整合があります。</exception>
    internal SealedCapture Seal(DateTimeOffset stopped, JsonElement expectedSettings)
    {
        if (failure is not null) throw new InvalidDataException("録画に書き込み失敗があるため確定できません。", failure);
        // 録画の受付終了後なら、同じファイルに保存されたパケットだけで確定できる。
        if (deferredAlignments is { } spool)
            foreach (var (row, known) in spool.ReadVerified())
                WriteAlignment(row, known ?? FindTrackerSequence(row.ExpectedPacket));

        var zero = DataKinds.ToDictionary(name => name, _ => 0);
        Write("manifest", stopped, new { schemaVersion = 2, phase = "complete", startedAt = started,
            stoppedAt = stopped.ToUniversalTime(), counts, skipped = zero, errors = zero, result = "complete" });
        writer!.Complete();
        writer.FlushToDisk();
        Dispose();
        return new SealedCapture(path, id, new Dictionary<string,int>(counts), expectedSettings.Clone());
    }

    /// <summary>追記を終えた同じ一時ファイルを、毎回再検査してから上書きせずに公開します。</summary>
    /// <param name="FinalPath">公開先の完成名。一時名には .partial を付けます。</param>
    /// <param name="Id">録画識別子。</param>
    /// <param name="Counts">記録種別ごとの件数。</param>
    /// <param name="Settings">照合対象の設定。</param>
    internal sealed record SealedCapture(string FinalPath, string Id, IReadOnlyDictionary<string,int> Counts, JsonElement Settings)
    {
        /// <summary>公開前に一時ファイルの実体を開き、識別子・件数・設定・内容を照合します。</summary>
        /// <exception cref="IOException">一時ファイルを読み取れません。</exception>
        /// <exception cref="InvalidDataException">内容が録画契約と一致しません。</exception>
        internal void Verify() => DebugCaptureValidation.Check(FinalPath + ".partial", Id, Counts, Settings);

        /// <summary>検査済み一時ファイルを既存録画に上書きせず公開します。</summary>
        /// <exception cref="IOException">完成名が使用中か、移動できません。</exception>
        internal void Publish() => File.Move(FinalPath + ".partial", FinalPath, overwrite: false);
    }

    /// <summary>書き込み先を閉じます。一時ファイルを完成名に変更する処理は行いません。</summary>
    public void Dispose()
    {
        var previous = writer;
        writer = null;
        var spool = deferredAlignments;
        deferredAlignments = null;
        try { previous?.Dispose(); }
        finally { spool?.Dispose(); }
    }

    /// <summary>記録順を通し番号と非減少のログ時刻に反映し、元の受信時刻を別に保存します。</summary>
    /// <typeparam name="T">行のデータ型。</typeparam>
    /// <param name="kind">トピックの種別。</param>
    /// <param name="received">元のイベントの時刻。</param>
    /// <param name="data">保存する行の値。</param>
    /// <returns>採番した通し番号。</returns>
    private uint Write<T>(string kind, DateTimeOffset received, T data)
    {
        uint sequence = next;
        long ticks = received.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks;
        ulong eventNs = checked((ulong)ticks * 100UL);
        lastLogTime = Math.Max(lastLogTime, eventNs);
        var header = new McapMessageHeader(channels[kind], sequence, lastLogTime, eventNs);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { recordingId = id, sequence, utc = received.ToUniversalTime(), data }, Json);
        (writer ?? throw new ObjectDisposedException(nameof(DebugCaptureArchive))).WriteToKnownChannel(in header, bytes);
        next = checked(next + 1);
        if (counts.ContainsKey(kind)) counts[kind] = checked(counts[kind] + 1);
        return sequence;
    }

    /// <summary>この録画に完全一致する追跡パケットを探します。</summary>
    /// <param name="packet">採取時の送信元・時刻・内容の識別子。</param>
    /// <returns>対応パケットの通し番号。未収録なら null。</returns>
    private uint? FindTrackerSequence(SourcePacketId? packet) =>
        packet is { } id && trackerSequences.TryGetValue(id, out uint sequence) ? sequence : null;

    /// <summary>画面採取時の比較元に完全一致するパケットのみ参照として保存します。</summary>
    /// <param name="row">画面標本と比較元の識別情報。</param>
    /// <param name="trackerSequence">対応する追跡パケットの通し番号。対応なしは null。</param>
    private void WriteAlignment(Alignment row, uint? trackerSequence) =>
        Write("alignment", row.SampledAt, new
        {
            row.SampleSequence, row.SampleIndex, row.SourceKey, row.SourceRole, row.SourceLabel, trackerSequence,
            rule = trackerSequence is not null ? "exact-render-source-packet" : "no-recorded-match",
            deltaTicks = trackerSequence is not null && row.ExpectedPacket is { } expected
                ? row.SampledAt.UtcTicks - expected.UtcTicks : (long?)null
        });

    /// <summary>確定が必要な表示元の対応を保持します。</summary>
    /// <param name="Row">採取した標本と比較元の対応情報。</param>
    /// <param name="KnownSequence">採取時点で既に分かっている通し番号。</param>
    private readonly record struct DeferredAlignment(Alignment Row, uint? KnownSequence);

    /// <summary>録画終了まで確定できない対応を、順序を変えず一時保存します。</summary>
    /// <param name="filePath">この録画専用の一時ファイルのパス。</param>
    private sealed class AlignmentSpool(string filePath) : IDisposable
    {
        private readonly FileStream stream = Open(filePath);
        private readonly IncrementalHash digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        /// <summary>表示時には確定していない対応を、採取順のまま一時保存します。</summary>
        /// <param name="alignment">停止時に追跡パケットの番号を解決する対応。</param>
        internal void Append(DeferredAlignment alignment)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(alignment, Json);
            stream.Write(bytes);
            stream.Write("\n"u8);
            digest.AppendData(bytes);
            digest.AppendData("\n"u8);
        }

        /// <summary>退避後の改変がないことを照合し、採取順で読み戻します。</summary>
        /// <returns>照合済みの対応。</returns>
        /// <exception cref="InvalidDataException">退避時の内容と一致しません。</exception>
        internal IEnumerable<DeferredAlignment> ReadVerified()
        {
            stream.Position = 0;
            if (!SHA256.HashData(stream).AsSpan().SequenceEqual(digest.GetHashAndReset()))
                throw new InvalidDataException("未確定の対応表が書き込んだ内容と一致しません。");

            stream.Position = 0;
            using var reader = new StreamReader(stream, leaveOpen: true);
            while (reader.ReadLine() is { } line)
                yield return JsonSerializer.Deserialize<DeferredAlignment>(line, Json);
        }

        /// <summary>終了時に消去される録画専用の一時ファイルを開きます。</summary>
        /// <param name="filePath">退避先のパス。</param>
        /// <returns>読み書き専用の退避ストリーム。</returns>
        private static FileStream Open(string filePath)
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None,
                Options = FileOptions.SequentialScan | (OperatingSystem.IsWindows() ? FileOptions.DeleteOnClose : FileOptions.None)
            };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            var file = new FileStream(filePath, options);
            if (OperatingSystem.IsWindows()) return file;
            // Unix は開いたまま名前を消せる。異常終了後も一時データを録画先に残さない。
            try { File.Delete(filePath); }
            catch { file.Dispose(); throw; }
            return file;
        }

        /// <summary>未確定の対応行の退避先を閉じます。完成録画は退避先に依存しません。</summary>
        public void Dispose()
        {
            try { stream.Dispose(); }
            finally { digest.Dispose(); }
        }
    }

    /// <summary>送信元・受信時刻・内容で追跡パケットの照合用識別子を構成します。</summary>
    /// <param name="source">送信元の照合キー。</param>
    /// <param name="time">元の受信時刻。</param>
    /// <param name="bytes">追跡パケットのバイト列。</param>
    /// <returns>内容のハッシュを含む照合キー。</returns>
    private static SourcePacketId Identify(string source, DateTimeOffset time, ReadOnlySpan<byte> bytes) =>
        new(source, time.UtcTicks, Convert.ToHexString(SHA256.HashData(bytes)));

    /// <summary>表示標本と追跡パケットを同じ送信元として照合するキーを作ります。</summary>
    /// <param name="role">送信元の区分。</param>
    /// <param name="uuid">パケットの送信元識別子。</param>
    /// <param name="label">表示用の識別名。</param>
    /// <param name="name">配信元の名前。</param>
    /// <param name="endpoint">受信したパケットの送信元。</param>
    /// <returns>区分・表示名・識別子・送信元を正規化した比較キー。</returns>
    internal static string Key(string role, string uuid, string label, string name, string endpoint) =>
        TrackerSnapshotAlignmentRecord.CreateSourceKey(TrackerPacketSnapshotRecord.NormalizeSourceRole(role),
            TrackerPacketSnapshotRecord.NormalizeSourceLabel(label, name, uuid, endpoint, role), uuid, endpoint);
}
