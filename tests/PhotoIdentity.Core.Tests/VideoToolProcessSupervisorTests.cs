using System.Security.Cryptography;
using PhotoIdentity.Core.Processing;
using Xunit;

namespace PhotoIdentity.Core.Tests;

public sealed class VideoToolProcessSupervisorTests
{
    private static readonly VideoToolExecutionBudget SmallBudget = new(
        TimeSpan.FromSeconds(10), 1024 * 1024, MaximumTemporaryEntries: 32,
        InspectionInterval: TimeSpan.FromMilliseconds(100));

    [Fact]
    public void Execution_budget_rejects_unbounded_durations_and_temporary_resources()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            (SmallBudget with { MaximumWallTime = TimeSpan.FromHours(1) }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            (SmallBudget with { MaximumTemporaryBytes = 0 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            (SmallBudget with { MaximumTemporaryEntries = 100000 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            (SmallBudget with { InspectionInterval = TimeSpan.FromMilliseconds(1) }).Validate());
        SmallBudget.Validate();
    }

    [Fact]
    public async Task Invalid_executable_digest_is_rejected_before_any_workspace_is_created()
    {
        if (!OperatingSystem.IsWindows()) return;
        string scratch = MakeScratch();
        try
        {
            string executable = CmdPath();
            InvalidOperationException digestFailure =
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    new VideoToolProcessSupervisor().RunAsync(
                        executable, new string('0', 64), scratch,
                        _ => ["/d", "/c", "echo should-not-run"], SmallBudget));
            Assert.Equal("tool-digest-mismatch",
                VideoToolFailureEvidence.Read(digestFailure));
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
        }
        finally { Directory.Delete(scratch, recursive: true); }
    }

    [Fact]
    public async Task Runs_trusted_command_with_discarded_output_and_cleans_scratch()
    {
        if (!OperatingSystem.IsWindows()) return;
        string scratch = MakeScratch();
        try
        {
            string executable = CmdPath();
            string hash = await HashAsync(executable);
            var supervisor = new VideoToolProcessSupervisor();
            VideoToolExecutionResult result = await supervisor.RunAsync(
                executable, hash, scratch,
                _ => ["/d", "/c", "echo this-can-contain-a-private-path"],
                SmallBudget);
            Assert.Equal(0, result.ExitCode);
            Assert.True(result.Elapsed >= TimeSpan.Zero);
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));

            VideoToolExecutionResult failed = await supervisor.RunAsync(
                executable, hash, scratch,
                _ => ["/d", "/c", "exit /b 17"], SmallBudget);
            Assert.Equal(17, failed.ExitCode);
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
        }
        finally { Directory.Delete(scratch, recursive: true); }
    }

    [Fact]
    public async Task Scratch_overage_fails_and_removes_only_its_temporary_child()
    {
        if (!OperatingSystem.IsWindows()) return;
        string scratch = MakeScratch();
        string keeper = Path.Combine(scratch, "unrelated-file.txt");
        await File.WriteAllTextAsync(keeper, "keep");
        try
        {
            string executable = CmdPath();
            string hash = await HashAsync(executable);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new VideoToolProcessSupervisor().RunAsync(
                    executable, hash, scratch,
                    _ => ["/d", "/c", "echo this-is-bigger-than-four-bytes > generated.txt"],
                    SmallBudget with { MaximumTemporaryBytes = 4 }));
            Assert.True(File.Exists(keeper));
            Assert.Single(Directory.EnumerateFileSystemEntries(scratch));
        }
        finally { Directory.Delete(scratch, recursive: true); }
    }

    [Fact]
    public async Task Cancelled_external_process_is_terminated_and_scratch_cleaned()
    {
        if (!OperatingSystem.IsWindows()) return;
        string scratch = MakeScratch();
        try
        {
            string executable = CmdPath();
            string hash = await HashAsync(executable);
            using CancellationTokenSource stop = new(TimeSpan.FromMilliseconds(350));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                new VideoToolProcessSupervisor().RunAsync(
                    executable, hash, scratch,
                    _ => ["/d", "/c", "ping -n 15 127.0.0.1 >NUL"],
                    SmallBudget, cancellationToken: stop.Token));
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
        }
        finally { Directory.Delete(scratch, recursive: true); }
    }

    [Fact]
    public async Task Timed_out_external_process_is_killed_and_cleans_temporary_data()
    {
        if (!OperatingSystem.IsWindows()) return;
        string scratch = MakeScratch();
        try
        {
            string executable = CmdPath();
            string hash = await HashAsync(executable);
            await Assert.ThrowsAsync<TimeoutException>(() =>
                new VideoToolProcessSupervisor().RunAsync(
                    executable, hash, scratch,
                    _ => ["/d", "/c", "ping -n 15 127.0.0.1 >NUL"],
                    SmallBudget with { MaximumWallTime = TimeSpan.FromMilliseconds(400) }));
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
        }
        finally { Directory.Delete(scratch, recursive: true); }
    }

    [Fact]
    public async Task Opt_in_windows_limits_apply_to_supervised_command_and_clean_scratch()
    {
        if (!OperatingSystem.IsWindows()) return;
        string scratch = MakeScratch();
        try
        {
            string executable = CmdPath();
            string hash = await HashAsync(executable);
            var supervisor = new VideoToolProcessSupervisor();
            using CancellationTokenSource stop = new(TimeSpan.FromMilliseconds(450));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                supervisor.RunAsync(
                    executable, hash, scratch,
                    _ => ["/d", "/c", "ping -n 15 127.0.0.1 >NUL"],
                    SmallBudget with
                    {
                        WindowsJobLimits = new WindowsVideoJobLimits(
                            MaximumJobMemoryMiB: 512,
                            MaximumProcesses: 2,
                            MaximumCpuPercent: 25)
                    },
                    cancellationToken: stop.Token));
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
        }
        finally { Directory.Delete(scratch, recursive: true); }
    }

    [Fact]
    public void Safety_checkpoints_are_allowlisted_and_never_emit_messages()
    {
        InvalidOperationException error = new(
            @"C:\\Archive\\Family\\Original.mp4");
        Assert.Null(VideoToolFailureEvidence.Read(error));
        Assert.Same(error, VideoToolFailureEvidence.Mark(error, "suspended-process-launch"));
        Assert.Equal("suspended-process-launch",
            VideoToolFailureEvidence.Read(error));
        // Preserve the first identified failure, even if an outer
        // supervised process adds an enclosing stage.
        Assert.Same(error, VideoToolFailureEvidence.Mark(error, "post-exit-validation"));
        Assert.Equal("suspended-process-launch",
            VideoToolFailureEvidence.Read(error));
        Assert.Throws<ArgumentException>(() =>
            VideoToolFailureEvidence.Mark(error, @"C:\\Archive\\Family\\Original.mp4"));
        InvalidOperationException fake = new("fake");
        fake.Data["PhotoIdentity.VideoTool.SanitizedCheckpoint"] =
            @"C:\\Archive\\Family\\Original.mp4";
        Assert.Null(VideoToolFailureEvidence.Read(fake));
    }

    private static string MakeScratch()
    {
        string root = Path.Combine(Path.GetTempPath(),
            "photoidentity-video-tool-unit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static string CmdPath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");

    private static async Task<string> HashAsync(string path)
    {
        await using FileStream file = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(file)).ToLowerInvariant();
    }
}
