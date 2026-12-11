using System;
using System.IO;
using System.Reflection;
using Xunit;

namespace Sussudio.Tests;

// Runtime path resolution has one owner. These tests exercise the public
// RuntimePaths surface behaviorally; RecordingFinalizationRecoveryArtifacts
// delegates to it, so automation commands need not widen Recording internals
// to report the recovery directory.
[Collection(RecoveryEnvironmentCollection.Name)]
public sealed class RuntimePathOwnershipTests
{
    [Fact]
    public void RecordingRecoveryDirectory_HonorsEnvironmentOverrideWithoutCreatingDirectory()
    {
        var previous = Environment.GetEnvironmentVariable("SUSSUDIO_RECOVERY_DIRECTORY");
        var overrideDirectory = Path.Combine(Path.GetTempPath(), $"sussudio-recovery-{Guid.NewGuid():N}");
        try
        {
            Environment.SetEnvironmentVariable("SUSSUDIO_RECOVERY_DIRECTORY", overrideDirectory);
            Assert.Equal(overrideDirectory, GetRecordingRecoveryDirectory());
            Assert.False(Directory.Exists(overrideDirectory));
        }
        finally
        {
            Environment.SetEnvironmentVariable("SUSSUDIO_RECOVERY_DIRECTORY", previous);
        }
    }

    [Fact]
    public void RecordingRecoveryDirectory_DefaultsToLocalAppData()
    {
        var previous = Environment.GetEnvironmentVariable("SUSSUDIO_RECOVERY_DIRECTORY");
        try
        {
            Environment.SetEnvironmentVariable("SUSSUDIO_RECOVERY_DIRECTORY", null);
            var expected = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Sussudio",
                "RecordingRecovery");
            Assert.Equal(expected, GetRecordingRecoveryDirectory());
        }
        finally
        {
            Environment.SetEnvironmentVariable("SUSSUDIO_RECOVERY_DIRECTORY", previous);
        }
    }

    private static string GetRecordingRecoveryDirectory()
    {
        var runtimePathsType = SussudioAssembly.Load().GetType("Sussudio.RuntimePaths", throwOnError: true)!;
        var method = runtimePathsType.GetMethod(
            "GetRecordingRecoveryDirectory",
            BindingFlags.Public | BindingFlags.Static);
        Assert.NotNull(method);
        return Assert.IsType<string>(method!.Invoke(null, null));
    }
}
