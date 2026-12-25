using System.IO.Compression;
using System.Text.Json;
using Google.Protobuf;
using Tracker.Core;
using Tracker.CaptureReplay;
using Tracker.DebugHost.Tracking;
using Tracker.Tests.Contracts;

namespace Tracker.Tests;

/// <summary>
/// 何を確認しているか: Tracker.CaptureReplay の CLI parse と detail 出力の調査用 contract を検証する。
/// </summary>
public class CaptureReplayTests : IClassFixture<TrackerContractFixture>
{
    private readonly TrackerContractFixture fixture;

    /// <summary>旧メタデータの有無や形式が異なっても、従来方式の録画を現行方式で計算しない。</summary>
    /// <param name="metadata">録画の設定情報。</param>
    [Theory]
    [InlineData("""{"ResolvedTrackerOptions":{"EngineSettings":{"RobotTrackingMode":"Duck"}}}""")]
    [InlineData("""{"ResolvedTrackerOptions":{"EngineSettings":{"ProfileName":"sim"}}}""")]
    [InlineData("""{"TrackerOptions":{"Profiles":{"sim":{}}}}""")]
    [InlineData("""{"Tracker":{"RobotTrackingMode":"Duck","Profiles":{"sim":{}}}}""")]
    public void RejectsLegacyRobotTrackingMetadata(string metadata)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var capture = Path.Combine(directory.FullName, "packets.jsonl.gz");
            var settings = Path.Combine(directory.FullName, "recorded.json");
            WriteEmptyCapture(capture);
            File.WriteAllText(settings, metadata);
            using var output = new StringWriter();
            using var error = new StringWriter();
            Assert.Equal(2, CaptureReplayCommand.Run(["--capture", capture, "--settings", settings], output, error));
            Assert.Contains("再計算できません", error.ToString());
            Assert.Empty(output.ToString());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    public CaptureReplayTests(TrackerContractFixture fixture)
    {
        this.fixture = fixture;
    }

