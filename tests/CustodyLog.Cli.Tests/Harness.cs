using Azure.Storage.Blobs;
using CustodyLog.Adapters.Sql;
using CustodyLog.Cli;
using CustodyLog.Core;
using CustodyLog.Core.Ledger;
using CustodyLog.Testing;
using Microsoft.EntityFrameworkCore;

[assembly: AssemblyFixture(typeof(DatabaseFixture))]
[assembly: AssemblyFixture(typeof(BlobStoreFixture))]

namespace CustodyLog.Cli.Tests;

/// <summary>What one CLI run printed and returned.</summary>
internal sealed record CliRun(int ExitCode, IReadOnlyList<string> Lines, string Error);

/// <summary>A clock that stands still unless moved.</summary>
internal sealed class FixedTime(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;

    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>
/// One test world: its own database (sa, app and verifier logins), its own checkpoint container, a local
/// key pair made with <c>custody keygen</c>, and helpers that write a chain with core's ChainAppender
/// directly into the ledger table as sa.
/// </summary>
internal sealed class World : IDisposable
{
    private readonly string _keyDir;
    private int _draftNumber;

    private World(
        CustodyDatabase database,
        string blobConnectionString,
        string container,
        string keyDir
    )
    {
        Database = database;
        BlobConnectionString = blobConnectionString;
        Container = container;
        _keyDir = keyDir;
    }

    public CustodyDatabase Database { get; }

    public string BlobConnectionString { get; }

    public string Container { get; }

    public string PrivateKeyPath => Path.Combine(_keyDir, "local-dev-1.key.pem");

    public string PublicKeyPath => Path.Combine(_keyDir, "local-dev-1.pub.pem");

    public FixedTime Time { get; } = new(new DateTimeOffset(2026, 3, 14, 10, 42, 0, TimeSpan.Zero));

    public ChainHead Head { get; private set; } = new(0, Hash32.Genesis);

    public BlobContainerClient ContainerClient => new(BlobConnectionString, Container);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task<World> CreateAsync(DatabaseFixture server, BlobStoreFixture blobs)
    {
        var database = await server.CreateDatabaseAsync(Ct);
        var container = "checkpoints-" + Secrets.NewSuffix();
        await new BlobContainerClient(blobs.ConnectionString, container).CreateAsync(
            cancellationToken: Ct
        );
        var keyDir = Path.Combine(Path.GetTempPath(), "custody-cli-" + Secrets.NewSuffix());
        var world = new World(database, blobs.ConnectionString, container, keyDir);
        var keygen = await world.RunAsync("keygen", "--out", keyDir);
        Assert.Equal(0, keygen.ExitCode);
        return world;
    }

    /// <summary>Runs <c>custody</c> in-process with captured output (not a terminal unless <paramref name="terminal"/>).</summary>
    public async Task<CliRun> RunAsync(params string[] args) => await RunAsync(false, args);

    public async Task<CliRun> RunAsync(bool terminal, params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var env = new CliEnvironment(output, error, _ => null, terminal, Time);
        var exit = await CustodyCli.RunAsync(args, env, Ct);
        var lines = output
            .ToString()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return new CliRun(exit, lines, error.ToString());
    }

    /// <summary><c>custody verify</c> with the verifier login (SELECT on the ledger only).</summary>
    public Task<CliRun> VerifyAsync(params string[] extra) =>
        RunAsync([
            "verify",
            "--sql",
            Database.VerifierConnectionString,
            "--blob",
            BlobConnectionString,
            "--container",
            Container,
            "--public-key",
            PublicKeyPath,
            .. extra,
        ]);

    /// <summary><c>custody checkpoint</c> with the local key, reading the head as the verifier login.</summary>
    public async Task<CliRun> CheckpointAsync(params string[] extra)
    {
        Time.Now = Time.Now.AddMinutes(1);
        return await RunAsync([
            "checkpoint",
            "--sql",
            Database.VerifierConnectionString,
            "--blob",
            BlobConnectionString,
            "--container",
            Container,
            "--private-key",
            PrivateKeyPath,
            .. extra,
        ]);
    }

    /// <summary>Appends <paramref name="count"/> entries built by core's ChainAppender, inserted as sa.</summary>
    public async Task AppendAsync(int count, string variant = "")
    {
        await using var db = Database.CreateAdminContext();
        for (var i = 0; i < count; i++)
        {
            var entry = ChainAppender.Append(Head, Draft(++_draftNumber, variant)).Value;
            db.Ledger.Add(LedgerAppender.ToRow(entry));
            Head = entry.Head;
        }

        await db.SaveChangesAsync(Ct);
    }

    /// <summary>
    /// The owner rewrites history from <paramref name="fromSeq"/>: deletes every later row (trigger disabled)
    /// and appends <paramref name="count"/> new, consistently chained entries.
    /// </summary>
    public async Task TruncateAndRewriteAsync(long fromSeq, int count)
    {
        await TamperAsync($"DELETE FROM [ledger] WHERE [seq] >= {fromSeq};");
        await using (var db = Database.CreateAdminContext())
        {
            var last = await db.Ledger.SingleAsync(r => r.Seq == fromSeq - 1, Ct);
            Head = new ChainHead((ulong)last.Seq, Hash32.FromBytes(last.EntryHash.AsSpan()));
        }

        await AppendAsync(count, variant: " (rewritten)");
    }

    /// <summary>Runs <paramref name="sql"/> as sa with the append-only trigger disabled, then re-enables it.</summary>
    public Task TamperAsync(string sql) =>
        CustodyDatabase.ExecuteAsync(
            Database.AdminConnectionString,
            $"""
            DISABLE TRIGGER [{CustodySchema.LedgerAppendOnlyTrigger}] ON [ledger];
            {sql}
            ENABLE TRIGGER [{CustodySchema.LedgerAppendOnlyTrigger}] ON [ledger];
            """,
            Ct
        );

    private static EntryDraft Draft(int n, string variant)
    {
        var item = new Guid(n, 0x0c0d, 0x4e1f, 0x8a, 0x10, 0, 0, 0, 0, 0, (byte)(n % 3));
        var at = Timestamp.FromMicros(1_773_484_920_000_000 + (n * 60_000_000L));
        return (n % 3) switch
        {
            1 => new EntryDraft(
                EntryKind.ItemRegistered,
                item,
                "officer-ana",
                at,
                Payloads.ItemRegistered($"CASE-2026-{n:D4}", $"Laptop {n}, grey{variant}")
            ),
            2 => new EntryDraft(
                EntryKind.HandoverAccepted,
                item,
                "clerk-ben",
                at,
                Payloads.HandoverAccepted(item, "evidence-room")
            ),
            _ => new EntryDraft(
                EntryKind.HandoverDeclined,
                item,
                "lab-cem",
                at,
                Payloads.HandoverDeclined(item)
            ),
        };
    }

    public void Dispose()
    {
        if (Directory.Exists(_keyDir))
        {
            Directory.Delete(_keyDir, recursive: true);
        }
    }
}
