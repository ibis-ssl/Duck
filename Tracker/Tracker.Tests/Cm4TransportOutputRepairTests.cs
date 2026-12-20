using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using Duck.Testing.AppHost;

namespace Tracker.Tests;

/// <summary>CM4 の補助実行ファイルと照合情報を対にして修復するビルド処理を検証します。</summary>
public sealed class Cm4TransportOutputRepairTests
{
    /// <summary>検証済みの中間出力と一致しない場合だけ出力を修復し、正常時は更新日時を保ち、失敗時は元の2ファイルを残すことを確認します。</summary>
    [Theory]
    [InlineData("newer-mismatch")]
    [InlineData("missing-manifest")]
    [InlineData("matching-pair")]
    [InlineData("manifest-write-fails")]
    [InlineData("invalid-source-pair")]
    public async Task BuildRepairsOnlyAnOutputPairThatDoesNotMatchTheVerifiedIntermediatePair(string outputState)
    {
        var temporary = Directory.CreateTempSubdirectory("duck-cm4-output-repair-");
        try
        {
            var intermediate = Path.Combine(temporary.FullName, "obj");
            var output = Path.Combine(temporary.FullName, "bin");
            Directory.CreateDirectory(intermediate);
            Directory.CreateDirectory(output);
            var sourceHelper = Path.Combine(intermediate, "cm4-transport-control");
            var sourceManifest = sourceHelper + ".sha256";
            WriteVerifiedHelperPair(sourceHelper);
            Cm4HelperPreflight.Validate(sourceHelper);

            var outputHelper = Path.Combine(output, "cm4-transport-control");
            var outputManifest = outputHelper + ".sha256";
            if (outputState == "matching-pair")
            {
                File.Copy(sourceHelper, outputHelper);
                File.Copy(sourceManifest, outputManifest);
            }
            else if (outputState is "manifest-write-fails" or "invalid-source-pair")
            {
                WriteVerifiedHelperPair(outputHelper, version: 1);
                Cm4HelperPreflight.Validate(outputHelper);
            }
            else
            {
                File.WriteAllBytes(outputHelper, [0x21, 0x22, 0x23]);
                if (outputState == "newer-mismatch")
                    File.WriteAllText(outputManifest, "wrong manifest\n");
            }

            var later = DateTime.UtcNow.AddMinutes(2);
            File.SetLastWriteTimeUtc(sourceHelper, later.AddHours(-1));
            File.SetLastWriteTimeUtc(sourceManifest, later.AddHours(-1));
            File.SetLastWriteTimeUtc(outputHelper, later);
            if (File.Exists(outputManifest)) File.SetLastWriteTimeUtc(outputManifest, later);
            var existingOutputTimes = outputState == "matching-pair"
                ? (File.GetLastWriteTimeUtc(outputHelper), File.GetLastWriteTimeUtc(outputManifest))
                : default;

            if (outputState is "manifest-write-fails" or "invalid-source-pair")
            {
                var oldHelper = File.ReadAllBytes(outputHelper);
                var oldManifest = File.ReadAllBytes(outputManifest);
                if (outputState == "invalid-source-pair")
                    File.AppendAllText(sourceHelper, "changed after preparation");

                // Keep the manifest readable for validation and backup, but block its replacement.
                using var manifestLock = outputState == "manifest-write-fails" && OperatingSystem.IsWindows()
                    ? new FileStream(outputManifest, FileMode.Open, FileAccess.Read, FileShare.Read)
                    : null;
                if (outputState == "manifest-write-fails" && !OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(outputManifest, UnixFileMode.UserRead);
                    try
                    {
                        using var probe = File.OpenHandle(outputManifest, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                        throw Xunit.Sdk.SkipException.ForSkip("The verifier can write to a read-only file.");
                    }
                    catch (UnauthorizedAccessException) { }
                }

                var failure = await RunRepairTargetAsync(intermediate, output, expectFailure: true);
                Assert.Contains(outputState == "manifest-write-fails" ? outputManifest : "manifest does not match", failure);
                Assert.DoesNotContain("Recovery files", failure);
                Assert.Equal(oldHelper, File.ReadAllBytes(outputHelper));
                Assert.Equal(oldManifest, File.ReadAllBytes(outputManifest));
                Cm4HelperPreflight.Validate(outputHelper);
                Assert.Empty(Directory.EnumerateDirectories(output, ".cm4-output-*"));
                return;
            }

            await RunRepairTargetAsync(intermediate, output);

            Assert.Equal(await File.ReadAllBytesAsync(sourceHelper), await File.ReadAllBytesAsync(outputHelper));
            Assert.Equal(await File.ReadAllBytesAsync(sourceManifest), await File.ReadAllBytesAsync(outputManifest));
            Cm4HelperPreflight.Validate(outputHelper);
            if (outputState == "matching-pair")
            {
                Assert.Equal(existingOutputTimes.Item1, File.GetLastWriteTimeUtc(outputHelper));
                Assert.Equal(existingOutputTimes.Item2, File.GetLastWriteTimeUtc(outputManifest));
            }
        }
        finally { temporary.Delete(recursive: true); }
    }

    private static async Task<string> RunRepairTargetAsync(string intermediate, string output, bool expectFailure = false)
    {
        var repositoryRoot = FindRepositoryRoot();
        var project = Path.Combine(repositoryRoot, "Testing", "Duck.Testing.AppHost", "Duck.Testing.AppHost.csproj");
        var start = new ProcessStartInfo(ResolveDotnetHost())
        {
            WorkingDirectory = repositoryRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add("msbuild");
        start.ArgumentList.Add(project);
        start.ArgumentList.Add("-target:RepairPreparedCm4TransportHelperOutput");
        start.ArgumentList.Add("-p:TargetFramework=net10.0");
        start.ArgumentList.Add("-p:Configuration=Debug");
        start.ArgumentList.Add("-p:DuckHostRuntimeProfile=false");
        start.ArgumentList.Add("-p:IntermediateOutputPath=" + Path.TrimEndingDirectorySeparator(intermediate) + Path.DirectorySeparatorChar);
        start.ArgumentList.Add("-p:OutputPath=" + Path.TrimEndingDirectorySeparator(output) + Path.DirectorySeparatorChar);

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the .NET MSBuild host.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var outputText = await stdout;
        var errorText = await stderr;
        Assert.True((process.ExitCode != 0) == expectFailure, $"CM4 output repair target failed ({process.ExitCode}).{Environment.NewLine}{outputText}{Environment.NewLine}{errorText}");
        return outputText + errorText;
    }

    private static string ResolveDotnetHost()
    {
        var configured = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured)) return configured;
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(directory, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
            if (File.Exists(candidate)) return candidate;
        }
        throw new InvalidOperationException("The .NET host was not found in DOTNET_HOST_PATH or PATH.");
    }

