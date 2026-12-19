using Microsoft.Extensions.Logging;
using Npgsql;
using PhotoIdentity.Api;
using PhotoIdentity.Catalog;
using PhotoIdentity.Core.Identifiers;
using Xunit;

namespace PhotoIdentity.Integration.Tests;

public sealed class ArchiveAdvancementFailureHandlerTests
{
    private const string PrivateMessage = @"C:\Users\someone\Pictures\private.jpg could not be read";

    [Fact]
    public async Task TransientDatabaseErrorWaitsAndTheNextIterationRecovers()
    {
        SourceId sourceId = SourceId.New();
        FakeControlRepository control = new(sourceId);
        CapturingLogger logger = new();
        ArchiveAdvancementFailureHandler handler = new(control, TimeProvider.System, logger);

        string state = await handler.HandleAsync(
            sourceId,
            syncOnlyRequested: false,
            await ThrowAndCatchAsync(() => throw new NpgsqlException(PrivateMessage, new EndOfStreamException(PrivateMessage))),
            CancellationToken.None);

        Assert.Equal("waiting", state);
        Assert.Equal("waiting", control.State.RuntimeState);
        Assert.Equal(ArchiveAdvancementFailureHandler.TransientDatabaseMessage, control.State.Message);
        // Desired state stays "running", so the loop picks the work up again on the next iteration.
        Assert.True(control.State.HasRequestedWork);
        Assert.Equal(0, control.BlockCalls);

        await control.UpdateRuntimeAsync(sourceId, "running", null, "Archive processing is continuing.", DateTimeOffset.UtcNow);
        Assert.Equal("running", control.State.RuntimeState);
        Assert.DoesNotContain(logger.Entries, entry => entry.Contains("private", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task TransientDatabaseErrorWrappedAsInnerExceptionDuringSyncOnlyWaitsForSync()
    {
        SourceId sourceId = SourceId.New();
        FakeControlRepository control = new(sourceId);
        ArchiveAdvancementFailureHandler handler = new(control, TimeProvider.System, new CapturingLogger());

        string state = await handler.HandleAsync(
            sourceId,
            syncOnlyRequested: true,
            new InvalidOperationException(PrivateMessage, new NpgsqlException(PrivateMessage, new TimeoutException())),
            CancellationToken.None);

        Assert.Equal("sync-waiting", state);
        Assert.Equal("sync-waiting", control.State.RuntimeState);
        Assert.Equal(0, control.BlockCalls);
    }

    [Fact]
    public async Task NonTransientErrorBlocksAndLogsTypesAndStackWithoutMessages()
    {
        SourceId sourceId = SourceId.New();
        FakeControlRepository control = new(sourceId);
        CapturingLogger logger = new();
        ArchiveAdvancementFailureHandler handler = new(control, TimeProvider.System, logger);
        Exception exception = await ThrowAndCatchAsync(
            () => throw new InvalidOperationException(PrivateMessage, new NpgsqlException(PrivateMessage)));

        string state = await handler.HandleAsync(sourceId, syncOnlyRequested: false, exception, CancellationToken.None);

        Assert.Equal("blocked", state);
        Assert.Equal("blocked", control.State.RuntimeState);
        Assert.False(control.State.HasRequestedWork);
        Assert.Equal(1, control.BlockCalls);

        string log = Assert.Single(logger.Entries);
        Assert.StartsWith("Error:", log, StringComparison.Ordinal);
        Assert.Contains("System.InvalidOperationException -> Npgsql.NpgsqlException", log, StringComparison.Ordinal);
        Assert.Contains(nameof(ThrowAndCatchAsync), log, StringComparison.Ordinal);
        Assert.DoesNotContain(PrivateMessage, log, StringComparison.Ordinal);
        Assert.DoesNotContain("private", log, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExistingOneDriveTransitionStillWaits()
    {
        SourceId sourceId = SourceId.New();
        FakeControlRepository control = new(sourceId);
        ArchiveAdvancementFailureHandler handler = new(control, TimeProvider.System, new CapturingLogger());

        string state = await handler.HandleAsync(
            sourceId,
            syncOnlyRequested: false,
            new InvalidOperationException("The file is currently being released."),
            CancellationToken.None);

        Assert.Equal("waiting", state);
        Assert.Equal(0, control.BlockCalls);
    }

    private static async Task<Exception> ThrowAndCatchAsync(Action action)
    {
        await Task.Yield();
        try
        {
            action();
        }
        catch (Exception exception)
        {
            return exception;
        }

        throw new InvalidOperationException("Expected an exception.");
    }

    private sealed class CapturingLogger : ILogger
    {
        public List<string> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Add($"{logLevel}: {formatter(state, exception)} {exception}");
    }

    private sealed class FakeControlRepository(SourceId sourceId) : IArchiveAdvancementControlRepository
    {
        public ArchiveAdvancementControlState State { get; private set; } =
            new(sourceId, "running", "running", false, null, DateTimeOffset.UtcNow);

        public int BlockCalls { get; private set; }

        public Task<ArchiveAdvancementControlState?> GetAsync(SourceId id, CancellationToken cancellationToken = default) =>
            Task.FromResult<ArchiveAdvancementControlState?>(State);

        public Task RequestRunAsync(SourceId id, DateTimeOffset now, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task RequestSyncAsync(SourceId id, DateTimeOffset now, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task PauseAsync(SourceId id, DateTimeOffset now, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task UpdateRuntimeAsync(
            SourceId id,
            string runtimeState,
            bool? syncRequired,
            string? message,
            DateTimeOffset now,
            CancellationToken cancellationToken = default)
        {
            State = State with { RuntimeState = runtimeState, Message = message, UpdatedAtUtc = now };
            return Task.CompletedTask;
        }

        public Task CompleteAsync(SourceId id, DateTimeOffset now, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task CompleteSyncAsync(SourceId id, DateTimeOffset now, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task BlockAsync(SourceId id, string message, DateTimeOffset now, CancellationToken cancellationToken = default)
        {
            BlockCalls++;
            State = State with { DesiredState = "paused", RuntimeState = "blocked", Message = message, UpdatedAtUtc = now };
            return Task.CompletedTask;
        }
    }
}
