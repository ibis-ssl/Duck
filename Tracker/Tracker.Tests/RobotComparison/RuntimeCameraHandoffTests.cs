using Tracker.Core;

namespace Tracker.Tests;

/// <summary>先着カメラが見失ったときの位置の連続性と、他機体への影響を確認する。</summary>
public sealed class RuntimeCameraHandoffTests
{
    /// <summary>加速中に先着カメラが欠測しても、位置の急変を抑え、別機体の追跡と撮影時刻を保つ。</summary>
    [Theory]
    [InlineData(0u, false)]
    [InlineData(0u, true)]
    [InlineData(1u, false)]
    [InlineData(1u, true)]
    public void EarlyHandoffReducesMotionErrorWithEitherCamera(uint primary, bool rejectNearbyIds)
    {
        var current = Replay(new TrackerEngine());
        var reference = Replay(TrackerEngine.ForRobotComparison(RobotTrackingParts.ErForce));
        Assert.Equal(reference.Length, current.Length);
        foreach (var (actual, expected) in current.Zip(reference))
        {
            Assert.Equal(expected.DataTimestampNs, actual.DataTimestampNs);
            Assert.Equal(State(expected, 1).XMm, State(actual, 1).XMm);
            Assert.Equal(State(expected, 1).VXMmPerS, State(actual, 1).VXMmPerS);
        }

        Assert.Equal(!rejectNearbyIds, current.Any(f => f.Robots.Any(r => r.RobotId == 2)));
        Assert.Equal(!rejectNearbyIds, reference.Any(f => f.Robots.Any(r => r.RobotId == 2)));

        var oldError = MaximumMoveError(reference);
        var newError = MaximumMoveError(current);
        Assert.True(oldError > 60, $"既存方式の座標飛びを再現できません: {oldError}");
        Assert.True(newError < 35 && newError < oldError / 2, $"移動誤差: {oldError} → {newError}");

        TrackerFrame[] Replay(TrackerEngine engine)
        {
            var options = new TrackerEngineSettings { ReorderWindowNs = 10_000_000, MergeWindowNs = 20_000_000, ErForceNearbyIdRejection = rejectNearbyIds };
            var frames = new List<TrackerFrame>();
            for (var i = 0; i < 58; i++)
            {
                foreach (var camera in new[] { primary, 1 - primary })
                {
                    if (i >= 10 && camera == primary)
                    {
                        continue;
                    }

                    var t = (100 + i * 16) / 1000d;
                    var frame = new SSL_DetectionFrame
                    {
                        CameraId = camera, FrameNumber = (uint)i + 1, TCapture = t, TSent = t,
                        RobotsBlue =
                        {
                            new SSL_DetectionRobot
                            {
                                RobotId = 0, X = (float)(Position(i) + (camera == 0 ? -20 : 20)),
                                Y = 0, Orientation = 0, Confidence = 1, PixelX = 0, PixelY = 0,
                            },
                            new SSL_DetectionRobot
                            {
                                RobotId = 1, X = 1500, Y = 100, Orientation = 0, Confidence = 1, PixelX = 0, PixelY = 0,
                            },
                        },
                    };
                    if (i >= 10)
                    {
                        // 別機体は先着側でも見えている。先着カメラが失ったのは青0だけ。
                        frames.AddRange(engine.Update(new SSL_WrapperPacket
                        {
                            Detection = new SSL_DetectionFrame
                            {
                                CameraId = primary, FrameNumber = (uint)i + 1, TCapture = t, TSent = t,
                                RobotsBlue = { frame.RobotsBlue[1].Clone() },
                            },
                        }, options).CommittedFrames);
                    }
                    if (i == 14)
                    {
                        frame.RobotsBlue.Add(new SSL_DetectionRobot
                        {
                            RobotId = 2, X = 1501, Y = 100, Orientation = 0, Confidence = 1, PixelX = 0, PixelY = 0,
                        });
                    }

                    frames.AddRange(engine.Update(new SSL_WrapperPacket { Detection = frame }, options).CommittedFrames);
                }
            }
            return frames.ToArray();
        }

        static double Position(int i)
        {
            var accelerating = Math.Clamp(i - 10, 0, 12);
            return accelerating * accelerating * 2 + 48 * Math.Max(0, i - 22);
        }

        static TrackedRobotState State(TrackerFrame frame, uint id) => Assert.Single(frame.Robots, r => r.RobotId == id);

        static double MaximumMoveError(TrackerFrame[] frames)
        {
            var errors = frames.Select(frame =>
            {
                var i = (int)frame.SourceDetections.Max(d => d.SourceFrameNumber) - 1;
                return State(frame, 0).XMm - Position(i);
            }).ToArray();
            return errors.Zip(errors.Skip(1), (a, b) => Math.Abs(b - a)).Max();
        }
    }

    /// <summary>主カメラ欠測中の遠方候補や別カメラの単発の外れで、静止中の位置・速度が変わらない。</summary>
    /// <param name="rejectNearbyIds">同一カメラで近接する別番号の検出を除くか。</param>
    /// <param name="remoteCandidate">遠方の候補を連続観測するか。偽の場合は別カメラの単発の外れ。</param>
    /// <param name="missingCaptures">主カメラの欠測枚数。</param>
    [Theory]
    [InlineData(false, true, 5)]
    [InlineData(true, true, 5)]
    [InlineData(false, false, 6)]
    [InlineData(false, false, 10)]
    [InlineData(true, false, 6)]
    [InlineData(true, false, 10)]
    public void UnreliableCameraCandidateDoesNotReplaceTheActiveTrack(bool rejectNearbyIds, bool remoteCandidate, int missingCaptures)
    {
        var engine = new TrackerEngine();
        var settings = new TrackerEngineSettings
        {
            ReorderWindowNs = 10_000_000, MergeWindowNs = 20_000_000, ErForceNearbyIdRejection = rejectNearbyIds,
        };
        var frames = new List<TrackerFrame>();
        for (var i = 0; i < 36; i++)
        {
            var mainMissing = i >= 18 && i < 18 + missingCaptures;
            if (!mainMissing)
            {
                Capture(i, 0, 0);
            }

            if (!remoteCandidate || mainMissing)
            {
                Capture(i, 1, remoteCandidate ? 1200 : i == 21 ? 380 : 0);
            }
        }

        Assert.True(frames.Count > 12);
        Assert.Contains(frames.SelectMany(f => f.SourceDetections), d => d.CameraId == 1);
        Assert.All(frames, frame =>
        {
            var robot = Assert.Single(frame.Robots);
            Assert.Equal(0, robot.XMm);
            Assert.Equal(0, robot.VXMmPerS);
        });

        void Capture(int i, uint camera, float x)
        {
            var t = (33 + 16 * i) / 1000d;
            frames.AddRange(engine.Update(new SSL_WrapperPacket
            {
                Detection = new SSL_DetectionFrame
                {
                    CameraId = camera, FrameNumber = (uint)i + 1, TCapture = t, TSent = t,
                    RobotsBlue =
                    {
                        new SSL_DetectionRobot
                        {
                            RobotId = 0, X = x, Y = 0, Orientation = 0, Confidence = 1, PixelX = 0, PixelY = 0,
                        },
                    },
                },
            }, settings).CommittedFrames);
        }
    }
}
