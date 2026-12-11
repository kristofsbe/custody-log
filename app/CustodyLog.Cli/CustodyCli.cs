using System.Globalization;
using System.Text;
using System.Text.Json;
using Azure;
using Azure.Storage.Blobs;
using CustodyLog.Adapters.Blob;
using CustodyLog.Adapters.LedgerReader;
using CustodyLog.Adapters.Signing;
using CustodyLog.Core.Checkpoints;
using CustodyLog.Core.Verification;
using Microsoft.Data.SqlClient;

namespace CustodyLog.Cli;

/// <summary>
/// <c>custody verify | checkpoint | keygen</c>. Exit codes of <c>verify</c> follow docs/ledger-encoding.md
/// section 9: 0 ok (an <c>unanchored</c> line is a warning), 1 tampering, 2 could not run. A command line
/// that cannot be run also exits with 2.
/// </summary>
internal static class CustodyCli
{
    public const int ExitOk = VerificationReport.ExitOk;
    public const int ExitTampering = VerificationReport.ExitTampering;
    public const int ExitCouldNotRun = VerificationReport.ExitCouldNotRun;

    private const string Red = "\u001b[31m";
    private const string Green = "\u001b[32m";
    private const string Yellow = "\u001b[33m";
    private const string Reset = "\u001b[0m";

    private const string Usage = """
        usage:
          custody verify --sql <conn> --blob <conn> --container <name> --public-key [<keyId>=]<pem>... [--json] [--color auto|always|never]
          custody checkpoint --sql <conn> --blob <conn> --container <name> --private-key [<keyId>=]<pem> [--public-key [<keyId>=]<pem>...] [--create-container]
          custody checkpoint --sql <conn> --blob <conn> --container <name> --key-uri <uri> --key-id <id> --public-key [<keyId>=]<pem>... [--managed-identity-client-id <id>]
          custody keygen --out <dir> [--key-id <id>]

        Without <keyId>=, the key id is the file name without .pub.pem, .key.pem or .pem.
        Options may come from the environment instead: CUSTODY_SQL, CUSTODY_BLOB, CUSTODY_CONTAINER,
        CUSTODY_PUBLIC_KEY (';'-separated), CUSTODY_PRIVATE_KEY, CUSTODY_KEY_URI, CUSTODY_KEY_ID,
        CUSTODY_MANAGED_IDENTITY_CLIENT_ID. Connection strings and keys are never printed.
        A --blob value without an account key (a blob endpoint URI) signs in with the default Azure credential;
        a --sql value can use Authentication=Active Directory Default.

        checkpoint verifies the ledger and the existing checkpoints first (as verify does) and signs only when
        nothing but unanchored is found. It trusts the --public-key keys and the public key of --private-key.

        verify exit codes: 0 ok, 1 tampering reported, 2 could not run.
        checkpoint exit codes: 0 written or nothing to do, 1 ledger verification failed (nothing written), 2 could not run.
        """;

    public static async Task<int> RunAsync(
        IReadOnlyList<string> args,
        CliEnvironment env,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(env);
        if (args.Count == 0 || args[0] is "--help" or "-h" or "help")
        {
            await env.Out.WriteLineAsync(Usage);
            return args.Count == 0 ? ExitCouldNotRun : ExitOk;
        }

        var command = args[0];
        var rest = args.Skip(1).ToArray();
        try
        {
            return command switch
            {
                "verify" => await VerifyAsync(rest, env, cancellationToken),
                "checkpoint" => await CheckpointAsync(rest, env, cancellationToken),
                "keygen" => await KeygenAsync(rest, env, cancellationToken),
                _ => throw new UsageException($"unknown command '{command}'"),
            };
        }
        catch (UsageException ex)
        {
            await env.Error.WriteLineAsync($"custody: {ex.Message}");
            await env.Error.WriteLineAsync(Usage);
            return ExitCouldNotRun;
        }
    }

