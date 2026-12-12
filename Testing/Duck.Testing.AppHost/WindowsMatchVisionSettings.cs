using System.Text.Json;

namespace Duck.Testing.AppHost;

/// <summary>標準 Windows 試合のカメラと検出ノイズを選び、同じ設定を録画に残します。</summary>
internal sealed record WindowsMatchVisionSettings(
    int CameraCount, bool VisionNoise, string Geometry, string Realism, IReadOnlyList<DockerContainerMount> Mounts)
{
    internal const string MetadataFileName = "simulator-settings.json";
    private const string ConfigDirectory = "/home/default/config";

    internal static WindowsMatchVisionSettings Create(string? cameraCount, string? noise, string fixtureRoot)
    {
        var cameras = cameraCount switch
        {
            "1" => 1,
            null or "2" => 2,
            _ => throw new InvalidOperationException("Testing:WindowsMatch:CameraCount must be 1 or 2."),
        };
        var realism = noise switch
        {
            "off" => "None",
            null or "on" => "Realistic",
            "coordinates" => "DuckVisionNoise",
            _ => throw new InvalidOperationException("Testing:WindowsMatch:VisionNoise must be on, coordinates, or off."),
        };
        var geometry = cameras == 2 ? "Duck2020BTwoCameras" : "2020B";
        var noiseEnabled = realism != "None";
        var mounts = new List<DockerContainerMount>(2);
        if (cameras == 2) mounts.Add(FixtureMount("simulator", geometry, fixtureRoot));
        if (realism == "DuckVisionNoise") mounts.Add(FixtureMount("simulator-realism", realism, fixtureRoot));
        return new(cameras, noiseEnabled, geometry, realism, mounts.AsReadOnly());
    }

    internal void WriteMetadata(string matchDirectory) =>
        File.WriteAllBytes(Path.Combine(matchDirectory, MetadataFileName), JsonSerializer.SerializeToUtf8Bytes(new
        {
            camera_count = CameraCount,
            vision_noise = VisionNoise,
            geometry = Geometry,
            realism = Realism,
        }));

    private static DockerContainerMount FixtureMount(string profileDirectory, string profile, string fixtureRoot)
    {
        var source = Path.Combine(fixtureRoot, profile + ".txt");
        if (!File.Exists(source)) throw new FileNotFoundException("Simulator fixture is missing.", source);
        return new(source, $"{ConfigDirectory}/{profileDirectory}/{profile}.txt", ReadOnly: true);
    }
}
