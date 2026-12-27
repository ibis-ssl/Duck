using System.Collections;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Google.Protobuf;
using Google.Protobuf.Reflection;
using Tracker.Core;
using Tracker.DebugHost.Tracking;

namespace Tracker.DebugHost.Capture;

/// <summary>検査に通った一つの録画。設定と座標は再生専用であり、稼働中のトラッカーに書き戻しません。</summary>
public sealed class DebugCaptureReplay
{
    private static readonly JsonSerializerOptions GeometryJson = new(DebugCaptureArchive.Json)
        { PreferredObjectCreationHandling = JsonObjectCreationHandling.Populate };
    /// <summary>録画開始時に保存された設定。</summary>
    /// <value>稼働中の設定を書き換えることなく、録画された値を表示します。</value>
    internal JsonElement Settings { get; private set; }
    private readonly List<Sample> samples = [];
    /// <summary>録画時の表示標本。</summary>
    /// <value>採取順。採取されなかった録画では空です。</value>
    internal IReadOnlyList<Sample> Samples => samples;
    /// <summary>録画時に使ったボールの比較距離。</summary>
    /// <value>単位はメートルです。</value>
    internal double BallGate => Settings.GetProperty("ballDistanceGateMeters").GetDouble();

    /// <summary>一回の表示採取に属する観測・描画・比較元をまとめます。</summary>
    /// <param name="observation">復元した診断標本。</param>
    internal sealed class Sample(DiagnosticsSampleRecord observation)
    {
        /// <summary>表示時刻と観測値を持つ診断標本。</summary>
        internal DiagnosticsSampleRecord Observation { get; } = observation;
        /// <summary>採取時のフィールド形状。</summary>
        /// <value>未取得なら null。</value>
        internal SSL_GeometryData? Geometry { get; set; }
        /// <summary>採取時の追跡フレーム。</summary>
        /// <value>確定フレームがなければ null。</value>
        internal TrackerFrame? Frame { get; set; }
        /// <summary>復元した比較元。</summary>
        /// <value>採取時の表示順。比較元が記録されなければ空です。</value>
        internal List<Source> Sources { get; } = [];
    }

    /// <summary>同じパケットから復元した意味情報と追跡フレーム。</summary>
    /// <param name="Summary">パケットから読み直した座標・送信元情報。</param>
    /// <param name="Frame">公式形式の追跡フレーム。含まない場合は null。</param>
    internal sealed record Packet(TrackerPacketSnapshotSemanticSummary Summary, TrackedFrame? Frame);
    /// <summary>比較元ごとの表示内容と根拠になったパケットとの対応。</summary>
    /// <param name="Key">記録中の送信元キー。</param>
    /// <param name="DisplayName">表示する配信名。</param>
    /// <param name="Sequence">対応パケットの通し番号。対応なしは null。</param>
    /// <param name="DeltaTicks">採取時刻から受信時刻を引いた差（100ナノ秒単位）。対応なしは null。</param>
    /// <param name="Packet">採取時に選ばれた記録済みパケット。対応なしは null。</param>
    internal sealed record Source(string Key, string DisplayName, int? Sequence, long? DeltaTicks, Packet? Packet)
    {
        /// <summary>画面で比較元を選択するためにエスケープしたキー。</summary>
        internal string SelectionKey => Uri.EscapeDataString(Key);
    }

    /// <summary>同じ入力を一回読み、全記録を検証してから再生結果を返します。</summary>
    /// <param name="input">呼び出し元が所有する MCAP 入力。</param>
    /// <returns>部分的な結果を含まない、検査済みの録画。</returns>
    /// <exception cref="InvalidDataException">記録の整合性が成立しません。</exception>
    internal static DebugCaptureReplay Read(Stream input)
    {
        var capture = new DebugCaptureReplay();
        DebugCaptureValidation.Visit(input, CreateVisitor(capture));
        return capture;
    }

    /// <summary>再生データを公開せず、録画一回分の意味情報を検査します。</summary>
    /// <returns>順番に受け取った行を照合する処理。録画間で共有しません。</returns>
    internal static Action<string, int, DateTimeOffset, JsonElement> CreateValidator() => CreateVisitor(null);