    private static async Task<int> VerifyAsync(
        string[] args,
        CliEnvironment env,
        CancellationToken cancellationToken
    )
    {
        var parsed = CliArguments.Parse(
            args,
            ["sql", "blob", "container", "public-key", "color"],
            ["json"]
        );
        var sql = Required(parsed, env, "sql", "CUSTODY_SQL");
        var blob = Required(parsed, env, "blob", "CUSTODY_BLOB");
        var container = Required(parsed, env, "container", "CUSTODY_CONTAINER");
        var color = UseColor(parsed.Single("color"), env);
        List<TrustedKey> keys;
        try
        {
            keys = await PublicKeysAsync(parsed, env, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return await CouldNotRunAsync(env, "verify", "trusted keys: " + ex.Message);
        }

        if (keys.Count == 0)
        {
            return await CouldNotRunAsync(
                env,
                "verify",
                "no trusted keys configured (--public-key)"
            );
        }

        using var trusted = TryCreateVerifier(keys, out var keyError);
        if (trusted is null)
        {
            return await CouldNotRunAsync(env, "verify", "trusted keys: " + keyError);
        }

        {
            VerificationReport report;
            try
            {
                // Read boundaries (docs/ledger-encoding.md section 9): checkpoints first, then one ledger snapshot.
                var store = new BlobCheckpointStore(CheckpointClient(blob, container));
                var stored = await store.ListAsync(cancellationToken);
                var captured = ChainVerifier.CaptureCheckpoints(
                    stored.Select(c => CheckpointValidator.Validate(c.Seq, c.Document, trusted))
                );
                var rows = await new LedgerSnapshotReader(sql).ReadAllAsync(cancellationToken);
                report = captured.Verify(rows);
            }
            catch (Exception ex) when (IsInfrastructure(ex))
            {
                return await CouldNotRunAsync(env, "verify", Describe(ex));
            }

            if (parsed.Has("json"))
            {
                await env.Out.WriteLineAsync(Json(report));
            }
            else
            {
                foreach (var line in report.Lines)
                {
                    await env.Out.WriteLineAsync(Colored(line, color));
                }
            }

            return report.ExitCode;
        }
    }

    private static async Task<int> CheckpointAsync(
        string[] args,
        CliEnvironment env,
        CancellationToken cancellationToken
    )
    {
        var parsed = CliArguments.Parse(
            args,
            [
                "sql",
                "blob",
                "container",
                "private-key",
                "key-uri",
                "key-id",
                "managed-identity-client-id",
                "public-key",
            ],
            ["create-container"]
        );
        var sql = Required(parsed, env, "sql", "CUSTODY_SQL");
        var blob = Required(parsed, env, "blob", "CUSTODY_BLOB");
        var container = Required(parsed, env, "container", "CUSTODY_CONTAINER");
        var privateKey = parsed.Single("private-key") ?? Env(env, "CUSTODY_PRIVATE_KEY");
        var keyUri = parsed.Single("key-uri") ?? Env(env, "CUSTODY_KEY_URI");
        if ((privateKey is null) == (keyUri is null))
        {
            throw new UsageException("give exactly one of --private-key and --key-uri");
        }

        List<TrustedKey> configured;
        try
        {
            configured = await PublicKeysAsync(parsed, env, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return await CouldNotRunAsync(env, "checkpoint", "trusted keys: " + ex.Message);
        }

        IChainSigner signer;
        try
        {
            if (privateKey is not null)
            {
                var (keyId, path) = KeySpec(privateKey, "--private-key");
                signer = await LocalEcdsaSigner.FromPemFileAsync(path, keyId, cancellationToken);
            }
            else
            {
                var keyId = parsed.Single("key-id")
                    ?? Env(env, "CUSTODY_KEY_ID")
                    ?? throw new UsageException("--key-uri needs --key-id");
                if (!Uri.TryCreate(keyUri, UriKind.Absolute, out var uri))
                {
                    throw new UsageException("--key-uri is not an absolute URI");
                }

                signer = ManagedKeyChainSigner.Create(
                    uri,
                    keyId,
                    parsed.Single("managed-identity-client-id")
                        ?? Env(env, "CUSTODY_MANAGED_IDENTITY_CLIENT_ID")
                );
            }
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return await CouldNotRunAsync(env, "checkpoint", "signing key: " + ex.Message);
        }

        Es256SignatureVerifier trusted;
        try
        {
            trusted = TrustedKeys.ForCheckpointJob(signer, configured);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            (signer as IDisposable)?.Dispose();
            return await CouldNotRunAsync(env, "checkpoint", "trusted keys: " + ex.Message);
        }

        try
        {
            var store = new BlobCheckpointStore(CheckpointClient(blob, container));
            if (parsed.Has("create-container"))
            {
                await store.CreateContainerIfNotExistsAsync(cancellationToken);
            }

            var reader = new LedgerSnapshotReader(sql);
            var job = new CheckpointJob(reader.ReadAllAsync, store, trusted, signer, env.Time);
            var run = await job.RunOnceAsync(cancellationToken);
            await env.Out.WriteLineAsync(Describe(run));
            return run.Outcome == CheckpointOutcome.VerificationFailed ? ExitTampering : ExitOk;
        }
        catch (Exception ex) when (IsInfrastructure(ex))
        {
            return await CouldNotRunAsync(env, "checkpoint", Describe(ex));
        }
        finally
        {
            trusted.Dispose();
            (signer as IDisposable)?.Dispose();
        }
    }

    /// <summary>The <c>--public-key</c> files (or <c>CUSTODY_PUBLIC_KEY</c>), read as trusted keys.</summary>
    private static async Task<List<TrustedKey>> PublicKeysAsync(
        CliArguments parsed,
        CliEnvironment env,
        CancellationToken cancellationToken
    )
    {
        var keySpecs = parsed.All("public-key");
        if (keySpecs.Count == 0)
        {
            keySpecs = SplitList(env.GetVariable("CUSTODY_PUBLIC_KEY"));
        }

        var keys = new List<TrustedKey>();
        foreach (var spec in keySpecs)
        {
            var (keyId, path) = KeySpec(spec, "--public-key");
            keys.Add(new TrustedKey(keyId, await File.ReadAllTextAsync(path, cancellationToken)));
        }

        return keys;
    }

    private static async Task<int> KeygenAsync(
        string[] args,
        CliEnvironment env,
        CancellationToken cancellationToken
    )
    {
        var parsed = CliArguments.Parse(args, ["out", "key-id"], []);
        var directory = parsed.Single("out") ?? throw new UsageException("--out is required");
        var keyId = parsed.Single("key-id") ?? KeyIds.LocalDefault;
        if (!KeyIds.IsValid(keyId))
        {
            throw new UsageException(
                "--key-id must be 1..128 characters of A-Z a-z 0-9 . _ - starting with a letter or digit"
            );
        }

        try
        {
            var paths = await LocalKeyFiles.GenerateAsync(directory, keyId, cancellationToken);
            await env.Out.WriteLineAsync($"private key: {paths.PrivateKeyPath}");
            await env.Out.WriteLineAsync($"public key:  {paths.PublicKeyPath}");
            await env.Out.WriteLineAsync($"key id:      {paths.KeyId}");
            return ExitOk;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return await CouldNotRunAsync(env, "keygen", ex.Message);
        }
    }

    private static Es256SignatureVerifier? TryCreateVerifier(
        List<TrustedKey> keys,
        out string? error
    )
    {
        try
        {
            error = null;
            return TrustedKeys.CreateVerifier(keys);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            error = ex.Message;
            return null;
        }
    }

    private static string Required(
        CliArguments parsed,
        CliEnvironment env,
        string option,
        string variable
    ) =>
        parsed.Single(option)
        ?? Env(env, variable)
        ?? throw new UsageException($"--{option} (or {variable}) is required");

    private static string? Env(CliEnvironment env, string variable) =>
        env.GetVariable(variable) is { Length: > 0 } value ? value : null;

    // An account connection string locally; a blob endpoint signs in with the default credential chain.
    private static BlobContainerClient CheckpointClient(string blob, string container) =>
        CheckpointContainers.Create(blob, container, () => AzureCredentials.Create(null));

    private static List<string> SplitList(string? value) =>
        value is null
            ? []
            :
            [
                .. value.Split(
                    ';',
                    StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
                ),
            ];

    /// <summary><c>[keyId=]path</c>; without <c>keyId=</c> the key id comes from the file name.</summary>
    internal static (string KeyId, string Path) KeySpec(string spec, string option)
    {
        var equals = spec.IndexOf('=', StringComparison.Ordinal);
        if (equals > 0 && KeyIds.IsValid(spec[..equals]))
        {
            return (spec[..equals], spec[(equals + 1)..]);
        }

        return (
            KeyIds.FromFileName(spec)
                ?? throw new UsageException(
                    $"{option} {spec}: cannot take a key id from the file name; write <keyId>=<path>"
                ),
            spec
        );
    }

    internal static bool UseColor(string? mode, CliEnvironment env) =>
        mode switch
        {
            null or "auto" => env.OutputIsTerminal && Env(env, "NO_COLOR") is null,
            "always" => true,
            "never" => false,
            _ => throw new UsageException("--color must be auto, always or never"),
        };

    internal static string Colored(string line, bool color)
    {
        if (!color)
        {
            return line;
        }

        var code = line switch
        {
            "ok" => Green,
            _ when line.StartsWith("unanchored:", StringComparison.Ordinal) => Yellow,
            _ => Red,
        };
        return code + line + Reset;
    }

    private static string Json(VerificationReport report)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteBoolean("ok", report.IsOk);
            json.WriteNumber("exitCode", report.ExitCode);
            json.WriteStartArray("lines");
            foreach (var line in report.Lines)
            {
                json.WriteStringValue(line);
            }

            json.WriteEndArray();
            json.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static string Describe(CheckpointRun run) =>
        run.Outcome switch
        {
            CheckpointOutcome.Written => Format($"checkpoint written: seq {run.Head.Seq}"),
            CheckpointOutcome.EmptyLedger => "nothing to do: the ledger is empty",
            CheckpointOutcome.Unchanged => Format(
                $"nothing to do: checkpoint seq {run.LatestCheckpointSeq} names the head"
            ),
            CheckpointOutcome.AlreadyExists => Format(
                $"not written: a checkpoint for seq {run.Head.Seq} already exists"
            ),
            CheckpointOutcome.VerificationFailed => Format(
                $"not written: ledger verification failed: {run.FirstFinding?.Line ?? "unknown finding"}"
            ),
            _ => throw new InvalidOperationException("Unknown checkpoint outcome."),
        };

    private static bool IsInfrastructure(Exception ex) =>
        ex
            is SqlException
                or RequestFailedException
                or Azure.Identity.AuthenticationFailedException
                or Azure.Identity.CredentialUnavailableException
                or InvalidDataException
                or InvalidOperationException
                or FormatException
                or ArgumentException
                or IOException
                or TimeoutException;

    /// <summary>
    /// A short reason that never contains a connection string or key: the error class plus the server's
    /// error number or status code.
    /// </summary>
    private static string Describe(Exception ex) =>
        ex switch
        {
            SqlException sql => Format(
                $"database unreachable or read refused (SQL error {sql.Number})"
            ),
            RequestFailedException { ErrorCode: "ContainerNotFound" } =>
                "checkpoint container not found",
            RequestFailedException storage => Format(
                $"storage unreachable or request refused (status {storage.Status}, {storage.ErrorCode ?? "no error code"})"
            ),
            Azure.Identity.AuthenticationFailedException
            or Azure.Identity.CredentialUnavailableException => "signing key: sign-in failed",
            FormatException or ArgumentException => "a connection string or option is malformed",
            InvalidDataException data => data.Message,
            _ => ex.GetType().Name,
        };

    private static async Task<int> CouldNotRunAsync(
        CliEnvironment env,
        string command,
        string reason
    )
    {
        await env.Error.WriteLineAsync($"custody {command}: could not run: {reason}");
        return ExitCouldNotRun;
    }

    private static string Format(FormattableString text) =>
        text.ToString(CultureInfo.InvariantCulture);
}
