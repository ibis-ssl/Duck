using System.Text.Json;
using Duck.Testing.RefereeDriver;
using Google.Protobuf;
using RefCommand = Referee.Types.Command;

namespace Duck.Testing.AppHost;

/// <summary>試合終了後、同じ録画区間からボールの中央観測と審判の再開を別々に抽出します。</summary>
internal sealed class WindowsGoalCenterRecording(string episode, RefereeCommandSnapshot stop, DateTimeOffset[] sends)
{
    private readonly DateTimeOffset sentAt = sends[0];
    private readonly Dictionary<uint, (double CaptureTime, bool AfterSend)> captureTimes = [];
    private ulong? latestPacket = stop.PacketTimestamp;
    private object? center;
    private DateTimeOffset? prepare;
    private DateTimeOffset? start;
    private DateTimeOffset? differentCommandAt;
    private long? timeLeftAtStart;
    private DateTimeOffset? clockAdvanced;

    private object Summary => new
    {
        episode, sentAtUtc = sentAt, sendTimesUtc = sends, blueScore = stop.BlueScore, yellowScore = stop.YellowScore,
        centerObserved = center, prepareKickoffAtUtc = prepare, normalStartAtUtc = start, clockAdvancedAtUtc = clockAdvanced,
    };

    /// <summary>録画本体の行順を保ち、中央戻しの判定だけを受信時刻順に実行します。</summary>
    internal sealed class Timeline(WindowsGoalCenterRecording[] goals)
    {
        private readonly List<VisionSample> vision = [];
        private readonly List<RefereeSample> referee = [];

        /// <summary>中央戻しと再開を確認するための元パケットを、試合用の受信行から取り込みます。</summary>
        /// <param name="kind">受信行の種別。Vision または審判。</param>
        /// <param name="received">このパケットが届いた UTC 時刻。</param>
        /// <param name="row">元パケットを含む JSON の受信行。</param>
        internal void Record(string kind, DateTimeOffset received, JsonElement row)
        {
            if (!row.TryGetProperty("payloadBase64", out var raw) || raw.ValueKind != JsonValueKind.String ||
                !raw.TryGetBytesFromBase64(out var bytes))
                return;
            try
            {
                if (kind == "vision")
                {
                    var frame = SSL_WrapperPacket.Parser.ParseFrom(bytes).Detection;
                    if (frame is not { HasCameraId: true, HasTCapture: true, HasFrameNumber: true } || !double.IsFinite(frame.TCapture))
                        return;
                    var ball = frame.Balls is [{ HasX: true, HasY: true } onlyBall] ? onlyBall : null;
                    vision.Add(new(received, frame.CameraId, frame.TCapture, frame.FrameNumber, ball?.X, ball?.Y));
                }
                else
                {
                    var packet = Referee.Parser.ParseFrom(bytes);
                    referee.Add(new(received, packet.PacketTimestamp, packet.SourceIdentifier, packet.Stage,
                        packet.Command, packet.CommandTimestamp, packet.NextCommand,
                        packet.HasCommandCounter ? packet.CommandCounter : null,
                        packet.Blue?.Name, packet.Blue is { HasScore: true } blue ? blue.Score : null,
                        packet.Yellow?.Name, packet.Yellow is { HasScore: true } yellow ? yellow.Score : null,
                        packet.HasStageTimeLeft ? packet.StageTimeLeft : null));
                }
            }
            catch (InvalidProtocolBufferException)
            {
                // 補足観測を得られなくても元の録画はそのまま残す。
            }
        }

        /// <summary>受信時刻順に観測を読み、同じ得点後の中央・再開・時計の進みを独立に判定します。</summary>
        /// <returns>中央戻しの一連の送信ごとにまとめた観測。確認できなかった時刻は設定しません。</returns>
        internal object[] Summarize()
        {
            referee.Sort(static (a, b) => (a.Received, a.PacketTimestamp).CompareTo((b.Received, b.PacketTimestamp)));
            vision.Sort(static (a, b) => (a.Received, a.CameraId, a.CaptureTime, a.FrameNumber)
                .CompareTo((b.Received, b.CameraId, b.CaptureTime, b.FrameNumber)));
            return goals.Select(goal => goal.Summarize(referee, vision)).ToArray();
        }
    }

    private readonly record struct VisionSample(DateTimeOffset Received, uint CameraId, double CaptureTime,
        uint FrameNumber, float? X, float? Y);

    private readonly record struct RefereeSample(DateTimeOffset Received, ulong PacketTimestamp, string SourceIdentifier,
        Referee.Types.Stage Stage, RefCommand Command, ulong CommandTimestamp, RefCommand NextCommand,
        uint? CommandCounter, string? BlueTeam, uint? BlueScore, string? YellowTeam, uint? YellowScore, long? TimeLeft);

    private object Summarize(List<RefereeSample> referee, List<VisionSample> vision)
    {
        foreach (var packet in referee)
        {
            // 送信完了を待つ間にも審判は進む。送信判断に使った STOP からたどる。
            if (!ObserveReferee(packet)) break;
        }
        var until = start ?? differentCommandAt;
        foreach (var frame in vision)
        {
            if (until is { } boundary && frame.Received >= boundary) break;
            // 撮影時刻はシミュレーターの時計。UTCに換算せず、同じカメラで送信前に受けた最新撮影も基準にする。
            if (captureTimes.TryGetValue(frame.CameraId, out var previous) && frame.CaptureTime <= previous.CaptureTime)
                continue;
            var afterSend = frame.Received > sentAt;
            captureTimes[frame.CameraId] = (frame.CaptureTime, afterSend);
            if (afterSend && previous.AfterSend && frame.X is { } x && frame.Y is { } y && x * x + y * y <= 150 * 150)
            {
                center = new { receivedAtUtc = frame.Received, cameraId = frame.CameraId, frameNumber = frame.FrameNumber, xMm = x, yMm = y };
                break;
            }
        }
        return Summary;
    }

    private bool ObserveReferee(RefereeSample packet)
    {
        if (packet.SourceIdentifier != stop.SourceIdentifier || !(packet.PacketTimestamp > latestPacket) ||
            packet.CommandCounter < stop.CommandCounter || packet.CommandTimestamp < stop.CommandTimestamp)
            return true;
        latestPacket = packet.PacketTimestamp;
        if (packet.Stage == stop.Stage && packet.BlueTeam == stop.BlueTeamName && packet.YellowTeam == stop.YellowTeamName &&
            packet.BlueScore == stop.BlueScore && packet.YellowScore == stop.YellowScore && packet.CommandCounter is { } counter)
        {
            switch ((long)counter - stop.CommandCounter)
            {
                case 0 when !prepare.HasValue && packet.Command == RefCommand.Stop &&
                    packet.CommandTimestamp == stop.CommandTimestamp && packet.NextCommand == stop.NextCommand:
                    return true;
                case 1 when !start.HasValue && packet.Command == stop.NextCommand:
                    prepare ??= packet.Received;
                    return true;
                case 2 when prepare.HasValue && packet.Command == RefCommand.NormalStart:
                    start ??= packet.Received;
                    if (packet.TimeLeft is not { } timeLeft) return true;
                    timeLeftAtStart ??= timeLeft;
                    if (timeLeft >= timeLeftAtStart) return true;
                    clockAdvanced = packet.Received;
                    return false;
            }
        }
        // 正式配置など別の指令に移ったら、その先の再開を中央戻しに紐づけない。
        differentCommandAt = packet.Received;
        return false;
    }
}
