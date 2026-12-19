using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Tracker.DebugHost.Capture;
using Tracker.DebugHost.Tracking;
using Tracker.DebugHost.Vision;

namespace Tracker.Tests;

public sealed partial class TrackerBallOutputThresholdTests
{
    /// <summary>画面で有効にした観測ノイズは、同値を設定経路で渡した追跡と同じ配信を生みます。</summary>
    [Fact]
    public async Task MeasurementNoiseChangesThePublishedBallOnlyAfterApply()
    {
        var edited = new Fixture();
        var control = new Fixture();
        var configured = new Fixture();
        Assert.True(configured.Requests.RequestProfileSwitch("default", runtimeOverrides:
            new() { BallTracker = new() { MeasurementNoise = 30, ProcessNoise = 6, VisibilityHalfLifeSeconds = 1.25 } }));

        await using var services = CreateServices(edited.Requests);
        await using var view = new PanelRenderer(services);
        await view.Show(edited.Options, edited.Snapshots.GetSnapshot());
        await view.Click("ボールの追跡設定を読み込む");
        Assert.Equal("3", await view.Value("measurement-noise"));
        await view.Enter("30", "measurement-noise");
        await view.Click("取消");
        Assert.Equal(0, edited.Snapshots.GetSnapshot().ProfileGeneration);
        Assert.Equal(3, edited.Requests.ReadBallVisibility()!.MeasurementNoise);
        await view.Click("ボールの追跡設定を読み込む");
        await view.Enter("30", "measurement-noise");
        await view.Click("適用");
        Assert.Equal(30, edited.Requests.ReadBallVisibility()!.MeasurementNoise);
        Assert.Equal(6, edited.Requests.ReadBallVisibility()!.ProcessNoise);
        Assert.Equal(3, edited.Options.Profiles["default"].BallTracker.MeasurementNoise);

        for (int i = 0; i < 5; i++)
        {
            var t = 10d + .1 * i;
            var raw = new SSL_DetectionFrame { FrameNumber = (uint)i + 1, CameraId = 0, TCapture = t, TSent = t };
            raw.Balls.Add(new SSL_DetectionBall { Confidence = .8f, X = i == 4 ? 60 : 0 });
            var packet = new SSL_WrapperPacket { Detection = raw };
            foreach (var target in new[] { edited, control, configured })
                target.Coordinator.ProcessPacket(packet, DateTimeOffset.UnixEpoch.AddSeconds(t));
            var published = Assert.Single(edited.Publisher.Packets.Last().TrackedFrame.Balls);
            var baseline = Assert.Single(control.Publisher.Packets.Last().TrackedFrame.Balls);
            Assert.Equal(Assert.Single(configured.Publisher.Packets.Last().TrackedFrame.Balls), published);
            if (i < 4)
                Assert.Equal(baseline, published);
            else
            {
                Assert.InRange(published.Pos.X, float.Epsilon, MathF.BitDecrement(baseline.Pos.X));
                Assert.InRange(published.Vel.X, float.Epsilon, MathF.BitDecrement(baseline.Vel.X));
                Assert.Equal(baseline.Visibility, published.Visibility);
            }
        }
        var last = edited.Snapshots.GetSnapshot().LatestFrame;
        await view.Click("適用");
        Assert.Same(last, edited.Snapshots.GetSnapshot().LatestFrame);
        Assert.Equal(1, edited.Snapshots.GetSnapshot().ProfileGeneration);
    }

    /// <summary>不正入力、低信頼度での二乗、二軸の合成で桁あふれする値は同時編集した項目ごと拒否します。</summary>
    /// <param name="noise">利用者が指定した観測ノイズです。</param>
    [Theory]
    [InlineData(0d)]
    [InlineData(-1d)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(1e200)]
    [InlineData(1.2e150)] // .001 の信頼度、100 倍では分散は有限でも二軸分の和は無限大。
    public void InvalidMeasurementNoiseCannotChangeAnySetting(double noise)
    {
        var fixture = new Fixture();
        var current = fixture.Requests.ReadBallVisibility()!;
        var frame = fixture.Sample();
        Assert.False(fixture.Requests.RequestScreenBallVisibility(current, new(.75, .2, 8, noise)));
        Assert.Equal(current, fixture.Requests.ReadBallVisibility());
        Assert.Same(frame, fixture.Snapshots.GetSnapshot().LatestFrame);
    }

    /// <summary>十分大きくても分散を有限に保てる観測ノイズなら、低信頼度の実入力を処理して球を配信できます。</summary>
    [Fact]
    public void LargeSafeMeasurementNoiseStillProducesFiniteLowConfidenceOutput()
    {
        var fixture = new Fixture(floor: 0);
        Assert.True(fixture.Requests.RequestScreenBallVisibility(fixture.Requests.ReadBallVisibility()!, new(MeasurementNoise: 1e149)));
        var ball = Assert.Single(fixture.Sample(.0001f).Balls);
        Assert.InRange(ball.XMm, 19.99999, 20.00001);
        var next = Assert.Single(fixture.Sample(.0001f).Balls);
        Assert.True(double.IsFinite(next.VXMmPerS));
        Assert.InRange(Assert.Single(fixture.Publisher.Packets.Last().TrackedFrame.Balls).Pos.X, .01999f, .02001f);
    }

