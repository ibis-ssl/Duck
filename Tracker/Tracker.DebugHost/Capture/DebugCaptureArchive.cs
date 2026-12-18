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
    internal const string Prefix = "/duck/debughost/capture/";
    internal static readonly string[] DataKinds = ["settings", "vision", "sample", "render", "tracker", "alignment"];
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly Dictionary<string, ushort> channels = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> counts = DataKinds.ToDictionary(name => name, _ => 0);
    // 表示標本を採取してから同じ送信元の次パケットが届いても、採取時に選ばれた方を失わない。
    // パケット本体はファイルにだけ保存し、対応表には識別に必要な情報と通し番号だけ残す。
    private readonly Dictionary<SourcePacketId, uint> trackerSequences = new();
    private readonly record struct SourcePacketId(string Source, long UtcTicks, string Digest);
    private readonly string id = Guid.NewGuid().ToString("N");
    private readonly DateTimeOffset started;
    private readonly string path;
    private McapWriter? writer;
    private uint next;
    private ulong lastLogTime;
    private Exception? failure;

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
            Write("manifest", started, new { schemaVersion = 1, phase = "start", startedAt = started });
            Write("settings", started, settings);
        }
        catch
        {
            try { writer?.Dispose(); } finally { stream.Dispose(); }
            throw;
        }
    }

    internal void Vision(byte[] bytes, string? source, DateTimeOffset received) =>
        Write("vision", received, new { remoteEndpoint = source, payload = bytes });

    internal void Tracker(TrackerPacketSnapshotRecord packet)
    {
        var seq = Write("tracker", packet.ReceivedAt, packet);
        var source = Key(packet.SourceRole, packet.SourceUuid, packet.SourceLabel, packet.SourceName, packet.RemoteEndpoint);
        trackerSequences[Identify(source, packet.ReceivedAt, Convert.FromBase64String(packet.PayloadBase64))] = seq;
    }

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
        foreach (var source in snapshot.ExternalTrackerSnapshots)
        {
            var key = Key(source.SourceRole, source.SourceUuid, source.SourceLabel, source.SourceName, source.RemoteEndpoint);
            var expected = source.ReceivedAt?.ToUniversalTime();
            uint trackerSequence = 0;
            bool matched = expected is { } received && trackerSequences.TryGetValue(
                Identify(key, received, source.Packet.ToByteArray()), out trackerSequence);
            Write("alignment", snapshot.SampledAt, new
            {
                sampleSequence = sample, sampleIndex = index, sourceKey = key, source.SourceRole, source.SourceLabel,
                trackerSequence = matched ? (uint?)trackerSequence : null,
                rule = matched ? "exact-render-source-packet" : "no-recorded-match",
                deltaTicks = matched ? (snapshot.SampledAt - expected!.Value).Ticks : (long?)null
            });
        }
    }

    internal void RecordFailure(Exception error) => failure ??= error;

    internal SealedCapture Seal(DateTimeOffset stopped, JsonElement expectedSettings)
    {
        if (failure is not null) throw new InvalidDataException("録画に書き込み失敗があるため確定できません。", failure);
        var zero = DataKinds.ToDictionary(name => name, _ => 0);
        Write("manifest", stopped, new { schemaVersion = 1, phase = "complete", startedAt = started,
            stoppedAt = stopped.ToUniversalTime(), counts, skipped = zero, errors = zero, result = "complete" });
        writer!.Complete();
        writer.FlushToDisk();
        Dispose();
        return new SealedCapture(path, id, new Dictionary<string,int>(counts), expectedSettings.Clone());
    }

    /// <summary>追記を終えた同じ一時ファイルを、毎回再検査してから上書きせずに公開します。</summary>
    internal sealed record SealedCapture(string FinalPath, string Id, IReadOnlyDictionary<string,int> Counts, JsonElement Settings)
    {
        internal void Verify() => DebugCaptureValidation.Check(FinalPath + ".partial", Id, Counts, Settings);

        internal void Publish() => File.Move(FinalPath + ".partial", FinalPath, overwrite: false);
    }

    /// <summary>書き込み先を閉じます。一時ファイルを完成名に変更する処理は行いません。</summary>
    public void Dispose()
    {
        var previous = writer;
        writer = null;
        previous?.Dispose();
    }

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

    private static SourcePacketId Identify(string source, DateTimeOffset time, ReadOnlySpan<byte> bytes) =>
        new(source, time.UtcTicks, Convert.ToHexString(SHA256.HashData(bytes)));

    internal static string Key(string role, string uuid, string label, string name, string endpoint) =>
        TrackerSnapshotAlignmentRecord.CreateSourceKey(TrackerPacketSnapshotRecord.NormalizeSourceRole(role),
            TrackerPacketSnapshotRecord.NormalizeSourceLabel(label, name, uuid, endpoint, role), uuid, endpoint);
}
