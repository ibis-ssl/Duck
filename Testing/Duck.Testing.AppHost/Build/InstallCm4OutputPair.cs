using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

public sealed class InstallCm4OutputPair : Task
{
    private const string HelperName = "cm4-transport-control";
    private const string ManifestName = HelperName + ".sha256";

    [Required] public ITaskItem[] NativeSources { get; set; }
    [Required] public string IntermediateDirectory { get; set; }
    [Required] public string OutputDirectory { get; set; }

    public override bool Execute()
    {
        try
        {
            Install();
            return true;
        }
        catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
        {
            Log.LogError("CM4 helper output repair failed: {0}", exception.Message);
            return false;
        }
    }

    private void Install()
    {
        var names = new[] { HelperName, ManifestName };
        var source = names.Select(name => Path.Combine(IntermediateDirectory, name)).ToArray();
        var output = names.Select(name => Path.Combine(OutputDirectory, name)).ToArray();
        var sourceHashes = source.Select(Hash).ToArray();
        if (output.Select(ExistingHash).SequenceEqual(sourceHashes))
            return;

        Directory.CreateDirectory(OutputDirectory);
        var staging = Path.Combine(Path.GetFullPath(OutputDirectory), ".cm4-output-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        var retainStaging = false;
        try
        {
            var staged = names.Select(name => Path.Combine(staging, name)).ToArray();
            var backup = names.Select(name => Path.Combine(staging, "previous." + name)).ToArray();
            for (var i = 0; i < names.Length; i++)
                File.Copy(source[i], staged[i]);

            var stagedHashes = staged.Select(Hash).ToArray();
            if (!stagedHashes.SequenceEqual(sourceHashes))
                throw new IOException("The staged CM4 pair changed during copying.");
            var expectedManifest = NativeSources.Select(item =>
            {
                var path = item.GetMetadata("FullPath");
                return Hash(path) + "  " + Path.GetFileName(path);
            }).Append(stagedHashes[0] + "  " + HelperName);
            var manifest = File.ReadAllLines(staged[1]);
            var expected = expectedManifest.ToArray();
            if (manifest.Length != expected.Length || manifest.Any(line => line.Length <= 66) ||
                !new HashSet<string>(manifest.Select(line => line.Substring(0, 64).ToUpperInvariant() + line.Substring(64)),
                    StringComparer.Ordinal).SetEquals(expected))
                throw new IOException("The staged CM4 manifest does not match the binary and native sources.");

            var originalHashes = new string[names.Length];
            for (var i = 0; i < names.Length; i++)
            {
                if (!File.Exists(output[i])) continue;
                File.Copy(output[i], backup[i]);
                originalHashes[i] = Hash(backup[i]);
            }

            try
            {
                for (var i = 0; i < names.Length; i++)
                {
                    try { File.Copy(staged[i], output[i], overwrite: true); }
                    catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
                    {
                        throw new IOException("Could not replace '" + output[i] + "': " + exception.Message, exception);
                    }
                }

                if (!output.Select(Hash).SequenceEqual(stagedHashes))
                    throw new IOException("The installed CM4 pair does not match the staged files.");
            }
            catch (Exception installFailure) when (installFailure is IOException || installFailure is UnauthorizedAccessException)
            {
                var restoreFailures = new List<string>();
                for (var i = 0; i < names.Length; i++)
                {
                    try
                    {
                        // Copy can fail before touching a destination, for example on a read-only manifest.
                        if (ExistingHash(output[i]) == originalHashes[i]) continue;
                        if (originalHashes[i] == null)
                            File.Delete(output[i]);
                        else
                            File.Copy(backup[i], output[i], overwrite: true);
                        if (ExistingHash(output[i]) != originalHashes[i])
                            throw new IOException("Restored file does not match its backup.");
                    }
                    catch (Exception restoreFailure) when (restoreFailure is IOException || restoreFailure is UnauthorizedAccessException)
                    {
                        restoreFailures.Add(output[i] + ": " + restoreFailure.Message);
                    }
                }

                if (restoreFailures.Count == 0) throw;
                retainStaging = true;
                throw new IOException(
                    "Recovery files (previous." + HelperName + " and previous." + ManifestName +
                    ") were retained in '" + staging + "'. Install failure: " + installFailure.Message +
                    " Restore failures: " + string.Join("; ", restoreFailures), installFailure);
            }
        }
        finally
        {
            if (!retainStaging)
            {
                // Backups can inherit read-only attributes from the old output.
                foreach (var file in Directory.EnumerateFiles(staging))
                    File.SetAttributes(file, FileAttributes.Normal);
                Directory.Delete(staging, recursive: true);
            }
        }
    }

    private static string ExistingHash(string path) => File.Exists(path) ? Hash(path) : null;

    private static string Hash(string path)
    {
        using (var sha = SHA256.Create())
        using (var stream = File.OpenRead(path))
            return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "");
    }
}