    /// <summary>次の録画には適用済みの観測ノイズを保存し、録画中に拒否した変更は再生に混入させません。</summary>
    [Fact]
    public void RecordingPreservesAppliedObservationNoiseForPortableReplay()
    {
        var directory = Directory.CreateTempSubdirectory("duck-observation-noise-");
        try
        {
            DebugCaptureRecorder? active = null;
            var admission = new VisionPacketCaptureRuntimeControl(false, changeCapture: enabled => active!.SetRecording(enabled));
            var fixture = new Fixture(capture: admission);
            var vision = Options.Create(new VisionReceiverOptions { PacketCapture = new() { DirectoryPath = directory.FullName } });
            using var recorder = new DebugCaptureRecorder(Options.Create(fixture.Options), vision, fixture.Coordinator,
                fixture.Publisher.Configuration, new ConfigurationBuilder().Build());
            active = recorder;
            Assert.True(fixture.Requests.RequestScreenBallVisibility(fixture.Requests.ReadBallVisibility()!, new(MeasurementNoise: 30)));
            Assert.True(admission.SetEnabled(true));
            Assert.False(fixture.Requests.RequestScreenBallVisibility(fixture.Requests.ReadBallVisibility()!, new(MeasurementNoise: 9)));
            recorder.CaptureSample(() => VisionLiveDisplayRenderSnapshot.Empty with { SampledAt = DateTimeOffset.UtcNow });
            Assert.True(admission.SetEnabled(false));
            Assert.True(fixture.Requests.RequestScreenBallVisibility(fixture.Requests.ReadBallVisibility()!, new(MeasurementNoise: 9)));

            var path = Assert.Single(directory.GetFiles("*.mcap")).FullName;
            var read = new TrackerDiagnosticsLogReader(vision, new TrackerDiagnosticsOptions()).ReadFile(path);
            Assert.Null(read.Error);
            var settings = read.Capture!.Settings;
            Assert.Equal(30, settings.GetProperty("runtimeOverrides").GetProperty("ballTracker").GetProperty("measurementNoise").GetDouble());
            Assert.Equal(30, settings.GetProperty("effective").GetProperty("ballMeasurementNoise").GetDouble());
            Assert.Equal(3, settings.GetProperty("profiles").GetProperty("default").GetProperty("ballTracker").GetProperty("measurementNoise").GetDouble());
            Assert.Single(read.Capture.Samples);
        }
        finally { directory.Delete(recursive: true); }
    }

    /// <summary>表示だけの旧設定を理由に別項目の変更を妨げず、危険な観測ノイズの再入力だけを拒否します。</summary>
    [Fact]
    public async Task UntouchedLegacyMeasurementNoiseIsNotRevalidated()
    {
        var fixture = new Fixture();
        Assert.True(fixture.Requests.RequestProfileSwitch("default", runtimeOverrides: new() { BallTracker = new() { MeasurementNoise = 1e200 } }));
        await using var services = CreateServices(fixture.Requests);
        await using var view = new PanelRenderer(services);
        await view.Show(fixture.Options, fixture.Snapshots.GetSnapshot());
        await view.Click("ボールの追跡設定を読み込む");
        await view.Enter("0.7");
        await view.Click("適用");
        var applied = fixture.Requests.ReadBallVisibility()!;
        Assert.Equal(.7, applied.OutputFloor);
        Assert.Equal(1e200, applied.MeasurementNoise);
        await view.Enter("0.8");
        await view.Enter("1E+200", "measurement-noise");
        await view.Click("適用");
        Assert.Equal(applied, fixture.Requests.ReadBallVisibility());
        Assert.Contains("観測分散", await view.Text());
    }

    /// <summary>世代が変わった場合は下書きのうち実効値を変更した項目だけを引き継ぎ、移行先の倍率で再検査します。</summary>
    /// <param name="input">観測ノイズの下書きです。</param>
    /// <param name="expected">切り替え先の実効値です。</param>
    /// <param name="accepted">下書きを取り込める場合は真です。</param>
    [Theory]
    [InlineData(".0001", 1d, true)]
    [InlineData("17", 17d, true)]
    [InlineData("", 1d, false)]
    [InlineData("1e146", 1d, false)]
    public async Task RebaseValidatesMeasurementDraftAgainstDestination(string input, double expected, bool accepted)
    {
        var fixture = new Fixture();
        fixture.Options.Profiles["high-scale"] = new()
        {
            Engine = new() { MeasurementNoiseVarianceScale = 1e12 },
            BallTracker = new() { OutputVisibilityThreshold = .6 },
        };
        Assert.True(fixture.Requests.RequestScreenBallVisibility(fixture.Requests.ReadBallVisibility()!, new(MeasurementNoise: .0005)));
        Assert.Equal(.001, fixture.Requests.ReadBallVisibility()!.MeasurementNoise);
        await using var services = CreateServices(fixture.Requests);
        await using var view = new PanelRenderer(services);
        await view.Show(fixture.Options, fixture.Snapshots.GetSnapshot());
        await view.Click("ボールの追跡設定を読み込む");
        await view.Enter(".7");
        await view.Enter(input, "measurement-noise");
        Assert.True(fixture.Requests.RequestProfileSwitch("high-scale", runtimeOverrides: new()));
        var switched = fixture.Requests.ReadBallVisibility()!;
        await view.Refresh(fixture.Options, fixture.Snapshots.GetSnapshot());
        Assert.True(await view.IsApplyDisabled());
        await view.Click("現在の設定で編集を続ける");
        await view.Click("適用");

        var current = fixture.Requests.ReadBallVisibility()!;
        Assert.Equal(expected, current.MeasurementNoise);
        Assert.Equal(accepted ? .7 : .6, current.OutputFloor);
        Assert.Equal(switched.ProfileGeneration + (accepted ? 1 : 0), current.ProfileGeneration);
        if (expected == 1)
            Assert.Null(fixture.Coordinator.CapturePublishedProfileConfiguration()!.Value.Overrides!.BallTracker.MeasurementNoise);
        if (!accepted)
            Assert.Equal(input, await view.Value("measurement-noise"));
    }
}
