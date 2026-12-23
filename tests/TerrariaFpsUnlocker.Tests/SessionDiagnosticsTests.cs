using TerrariaFpsStub;
using Xunit;

namespace TerrariaFpsUnlocker.Tests;

public class SessionDiagnosticsTests
{
    [Fact]
    public void SnapshotIncludesLaunchOnlyAndLiveSettingsWithoutBenchmarkIdentifiers()
    {
        var settings = new RuntimeSettings
        {
            ResolutionWidth = 1920, ResolutionHeight = 1080,
            DisableVSync = true, RtSliceCount = 4, EnableGpuLighting = true,
            Bench = new BenchLaunchOptions { Enabled = true, PlayerName = "private-player", WorldName = "private-world" }
        };
        string snapshot = settings.DescribeSettings();
        Assert.Contains("Resolution=1920x1080", snapshot);
        Assert.Contains("DisableVSync=True", snapshot);
        Assert.Contains("EnableProfiler=False", snapshot);
        Assert.Contains("EnableRtStagger=True RtSliceCount=4 EnableGpuLighting=True", snapshot);
        Assert.Contains("Benchmark=True", snapshot);
        Assert.DoesNotContain("private-", snapshot);
    }

    [Fact]
    public void LiveChangesRecordOnlyAppliedDifferencesAndRejectInvalidValuesWithoutEchoingThem()
    {
        var settings = new RuntimeSettings();
        using var ipc = new IpcClient("unused", settings);
        const string command = "CONFIG|v=2|fps=0|powersave=1|rt_stagger=0|rt_slice=99|gpu_light=true|unknown=private";
        Assert.Equal("TargetFps: 144 -> 0; EnableRtStagger: True -> False; RtSliceCount: 0 -> 16; EnableGpuLighting: False -> True", ipc.HandleCommand(command));
        Assert.Null(ipc.HandleCommand(command));
        Assert.Equal("TargetFps rejected (invalid integer); EnableProfiler rejected (invalid boolean)",
            ipc.HandleCommand("CONFIG|fps=private|profiler=private"));
        Assert.Equal(0, settings.TargetFps);
        Assert.False(settings.EnableProfiler);
        Assert.Equal(16, settings.RtSliceCount);
        Assert.False(settings.EnableRtStagger);
        Assert.True(settings.EnableGpuLighting);
    }

    [Fact]
    public void RelaunchPreservesLastTenSessionsAndLeavesUnrelatedFilesAlone()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(root.FullName, "stub.log");
            var logs = root.CreateSubdirectory("logs");
            File.WriteAllText(Path.Combine(logs.FullName, "stub-notes.log"), "notes");
            for (int i = 0; i < 12; i++)
            {
                File.WriteAllText(path, $"session {i}");
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(i - 12));
                StubLogger.StartSession(path);
                Assert.Contains("initialized session=", File.ReadAllText(path));
            }
            var history = logs.GetFiles().Select(f => File.ReadAllText(f.FullName)).ToArray();
            Assert.Equal(11, history.Length);
            Assert.Contains("notes", history);
            Assert.DoesNotContain("session 1", history);
            Assert.Contains("session 11", history);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void FailedArchiveDoesNotOverwriteEvidence()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(root.FullName, "stub.log");
            File.WriteAllText(path, "crash");
            File.WriteAllText(Path.Combine(root.FullName, "logs"), "not a directory");
            Assert.ThrowsAny<IOException>(() => StubLogger.StartSession(path));
            Assert.Equal("crash", File.ReadAllText(path));
        }
        finally { root.Delete(true); }
    }
}
