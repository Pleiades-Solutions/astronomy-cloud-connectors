using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace AstronomyCloud.ConnectorCore;

public sealed class SqliteTransferStore : ITransferStore
{
    private readonly string connectionString;
    private readonly SemaphoreSlim initializationGate = new(1, 1);
    private bool initialized;

    public SqliteTransferStore(string databasePath)
    {
        if (string.IsNullOrWhiteSpace(databasePath))
        {
            throw new ArgumentException("A SQLite database path is required.", nameof(databasePath));
        }

        DatabasePath = Path.GetFullPath(databasePath);
        connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = true,
        }.ToString();
    }

    public string DatabasePath { get; }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (initialized)
        {
            return;
        }

        await initializationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (initialized)
            {
                return;
            }

            Directory.CreateDirectory(
                Path.GetDirectoryName(DatabasePath)
                ?? throw new InvalidOperationException("The database path has no parent directory."));
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await ExecuteAsync(
                connection,
                """
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = FULL;
                PRAGMA foreign_keys = ON;
                CREATE TABLE IF NOT EXISTS connector_transfers (
                    id TEXT PRIMARY KEY,
                    revision_key TEXT NOT NULL UNIQUE,
                    source_type TEXT NOT NULL,
                    source_key TEXT NOT NULL,
                    checksum_sha256 TEXT NULL,
                    state TEXT NOT NULL,
                    next_attempt_at TEXT NULL,
                    payload_json TEXT NOT NULL,
                    version INTEGER NOT NULL DEFAULT 0,
                    created_at TEXT NOT NULL,
                    updated_at TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS connector_transfers_ready
                    ON connector_transfers(state, next_attempt_at, created_at);
                CREATE INDEX IF NOT EXISTS connector_transfers_content
                    ON connector_transfers(source_type, source_key, checksum_sha256, state);
                """,
                cancellationToken).ConfigureAwait(false);
            initialized = true;
        }
        finally
        {
            initializationGate.Release();
        }
    }

    public async Task<TransferRecord> EnqueueAsync(
        UploadCandidate candidate,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        var transfer = new TransferRecord
        {
            Id = Guid.NewGuid().ToString("N"),
            RevisionKey = candidate.RevisionKey,
            Candidate = candidate,
            State = TransferState.Pending,
            CreatedAt = now,
            UpdatedAt = now,
            Version = 0,
        };

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO connector_transfers (
                id, revision_key, source_type, source_key, checksum_sha256,
                state, next_attempt_at, payload_json, version, created_at, updated_at
            ) VALUES (
                $id, $revisionKey, $sourceType, $sourceKey, NULL,
                $state, NULL, $payload, 0, $createdAt, $updatedAt
            )
            ON CONFLICT(revision_key) DO NOTHING;
            """;
        Add(command, "$id", transfer.Id);
        Add(command, "$revisionKey", transfer.RevisionKey);
        Add(command, "$sourceType", candidate.SourceType);
        Add(command, "$sourceKey", candidate.SourceKey);
        Add(command, "$state", StateValue(transfer.State));
        Add(command, "$payload", Serialize(transfer));
        Add(command, "$createdAt", Timestamp(transfer.CreatedAt));
        Add(command, "$updatedAt", Timestamp(transfer.UpdatedAt));
        var inserted = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        if (inserted == 1)
        {
            return transfer;
        }

        await using var existing = connection.CreateCommand();
        existing.CommandText =
            "SELECT payload_json, version FROM connector_transfers WHERE revision_key = $revisionKey;";
        Add(existing, "$revisionKey", transfer.RevisionKey);
        await using var reader = await existing.ExecuteReaderAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("The transfer could not be persisted.");
        }

        var duplicate = Deserialize(reader.GetString(0)) with { Version = reader.GetInt64(1) };
        if (!candidate.VerifyContentOnDuplicate
            || duplicate.State is not (TransferState.Completed or TransferState.Failed))
        {
            return duplicate;
        }

        await reader.DisposeAsync().ConfigureAwait(false);
        if (!candidate.CreateVerificationTransferOnDuplicate
            && !duplicate.Candidate.CreateVerificationTransferOnDuplicate
            && string.Equals(
                duplicate.Candidate.ImportMetadataKey,
                candidate.ImportMetadataKey,
                StringComparison.Ordinal))
        {
            return duplicate;
        }

        var verificationRevisionKey = candidate.CreateVerificationTransferOnDuplicate
            ? $"{candidate.RevisionKey}:verify:{Guid.NewGuid():N}"
            : $"{candidate.RevisionKey}:verify-once:{candidate.ImportMetadataKey}";
        transfer = transfer with
        {
            Id = Guid.NewGuid().ToString("N"),
            RevisionKey = verificationRevisionKey,
        };
        await using var verification = connection.CreateCommand();
        verification.CommandText =
            """
            INSERT INTO connector_transfers (
                id, revision_key, source_type, source_key, checksum_sha256,
                state, next_attempt_at, payload_json, version, created_at, updated_at
            ) VALUES (
                $id, $revisionKey, $sourceType, $sourceKey, NULL,
                $state, NULL, $payload, 0, $createdAt, $updatedAt
            )
            ON CONFLICT(revision_key) DO NOTHING;
            """;
        Add(verification, "$id", transfer.Id);
        Add(verification, "$revisionKey", transfer.RevisionKey);
        Add(verification, "$sourceType", candidate.SourceType);
        Add(verification, "$sourceKey", candidate.SourceKey);
        Add(verification, "$state", StateValue(transfer.State));
        Add(verification, "$payload", Serialize(transfer));
        Add(verification, "$createdAt", Timestamp(transfer.CreatedAt));
        Add(verification, "$updatedAt", Timestamp(transfer.UpdatedAt));
        if (await verification.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1)
        {
            return transfer;
        }

        await using var existingVerification = connection.CreateCommand();
        existingVerification.CommandText =
            """
            SELECT payload_json, version
            FROM connector_transfers
            WHERE revision_key = $revisionKey;
            """;
        Add(existingVerification, "$revisionKey", verificationRevisionKey);
        await using var verificationReader = await existingVerification
            .ExecuteReaderAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!await verificationReader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException(
                "The verification transfer could not be persisted.");
        }

        return Deserialize(verificationReader.GetString(0)) with
        {
            Version = verificationReader.GetInt64(1),
        };
    }

    public async Task<TransferRecord?> ClaimNextAsync(
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction =
            (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken)
                .ConfigureAwait(false);
        await using var select = connection.CreateCommand();
        select.Transaction = transaction;
        select.CommandText =
            """
            SELECT payload_json, version
            FROM connector_transfers
            WHERE state IN ('PENDING', 'RETRY')
              AND (next_attempt_at IS NULL OR next_attempt_at <= $now)
            ORDER BY created_at ASC
            LIMIT 1;
            """;
        Add(select, "$now", Timestamp(DateTimeOffset.UtcNow));
        await using var reader = await select.ExecuteReaderAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return null;
        }

        var transfer = Deserialize(reader.GetString(0)) with { Version = reader.GetInt64(1) };
        await reader.DisposeAsync().ConfigureAwait(false);
        var claimed = transfer with
        {
            State = TransferState.Hashing,
            UpdatedAt = DateTimeOffset.UtcNow,
            NextAttemptAt = null,
            ErrorCode = null,
            SafeErrorMessage = null,
            Version = transfer.Version + 1,
        };
        await using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText =
            """
            UPDATE connector_transfers
            SET state = $state,
                next_attempt_at = NULL,
                payload_json = $payload,
                version = $nextVersion,
                updated_at = $updatedAt
            WHERE id = $id AND version = $version AND state IN ('PENDING', 'RETRY');
            """;
        Add(update, "$state", StateValue(claimed.State));
        Add(update, "$payload", Serialize(claimed));
        Add(update, "$nextVersion", claimed.Version);
        Add(update, "$updatedAt", Timestamp(claimed.UpdatedAt));
        Add(update, "$id", claimed.Id);
        Add(update, "$version", transfer.Version);
        var changed = await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return changed == 1 ? claimed : null;
    }

    public async Task<TransferRecord> SaveAsync(
        TransferRecord transfer,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transfer);
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        var saved = transfer with
        {
            UpdatedAt = DateTimeOffset.UtcNow,
            Version = transfer.Version + 1,
        };
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE connector_transfers
            SET state = $state,
                next_attempt_at = $nextAttemptAt,
                checksum_sha256 = $checksumSha256,
                payload_json = $payload,
                version = $nextVersion,
                updated_at = $updatedAt
            WHERE id = $id AND version = $version;
            """;
        Add(command, "$state", StateValue(saved.State));
        Add(
            command,
            "$nextAttemptAt",
            saved.NextAttemptAt is null ? DBNull.Value : Timestamp(saved.NextAttemptAt.Value));
        Add(command, "$checksumSha256", saved.ChecksumSha256 ?? (object)DBNull.Value);
        Add(command, "$payload", Serialize(saved));
        Add(command, "$nextVersion", saved.Version);
        Add(command, "$updatedAt", Timestamp(saved.UpdatedAt));
        Add(command, "$id", saved.Id);
        Add(command, "$version", transfer.Version);
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
        {
            throw new InvalidOperationException(
                "The transfer changed concurrently and could not be saved.");
        }

        return saved;
    }

    public async Task<TransferRecord?> GetAsync(
        string transferId,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT payload_json, version FROM connector_transfers WHERE id = $id;";
        Add(command, "$id", transferId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken)
            .ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? Deserialize(reader.GetString(0)) with { Version = reader.GetInt64(1) }
            : null;
    }

    public async Task<TransferRecord?> FindCompletedAsync(
        string sourceType,
        string sourceKey,
        string checksumSha256,
        string excludingTransferId,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT payload_json, version
            FROM connector_transfers
            WHERE source_type = $sourceType
              AND source_key = $sourceKey
              AND checksum_sha256 = $checksumSha256
              AND state = 'COMPLETED'
              AND id <> $excludingTransferId
            ORDER BY updated_at DESC
            LIMIT 1;
            """;
        Add(command, "$sourceType", sourceType);
        Add(command, "$sourceKey", sourceKey);
        Add(command, "$checksumSha256", checksumSha256);
        Add(command, "$excludingTransferId", excludingTransferId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken)
            .ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? Deserialize(reader.GetString(0)) with { Version = reader.GetInt64(1) }
            : null;
    }

    public async Task<TransferStatus> GetStatusAsync(
        bool paused,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT state, COUNT(*) FROM connector_transfers GROUP BY state;";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken)
            .ConfigureAwait(false);
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            counts[reader.GetString(0)] = reader.GetInt32(1);
        }

        return new TransferStatus(
            Count(counts, TransferState.Pending) + Count(counts, TransferState.Retry),
            Count(counts, TransferState.Hashing)
                + Count(counts, TransferState.Preparing)
                + Count(counts, TransferState.Uploading)
                + Count(counts, TransferState.Finalizing),
            Count(counts, TransferState.Failed),
            Count(counts, TransferState.Completed),
            paused);
    }

    public async Task RecoverInterruptedAsync(CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT payload_json, version
            FROM connector_transfers
            WHERE state IN ('HASHING', 'PREPARING', 'UPLOADING', 'FINALIZING');
            """;
        var interrupted = new List<TransferRecord>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken)
                         .ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                interrupted.Add(
                    Deserialize(reader.GetString(0)) with { Version = reader.GetInt64(1) });
            }
        }

        foreach (var transfer in interrupted)
        {
            await SaveAsync(
                transfer with
                {
                    State = TransferState.Retry,
                    NextAttemptAt = now,
                    ErrorCode = "PROCESS_INTERRUPTED",
                    SafeErrorMessage = "The interrupted transfer will resume.",
                },
                cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<int> RetryFailedAsync(CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT payload_json, version FROM connector_transfers WHERE state = 'FAILED';";
        var failed = new List<TransferRecord>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken)
                         .ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                failed.Add(
                    Deserialize(reader.GetString(0)) with { Version = reader.GetInt64(1) });
            }
        }

        var retried = 0;
        foreach (var transfer in failed)
        {
            await SaveAsync(
                transfer with
                {
                    State = TransferState.Pending,
                    Attempts = 0,
                    NextAttemptAt = null,
                    ErrorCode = null,
                    SafeErrorMessage = null,
                    Upload = null,
                },
                cancellationToken).ConfigureAwait(false);
            retried++;
        }

        return retried;
    }

    public ValueTask DisposeAsync()
    {
        initializationGate.Dispose();
        return ValueTask.CompletedTask;
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA busy_timeout = 30000;";
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }

    private static async Task ExecuteAsync(
        SqliteConnection connection,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string Serialize(TransferRecord transfer) =>
        JsonSerializer.Serialize(transfer, ConnectorJson.Options);

    private static TransferRecord Deserialize(string payload) =>
        JsonSerializer.Deserialize<TransferRecord>(payload, ConnectorJson.Options)
        ?? throw new InvalidDataException("A persisted transfer is invalid.");

    private static string StateValue(TransferState state) => state.ToString().ToUpperInvariant();

    private static string Timestamp(DateTimeOffset value) =>
        value.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    private static int Count(IReadOnlyDictionary<string, int> counts, TransferState state) =>
        counts.GetValueOrDefault(StateValue(state));

    private static void Add(SqliteCommand command, string name, object value) =>
        command.Parameters.AddWithValue(name, value);
}
