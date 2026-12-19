using System.Text;
using Npgsql;
using PhotoIdentity.Catalog;
using PhotoIdentity.Core.Identifiers;

namespace PhotoIdentity.Api;

/// <summary>
/// Decides what an archive advancement failure does to the persisted runtime state:
/// retryable failures (OneDrive transitions, transient database errors) wait and retry,
/// anything else blocks. Host logs carry exception types and stack traces only, never
/// exception messages, because provider messages can contain private paths.
/// </summary>
public sealed class ArchiveAdvancementFailureHandler
{
    internal const string TransientDatabaseMessage =
        "The database connection was interrupted; archive processing will retry.";

    private readonly IArchiveAdvancementControlRepository _control;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;

    public ArchiveAdvancementFailureHandler(
        IArchiveAdvancementControlRepository control,
        TimeProvider timeProvider,
        ILogger logger)
    {
        _control = control;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    /// <summary>Persists the recovery state for <paramref name="exception"/> and returns it.</summary>
    public async Task<string> HandleAsync(
        SourceId sourceId,
        bool syncOnlyRequested,
        Exception exception,
        CancellationToken stoppingToken)
    {
        bool transientDatabase = IsTransientDatabaseError(exception);
        if (transientDatabase || IsRetryableTransition(exception))
        {
            string recoveryState = syncOnlyRequested ? "sync-waiting" : "waiting";
            if (transientDatabase)
            {
                _logger.LogWarning(
                    "Archive advancement hit a transient database error and will retry. Exception types: {ExceptionTypes}",
                    DescribeTypes(exception));
            }

            await TryPersistAsync(
                recoveryState,
                cancellationToken => _control.UpdateRuntimeAsync(
                    sourceId,
                    recoveryState,
                    syncRequired: null,
                    transientDatabase ? TransientDatabaseMessage : exception.Message,
                    _timeProvider.GetUtcNow(),
                    cancellationToken),
                stoppingToken);
            return recoveryState;
        }

        _logger.LogError(
            "Archive advancement blocked. Exception types: {ExceptionTypes}{NewLine}{StackTraces}",
            DescribeTypes(exception),
            Environment.NewLine,
            DescribeStackTraces(exception));
        await TryPersistAsync(
            "blocked",
            cancellationToken => _control.BlockAsync(
                sourceId,
                exception.Message,
                _timeProvider.GetUtcNow(),
                cancellationToken),
            stoppingToken);
        return "blocked";
    }

    internal static bool IsTransientDatabaseError(Exception exception) =>
        Chain(exception).Any(value => value is NpgsqlException { IsTransient: true });

    internal static string DescribeTypes(Exception exception) =>
        string.Join(" -> ", Chain(exception).Select(value => value.GetType().FullName));

    internal static string DescribeStackTraces(Exception exception)
    {
        StringBuilder builder = new();
        foreach (Exception value in Chain(exception))
        {
            builder.Append("--- ").Append(value.GetType().FullName).AppendLine(" ---");
            builder.AppendLine(value.StackTrace ?? "   (no stack trace)");
        }

        return builder.ToString();
    }

    private static IEnumerable<Exception> Chain(Exception exception)
    {
        for (Exception? value = exception; value is not null; value = value.InnerException)
        {
            yield return value;
        }
    }

    private async Task TryPersistAsync(
        string recoveryState,
        Func<CancellationToken, Task> persistAsync,
        CancellationToken stoppingToken)
    {
        try
        {
            await persistAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Host shutdown owns cancellation; recovery persistence must never turn it into a fault.
        }
        catch (Exception recoveryException)
        {
            _logger.LogError(
                "Archive advancement failed to persist recovery state {RecoveryState}; the worker will continue. Exception types: {ExceptionTypes}",
                recoveryState,
                DescribeTypes(recoveryException));
        }
    }

    private static bool IsRetryableTransition(Exception exception)
    {
        if (exception is not InvalidOperationException)
        {
            return false;
        }

        string message = exception.Message;
        return message.Contains("Retry after", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("currently being released", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("concurrency limit", StringComparison.OrdinalIgnoreCase);
    }
}