    /// <summary>一つの録画の表示標本・比較元・視覚入力を順番に関連付けて検査します。</summary>
    /// <param name="capture">再生表示用の格納先。null なら検査のみ行います。</param>
    /// <returns>他の録画と共有しない行処理。</returns>
    private static Action<string, int, DateTimeOffset, JsonElement> CreateVisitor(DebugCaptureReplay? capture)
    {
        bool viewer = false;
        var awaitingRender = new Dictionary<int, DiagnosticsSampleRecord>();
        var packets = new Dictionary<int, Packet>();
        // 厳密検査ではパケット本体を保持せず、自チーム表示と対応元の座標を照合する。
        var ownPackets = new Dictionary<int, (DateTimeOffset Time, byte[] Summary)>();
        var ownSamples = new Dictionary<int, (DateTimeOffset? Received, byte[] Summary)>();
        // 表示標本と公式パケットの意味情報を同じ表現でハッシュ化する。
        static byte[] Fingerprint(TrackerPacketSnapshotSemanticSummary summary) =>
            SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(summary, DebugCaptureArchive.Json));
        var vision = new DebugCaptureVisionEvidence();
        return (kind, sequence, utc, data) =>
        {
            switch (kind)
            {
                case "settings":
                    viewer = data.TryGetProperty("settingsScope", out _);
                    if (capture is not null) capture.Settings = data.Clone();
                    break;
                case "vision":
                    if (viewer)
                    {
                        if (!data.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.String ||
                            !payload.TryGetBytesFromBase64(out _)) throw new InvalidDataException("生 Vision のバイト列が不正です。");
                    }
                    else vision.Observe(data, utc);
                    break;
                case "tracker":
                    var snapshot = DebugCaptureValidation.ReadExact<TrackerPacketSnapshotRecord>(data);
                    if (snapshot.SchemaVersion != 1 || !HasCoordinates(snapshot.SemanticSummary))
                        throw new InvalidDataException("比較元の追跡記録が不正です。");
                    var packet = TrackerWrapperPacket.Parser.ParseFrom(Convert.FromBase64String(snapshot.PayloadBase64));
                    var fromPacket = TrackerPacketSnapshotSemanticSummary.FromPacket(packet, snapshot.SourceRole, snapshot.SourceLabel);
                    if (snapshot.SourceName != fromPacket.SourceName || snapshot.SourceUuid != fromPacket.SourceUuid ||
                        snapshot.TrackedFrameNumber != fromPacket.TrackedFrameNumber || snapshot.TrackedFrameTimestampNs != fromPacket.TrackedFrameTimestampNs ||
                        !JsonElement.DeepEquals(data.GetProperty("semanticSummary"), JsonSerializer.SerializeToElement(fromPacket, DebugCaptureArchive.Json)))
                        throw new InvalidDataException("外部追跡の生パケットと保存された座標・送信元が一致しません。");
                    if (viewer && snapshot.SourceRole == "own" && packet.TrackedFrame is not null) ownPackets.Add(sequence, (utc, Fingerprint(fromPacket)));
                    if (capture is not null) packets.Add(sequence, new Packet(fromPacket, packet.TrackedFrame));
                    break;
                case "sample":
                    var obs = DebugCaptureValidation.ReadExact<DiagnosticsSampleRecord>(data);
                    if (obs.SchemaVersion != 1 || obs.SampleKind != DiagnosticsSampleRecord.DiagnosticsSampleKind ||
                        !HasCoordinates(obs.RawSemanticSummary) || (obs.TrackedSemanticSummary is not null && !HasCoordinates(obs.TrackedSemanticSummary)) ||
                        obs.WorldFrameCommitted != (obs.TrackedSemanticSummary is not null))
                        throw new InvalidDataException("未対応の診断標本です。");
                    if (viewer)
                    {
                        var tracked = obs.TrackedSemanticSummary;
                        if (obs.TrackedFrameNumber != tracked?.TrackedFrameNumber || obs.TrackedFrameTimestampNs != tracked?.TrackedFrameTimestampNs ||
                            (tracked is not null && (tracked.SourceRole != "own" || obs.TrackedReceivedAt is null)))
                            throw new InvalidDataException("標本の追跡元・フレーム番号・時刻が一致しません。");
                        if (tracked is not null) ownSamples.Add(obs.SampleIndex, (obs.TrackedReceivedAt, Fingerprint(tracked)));
                    }
                    if (capture is null) awaitingRender.Add(obs.SampleIndex, obs);
                    else capture.samples.Add(new Sample(obs));
                    break;
                case "render":
                    var index = data.GetProperty("sampleIndex").GetInt32();
                    var sample = capture?.samples[index];
                    var observation = sample?.Observation ?? awaitingRender[index];
                    if (sample is null) awaitingRender.Remove(index);
                    var savedGeometry = data.GetProperty("geometry");
                    var geometry = savedGeometry.Deserialize<SSL_GeometryData>(GeometryJson);
                    if (geometry is not null)
                    {
                        RestorePresence(geometry, savedGeometry, allowMissingRequired: true);
                        if (!JsonElement.DeepEquals(savedGeometry, JsonSerializer.SerializeToElement(geometry, DebugCaptureArchive.Json)))
                            throw new InvalidDataException("録画したフィールド形状の項目が欠落または矛盾しています。");
                    }
                    var savedFrame = data.GetProperty("frame");
                    var frame = savedFrame.ValueKind == JsonValueKind.Null ? null :
                        DebugCaptureValidation.ReadExact<TrackerFrame>(savedFrame, RestoreFramePresence);
                    if ((viewer ? frame is not null : observation.WorldFrameCommitted != (frame is not null)) ||
                        (frame is not null && (frame.Balls is null || frame.Robots is null ||
                            frame.Balls.Any(b => b is null) || frame.Robots.Any(r => r is null))) ||
                        observation.RenderTickId != data.GetProperty("renderTickId").GetInt64() ||
                        (viewer ? observation.RenderFrameNumber != observation.TrackedSemanticSummary?.TrackedFrameNumber : observation.RenderFrameNumber != frame?.FrameNumber))
                        throw new InvalidDataException("診断標本と描画フレームが一致しません。");
                    if (frame is not null)
                    {
                        if (!JsonElement.DeepEquals(
                            JsonSerializer.SerializeToElement(observation.TrackedSemanticSummary, DebugCaptureArchive.Json),
                            JsonSerializer.SerializeToElement(DiagnosticsSampleRecord.CreateTrackedSemanticSummary(frame), DebugCaptureArchive.Json)))
                            throw new InvalidDataException("自前の追跡標本の座標と、描画フレームが一致しません。");
                        vision.Check(frame);
                    }

                    if (sample is not null)
                    {
                        sample.Geometry = geometry;
                        sample.Frame = frame;
                    }
                    break;
                case "alignment":
                    var reference = data.GetProperty("trackerSequence").Deserialize<int?>();
                    var key = data.GetProperty("sourceKey").GetString()!;
                    var parts = key.Split(TrackerSourceIdentity.KeySeparator);
                    if (parts.Length != 4 || parts[0] != data.GetProperty("sourceRole").GetString() || parts[1] != data.GetProperty("sourceLabel").GetString())
                        throw new InvalidDataException("外部の表示元と対応表の識別子が一致しません。");
                    if (viewer && parts[0] == "own" && reference is int seq &&
                        ownSamples.TryGetValue(data.GetProperty("sampleIndex").GetInt32(), out var trackedSample) &&
                        ownPackets.TryGetValue(seq, out var sourcePacket) && (sourcePacket.Time != trackedSample.Received ||
                            !sourcePacket.Summary.AsSpan().SequenceEqual(trackedSample.Summary)))
                        throw new InvalidDataException("自チームの表示標本と対応する公式パケットの座標・受信時刻が一致しません。");
                    if (capture is not null)
                    {
                        var displayName = $"{parts[1]}（{parts[0]} / UUID: {parts[2]} / 送信元: {parts[3]}）";
                        capture.samples[data.GetProperty("sampleIndex").GetInt32()].Sources.Add(new Source(
                            key, displayName,
                            reference, data.GetProperty("deltaTicks").Deserialize<long?>(),
                            reference is int n ? packets[n] : null));
                    }
                    break;
            }
        };
    }

    /// <summary>意味情報に有限な平面座標を持つ全対象が揃っているかを検査します。</summary>
    /// <param name="s">記録した座標と対象数。</param>
    /// <returns>対象数と座標に欠落や矛盾がなければ真。</returns>
    private static bool HasCoordinates(TrackerPacketSnapshotSemanticSummary? s) =>
        s is { Balls: not null, Robots: not null } && s.Balls.Count == s.BallCount && s.Robots.Count == s.RobotCount &&
        s.Balls.All(b => b is not null && double.IsFinite(b.XMm) && double.IsFinite(b.YMm)) &&
        s.Robots.All(r => r is not null && double.IsFinite(r.XMm) && double.IsFinite(r.YMm));

    /// <summary>旧録画の追跡フレームに記録された元観測の設定有無を復元します。</summary>
    /// <param name="frame">読み込んだ追跡フレーム。</param>
    /// <param name="saved">設定有無を含む記録値。</param>
    private static void RestoreFramePresence(TrackerFrame frame, JsonElement saved) =>
        RestoreArray(frame.SourceDetections, saved.GetProperty("sourceDetections"), (source, detection) =>
        {
            // 元観測の復元では、必須項目の欠落を許可しない。
            static void RestoreDetection(IMessage value, JsonElement data) =>
                RestorePresence(value, data, allowMissingRequired: false);
            RestoreArray(source.Balls, detection.GetProperty("balls"), RestoreDetection);
            RestoreArray(source.RobotsYellow, detection.GetProperty("robotsYellow"), RestoreDetection);
            RestoreArray(source.RobotsBlue, detection.GetProperty("robotsBlue"), RestoreDetection);
        });

    /// <summary>観測一覧の要素数を照合し、各要素に記録された設定有無を復元します。</summary>
    /// <typeparam name="T">観測一覧の要素型。</typeparam>
    /// <param name="values">読み込んだ一覧。</param>
    /// <param name="saved">記録した一覧。</param>
    /// <param name="restore">対応する要素を復元する処理。</param>
    private static void RestoreArray<T>(IReadOnlyList<T> values, JsonElement saved, Action<T, JsonElement> restore) where T : class
    {
        if (values is null || saved.ValueKind != JsonValueKind.Array || values.Count != saved.GetArrayLength())
            throw new InvalidDataException("録画の追跡フレームに不正な検出一覧があります。");
        for (int i = 0; i < values.Count; i++)
        {
            var value = values[i] ?? throw new InvalidDataException("録画の追跡フレームに空の検出があります。");
            restore(value, saved[i]);
        }
    }

    /// <summary>protobuf の値と HasX の組から、未設定と明示的な0を区別して復元します。</summary>
    /// <param name="message">復元するprotobufメッセージ。</param>
    /// <param name="saved">録画時の値と設定有無。</param>
    /// <param name="allowMissingRequired">必須項目が未設定の記録を許容する場合は真。</param>
    private static void RestorePresence(IMessage message, JsonElement saved, bool allowMissingRequired)
    {
        foreach (var field in message.Descriptor.Fields.InDeclarationOrder())
        {
            if (field.HasPresence && saved.TryGetProperty("has" + field.PropertyName, out var present) && !present.GetBoolean())
            {
                if (!allowMissingRequired && field.IsRequired)
                    throw new InvalidDataException($"録画の元観測に必須項目 {field.JsonName} がありません。");
                field.Accessor.Clear(message);
                continue;
            }
            if (field.FieldType != FieldType.Message || !saved.TryGetProperty(field.JsonName, out var child)) continue;
            var value = field.Accessor.GetValue(message);
            if (value is IMessage nested) RestorePresence(nested, child, allowMissingRequired);
            else if (value is IList items)
                for (int i = 0; i < items.Count; i++) RestorePresence((IMessage)items[i]!, child[i], allowMissingRequired);
        }
    }
}
