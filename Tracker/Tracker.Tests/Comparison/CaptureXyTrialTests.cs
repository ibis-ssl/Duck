#if DUCK_CAPTURE_XY_TRIAL
using Tracker.Core;
using Tracker.Tests.Contracts;

namespace Tracker.Tests.Comparison;

/// <summary>比較ビルドの出力だけが独立推定器の位置と並進速度に変わることを確認する。</summary>
public sealed class CaptureXyTrialTests
{
    /// <summary>同一入力で向き、ボール、接触を保ち、欠測後の復帰でも観測間隔から推定を再開する。</summary>
    [Fact]
    public void Output_UsesSameObservationsWithoutFeedingBackTheMissingFrame()
    {
        var settings = new TrackerContractFixture().CreateSettings(reorderWindowNs: 0, mergeWindowNs: 0);
        var baseline = new TrackerEngine { UseCaptureXyTrial = false };
        var candidate = new TrackerEngine { UseCaptureXyTrial = true };
        var expected = new CaptureTimeXyEstimator(0, 0, 0);

        for (var i = 0; i < 5; i++)
        {
            var t = i * 16_000_000L;
            var x = i * 16;
            var packet = TrackerContractTestData.CreateDetectionPacket(
                frameNumber: (uint)i,
                captureTimeSeconds: 1 + i * 0.016,
                balls: [TrackerContractTestData.CreateBall(500, 500)],
                robotsBlue: i == 2 ? [] : [TrackerContractTestData.CreateRobot(8, x, -x, i * 0.04f)]);
            if (i is not (0 or 2))
            {
                expected.Observe(t, x, -x);
            }

            var controlFrame = Assert.Single(baseline.Update(packet, settings).CommittedFrames);
            var trialFrame = Assert.Single(candidate.Update(packet, settings).CommittedFrames);
            var control = Assert.Single(controlFrame.Robots);
            var trial = Assert.Single(trialFrame.Robots);
            var reference = expected.Predict(t);
            Assert.Equal(reference.XMm, trial.XMm, 5);
            Assert.Equal(reference.YMm, trial.YMm, 5);
            Assert.Equal(reference.VXMmPerS, trial.VXMmPerS, 5);
            Assert.Equal(reference.VYMmPerS, trial.VYMmPerS, 5);
            Assert.Equal(control.OrientationRad, trial.OrientationRad);
            Assert.Equal(control.AngularVelocityRadPerS, trial.AngularVelocityRadPerS);
            Assert.Equal(control.HasBallContact, trial.HasBallContact);
            Assert.Equal(Assert.Single(controlFrame.Balls).XMm, Assert.Single(trialFrame.Balls).XMm);
            if (i == 1)
            {
                Assert.NotEqual(control.XMm, trial.XMm);
                Assert.NotEqual(control.VXMmPerS, trial.VXMmPerS);
            }
        }
    }
}
#endif
