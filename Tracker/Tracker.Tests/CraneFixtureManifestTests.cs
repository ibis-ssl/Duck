using Duck.Testing.AppHost;

namespace Tracker.Tests;

/// <summary>Crane のチーム設定を保存したマニフェストの読み書きを検証します。</summary>
public sealed class CraneFixtureManifestTests
{
    /// <summary>保存したチーム設定を同じスタックで読み出せる一方、別のスタックからの読み出しと上書きは拒否されることを確認します。</summary>
    [Fact]
    public void ReadsOnlyTheExpectedStackAndNeverReplacesAnExistingManifest()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"duck-crane-manifest-{Guid.NewGuid():N}");
        var path = Path.Combine(directory, "run.json");
        var settings = new CraneFixtureSettings("nondefault_crane", CraneFixtureSettings.YellowTeamColor);
        try
        {
            CraneFixtureManifest.WriteAtomically(path, "stack-one", settings);
            Assert.Equal(settings, CraneFixtureManifest.ReadForStack(path, "stack-one"));
            Assert.Throws<IOException>(() => CraneFixtureManifest.WriteAtomically(
                path, "stack-two", new CraneFixtureSettings("other", CraneFixtureSettings.YellowTeamColor)));
            Assert.Equal(settings, CraneFixtureManifest.ReadForStack(path, "stack-one"));
            Assert.Throws<InvalidDataException>(() => CraneFixtureManifest.ReadForStack(path, "stack-two"));

            var json = File.ReadAllText(path);
            Assert.Contains("stack-one", json, StringComparison.Ordinal);
            Assert.Contains("nondefault_crane", json, StringComparison.Ordinal);
            Assert.DoesNotContain("secret", json, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>ファイルの欠落、JSON の破損、チーム名の不正のいずれでも、読み込み時に <see cref="InvalidDataException"/> が発生することを確認します。</summary>
    [Fact]
    public void MissingMalformedOrInvalidManifestFailsClosed()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"duck-crane-manifest-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var malformedPath = Path.Combine(directory, "malformed.json");
        var invalidPath = Path.Combine(directory, "invalid.json");
        try
        {
            Assert.Throws<InvalidDataException>(() =>
                CraneFixtureManifest.ReadForStack(Path.Combine(directory, "missing.json"), "stack"));
            File.WriteAllText(malformedPath, "{");
            Assert.Throws<InvalidDataException>(() =>
                CraneFixtureManifest.ReadForStack(malformedPath, "stack"));
            File.WriteAllText(invalidPath, """{"StackId":"stack","TeamName":"invalid name","TeamColor":"YELLOW"}""");
            Assert.Throws<InvalidDataException>(() =>
                CraneFixtureManifest.ReadForStack(invalidPath, "stack"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
