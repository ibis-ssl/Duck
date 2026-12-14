using Tracker.Core;

namespace Tracker.Tests;

/// <summary>撮影時刻ごとに出力を照会した ER-Force の近接別番号判定を、本体の入口から確認する。</summary>
public sealed class ErForceNearbyIdTests
{
    private static readonly TrackerEngineSettings Enabled = new() { ErForceNearbyIdRejection = true };

    /// <summary>同じカメラ・別番号・135 mm 未満がそろう場合だけ除外する。相手色も対象にする。</summary>
    /// <param name="otherTeam">相手色か。</param>
    /// <param name="number">次の撮影の番号。</param>
    /// <param name="camera">次の撮影のカメラ。</param>
    /// <param name="x">前回の生位置からの距離（mm）。</param>
    /// <param name="accepted">本家で新たに出力されたか。</param>
    [Theory]
    [InlineData(false, 2, 0, 134.99f, false)]
    [InlineData(false, 2, 0, 135f, true)]
    [InlineData(false, 2, 0, 135.01f, true)]
    [InlineData(true, 2, 0, 0f, false)]
    [InlineData(true, 4, 0, 0f, true)]
    [InlineData(false, 2, 1, 0f, true)]
    public void GateUsesCameraAndNumber(bool otherTeam, int number, int camera, float x, bool accepted)
    {
        var engine = new TrackerEngine();
        Step(engine, 0, 0, Detection(4, 0));
        var next = Packet(16, camera);
        (otherTeam ? next.Detection.RobotsYellow : next.Detection.RobotsBlue).Add(Detection((uint)number, x));
        var frame = Assert.Single(engine.Update(next, Enabled).CommittedFrames);
        Assert.Equal(accepted ? 2 : 1, frame.Robots.Count);
    }

    /// <summary>一度だけ番号を読み違えた時、既定では両方を出力し、明示指定で誤番号だけを除く。録画用の入力は残す。</summary>
    [Fact]
    public void OptionRejectsFalseIdWithoutEditingInput()
    {
        var current = new TrackerEngine();
        var candidate = new TrackerEngine();
        var first = Packet(0, 0, Detection(4, 0));
        var next = Packet(16, 0, Detection(2, 1, 1));
        current.Update(first, new());
        candidate.Update(first, Enabled);
        var ordinary = Assert.Single(current.Update(next, new()).CommittedFrames);
        var filtered = Assert.Single(candidate.Update(next, Enabled).CommittedFrames);
        Assert.Equal(2, ordinary.Robots.Count);
        Assert.Equal(4u, Assert.Single(filtered.Robots).RobotId);
        Assert.Equal(2u, Assert.Single(Assert.Single(filtered.SourceDetections).RobotsBlue).RobotId);
        Assert.Equal(4u, Assert.Single(Step(candidate, 32, 0, Detection(4, 16)).Robots).RobotId);
    }

    /// <summary>今回の検出同士ではなく、前回照会した時点の生位置を使う。既存の番号でも除外時は消さずに予測を出す。</summary>
    /// <param name="camera">先に撮影するカメラ。</param>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void UsesPreviousQueryBeforeUpdatingAnyRobot(int camera)
    {
        var engine = new TrackerEngine();
        Step(engine, 0, camera, Detection(4, 0), Detection(2, 300));
        var frame = Step(engine, 10, camera, Detection(4, 200), Detection(2, 150));
        // 青 4 の検出は青 2 の旧位置から 100 mm。青 2 は青 4 の旧位置から 150 mm。
        Assert.Equal(0, frame.Robots.Single(r => r.RobotId == 4).XMm);
        Assert.Equal(168.17635, frame.Robots.Single(r => r.RobotId == 2).XMm, 4);
        Step(engine, 20, 1 - camera, Detection(4, 200), Detection(2, 150));
        var returned = Step(engine, 30, camera, Detection(4, 200), Detection(2, 150));
        Assert.Equal(151.17553, returned.Robots.Single(r => r.RobotId == 4).XMm, 4);
        Assert.Equal(130.50868, returned.Robots.Single(r => r.RobotId == 2).XMm, 4);
    }