    /// <summary>生 Vision の製品 CLI は受信時刻の間隔を周期として再生し、RuntimeHost と同じ既定球モデルを使う。</summary>
    [Theory]
    [InlineData("sim", "0.35/0.71/0.57")]
    [InlineData("default", "0.26/0.69/0.43")]
    public void CliReplaysRawVisionThroughErForcePeriods(string profile, string model)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "packets.jsonl.gz");
            var start = DateTimeOffset.UnixEpoch.AddSeconds(10);
            WriteCapture(path, Enumerable.Range(0, 5).Select(index =>
                (start.AddMilliseconds(index * 10), TrackerContractTestData.CreateDetectionPacket(
                    frameNumber: (uint)index + 100,
                    cameraId: 0, balls: [new SSL_DetectionBall
                    { Confidence = 1, X = 100 + index, Y = 0, PixelX = 0, PixelY = 0 }],
                    captureTimeSeconds: 1 + index * .01, sentTimeSeconds: 1 + index * .01))).ToArray());
            using var output = new StringWriter();
            using var error = new StringWriter();
            Assert.Equal(0, CaptureReplayCommand.Run(["--capture", path, "--profile", profile,
                "--analyze-latency", "--detail-filter", "frame>=1"], output, error));
            Assert.Contains("mode=erforce-periodic intervalNs=10000000 ballModel=" + model, output.ToString());
            Assert.Contains("packets=5 detections=5 geometries=0 committedFrames=4", output.ToString());
            Assert.Contains("official=", output.ToString());
            Assert.Contains("sourceCommitLag=unavailable", output.ToString());
            Assert.Empty(error.ToString());
        }
        finally { directory.Delete(recursive: true); }
    }

    /// <summary>記録プロファイルと明示球モデルの優先順で、実効値と異なる係数による再計算を防ぐ。</summary>
    [Theory]
    [InlineData("""{"ResolvedTrackerOptions":{"EngineSettings":{"RobotTrackingMode":"ErForce","ProfileName":"default"}}}""", "0.26/0.69/0.43", "profile-default")]
    [InlineData("""{"ResolvedTrackerOptions":{"EngineSettings":{"RobotTrackingMode":"ErForce","ProfileName":"default"},"SelectedWorld":{"RollingDeceleration":0.33,"XyDamping":0.6,"ZDamping":0.7}}}""", "0.33/0.6/0.7", "recorded-effective")]
    [InlineData("""{"Tracker":{"Profiles":{"sim":{"ErForceBallModel":{"RollingDeceleration":0.33,"XyDamping":0.6,"ZDamping":0.7}}}}}""", "0.33/0.6/0.7", "profile-explicit")]
    public void CliUsesResolvedPeriodicBallModel(string metadata, string expected, string source)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var capture = Path.Combine(directory.FullName, "packets.jsonl.gz");
            WriteEmptyCapture(capture);
            var settings = Path.Combine(directory.FullName, "settings.json");
            File.WriteAllText(settings, metadata);
            using var output = new StringWriter();
            using var error = new StringWriter();
            Assert.Equal(0, CaptureReplayCommand.Run(["--capture", capture, "--settings", settings], output, error));
            Assert.Contains("ballModel=" + expected, output.ToString());
            Assert.Contains("ballModelSource=" + source, output.ToString());
            if (metadata.Contains("ProfileName"))
            {
                output.GetStringBuilder().Clear();
                Assert.Equal(2, CaptureReplayCommand.Run(["--capture", capture, "--settings", settings, "--profile", "sim"], output, error));
                Assert.Contains("記録済みの有効プロファイルは default", error.ToString());
                Assert.Empty(output.ToString());
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    /// <summary>不正係数・不足係数の再計算は中断コード2と移行診断を返す。</summary>
    [Theory]
    [InlineData("""{"RollingDeceleration":0.33,"XyDamping":1.1,"ZDamping":0.7}""")]
    [InlineData("""{"RollingDeceleration":0.33,"XyDamping":0.6}""")]
    public void CliRejectsInvalidPeriodicBallModel(string model)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var capture = Path.Combine(directory.FullName, "packets.jsonl.gz");
            WriteEmptyCapture(capture);
            var settings = Path.Combine(directory.FullName, "settings.json");
            File.WriteAllText(settings, "{\"Tracker\":{\"Profiles\":{\"sim\":{\"ErForceBallModel\":" + model + "}}}}");
            using var output = new StringWriter();
            using var error = new StringWriter();
            Assert.Equal(2, CaptureReplayCommand.Run(["--capture", capture, "--settings", settings], output, error));
            Assert.Contains("ErForceBallModel", error.ToString());
            Assert.Empty(output.ToString());
        }
        finally { directory.Delete(recursive: true); }
    }

    /// <summary>受信時計が逆行した入力を並べ替えず、明示的な終了コードと理由を返す。</summary>
    [Fact]
    public void CliRejectsRegressingReceiveClockWithoutAborting()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var capture = Path.Combine(directory.FullName, "packets.jsonl.gz");
            var start = DateTimeOffset.UnixEpoch.AddSeconds(10);
            var records = Enumerable.Range(0, 5).Select(index =>
                (start.AddMilliseconds(index * 10), TrackerContractTestData.CreateDetectionPacket(
                    frameNumber: (uint)index + 100, cameraId: 0,
                    balls: [new SSL_DetectionBall { Confidence = 1, X = 100 + index, Y = 0, PixelX = 0, PixelY = 0 }],
                    captureTimeSeconds: 1 + index * .01, sentTimeSeconds: 1 + index * .01))).ToArray();
            (records[1], records[2]) = (records[2], records[1]);
            WriteCapture(capture, records);
            using var output = new StringWriter();
            using var error = new StringWriter();
            Assert.Equal(2, CaptureReplayCommand.Run(["--capture", capture], output, error));
            Assert.Contains("受信時刻が逆行", error.ToString());
            Assert.Empty(output.ToString());
        }
        finally { directory.Delete(recursive: true); }
    }

    /// <summary>
    /// 何を確認しているか: detail filter が committed frame number で対象 frame を絞り込めることを確認する。
    /// </summary>
    [Fact]
    public void Parse_AllowsFrameDetailFilter()
    {
        var options = ReplayOptions.Parse(["--capture", "capture.jsonl.gz", "--detail-filter", "frame==1234"]);

        var filter = Assert.Single(options.DetailFilters);
        Assert.Null(options.Error);
        Assert.Equal("frame", filter.Metric);
        Assert.Equal(ComparisonOperator.Equal, filter.Operator);
        Assert.Equal(1234, filter.Expected);
    }

    /// <summary>
    /// 何を確認しているか: robot detail に向きと角速度が出力され、replay CLI だけで姿勢差分を調査できることを確認する。
    /// </summary>
    [Fact]
    public void FormatFrame_IncludesRobotOrientationAndAngularVelocity()
    {
        var frame = new TrackerFrame
        {
            FrameNumber = 1234,
            DataTimestampNs = 1_000_000_000,
            Robots =
            [
                new TrackedRobotState
                {
                    Team = TrackerTeam.Blue,
                    RobotId = 3,
                    XMm = 120.2,
                    YMm = -340.4,
                    OrientationRad = -1.569,
                    AngularVelocityRadPerS = 0.42,
                    Visibility = 1.0f,
                    Quality = 0.05,
                },
            ],
        };

        var detail = ReplayFrameFormatter.FormatFrame(
            packetIndex: 42,
            receivedAt: new DateTimeOffset(2026, 5, 11, 13, 31, 13, TimeSpan.Zero),
            frame);

        Assert.Contains("committedFrame=1234", detail);
        Assert.Contains("B3:x=120.2,y=-340.4,o=-1.569,w=0.420,vis=1.000", detail);
    }

    /// <summary>
    /// 何を確認しているか: detail frame ごとの robot 表示件数を CLI option で増やせることを確認する。
    /// </summary>
    [Fact]
    public void Parse_AllowsMaxDetailRobots()
    {
        var options = ReplayOptions.Parse(["--capture", "capture.jsonl.gz", "--max-detail-robots", "32"]);

        Assert.Null(options.Error);
        Assert.Equal(32, options.MaxDetailRobots);
    }

    /// <summary>
    /// 何を確認しているか: latency analysis を明示 opt-in でき、通常 summary 互換を維持できることを確認する。
    /// </summary>
    [Fact]
    public void Parse_AllowsLatencyAnalysis()
    {
        var options = ReplayOptions.Parse([
            "--capture",
            "capture.jsonl.gz",
            "--analyze-latency",
            "--max-latency-frames",
            "3",
            "--skip-tracker-snapshots"]);

        Assert.Null(options.Error);
        Assert.True(options.AnalyzeLatency);
        Assert.Equal(3, options.MaxLatencyFrames);
        Assert.True(options.SkipTrackerSnapshots);
    }

    /// <summary>
    /// 何を確認しているか: maxDetailRobots により省略されていた後続 robot まで detail 出力できることを確認する。
    /// </summary>
    [Fact]
    public void FormatFrame_UsesConfiguredRobotDetailLimit()
    {
        var robots = new List<TrackedRobotState>();
        for (uint robotId = 0; robotId <= 17; robotId++)
        {
            robots.Add(new TrackedRobotState
            {
                Team = TrackerTeam.Blue,
                RobotId = robotId,
                Visibility = 1.0f,
            });
        }

        var frame = new TrackerFrame
        {
            FrameNumber = 1234,
            Robots = robots,
        };

        var detail = ReplayFrameFormatter.FormatFrame(
            packetIndex: 42,
            receivedAt: new DateTimeOffset(2026, 5, 11, 13, 31, 13, TimeSpan.Zero),
            frame,
            maxDetailRobots: 18);

        Assert.Contains("B17:x=0.0,y=0.0,o=0.000,w=0.000,vis=1.000", detail);
        Assert.DoesNotContain("... +", detail);
    }

    /// <summary>
    /// 何を確認しているか: appsettings 形状の replay settings から Kalman scale 系設定と robot 向き tuning を失わずに復元できることを確認する。
    /// </summary>
    [Fact]
    public void CreateSettings_FromAppsettingsShapePreservesKalmanScalesAndRobotOrientationTuning()
    {
        var settingsPath = Path.Combine(Path.GetTempPath(), $"capture-replay-settings-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(
                settingsPath,
                """
                {
                  "Tracker": {
                    "Profiles": {
                      "sim": {
                        "Engine": {
                          "ReorderWindowNs": 123,
                          "MergeWindowNs": 456,
                          "KalmanInitialVelocityVariance": 111,
                          "KalmanProcessNoiseScale": 222,
                          "MeasurementNoiseVarianceScale": 333
                        },
                        "RobotTracker": {
                          "IdentitySwitchDistanceMm": 145,
                          "OrientationMeasurementNoiseRad": 0.07,
                          "OrientationProcessNoise": 0.08,
                          "InitialAngularVelocityVariance": 12,
                          "AngularVelocityLimitRadPerS": 5.0
                        }
                      }
                    }
                  }
                }
                """);

            var settings = TrackerSettingsFactory.Create(
                "sim",
                settingsPath,
                new TrackerSettingOverrides(
                    BallGate: null,
                    BallOutlierLimitMm: null,
                    BallOutputVisibility: null,
                    BallTrackLifetimeNs: null,
                    MergeWindowNs: null,
                    ReorderWindowNs: null));

            Assert.Equal(123, settings.ReorderWindowNs);
            Assert.Equal(456, settings.MergeWindowNs);
            Assert.Equal(111d, settings.KalmanInitialVelocityVariance);
            Assert.Equal(222d, settings.KalmanProcessNoiseScale);
            Assert.Equal(333d, settings.MeasurementNoiseVarianceScale);
            Assert.Equal(145d, settings.RobotTracker.IdentitySwitchDistanceMm);
            Assert.Equal(0.07d, settings.RobotTracker.OrientationMeasurementNoiseRad);
            Assert.Equal(0.08d, settings.RobotTracker.OrientationProcessNoise);
            Assert.Equal(12d, settings.RobotTracker.InitialAngularVelocityVariance);
            Assert.Equal(5.0d, settings.RobotTracker.AngularVelocityLimitRadPerS);
        }
        finally
        {
            File.Delete(settingsPath);
        }
    }

    /// <summary>
    /// 何を確認しているか: capture metadata の解決済み settings を CLI override に通しても Kalman scale 系設定が保持されることを確認する。
    /// </summary>
    [Fact]
    public void CreateSettings_FromResolvedMetadataPreservesKalmanScalesWhenApplyingCliOverrides()
    {
        var settingsPath = Path.Combine(Path.GetTempPath(), $"capture-replay-metadata-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(
                settingsPath,
                """
                {
                  "ResolvedTrackerOptions": {
                    "EngineSettings": {
                      "ProfileName": "sim",
                      "RobotTrackingMode": "ErForce",
                      "ReorderWindowNs": 123,
                      "MergeWindowNs": 456,
                      "KalmanInitialVelocityVariance": 111,
                      "KalmanProcessNoiseScale": 222,
                      "MeasurementNoiseVarianceScale": 333,
                      "ObservationRegion": {
                        "MinXMm": -20,
                        "MaxXMm": 20,
                        "MinYMm": -20,
                        "MaxYMm": 20
                      },
                      "RobotTracker": {
                        "IdentitySwitchDistanceMm": 145,
                        "OrientationMeasurementNoiseRad": 0.07,
                        "OrientationProcessNoise": 0.08,
                        "InitialAngularVelocityVariance": 12,
                        "AngularVelocityLimitRadPerS": 5.0
                      }
                    }
                  }
                }
                """);

            var settings = TrackerSettingsFactory.Create(
                "sim",
                settingsPath,
                new TrackerSettingOverrides(
                    BallGate: null,
                    BallOutlierLimitMm: null,
                    BallOutputVisibility: null,
                    BallTrackLifetimeNs: null,
                    MergeWindowNs: 789,
                    ReorderWindowNs: null));

            Assert.Equal(123, settings.ReorderWindowNs);
            Assert.Equal(789, settings.MergeWindowNs);
            Assert.Equal(111d, settings.KalmanInitialVelocityVariance);
            Assert.Equal(222d, settings.KalmanProcessNoiseScale);
            Assert.Equal(333d, settings.MeasurementNoiseVarianceScale);
            Assert.Null(settings.ObservationRegion);
            Assert.Equal(145d, settings.RobotTracker.IdentitySwitchDistanceMm);
            Assert.Equal(0.07d, settings.RobotTracker.OrientationMeasurementNoiseRad);
            Assert.Equal(0.08d, settings.RobotTracker.OrientationProcessNoise);
            Assert.Equal(12d, settings.RobotTracker.InitialAngularVelocityVariance);
            Assert.Equal(5.0d, settings.RobotTracker.AngularVelocityLimitRadPerS);
        }
        finally
        {
            File.Delete(settingsPath);
        }
    }

    /// <summary>
    /// 何を確認しているか: CaptureReplay が metadata relative path から tracker snapshot sidecar を読み、比較表示に必要な source / count / raw payload / nearest summary を返すことを確認する。
    /// </summary>
    [Fact]
    public void Run_WithMetadataSnapshotSidecar_ReturnsTrackerSnapshotComparisonLines()
    {
        var session = CreateSnapshotReplaySession();
        var settings = TrackerSettingsFactory.Create(
            "sim",
            settingsPath: null,
            new TrackerSettingOverrides(
                BallGate: null,
                BallOutlierLimitMm: null,
                BallOutputVisibility: null,
                BallTrackLifetimeNs: null,
                MergeWindowNs: null,
                ReorderWindowNs: null));

        var summary = CaptureReplayRunner.Run(
            session.CapturePath,
            settings,
            [],
            maxDetails: 40,
            maxDetailRobots: 16,
            metadataPath: session.MetadataPath);

        Assert.Contains(
            "trackerSnapshot source=thirdparty-replay role=external trackedFrame=8101 trackedTs=88001000000 balls=1 robots=1 rawPayloadRestored=True",
            summary.TrackerSnapshotLines);
        Assert.DoesNotContain(
            summary.TrackerSnapshotLines,
            line => line.StartsWith("trackerComparison ", StringComparison.Ordinal));
    }

    /// <summary>再生時もライブ比較と同じ規則で TIGERs の役割を決め、送信元名と接続先から同じ識別キーを得ることを確認します。</summary>
    [Fact]
    public void SnapshotReplayInput_ResolvesComparisonIdentityWithTheLiveSourceContract()
    {
        var session = CreateSnapshotReplaySession(
            replaySourceUuid: string.Empty,
            replaySourceName: "TIGERs");

        var replay = new TrackerSnapshotReplayReader().ReadSession(session.MetadataPath);
        var input = Assert.Single(replay.SnapshotInputs, item => item.SourceName == "TIGERs");
        var live = TrackerComparisonSourceResolver.Resolve(
            input.SourceName,
            input.SourceLabel,
            input.SourceUuid,
            input.RemoteEndpoint,
            input.SourceRole);

        Assert.Equal("TIGERs", input.SourceName);
        Assert.Equal("external", input.SourceRole);
        Assert.Equal(live.LogicalRole, input.ComparisonLogicalRole);
        Assert.Equal(live.IdentityKey, input.ComparisonSourceIdentityKey);
        Assert.Equal("TIGERs", input.ComparisonLogicalRole);
        Assert.Equal("comparison:fallback:TIGERs\u001f192.0.2.77:10010", input.ComparisonSourceIdentityKey);
    }

    /// <summary>
    /// 何を確認しているか: CaptureReplay が raw detection cadence と ibis tracker commit lag を汎用行として返すことを確認する。
    /// </summary>
    [Fact]
    public void Run_WithLatencyAnalysis_ReturnsRawCadenceAndCommitLagLines()
    {
        var capturePath = Path.Combine(Path.GetTempPath(), $"capture-replay-latency-{Guid.NewGuid():N}.jsonl.gz");
        try
        {
            var baseReceivedAt = new DateTimeOffset(2026, 5, 16, 12, 0, 0, TimeSpan.Zero);
            WriteCapture(
                capturePath,
                [
                    (baseReceivedAt, TrackerContractTestData.CreateDetectionPacket(
                        frameNumber: 100,
                        cameraId: 0,
                        balls: [TrackerContractTestData.CreateBall(x: 100)],
                        captureTimeSeconds: 1.000)),
                    (baseReceivedAt.AddMilliseconds(10), TrackerContractTestData.CreateDetectionPacket(
                        frameNumber: 101,
                        cameraId: 0,
                        balls: [TrackerContractTestData.CreateBall(x: 101)],
                        captureTimeSeconds: 1.010)),
                    (baseReceivedAt.AddMilliseconds(20), TrackerContractTestData.CreateDetectionPacket(
                        frameNumber: 102,
                        cameraId: 0,
                        balls: [TrackerContractTestData.CreateBall(x: 102)],
                        captureTimeSeconds: 1.020)),
                    (baseReceivedAt.AddMilliseconds(40), TrackerContractTestData.CreateDetectionPacket(
                        frameNumber: 103,
                        cameraId: 0,
                        balls: [TrackerContractTestData.CreateBall(x: 103)],
                        captureTimeSeconds: 1.040)),
                ]);
            var settings = fixture.CreateSettings(
                reorderWindowNs: 15_000_000,
                mergeWindowNs: 1_000_000);

            var summary = CaptureReplayRunner.Run(
                capturePath,
                settings,
                [],
                maxDetails: 40,
                maxDetailRobots: 16,
                analyzeLatency: true);

            Assert.Contains(
                "latencySummary rawDetections=4 committedFrames=3 rawAvgDeltaMs=13.333 committedAvgDeltaMs=10.000 avgCommitLagMs=23.333 maxCommitLagMs=30.000 maxCommitLagInputs=2 reorderWindowMs=15.000 mergeWindowMs=1.000",
                summary.LatencyLines);
            Assert.Contains(
                "latencyFrame input=3 committedFrame=1 rawFrame=100 rawCamera=0 sourceReceivedAt=2026-05-16T12:00:00.0000000+00:00 commitReceivedAt=2026-05-16T12:00:00.0200000+00:00 commitLagMs=20.000 commitLagInputs=2 dataTs=1000000000",
                summary.LatencyLines);
        }
        finally
        {
            File.Delete(capturePath);
        }
    }

    /// <summary>
    /// 何を確認しているか: --capture に CaptureOn session folder を渡した場合に metadata から packet capture と settings を解決できることを確認する。
    /// </summary>
    [Fact]
    public void Resolve_WithSessionFolder_UsesMetadataPacketPathAndSettings()
    {
        var captureDirectory = Path.Combine(Path.GetTempPath(), $"capture-replay-folder-{Guid.NewGuid():N}");
        var sessionFolder = "folder-session";
        var sessionFolderPath = Path.Combine(captureDirectory, sessionFolder);
        Directory.CreateDirectory(sessionFolderPath);
        var capturePath = Path.Combine(sessionFolderPath, "packets.jsonl.gz");
        WriteEmptyCapture(capturePath);
        var metadataPath = Path.Combine(sessionFolderPath, "folder-session.metadata.json");
        File.WriteAllText(
            metadataPath,
            JsonSerializer.Serialize(new
            {
                SessionFolder = sessionFolder,
                PacketPath = Path.Combine(sessionFolder, Path.GetFileName(capturePath)),
                MetadataPath = Path.Combine(sessionFolder, Path.GetFileName(metadataPath)),
                ResolvedTrackerOptions = new
                {
                    EngineSettings = new
                    {
                        ProfileName = "sim",
                    },
                },
            }));

        var resolved = ReplayInputPathResolver.Resolve(sessionFolderPath, settingsPath: null);

        Assert.Equal(capturePath, resolved.CapturePath);
        Assert.Equal(metadataPath, resolved.SettingsPath);
        Assert.Equal(metadataPath, resolved.MetadataPath);
    }

    /// <summary>
    /// 何を確認しているか: metadata に snapshot sidecar がない既存 capture / diagnostics / render snapshot では追加比較行を出さず、既存 replay summary を維持することを確認する。
    /// </summary>
    [Fact]
    public void Run_WithLegacyMetadataWithoutSnapshotSidecar_KeepsExistingReplaySummary()
    {
        var captureDirectory = Path.Combine(Path.GetTempPath(), $"capture-replay-legacy-{Guid.NewGuid():N}");
        var sessionFolder = Path.Combine(captureDirectory, "legacy-session");
        Directory.CreateDirectory(sessionFolder);
        var capturePath = Path.Combine(sessionFolder, "packets.jsonl.gz");
        WriteEmptyCapture(capturePath);
        var metadataPath = Path.Combine(sessionFolder, "legacy-session.metadata.json");
        File.WriteAllText(
            metadataPath,
            JsonSerializer.Serialize(new
            {
                SessionFolder = "legacy-session",
                PacketPath = Path.Combine("legacy-session", Path.GetFileName(capturePath)),
                DiagnosticsLogPath = Path.Combine("legacy-session", "legacy-session.tracker-diagnostics.log"),
                RenderSnapshotPath = Path.Combine("legacy-session", "legacy-session.render-snapshots.jsonl.gz"),
            }));
        var settings = TrackerSettingsFactory.Create(
            "sim",
            settingsPath: null,
            new TrackerSettingOverrides(
                BallGate: null,
                BallOutlierLimitMm: null,
                BallOutputVisibility: null,
                BallTrackLifetimeNs: null,
                MergeWindowNs: null,
                ReorderWindowNs: null));

        var summary = CaptureReplayRunner.Run(
            capturePath,
            settings,
            [],
            maxDetails: 40,
            maxDetailRobots: 16,
            metadataPath: metadataPath);

        Assert.Equal(0, summary.PacketCount);
        Assert.Empty(summary.TrackerSnapshotLines);
    }

    private SnapshotReplaySession CreateSnapshotReplaySession(
        string replaySourceUuid = "external-replay",
        string replaySourceName = "thirdparty-replay")
    {
        var captureDirectory = Path.Combine(Path.GetTempPath(), $"capture-replay-snapshot-{Guid.NewGuid():N}");
        var sessionFolder = "snapshot-session";
        var sessionFolderPath = Path.Combine(captureDirectory, sessionFolder);
        Directory.CreateDirectory(sessionFolderPath);

        var capturePath = Path.Combine(sessionFolderPath, "packets.jsonl.gz");
        WriteEmptyCapture(capturePath);

        var ownPacket = CreateTrackerPacket("ibis-runtime", "ibis", 8100, 88_000_000_000);
        var externalPacket = CreateTrackerPacket(replaySourceUuid, replaySourceName, 8101, 88_001_000_000);
        var sidecarPath = Path.Combine(sessionFolderPath, TrackerPacketSnapshotLogReader.SidecarFileName);
        File.WriteAllLines(
            sidecarPath,
            [
                JsonSerializer.Serialize(TrackerPacketSnapshotRecord.FromPacket(
                    ownPacket,
                    new DateTimeOffset(2026, 5, 12, 12, 0, 0, TimeSpan.Zero),
                    remoteEndpoint: "self",
                    sourceRole: "own",
                    sourceLabel: "ibis")),
                JsonSerializer.Serialize(TrackerPacketSnapshotRecord.FromPacket(
                    externalPacket,
                    new DateTimeOffset(2026, 5, 12, 12, 0, 1, TimeSpan.Zero),
                    remoteEndpoint: "192.0.2.77:10010",
                    sourceRole: "external",
                    sourceLabel: replaySourceName)),
            ]);

        var diagnosticsPath = Path.Combine(sessionFolderPath, "snapshot-session.tracker-diagnostics.log");
        File.WriteAllText(
            diagnosticsPath,
            $"2026-05-12T12:00:00.0000000+00:00 Tracker diagnostics profile=sim rawFrame=8001 rawCamera=0 rawBalls=1 rawBallDetails=[x=100,y=200,z=0,c=1] rawBlue=[] rawYellow=[] trackedFrame=8100 trackedBalls=1 trackedBallDetails=[#1:x=100,y=200,z=0,vis=1,q=1,cams=0] trackedRobots=1 trackedRobotDetails=[Y3:x=1200,y=-300,o=0,w=0,vis=1,q=1] ballOutVisibility=0 ballHalfLifeSec=1 ballLifetimeNs=1000000000{Environment.NewLine}");

        var alignmentPath = Path.Combine(sessionFolderPath, TrackerSnapshotAlignmentLogReader.SidecarFileName);
        File.WriteAllText(
            alignmentPath,
            JsonSerializer.Serialize(new
            {
                schemaVersion = 2,
                replayTimelineIndex = 0,
                replayTimelineReceivedAt = new DateTimeOffset(2026, 5, 12, 12, 0, 0, TimeSpan.Zero),
                replayTimelineKind = "diagnostics-entry",
                diagnosticsLineNumber = 1,
                renderFrameNumber = 8100,
                renderReceivedAt = new DateTimeOffset(2026, 5, 12, 12, 0, 0, TimeSpan.Zero),
                renderMatchRule = "exact",
                sourceKey = TrackerSnapshotAlignmentRecord.CreateSourceKey(
                    "external",
                    replaySourceName,
                    replaySourceUuid,
                    "192.0.2.77:10010"),
                sourceRole = "external",
                sourceLabel = replaySourceName,
                sourceUuid = replaySourceUuid,
                remoteEndpoint = "192.0.2.77:10010",
                trackerSnapshotRecordIndex = 1,
                trackerSnapshotReceivedAt = new DateTimeOffset(2026, 5, 12, 12, 0, 1, TimeSpan.Zero),
                trackerSnapshotTrackedFrameNumber = 8101,
                trackerSnapshotTimestampNs = 88_001_000_000,
                matchingRule = "saved-session-alignment",
                receivedAtDeltaTicks = TimeSpan.FromSeconds(1).Ticks,
                status = "ready",
            }) + Environment.NewLine);

        var metadataPath = Path.Combine(sessionFolderPath, "snapshot-session.metadata.json");
        File.WriteAllText(
            metadataPath,
            JsonSerializer.Serialize(new
            {
                SessionFolder = sessionFolder,
                PacketPath = Path.Combine(sessionFolder, Path.GetFileName(capturePath)),
                DiagnosticsLogPath = Path.Combine(sessionFolder, Path.GetFileName(diagnosticsPath)),
                RenderSnapshotPath = Path.Combine(sessionFolder, "snapshot-session.render-snapshots.jsonl.gz"),
                TrackerSnapshotSidecarPath = Path.Combine(sessionFolder, TrackerPacketSnapshotLogReader.SidecarFileName),
                TrackerSnapshotAlignmentPath = Path.Combine(sessionFolder, TrackerSnapshotAlignmentLogReader.SidecarFileName),
                TrackerSnapshotLog = new
                {
                    Format = "jsonl",
                    IsCreated = true,
                    RecordCount = 2,
                    SkippedRecordCount = 0,
                    ErrorCount = 0,
                },
                TrackerSnapshotAlignmentLog = new
                {
                    Format = "jsonl",
                    IsCreated = true,
                    RecordCount = 1,
                    SkippedRecordCount = 0,
                    ErrorCount = 0,
                },
            }));

        return new SnapshotReplaySession(capturePath, metadataPath);
    }

    private TrackerWrapperPacket CreateTrackerPacket(
        string sourceUuid,
        string sourceName,
        uint frameNumber,
        long timestampNs)
    {
        var frame = fixture.CreateFrame(
            frameNumber: frameNumber,
            dataTimestampNs: timestampNs,
            balls:
            [
                fixture.CreateTrackedBall(trackId: 10, xMm: 100, yMm: 200),
            ],
            robots:
            [
                new TrackedRobotState { Team = TrackerTeam.Yellow, RobotId = 3, XMm = 1200, YMm = -300 },
            ],
            primaryBallTrackId: 10);
        return fixture.CreatePacketGenerator(sourceName, sourceUuid).Generate(frame);
    }

    private static void WriteEmptyCapture(string capturePath)
    {
        using var fileStream = File.Create(capturePath);
        using var gzipStream = new GZipStream(fileStream, CompressionLevel.SmallestSize);
        using var writer = new StreamWriter(gzipStream);
    }

    private static void WriteCapture(
        string capturePath,
        IReadOnlyList<(DateTimeOffset ReceivedAt, SSL_WrapperPacket Packet)> records)
    {
        using var fileStream = File.Create(capturePath);
        using var gzipStream = new GZipStream(fileStream, CompressionLevel.SmallestSize);
        using var writer = new StreamWriter(gzipStream);
        foreach (var record in records)
        {
            writer.WriteLine(JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                receivedAt = record.ReceivedAt.ToString("O"),
                remoteEndpoint = "127.0.0.1:10020",
                payloadBase64 = Convert.ToBase64String(record.Packet.ToByteArray()),
            }));
        }
    }

    private sealed record SnapshotReplaySession(string CapturePath, string MetadataPath);
}
