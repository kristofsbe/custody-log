using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.Data.SqlClient;

namespace CustodyLog.Proof.Scenarios.Support;

/// <summary>One ledger row as plain SQL returns it.</summary>
internal sealed record OracleRow(
    long Seq,
    string Kind,
    Guid ItemId,
    string Actor,
    DateTime OccurredAt,
    string PayloadJson,
    string EntryHashHex
);

/// <summary>A checkpoint blob as stored: seq from the blob name, head hash from the document.</summary>
internal sealed record OracleCheckpoint(long Seq, string HeadHash, string SignedAt);

/// <summary>
/// The independent oracle: plain SQL over its own connection (no EF Core model, no custody code) and a plain
/// listing of the checkpoint container (no checkpoint store or validator). The expected verifier lines are
/// computed here from the rules in docs/ledger-encoding.md section 9, not by calling the verifier.
/// </summary>
internal static partial class Oracle
{
    public static async Task<IReadOnlyList<OracleRow>> LedgerAsync(
        string connectionString,
        CancellationToken cancellationToken
    )
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            "SELECT seq, kind, item_id, actor, occurred_at, payload_json, entry_hash FROM ledger ORDER BY seq",
            connection
        );
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<OracleRow>();
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(
                new OracleRow(
                    reader.GetInt64(0),
                    reader.GetString(1),
                    reader.GetGuid(2),
                    reader.GetString(3),
                    reader.GetDateTime(4),
                    reader.GetString(5),
                    Convert.ToHexStringLower((byte[])reader[6])
                )
            );
        }

        return rows;
    }

    /// <summary>Runs one scalar query over its own connection.</summary>
    /// <remarks>Callers pass constant SQL; values go in <paramref name="parameters"/>.</remarks>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Security",
        "CA2100",
        Justification = "Constant query text from the scenarios; values are parameters."
    )]
    public static async Task<T> ScalarAsync<T>(
        string connectionString,
        string sql,
        CancellationToken cancellationToken,
        params (string Name, object Value)[] parameters
    )
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return (T)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    /// <summary>Every checkpoint blob (<c>checkpoints/{20 digits}.json</c>) in ascending seq.</summary>
    public static async Task<IReadOnlyList<OracleCheckpoint>> CheckpointsAsync(
        BlobContainerClient container,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(container);
        var checkpoints = new List<OracleCheckpoint>();
        await foreach (
            var blob in container.GetBlobsAsync(
                BlobTraits.None,
                BlobStates.None,
                "checkpoints/",
                cancellationToken
            )
        )
        {
            var match = CheckpointName().Match(blob.Name);
            if (!match.Success)
            {
                continue;
            }

            var content = await container
                .GetBlobClient(blob.Name)
                .DownloadContentAsync(cancellationToken);
            using var document = JsonDocument.Parse(content.Value.Content.ToString());
            checkpoints.Add(
                new OracleCheckpoint(
                    long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture),
                    document.RootElement.GetProperty("headHash").GetString()!,
                    document.RootElement.GetProperty("signedAt").GetString()!
                )
            );
        }

        return [.. checkpoints.OrderBy(c => c.Seq)];
    }

    /// <summary>Polls until a checkpoint at <paramref name="seq"/> exists; fails after <paramref name="timeout"/>.</summary>
    public static async Task<OracleCheckpoint> WaitForCheckpointAsync(
        BlobContainerClient container,
        long seq,
        TimeSpan timeout,
        CancellationToken cancellationToken
    )
    {
        OracleCheckpoint? found = null;
        await WaitUntilAsync(
            async () =>
            {
                found = (await CheckpointsAsync(container, cancellationToken)).FirstOrDefault(c =>
                    c.Seq == seq
                );
                return found is not null;
            },
            timeout,
            $"a checkpoint at seq {seq}",
            cancellationToken
        );
        return found!;
    }

    /// <summary>Polls <paramref name="condition"/> every 250 ms until it holds.</summary>
    /// <exception cref="TimeoutException">It did not hold within <paramref name="timeout"/>.</exception>
    public static async Task WaitUntilAsync(
        Func<Task<bool>> condition,
        TimeSpan timeout,
        string what,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(condition);
        var deadline = TimeProvider.System.GetTimestamp();
        while (!await condition())
        {
            if (TimeProvider.System.GetElapsedTime(deadline) > timeout)
            {
                throw new TimeoutException(
                    $"timed out after {timeout.TotalSeconds:F0} s waiting for {what}"
                );
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
        }
    }

    /// <summary>
    /// Expected verifier lines when the first damage is a changed row at <paramref name="damageSeq"/> (stored
    /// hashes left in place) and every checkpoint is valid.
    /// </summary>
    public static IReadOnlyList<string> ExpectedAfterEdit(
        long damageSeq,
        IReadOnlyList<long> checkpointSeqs,
        long head
    )
    {
        var lines = new List<string> { $"content-changed at seq {damageSeq}" };
        var unverifiable = checkpointSeqs.Where(m => m >= damageSeq).Order().ToList();
        if (unverifiable.Count > 0)
        {
            lines.Add(
                $"unverifiable: checkpoint seq {unverifiable[0]} (first damage at seq {damageSeq})"
            );
        }

        var anchored = checkpointSeqs.Where(m => m < damageSeq).DefaultIfEmpty(0).Max();
        if (head > anchored)
        {
            lines.Add($"unanchored: seq {anchored + 1}..{head}");
        }

        return lines;
    }

    /// <summary>
    /// Expected verifier lines after every row from <paramref name="fromSeq"/> on was deleted and replaced by a
    /// consistent chain of different entries, up to <paramref name="head"/>.
    /// </summary>
    public static IReadOnlyList<string> ExpectedAfterRewrite(
        long fromSeq,
        IReadOnlyList<long> checkpointSeqs,
        long head
    )
    {
        var lines = new List<string>();
        var mismatched = checkpointSeqs.Where(m => m >= fromSeq).Order().ToList();
        lines.Add(mismatched.Count > 0 ? $"checkpoint-mismatch at seq {mismatched[0]}" : "ok");
        var anchored = checkpointSeqs.Where(m => m < fromSeq).DefaultIfEmpty(0).Max();
        if (head > anchored)
        {
            lines.Add($"unanchored: seq {anchored + 1}..{head}");
        }

        return lines;
    }

    [GeneratedRegex("^checkpoints/([0-9]{20})\\.json$")]
    private static partial Regex CheckpointName();
}