    private static string FindRepositoryRoot()
    {
        for (var current = new DirectoryInfo(AppContext.BaseDirectory); current is not null; current = current.Parent)
            if (File.Exists(Path.Combine(current.FullName, "Duck.slnx"))) return current.FullName;
        throw new DirectoryNotFoundException("Could not find Duck.slnx from the test output directory.");
    }

    private static void WriteVerifiedHelperPair(string helperPath, byte version = 0)
    {
        var elf = new byte[120];
        new byte[] { 0x7f, 0x45, 0x4c, 0x46, 2, 1, 1 }.CopyTo(elf, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(16), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(18), 62);
        BinaryPrimitives.WriteUInt64LittleEndian(elf.AsSpan(32), 64);
        BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(54), 56);
        BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(56), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(64), 1);
        elf[^1] = version;
        File.WriteAllBytes(helperPath, elf);

        const string prefix = "Cm4HelperSource.";
        var assembly = typeof(Cm4HelperPreflight).Assembly;
        var hashes = assembly.GetManifestResourceNames()
            .Where(name => name.StartsWith(prefix, StringComparison.Ordinal))
            .Select(name =>
            {
                using var stream = assembly.GetManifestResourceStream(name)!;
                return Convert.ToHexString(SHA256.HashData(stream)) + "  " + name[prefix.Length..];
            })
            .ToList();
        hashes.Add(Convert.ToHexString(SHA256.HashData(elf)) + "  cm4-transport-control");
        File.WriteAllLines(helperPath + ".sha256", hashes);
    }
}
