namespace Tracker.Tests;

public sealed partial class TrackerBallOutputThresholdTests
{
    /// <summary>予測ノイズの下書きだけでは追跡を変えず、実際に適用した後の配信で観測位置への応答が変わります。</summary>
    [Fact]
    public async Task ProcessNoiseDraftOnlyChangesPredictedAndPublishedPositionAfterApply()
    {
        var changed = new Fixture();
        var baseline = new Fixture();
        await using var services = CreateServices(changed.Requests);
        await using var view = new PanelRenderer(services);
        await view.Show(changed.Options, changed.Snapshots.GetSnapshot());
        await view.Click("ボールの追跡設定を読み込む");
        var frame = changed.Sample();
        await view.Enter("50", "process-noise");
        Assert.Same(frame, changed.Snapshots.GetSnapshot().LatestFrame);
        await view.Click("取消");
        Assert.Equal(6, changed.Requests.ReadBallVisibility()!.ProcessNoise);
        Assert.Same(frame, changed.Snapshots.GetSnapshot().LatestFrame);

        await view.Click("ボールの追跡設定を読み込む");
        await view.Enter("50", "process-noise");
        await view.Click("適用");
        var applied = changed.Requests.ReadBallVisibility()!;
        Assert.Equal(50, applied.ProcessNoise);
        Assert.Equal(1, applied.ProfileGeneration);
        Assert.Null(changed.Snapshots.GetSnapshot().LatestFrame);
        Assert.Equal(3, changed.Coordinator.CaptureAppliedConfiguration().Item2.EngineSettings.BallTracker.MeasurementNoise);
        Assert.Equal(.25, applied.OutputFloor);
        Assert.Equal(1.25, applied.HalfLifeSeconds);

        foreach (var i in Enumerable.Range(0, 5))
        {
            var t = 10d + .1 * i;
            var detection = new SSL_DetectionFrame { FrameNumber = (uint)i + 1, CameraId = 0, TCapture = t, TSent = t };
            detection.Balls.Add(new SSL_DetectionBall { Confidence = .8f, X = i == 4 ? 60 : 0, Y = 0, Z = 0 });
            var input = new SSL_WrapperPacket { Detection = detection };
            var a = Assert.Single(Assert.Single(baseline.Coordinator.ProcessPacket(input, DateTimeOffset.UnixEpoch.AddSeconds(t)).CommittedFrames).Balls);
            var b = Assert.Single(Assert.Single(changed.Coordinator.ProcessPacket(input, DateTimeOffset.UnixEpoch.AddSeconds(t)).CommittedFrames).Balls);
            var controlPacket = Assert.Single(baseline.Publisher.Packets.Last().TrackedFrame.Balls);
            var changedPacket = Assert.Single(changed.Publisher.Packets.Last().TrackedFrame.Balls);
            Assert.Equal((float)(b.XMm / 1_000d), changedPacket.Pos.X);
            Assert.Equal((float)(b.VXMmPerS / 1_000d), changedPacket.Vel.X);
            Assert.Equal(a.Visibility, b.Visibility);
            if (i == 4)
            {
                Assert.InRange(b.XMm, Math.BitIncrement(a.XMm), 60);
                Assert.True(changedPacket.Pos.X > controlPacket.Pos.X);
            }
            else
                Assert.Equal(a.XMm, b.XMm);
        }
        var latest = changed.Snapshots.GetSnapshot().LatestFrame;
        await view.Click("適用");
        Assert.Same(latest, changed.Snapshots.GetSnapshot().LatestFrame);
        Assert.Equal(1, changed.Requests.ReadBallVisibility()!.ProfileGeneration);
    }

