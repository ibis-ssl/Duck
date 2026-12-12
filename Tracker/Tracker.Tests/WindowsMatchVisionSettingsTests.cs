using System.Text.Json;
using System.Text.RegularExpressions;
using Duck.Testing.AppHost;

namespace Tracker.Tests;

public sealed class WindowsMatchVisionSettingsTests
{
    [Theory]
    [InlineData(null, null, 2, true, 2)]
    [InlineData("1", "on", 1, true, 1)]
    [InlineData("2", "off", 2, false, 1)]
    [InlineData("1", "off", 1, false, 0)]
    public void SelectsCameraAndNoiseIndependently(string? cameras, string? noise,
        int expectedCameras, bool expectedNoise, int expectedMounts)
    {
        var settings = WindowsMatchVisionSettings.Create(cameras, noise,
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "match"));
        Assert.Equal(expectedCameras, settings.CameraCount);
        Assert.Equal(expectedNoise, settings.VisionNoise);
        Assert.Equal(expectedMounts, settings.Mounts.Count);
        Assert.All(settings.Mounts, mount => Assert.True(mount.ReadOnly));
        if (expectedCameras == 2)
        {
            var mount = Assert.Single(settings.Mounts, mount => mount.Target.Contains("/simulator/"));
            var text = File.ReadAllText(mount.Source);
            Assert.Equal(new[] { "0", "1" }, Regex.Matches(text, @"camera_id:\s*(\d+)").Select(m => m.Groups[1].Value));
            Assert.Contains("field_width: 6.0", text);
            Assert.Contains("field_height: 9.0", text);
        }
        if (expectedNoise)
        {
            var mount = Assert.Single(settings.Mounts, mount => mount.Target.Contains("/simulator-realism/"));
            var text = File.ReadAllText(mount.Source).ReplaceLineEndings("\n");
            Assert.Contains("stddev_ball_p: 0.0014", text);
            Assert.Contains("stddev_robot_p: 0.0013", text);
            Assert.Contains("robot_command_loss: 0\n", text);
            Assert.Contains("missing_ball_detections: 0\n", text);
        }
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            settings.WriteMetadata(directory.FullName);
            using var json = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(directory.FullName,
                WindowsMatchVisionSettings.MetadataFileName)));
            Assert.Equal(expectedCameras, json.RootElement.GetProperty("camera_count").GetInt32());
            Assert.Equal(expectedNoise, json.RootElement.GetProperty("vision_noise").GetBoolean());
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void LauncherDefaultsToTwoCamerasWithNoiseAndAcceptsOverrides()
    {
        var defaults = Launcher.Options.Parse(["--play-match"]);
        Assert.Equal(2, defaults.CameraCount);
        Assert.True(defaults.VisionNoise);
        var overridden = Launcher.Options.Parse(["--play-match", "--camera-count", "1", "--vision-noise", "off"]);
        Assert.Equal(1, overridden.CameraCount);
        Assert.False(overridden.VisionNoise);
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--play-match", "--camera-count", "3"]));
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--play-match", "--vision-noise", "yes"]));
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--play-match", "--vision-noise"]));
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--play-match", "--camera-count", "1", "--camera-count", "2"]));
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--play-docker-match", "--camera-count", "2"]));
    }
}
