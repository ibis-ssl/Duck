using System.Text.Json;
using Duck.Testing.RefereeDriver;
using Google.Protobuf;
using RefCommand = Referee.Types.Command;

namespace Duck.Testing.AppHost;

/// <summary>試合終了後、同じ録画区間からボールの中央観測と審判の再開を別々に抽出します。</summary>
internal sealed class WindowsGoalCenterRecording(string episode, RefereeCommandSnapshot stop, DateTimeOffset sentAt)
{
    private readonly Dictionary<uint, double> captureTimes = [];
    private ulong? latestPacket = stop.PacketTimestamp;
    private bool finished;
    private object? center;
    private DateTimeOffset? prepare;
    private DateTimeOffset? start;
    private long? timeLeftAtStart;
    private DateTimeOffset? clockAdvanced;

    internal object Summary => new
    {
        episode, sentAtUtc = sentAt, blueScore = stop.BlueScore, yellowScore = stop.YellowScore,
        centerObserved = center, prepareKickoffAtUtc = prepare, normalStartAtUtc = start, clockAdvancedAtUtc = clockAdvanced,
    };

    internal void Observe(string kind, DateTimeOffset received, JsonElement row)
    {
        if (finished || received <= sentAt || kind == "vision" && (center is not null || start.HasValue) ||
            !row.TryGetProperty("payloadBase64", out var raw) || raw.ValueKind != JsonValueKind.String ||
            !raw.TryGetBytesFromBase64(out var bytes))
            return;
        try
        {
            if (kind == "vision")
                ObserveVision(SSL_WrapperPacket.Parser.ParseFrom(bytes).Detection, received);
            else
                ObserveReferee(Referee.Parser.ParseFrom(bytes), received);
        }
        catch (InvalidProtocolBufferException)
        {
            // 補足観測を得られなくても元の録画はそのまま残す。
        }
    }

    private void ObserveVision(SSL_DetectionFrame? frame, DateTimeOffset received)
    {
        if (frame is not { HasCameraId: true, HasTCapture: true, HasFrameNumber: true } || !double.IsFinite(frame.TCapture))
            return;
        // 撮影時刻はシミュレーターの時計。UTC に換算せず、送信後に受けた同じカメラ内での進みを確認する。
        if (captureTimes.TryAdd(frame.CameraId, frame.TCapture) || frame.TCapture <= captureTimes[frame.CameraId])
            return;
        captureTimes[frame.CameraId] = frame.TCapture;
        if (frame.Balls is [{ HasX: true, HasY: true } b] && b.X * b.X + b.Y * b.Y <= 150 * 150)
            center = new { receivedAtUtc = received, cameraId = frame.CameraId, frameNumber = frame.FrameNumber, xMm = b.X, yMm = b.Y };
    }

    private void ObserveReferee(Referee packet, DateTimeOffset received)
    {
        if (packet.SourceIdentifier != stop.SourceIdentifier || !(packet.PacketTimestamp > latestPacket))
            return;
        latestPacket = packet.PacketTimestamp;
        if (packet.Stage == stop.Stage && packet.Blue is { HasScore: true } blue && packet.Yellow is { HasScore: true } yellow &&
            blue.Name == stop.BlueTeamName && yellow.Name == stop.YellowTeamName &&
            blue.Score == stop.BlueScore && yellow.Score == stop.YellowScore && packet.HasCommandCounter)
        {
            switch ((long)packet.CommandCounter - stop.CommandCounter)
            {
                case 0 when !prepare.HasValue && packet.Command == RefCommand.Stop &&
                    packet.CommandTimestamp == stop.CommandTimestamp && packet.NextCommand == stop.NextCommand:
                    return;
                case 1 when !start.HasValue && packet.Command == stop.NextCommand:
                    prepare ??= received;
                    return;
                case 2 when prepare.HasValue && packet.Command == RefCommand.NormalStart:
                    start ??= received;
                    if (!packet.HasStageTimeLeft) return;
                    timeLeftAtStart ??= packet.StageTimeLeft;
                    if (packet.StageTimeLeft >= timeLeftAtStart) return;
                    clockAdvanced = received;
                    break;
            }
        }
        // 正式配置など別の指令に移ったら、その先の再開を中央戻しに紐づけない。
        finished = true;
    }
}
