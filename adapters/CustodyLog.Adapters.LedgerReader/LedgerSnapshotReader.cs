using System.Data;
using CustodyLog.Core;
using CustodyLog.Core.Ledger;
using CustodyLog.Core.Verification;
using Microsoft.Data.SqlClient;

namespace CustodyLog.Adapters.LedgerReader;

/// <summary>
/// Reads the ledger table for the verifier and the checkpoint job. Plain ADO.NET over one table, independent
/// of the EF Core model, and read-only: the verifier login only has <c>SELECT</c> on <c>ledger</c>.
/// Every read is one statement inside a <c>SNAPSHOT</c> transaction (docs/ledger-encoding.md section 9), so it
/// sees one committed state, never waits for an open append and never blocks one.
/// </summary>
public sealed class LedgerSnapshotReader
{
    private const string RowsSql = """
        SELECT [seq], [format_version], [kind], [item_id], [actor], [occurred_at], [payload_json], [prev_hash], [entry_hash]
        FROM [dbo].[ledger]
        ORDER BY [seq];
        """;

    private const string HeadSql = """
        SELECT TOP (1) [seq], [entry_hash]
        FROM [dbo].[ledger]
        ORDER BY [seq] DESC;
        SELECT [entry_hash]
        FROM [dbo].[ledger]
        WHERE [seq] = @anchor;
        """;

    private readonly string _connectionString;

    /// <param name="connectionString">A login with <c>SELECT</c> on <c>ledger</c> (the verifier login). Never logged.</param>
    public LedgerSnapshotReader(string connectionString)
    {
        ArgumentException.ThrowIfNullOrEmpty(connectionString);
        _connectionString = connectionString;
    }

    /// <summary>Every ledger row in ascending seq order, from one snapshot, exactly as stored.</summary>
    public async Task<IReadOnlyList<StoredLedgerRow>> ReadAllAsync(
        CancellationToken cancellationToken
    )
    {
        var rows = new List<StoredLedgerRow>();
        await InSnapshotAsync(
            (connection, transaction) => new SqlCommand(RowsSql, connection, transaction),
            async reader =>
            {
                var values = new object[9];
                while (await reader.ReadAsync(cancellationToken))
                {
                    // Every column is NOT NULL in the schema; an owner can change that, so NULL maps to an
                    // empty value that the verifier reports instead of crashing.
                    reader.GetValues(values);
                    rows.Add(
                        new StoredLedgerRow(
                            values[0] is long seq ? seq : 0,
                            values[1] is byte version ? version : 0,
                            values[2] as string ?? string.Empty,
                            values[3] is Guid itemId ? itemId : Guid.Empty,
                            values[4] as string ?? string.Empty,
                            values[5] is DateTime occurredAt ? occurredAt : DateTime.MinValue,
                            values[6] as string ?? string.Empty,
                            values[7] as byte[] ?? [],
                            values[8] as byte[] ?? []
                        )
                    );
                }
            },
            cancellationToken
        );
        return rows;
    }

    /// <summary>
    /// The committed head as stored: the highest seq and its entry hash (seq 0 and GENESIS for an empty
    /// ledger). Read in a snapshot, so an append that has not committed is never seen.
    /// </summary>
    /// <exception cref="InvalidDataException">The stored entry hash is not 32 bytes.</exception>
    public async Task<ChainHead> ReadHeadAsync(CancellationToken cancellationToken) =>
        (await ReadHeadAsync(0, cancellationToken)).Head;

    /// <summary>
    /// The committed head and, from the same snapshot, the stored entry hash at <paramref name="anchorSeq"/>
    /// (null when there is no such row or <paramref name="anchorSeq"/> is 0). Stored hashes only: the
    /// checkpoint job does not use it, it verifies the whole snapshot from <see cref="ReadAllAsync"/>.
    /// </summary>
    /// <exception cref="InvalidDataException">The stored entry hash of the head is not 32 bytes.</exception>
    public async Task<(ChainHead Head, Hash32? HashAtAnchor)> ReadHeadAsync(
        ulong anchorSeq,
        CancellationToken cancellationToken
    )
    {
        var head = new ChainHead(0, Hash32.Genesis);
        Hash32? atAnchor = null;
        await InSnapshotAsync(
            (connection, transaction) =>
            {
                var command = new SqlCommand(HeadSql, connection, transaction);
                command.Parameters.Add("@anchor", SqlDbType.BigInt).Value =
                    anchorSeq > long.MaxValue ? -1L : (long)anchorSeq;
                return command;
            },
            async reader =>
            {
                if (await reader.ReadAsync(cancellationToken))
                {
                    var values = new object[2];
                    reader.GetValues(values);
                    if (
                        values[0] is not long seq
                        || seq < 1
                        || !Hash32.TryFromBytes(values[1] as byte[] ?? [], out var hash)
                    )
                    {
                        throw new InvalidDataException(
                            "The ledger head row has a seq below 1 or an entry hash that is not 32 bytes."
                        );
                    }

                    head = new ChainHead((ulong)seq, hash);
                }

                if (
                    await reader.NextResultAsync(cancellationToken)
                    && await reader.ReadAsync(cancellationToken)
                    && reader.GetValue(0) is byte[] bytes
                    && Hash32.TryFromBytes(bytes, out var anchorHash)
                )
                {
                    atAnchor = anchorHash;
                }
            },
            cancellationToken
        );
        return (head, atAnchor);
    }

    private async Task InSnapshotAsync(
        Func<SqlConnection, SqlTransaction, SqlCommand> createCommand,
        Func<SqlDataReader, Task> read,
        CancellationToken cancellationToken
    )
    {
        var connection = new SqlConnection(_connectionString);
        await using (connection)
        {
            await connection.OpenAsync(cancellationToken);
            var transaction = (SqlTransaction)
                await connection.BeginTransactionAsync(IsolationLevel.Snapshot, cancellationToken);
            await using (transaction)
            {
                var command = createCommand(connection, transaction);
                await using (command)
                {
                    var reader = await command.ExecuteReaderAsync(cancellationToken);
                    await using (reader)
                    {
                        await read(reader);
                    }
                }

                await transaction.CommitAsync(cancellationToken);
            }
        }
    }
}
