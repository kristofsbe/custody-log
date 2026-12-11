using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace CustodyLog.Adapters.Sql.Provisioning;

/// <summary>
/// A database user for a directory principal (a managed identity, by its display name) and the custody role
/// it joins: <see cref="CustodySchema.AppRole"/> or <see cref="CustodySchema.VerifierRole"/>.
/// </summary>
public sealed record ExternalPrincipal(string Name, string Role);

/// <summary>
/// The managed-identity counterpart of <see cref="LoginProvisioner"/> for Azure SQL: contained users
/// <c>FROM EXTERNAL PROVIDER</c> (no logins, no passwords) added to the roles from the migrations.
/// Idempotent: an existing user and membership are kept. The script must run in the custody database as a
/// directory principal with ALTER ANY USER (the server's directory admin).
/// </summary>
public static partial class ExternalUserProvisioner
{
    // Managed identity names in Azure: letters, digits, '-' and '_', starting with a letter or digit.
    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_-]{0,127}$", RegexOptions.CultureInvariant)]
    private static partial Regex PrincipalName();

    /// <summary>
    /// The T-SQL script for <paramref name="principals"/>. Names are validated, then written as bracketed
    /// identifiers and N'' literals; the script takes no parameters, so it can be reviewed and run by hand.
    /// </summary>
    /// <exception cref="ArgumentException">No principals, a name is not allowed or repeated, or a role is not a custody role.</exception>
    public static string Script(IReadOnlyCollection<ExternalPrincipal> principals)
    {
        ArgumentNullException.ThrowIfNull(principals);
        if (principals.Count == 0)
        {
            throw new ArgumentException("No principals to provision.", nameof(principals));
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var principal in principals)
        {
            ArgumentNullException.ThrowIfNull(principal, nameof(principals));
            if (!PrincipalName().IsMatch(principal.Name))
            {
                throw new ArgumentException(
                    $"Principal name '{principal.Name}' is not allowed.",
                    nameof(principals)
                );
            }

            if (principal.Role is not (CustodySchema.AppRole or CustodySchema.VerifierRole))
            {
                throw new ArgumentException(
                    $"Role '{principal.Role}' is not a custody role.",
                    nameof(principals)
                );
            }

            if (!seen.Add(principal.Name))
            {
                throw new ArgumentException(
                    $"Principal '{principal.Name}' is listed twice.",
                    nameof(principals)
                );
            }
        }

        var script = new StringBuilder();
        script.Append("SET NOCOUNT ON;\nSET XACT_ABORT ON;\n");
        foreach (var role in principals.Select(p => p.Role).Distinct(StringComparer.Ordinal))
        {
            script.Append(
                CultureInfo.InvariantCulture,
                $"IF DATABASE_PRINCIPAL_ID({Literal(role)}) IS NULL\n    THROW 51001, N'Role missing: apply the migrations before provisioning users.', 1;\n"
            );
        }

        foreach (var principal in principals)
        {
            var name = Literal(principal.Name);
            var user = Identifier(principal.Name);
            script.Append(
                CultureInfo.InvariantCulture,
                $"IF DATABASE_PRINCIPAL_ID({name}) IS NULL\n    CREATE USER {user} FROM EXTERNAL PROVIDER WITH DEFAULT_SCHEMA = dbo;\n"
            );
            script.Append(
                CultureInfo.InvariantCulture,
                $"IF IS_ROLEMEMBER({Literal(principal.Role)}, {name}) = 0\n    ALTER ROLE {Identifier(principal.Role)} ADD MEMBER {user};\n"
            );
        }

        return script.ToString();
    }

    /// <summary>Runs <see cref="Script"/> over <paramref name="ownerConnectionString"/>.</summary>
    public static async Task ProvisionAsync(
        string ownerConnectionString,
        IReadOnlyCollection<ExternalPrincipal> principals,
        CancellationToken cancellationToken = default
    )
    {
        var script = Script(principals);
        await using var connection = new SqlConnection(ownerConnectionString);
        await connection.OpenAsync(cancellationToken);
#pragma warning disable CA2100 // Built from validated names, quoted as identifiers and literals.
        await using var command = new SqlCommand(script, connection);
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static string Identifier(string name) =>
        "[" + name.Replace("]", "]]", StringComparison.Ordinal) + "]";

    private static string Literal(string value) =>
        "N'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
}
