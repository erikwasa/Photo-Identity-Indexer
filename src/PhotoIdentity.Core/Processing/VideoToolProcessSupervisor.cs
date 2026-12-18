using System.Diagnostics;
using System.Security.Cryptography;

namespace PhotoIdentity.Core.Processing;

/// <summary>
/// Process supervision budget. This is NOT an OS sandbox or CPU/GPU/memory
/// quota by default. Explicit WindowsJobLimits opts into native memory/CPU/
/// process caps; a later worker must still enforce OS startup containment,
/// disk/IO/GPU limits and independent authorization of source media.
/// </summary>
public sealed record VideoToolExecutionBudget(
    TimeSpan MaximumWallTime,
    long MaximumTemporaryBytes,
    int MaximumTemporaryEntries = 1024,
    TimeSpan? InspectionInterval = null,
    WindowsVideoJobLimits? WindowsJobLimits = null)
{
    public void Validate()
    {
        if (MaximumWallTime < TimeSpan.FromMilliseconds(100) ||
            MaximumWallTime > TimeSpan.FromMinutes(30) ||
            MaximumTemporaryBytes is < 1 or > 8L * 1024 * 1024 * 1024 ||
            MaximumTemporaryEntries is < 1 or > 4096 ||
            (InspectionInterval is { } interval &&
             (interval < TimeSpan.FromMilliseconds(50) || interval > TimeSpan.FromSeconds(1))))
            throw new ArgumentOutOfRangeException(nameof(VideoToolExecutionBudget),
                "Local video tool execution requires bounded time and scratch-space estimates.");
        WindowsJobLimits?.Validate();
    }
}

/// <summary>Only sanitized measurements, never subprocess stdout, stderr or media paths.</summary>
public sealed record VideoToolExecutionResult(
    int ExitCode, TimeSpan Elapsed,
    ulong? ObservedReadBytes = null, ulong? ObservedWriteBytes = null);