    /// <summary>予測分散を計算できない入力は、同時に編集した出力下限と半減期を含め一切適用しません。</summary>
    /// <param name="noise">不適合な予測ノイズです。</param>
    [Theory]
    [InlineData(0d)]
    [InlineData(-1d)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.MaxValue)]
    [InlineData(1e300)]
    public void InvalidOrOverflowingProcessNoiseRejectsTheWholeRequest(double noise)
    {
        var fixture = new Fixture();
        var current = fixture.Requests.ReadBallVisibility()!;
        var frame = fixture.Sample();
        Assert.False(fixture.Requests.RequestScreenBallVisibility(current, new(.75, .2, noise)));
        Assert.Same(frame, fixture.Snapshots.GetSnapshot().LatestFrame);
        Assert.Equal(current, fixture.Requests.ReadBallVisibility());
    }

    /// <summary>有効な大きいノイズを固定上限では拒否せず、下限への正規化と同値再適用も確かめます。</summary>
    [Fact]
    public void ProcessNoiseRespectsTheTrackerFloorAndHasNoOperationalCeiling()
    {
        var fixture = new Fixture();
        var current = fixture.Requests.ReadBallVisibility()!;
        Assert.True(fixture.Requests.RequestScreenBallVisibility(current, new(ProcessNoise: 1e250)));
        Assert.Equal(1e250, fixture.Requests.ReadBallVisibility()!.ProcessNoise);
        Assert.True(fixture.Requests.RequestScreenBallVisibility(fixture.Requests.ReadBallVisibility()!, new(ProcessNoise: .0001)));
        var normalized = fixture.Requests.ReadBallVisibility()!;
        Assert.Equal(.001, normalized.ProcessNoise);
        var frame = fixture.Sample();
        Assert.True(fixture.Requests.RequestScreenBallVisibility(normalized, new(ProcessNoise: .001)));
        Assert.Same(frame, fixture.Snapshots.GetSnapshot().LatestFrame);
        Assert.Equal(normalized, fixture.Requests.ReadBallVisibility());
    }

    /// <summary>別設定に移るときに保持するのは実際に編集した項目だけです。不正値は訂正まで適用しません。</summary>
    /// <param name="input">旧設定の実効値と同じ、変更あり、または不正な下書きです。</param>
    /// <param name="expected">切り替え先の適用結果です。</param>
    /// <param name="valid">下書き全体を適用できるかどうかです。</param>
    [Theory]
    [InlineData("0.0001", 7d, true)]
    [InlineData("42", 42d, true)]
    [InlineData("", 7d, false)]
    [InlineData("3E+265", 7d, false)]
    public async Task RebaseSeparatesEditedAndUnchangedProcessNoise(string input, double expected, bool valid)
    {
        var fixture = new Fixture();
        Assert.True(fixture.Requests.RequestScreenBallVisibility(fixture.Requests.ReadBallVisibility()!, new(ProcessNoise: .001)));
        await using var services = CreateServices(fixture.Requests);
        await using var view = new PanelRenderer(services);
        await view.Show(fixture.Options, fixture.Snapshots.GetSnapshot());
        await view.Click("ボールの追跡設定を読み込む");
        await view.Enter("0.8");
        await view.Enter(input, "process-noise");
        Assert.True(fixture.Requests.RequestProfileSwitch("fast", runtimeOverrides: new() { BallTracker = new() { ProcessNoise = 7 } }));
        await view.Refresh(fixture.Options, fixture.Snapshots.GetSnapshot());
        Assert.True(await view.IsApplyDisabled());
        await view.Click("現在の設定で編集を続ける");
        await view.Click("適用");
        var latest = fixture.Requests.ReadBallVisibility()!;
        Assert.Equal(expected, latest.ProcessNoise);
        Assert.Equal(valid ? .8 : .6, latest.OutputFloor);
        Assert.Equal(valid ? 3 : 2, latest.ProfileGeneration);
        if (!valid)
        {
            Assert.Equal(input, await view.Value("process-noise"));
            Assert.Contains("予測分散", await view.Text());
        }
    }

    /// <summary>旧経路の適用済みノイズは、未入力なら別設定への下書きに持ち込みません。</summary>
    [Fact]
    public async Task RebaseWithUntouchedLegacyProcessNoiseKeepsOnlyTheFloorDraft()
    {
        var fixture = new Fixture();
        Assert.True(fixture.Requests.RequestProfileSwitch("default", runtimeOverrides: new() { BallTracker = new() { ProcessNoise = 3e265 } }));
        await using var services = CreateServices(fixture.Requests);
        await using var view = new PanelRenderer(services);
        await view.Show(fixture.Options, fixture.Snapshots.GetSnapshot());
        await view.Click("ボールの追跡設定を読み込む");
        Assert.Equal("3E+265", await view.Value("process-noise"));
        await view.Enter("0.8");

        Assert.True(fixture.Requests.RequestProfileSwitch("fast", runtimeOverrides: new() { BallTracker = new() { ProcessNoise = 7 } }));
        var switched = fixture.Requests.ReadBallVisibility()!;
        await view.Refresh(fixture.Options, fixture.Snapshots.GetSnapshot());
        Assert.True(await view.IsApplyDisabled());
        await view.Click("現在の設定で編集を続ける");
        await view.Click("適用");

        var applied = fixture.Requests.ReadBallVisibility()!;
        Assert.Equal(.8, applied.OutputFloor);
        Assert.Equal(7, applied.ProcessNoise);
        Assert.Equal(switched.ProfileGeneration + 1, applied.ProfileGeneration);
        Assert.Equal("7", await view.Value("process-noise"));
    }

    /// <summary>同じ旧ノイズでも表示だけなら下限を編集でき、利用者が入力した値は厳密に検証します。</summary>
    /// <param name="explicitInput">旧ノイズを読み込むだけでなく、入力として送るかどうかです。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacyProcessNoiseIsValidatedOnlyIfTheOperatorTypesIt(bool explicitInput)
    {
        var fixture = new Fixture();
        Assert.True(fixture.Requests.RequestProfileSwitch("default", runtimeOverrides: new() { BallTracker = new() { ProcessNoise = 3e265 } }));
        var original = fixture.Requests.ReadBallVisibility()!;
        var frame = fixture.Sample();
        await using var services = CreateServices(fixture.Requests);
        await using var view = new PanelRenderer(services);
        await view.Show(fixture.Options, fixture.Snapshots.GetSnapshot());
        await view.Click("ボールの追跡設定を読み込む");

        await view.Click("適用");
        Assert.Equal(original, fixture.Requests.ReadBallVisibility());
        Assert.Same(frame, fixture.Snapshots.GetSnapshot().LatestFrame);

        await view.Enter("0.8");
        if (explicitInput)
            await view.Enter("3E+265", "process-noise");
        await view.Click("適用");

        var applied = fixture.Requests.ReadBallVisibility()!;
        Assert.Equal(original.ProcessNoise, applied.ProcessNoise);
        if (explicitInput)
        {
            Assert.Equal(original, applied);
            Assert.Same(frame, fixture.Snapshots.GetSnapshot().LatestFrame);
            Assert.Contains("予測分散", await view.Text());
        }
        else
        {
            Assert.Equal(.8, applied.OutputFloor);
            Assert.Equal(original.ProfileGeneration + 1, applied.ProfileGeneration);
            Assert.DoesNotContain("いずれも適用していません", await view.Text());
        }
    }

    /// <summary>未設定なら本体の既定値を表示し、ほかの値を変更してもノイズの一時上書きは作りません。</summary>
    [Fact]
    public void AnUneditedDefaultProcessNoiseRemainsUnsetWhenAnotherFieldChanges()
    {
        var fixture = new Fixture();
        Assert.True(fixture.Requests.RequestProfileSwitch("fast", runtimeOverrides: new()));
        var current = fixture.Requests.ReadBallVisibility()!;
        Assert.Equal(50, current.ProcessNoise);
        Assert.True(fixture.Requests.RequestScreenBallVisibility(current, new(.7, ProcessNoise: 50)));
        var applied = fixture.Coordinator.CapturePublishedProfileConfiguration()!.Value;
        Assert.Null(applied.Overrides!.BallTracker.ProcessNoise);
        Assert.Equal(50, fixture.Requests.ReadBallVisibility()!.ProcessNoise);
    }
}
