using System.Text.Json;
using System.Text.RegularExpressions;
using Duck.Testing.AppHost;

namespace Tracker.Tests;

/// <summary>Windows の試合で使うカメラ台数と Vision ノイズの設定を検証します。</summary>
public sealed class WindowsMatchVisionSettingsTests
{
    /// <summary>カメラ台数とノイズの組み合わせがシミュレーターの設定と保存するメタデータに反映されることを確認します。</summary>
    [Theory]
    [InlineData(null, null, 2, true, 1, "Realistic")]
    [InlineData("1", "on", 1, true, 0, "Realistic")]
    [InlineData("2", "coordinates", 2, true, 2, "DuckVisionNoise")]
    [InlineData("2", "off", 2, false, 1, "None")]
    [InlineData("1", "off", 1, false, 0, "None")]
    public void SelectsCameraAndNoiseIndependently(string? cameras, string? noise,
        int expectedCameras, bool expectedNoise, int expectedMounts, string expectedRealism)
    {
        var settings = WindowsMatchVisionSettings.Create(cameras, noise,
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "match"));
        Assert.Equal(expectedCameras, settings.CameraCount);
        Assert.Equal(expectedNoise, settings.VisionNoise);
        Assert.Equal(expectedMounts, settings.Mounts.Count);
        Assert.Equal(expectedRealism, settings.Realism);
        Assert.All(settings.Mounts, mount => Assert.True(mount.ReadOnly));
        if (expectedCameras == 2)
        {
            var mount = Assert.Single(settings.Mounts, mount => mount.Target.Contains("/simulator/"));
            var text = File.ReadAllText(mount.Source);
            Assert.Equal(new[] { "0", "1" }, Regex.Matches(text, @"camera_id:\s*(\d+)").Select(m => m.Groups[1].Value));
            Assert.Contains("field_width: 6.0", text);
            Assert.Contains("field_height: 9.0", text);
        }
        if (expectedRealism == "DuckVisionNoise")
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
            Assert.Equal(expectedRealism, json.RootElement.GetProperty("realism").GetString());
        }
        finally { directory.Delete(recursive: true); }
    }

    /// <summary>試合起動時の既定はカメラ2台・ノイズ有効で、上書きを受け付け、不正値や重複した台数指定を拒否することを確認します。</summary>
    [Fact]
    public void LauncherDefaultsToTwoCamerasWithNoiseAndAcceptsOverrides()
    {
        var defaults = Launcher.Options.Parse(["--play-match"]);
        Assert.Equal(2, defaults.CameraCount);
        Assert.Equal("on", defaults.VisionNoiseProfile);
        var overridden = Launcher.Options.Parse(["--play-match", "--camera-count", "1", "--vision-noise", "off"]);
        Assert.Equal(1, overridden.CameraCount);
        Assert.Equal("off", overridden.VisionNoiseProfile);
        Assert.Equal("coordinates", Launcher.Options.Parse(["--play-match", "--vision-noise", "coordinates"]).VisionNoiseProfile);
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--play-match", "--camera-count", "3"]));
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--play-match", "--vision-noise", "yes"]));
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--play-match", "--vision-noise"]));
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--play-match", "--camera-count", "1", "--camera-count", "2"]));
        Assert.Throws<ArgumentException>(() => Launcher.Options.Parse(["--play-docker-match", "--camera-count", "2"]));
    }
}