/// <summary>
/// Unregistered, explicit-call local process supervisor for a future video
/// adapter. Creates a private working directory, verifies the selected binary,
/// discards stdout/stderr without retaining media names, checks scratch usage,
/// and kills the process tree on cancel/time limit/over-budget. Does NOT take
/// a source path or open/authorize video originals, publish artifacts, hydrate,
/// or schedule a job itself. An optional post-exit callback can publish a
/// validated output before owned workspace teardown; this remains unregistered.
/// Callers must use a fixed, audited FFmpeg argument profile before activation.
///
/// Scratch polling is best-effort: an OS disk quota is still required to bound
/// transient allocation. WindowsJobLimits, when explicitly supplied, configures
/// a Windows Job Object for memory/CPU/process caps and kill-on-close.
/// Capped children launch natively suspended, are assigned before executing,
/// then resumed. An activated worker still needs disk/IO and source controls.
/// </summary>
public sealed class VideoToolProcessSupervisor
{
    public async Task<VideoToolExecutionResult> RunAsync(
        string executablePath,
        string expectedSha256,
        string scratchRoot,
        Func<string, IReadOnlyList<string>> buildArguments,
        VideoToolExecutionBudget budget,
        Func<string, CancellationToken, Task>? afterSuccessfulExit = null,
        WindowsVideoAppContainerProfile? syntheticAppContainer = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(scratchRoot);
        ArgumentNullException.ThrowIfNull(buildArguments);
        ArgumentNullException.ThrowIfNull(budget);
        budget.Validate();
        if (syntheticAppContainer is not null &&
            (!OperatingSystem.IsWindows() ||
             budget.WindowsJobLimits?.MaximumProcesses != 1 ||
             budget.WindowsJobLimits.RequireChildProcessRestriction))
            throw new InvalidOperationException(
                "Synthetic AppContainer experiment requires a single-process Windows Job Object without unproven child mitigations.");
        // Publication may only happen after the complete constrained process
        // tree has ended. With a one-process Job Object, an exited parent
        // cannot have left a live media-writing descendant. Uncapped and
        // multi-process profiles remain execution-only, never publishers.
        if (afterSuccessfulExit is not null &&
            (!OperatingSystem.IsWindows() ||
             budget.WindowsJobLimits?.MaximumProcesses != 1))
            throw VideoToolFailureEvidence.Mark(new InvalidOperationException(
                "Video publication requires a single-process Windows Job Object."),
                "resource-profile-refused");
        if (!Path.IsPathFullyQualified(executablePath) || !File.Exists(executablePath))
            throw new ArgumentException("Video executable must be an existing absolute local file.", nameof(executablePath));
        if (!Path.IsPathFullyQualified(scratchRoot) || !Directory.Exists(scratchRoot))
            throw new ArgumentException("Video scratch root must be an existing absolute directory.", nameof(scratchRoot));
        if (OperatingSystem.IsWindows() &&
            (scratchRoot.StartsWith(@"\\", StringComparison.Ordinal) ||
             executablePath.StartsWith(@"\\", StringComparison.Ordinal)))
            throw new ArgumentException("Remote paths cannot be used for video tool execution.");

        AssertNoReparsePoints(scratchRoot);
        // Production-shaped, OS-capped video tools must also prove enough
        // local free space for their worst-case scratch output before launch.
        // Preserve uncapped legacy synthetic callers until their migration.
        if (budget.WindowsJobLimits is not null)
            VideoScratchCapacityGuard.EnsureCapacity(scratchRoot, budget.MaximumTemporaryBytes);
        AssertNoReparsePoints(Path.GetDirectoryName(Path.GetFullPath(executablePath))!);
        if ((File.GetAttributes(executablePath) & FileAttributes.ReparsePoint) != 0)
            throw VideoToolFailureEvidence.Mark(new InvalidOperationException(
                "Video executable must not be a symbolic link."), "linked-executable");
        if (expectedSha256 is null || expectedSha256.Length != 64 ||
            expectedSha256.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
            throw new ArgumentException("Provide the lowercase SHA-256 of the approved executable.", nameof(expectedSha256));

        byte[] digest;
        await using (FileStream file = new(executablePath, FileMode.Open, FileAccess.Read,
            FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
            digest = await SHA256.HashDataAsync(file, cancellationToken);
        if (!string.Equals(
            Convert.ToHexString(digest), expectedSha256,
            StringComparison.OrdinalIgnoreCase))
            throw VideoToolFailureEvidence.Mark(new InvalidOperationException(
                "Video executable digest is not approved."), "tool-digest-mismatch");

        cancellationToken.ThrowIfCancellationRequested();
        string workspace = VideoScratchOwnership.Create(scratchRoot, "video-tool");
        WindowsVideoJobObject? resourceJob = null;
        bool resourceJobAssigned = false;
        bool processStopped = true;
        Task? stdoutDrain = null;
        Task? stderrDrain = null;
        using Process defaultProcess = new();
        Process process = defaultProcess;
        Process? nativeProcess = null;
        Stopwatch timer = Stopwatch.StartNew();
        using CancellationTokenSource timeout = new(budget.MaximumWallTime);
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, timeout.Token);

        string checkpoint = "argument-preparation";
        try
        {
            IReadOnlyList<string> arguments = buildArguments(workspace)
                ?? throw new ArgumentException("Video tool argument builder returned no arguments.");
            if (arguments.Count > 128 ||
                arguments.Any(value => value is null || value.Length > 4096 ||
                                       value.Any(c => c is '\0' or '\r' or '\n')))
                throw new ArgumentException("Video process arguments exceed the safety envelope.");

            ProcessStartInfo start = new(executablePath)
            {
                WorkingDirectory = workspace,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            // Never leak launcher credentials or private operator settings into
            // untrusted media tooling. Keep the essential Windows loader values.
            start.Environment.Clear();
            foreach (string name in new[] { "SystemRoot", "WINDIR" })
            {
                string? value = Environment.GetEnvironmentVariable(name);
                if (!string.IsNullOrEmpty(value)) start.Environment[name] = value;
            }
            if (OperatingSystem.IsWindows())
            {
                // Tools such as cmd.exe may need standard system utilities, but
                // never search inherited/current/user PATH entries.
                start.Environment["PATH"] =
                    Environment.GetFolderPath(Environment.SpecialFolder.System);
            }
            start.Environment["TEMP"] = workspace;
            start.Environment["TMP"] = workspace;
            start.Environment["TMPDIR"] = workspace;
            foreach (string argument in arguments) start.ArgumentList.Add(argument);

            // Resource constraints must be configured successfully before
            // starting the process. On failure, refuse execution and clean scratch.
            checkpoint = "job-object-setup";
            if (budget.WindowsJobLimits is { } resourceLimits)
                resourceJob = WindowsVideoJobObject.Create(resourceLimits);

            if (resourceJob is not null)
            {
                // Never run capped video media before the OS job is attached.
                // Child stdout/stderr/stdin go directly to inherited NUL handles.
                checkpoint = "suspended-process-launch";
                nativeProcess = WindowsVideoSuspendedLauncher.Start(
                    resourceJob, executablePath, workspace, arguments,
                    start.Environment, linked.Token, syntheticAppContainer);
                process = nativeProcess;
                processStopped = false;
                resourceJobAssigned = true;
                stdoutDrain = Task.CompletedTask;
                stderrDrain = Task.CompletedTask;
            }
            else
            {
                process.StartInfo = start;
                if (!process.Start())
                    throw new InvalidOperationException("Approved video tool could not start.");
                processStopped = false;
                // Streaming discard prevents unbounded private output,
                // backpressure and inherited pipe lifetime on ordinary tools.
                stdoutDrain = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, CancellationToken.None);
                stderrDrain = process.StandardError.BaseStream.CopyToAsync(Stream.Null, CancellationToken.None);
            }

            checkpoint = "process-observation";
            while (!process.HasExited)
            {
                linked.Token.ThrowIfCancellationRequested();
                CheckWorkspace(workspace, budget);
                _ = resourceJob?.CheckObservedIo();
                await Task.Delay(
                    budget.InspectionInterval ?? TimeSpan.FromMilliseconds(200),
                    linked.Token);
            }

            await process.WaitForExitAsync(linked.Token);
            await Task.WhenAll(stdoutDrain, stderrDrain).WaitAsync(TimeSpan.FromSeconds(5), linked.Token);
            CheckWorkspace(workspace, budget);
            VideoJobIoSnapshot? finalIo = resourceJob?.CheckObservedIo();
            if (process.ExitCode == 0 && afterSuccessfulExit is not null)
            {
                // The child tree has exited, but the owned workspace still
                // exists. External publication must revalidate the exact lease
                // before moving any bytes. Finally always cleans scratch.
                linked.Token.ThrowIfCancellationRequested();
                checkpoint = "post-exit-validation";
                await afterSuccessfulExit(workspace, linked.Token);
            }
            // The independent callback runs in the caller, not in the
            // supervised job, so the post-exit accounting snapshot already
            // covers the complete child process. Publication is never
            // followed by a new failure on the same unchanged counters.
            return new VideoToolExecutionResult(process.ExitCode, timer.Elapsed,
                finalIo?.ReadBytes, finalIo?.WriteBytes);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested &&
                                                 timeout.IsCancellationRequested)
        {
            throw new TimeoutException("Video tool exceeded its maximum wall-clock duration.");
        }
        catch (InvalidOperationException error)
        {
            // Preserve the original exception type/throw semantics. The
            // diagnostic marker is a fixed, source-free phase and is never
            // derived from the exception message or child process output.
            VideoToolFailureEvidence.Mark(error, checkpoint);
            throw;
        }
        finally
        {
            // Closing the last job handle kills any remaining descendants,
            // including grandchildren which Process.WaitForExit cannot observe.
            resourceJob?.Dispose();
            if (!processStopped)
            {
                // Closing an assigned Job Object already terminates its
                // process tree. Calling Kill again can race the kernel's job
                // teardown; only use the old explicit fallback when no job
                // successfully contained the started process.
                if (!process.HasExited && !resourceJobAssigned)
                {
                    try { process.Kill(entireProcessTree: true); }
                    catch (InvalidOperationException) { /* exited concurrently */ }
                }
                using CancellationTokenSource shutdown = new(TimeSpan.FromSeconds(10));
                try
                {
                    await process.WaitForExitAsync(shutdown.Token);
                    // WaitForExitAsync only waits for the parent process. On
                    // Windows, killed descendants may still hold inherited
                    // output pipes and the workspace for a short period.
                    // Drain to EOF before attempting to remove the directory.
                    if (stdoutDrain is not null && stderrDrain is not null)
                    {
                        await Task.WhenAll(stdoutDrain, stderrDrain)
                            .WaitAsync(shutdown.Token);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw VideoToolFailureEvidence.Mark(
                        new InvalidOperationException(
                            "Video process tree or its inherited pipes did not terminate; " +
                            "preserve scratch for controlled cleanup."),
                        "process-shutdown-unverified");
                }
            }

            // Delete only our newly created scratch folder after the process
            // tree has released its handles. Windows may briefly report a
            // directory-in-use error after Kill(entireProcessTree: true) and
            // the root process's exit. Use a bounded, uncancellable retry;
            // never treat the caller's cancellation as permission to leave
            // temporary files behind.
            try { await DeleteWorkspaceAfterExitAsync(workspace); }
            finally { nativeProcess?.Dispose(); }
        }
    }

    private static async Task DeleteWorkspaceAfterExitAsync(string workspace)
    {
        Stopwatch cleanup = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                Directory.Delete(workspace, recursive: true);
                return;
            }
            catch (IOException) when (cleanup.Elapsed < TimeSpan.FromSeconds(8))
            {
                // Descendant working-directory handles can outlive their
                // parent Process.WaitForExitAsync on Windows.
            }
            catch (UnauthorizedAccessException) when (
                OperatingSystem.IsWindows() &&
                cleanup.Elapsed < TimeSpan.FromSeconds(8))
            {
                // Windows may temporarily deny removal of recently closed
                // child handles. Other errors remain terminal.
            }

            await Task.Delay(TimeSpan.FromMilliseconds(125));
        }
    }

    private static void AssertNoReparsePoints(string directory)
    {
        for (string? cursor = Path.GetFullPath(directory); cursor is not null;
             cursor = Path.GetDirectoryName(cursor))
        {
            if ((File.GetAttributes(cursor) & FileAttributes.ReparsePoint) != 0)
                throw VideoToolFailureEvidence.Mark(new InvalidOperationException(
                    "Video tool paths must not traverse junctions or links."),
                    "linked-tool-path");
            if (Path.GetPathRoot(cursor) == cursor) break;
        }
    }

    private static void CheckWorkspace(string workspace, VideoToolExecutionBudget budget)
    {
        long bytes = 0;
        int entries = 0;
        Stack<string> dirs = new();
        dirs.Push(workspace);
        while (dirs.TryPop(out string? dir))
        {
            foreach (string entry in Directory.EnumerateFileSystemEntries(dir))
            {
                if (++entries > budget.MaximumTemporaryEntries)
                    throw VideoToolFailureEvidence.Mark(new InvalidOperationException(
                        "Video tool exceeded its scratch entry limit."),
                        "scratch-entry-limit");
                FileAttributes attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw VideoToolFailureEvidence.Mark(new InvalidOperationException(
                        "Video tool created a linked scratch entry."),
                        "scratch-linked-entry");
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    dirs.Push(entry);
                    continue;
                }
                bytes += new FileInfo(entry).Length;
                if (bytes > budget.MaximumTemporaryBytes)
                    throw VideoToolFailureEvidence.Mark(new InvalidOperationException(
                        "Video tool exceeded its scratch byte estimate."),
                        "scratch-byte-limit");
            }
        }
    }
}