    /// <summary>補正した位置ではなく前回返した生位置を用い、まだ出力していない今回分は参照しない。</summary>
    [Fact]
    public void CheckAllNumbersAgainstTheLastPublishedRawPosition()
    {
        var engine = new TrackerEngine();
        Step(engine, 0, 0, Detection(4, 0));
        // 2 は 4 の今回の位置に近いが、前回の位置からは離れている。
        var frame = Step(engine, 16, 0, Detection(4, 180), Detection(2, 180));
        Assert.Equal(2, frame.Robots.Count);

        var other = new TrackerEngine();
        Step(other, 0, 0, Detection(4, 0));
        var measured = Step(other, 16, 0, Detection(4, 180));
        Assert.Equal(170.00909, Assert.Single(measured.Robots).XMm, 4);
        // 310 は生位置 180 から 130 mm、補正後の位置から約 140 mm。
        Assert.Equal(4u, Assert.Single(Step(other, 32, 0, Detection(2, 310)).Robots).RobotId);
    }

    /// <summary>未出力の候補の観測は別番号を排除せず、5 回受けた別番号が現れる。</summary>
    [Fact]
    public void HiddenCandidateDoesNotRejectVisibleTrack()
    {
        var engine = new TrackerEngine();
        Step(engine, 0, 0);
        Assert.Empty(Step(engine, 601, 0, Detection(4, 0)).Robots);
        for (var i = 0; i < 4; i++)
        {
            Assert.Empty(Step(engine, 620 + i * 16, 0, Detection(2, 1, 1)).Robots);
        }
        Assert.Equal(2u, Assert.Single(Step(engine, 684, 0, Detection(2, 1, 1)).Robots).RobotId);
    }

    /// <summary>未成熟候補は 200 ms まで有効で、その後は近接判定からも外れる。</summary>
    /// <param name="elapsed">次の撮影までの時間（ms）。</param>
    /// <param name="expected">出力に残る番号。</param>
    [Theory]
    [InlineData(200, 4)]
    [InlineData(201, 2)]
    public void ExpireBeforeCheckingOtherIds(int elapsed, int expected)
    {
        var engine = new TrackerEngine();
        Step(engine, 0, 0, Detection(4, 0));
        Assert.Equal((uint)expected, Assert.Single(Step(engine, elapsed, 0, Detection(2, 0)).Robots).RobotId);
    }

    /// <summary>正しい二台が 190 mm 離れた平行な経路ですれ違う場合は、双方の番号を保持する。</summary>
    [Fact]
    public void CrossingInAdjacentLanesKeepsBothNumbers()
    {
        var engine = new TrackerEngine();
        for (var i = 0; i <= 20; i++)
        {
            var x = 32 * (i - 10);
            var frame = Step(engine, i * 16, 0, Detection(2, x, 95), Detection(4, -x, -95));
            Assert.Equal(2, frame.Robots.Count);
            Assert.True(frame.Robots.Single(r => r.RobotId == 2).YMm > 0);
            Assert.True(frame.Robots.Single(r => r.RobotId == 4).YMm < 0);
        }
    }

    /// <summary>正しい後続機を先行機の旧位置で除いてしまう反例を、既定の追跡と対照する。</summary>
    [Fact]
    public void FollowingAtThreeMetresPerSecondCanHideARealRobot()
    {
        var candidate = new TrackerEngine();
        var ordinary = new TrackerEngine();
        for (var i = 0; i <= 16; i++)
        {
            var x = 60 * i;
            var packet = Packet(i * 20, 0, Detection(2, x), Detection(4, x - 190));
            var on = Assert.Single(candidate.Update(packet, Enabled).CommittedFrames);
            var off = Assert.Single(ordinary.Update(packet, new()).CommittedFrames);
            Assert.InRange(Math.Abs(off.Robots.Single(r => r.RobotId == 4).XMm - (x - 190)), 0, 2.22);
            if (i <= 10)
            {
                Assert.Equal(-190, on.Robots.Single(r => r.RobotId == 4).XMm, 3);
            }
            else
            {
                Assert.DoesNotContain(on.Robots, r => r.RobotId == 4);
            }
        }
    }

    private static SSL_DetectionRobot Detection(uint number, float x, float y = 0) =>
        new() { RobotId = number, X = x, Y = y, Orientation = 0, Confidence = 1, PixelX = 1, PixelY = 1 };

    private static SSL_WrapperPacket Packet(int ms, int camera, params SSL_DetectionRobot[] detections)
    {
        var packet = new SSL_WrapperPacket
        {
            Detection = new SSL_DetectionFrame
            {
                CameraId = (uint)camera, FrameNumber = (uint)(1000 + ms),
                TCapture = 1 + ms / 1000d, TSent = 1 + ms / 1000d,
            },
        };
        packet.Detection.RobotsBlue.Add(detections);
        return packet;
    }

    private static TrackerFrame Step(TrackerEngine engine, int ms, int camera, params SSL_DetectionRobot[] detections) =>
        Assert.Single(engine.Update(Packet(ms, camera, detections), Enabled).CommittedFrames);
}
