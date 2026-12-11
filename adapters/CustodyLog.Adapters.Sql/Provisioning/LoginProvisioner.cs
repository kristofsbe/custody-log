using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace CustodyLog.Adapters.Sql.Provisioning;

/// <summary>A database login name and its password, both from configuration. The password is never logged.</summary>
public sealed record DatabaseLogin(string Name, string Password)
{
    public override string ToString() => $"DatabaseLogin {{ Name = {Name} }}";
}

/// <summary>
/// Creates or updates the app and verifier logins and users of a migrated custody database and adds
/// them to the <see cref="CustodySchema.AppRole"/> and <see cref="CustodySchema.VerifierRole"/> roles.
/// The roles and their permissions come from the migrations; this only manages principals.
/// Idempotent: an existing login gets the new password, an existing user and membership are kept.
/// </summary>
public static partial class LoginProvisioner
{
    /// <summary>
    /// Run against the custody database as a login with ALTER ANY LOGIN and ALTER ANY USER.
    /// Parameters: <c>@app_login</c>, <c>@app_password</c>, <c>@verifier_login</c>, <c>@verifier_password</c>.
    /// CREATE/ALTER LOGIN take no variables, so the statements are built with QUOTENAME and an escaped literal.
    /// </summary>
    public const string Script = """
        SET NOCOUNT ON;
        SET XACT_ABORT ON;

        DECLARE @principals TABLE (login_name sysname NOT NULL, password nvarchar(128) NOT NULL, role_name sysname NOT NULL);
        INSERT INTO @principals VALUES
            (@app_login, @app_password, N'custody_app'),
            (@verifier_login, @verifier_password, N'custody_verifier');

        DECLARE @login sysname, @password nvarchar(128), @role sysname, @sql nvarchar(max);
        DECLARE principal_cursor CURSOR LOCAL FAST_FORWARD FOR SELECT login_name, password, role_name FROM @principals;
        OPEN principal_cursor;
        FETCH NEXT FROM principal_cursor INTO @login, @password, @role;
        WHILE @@FETCH_STATUS = 0
        BEGIN
            IF DATABASE_PRINCIPAL_ID(@role) IS NULL
                THROW 51001, N'Role missing: apply the migrations before provisioning logins.', 1;

            SET @sql =
                CASE WHEN SUSER_ID(@login) IS NULL THEN N'CREATE' ELSE N'ALTER' END
                + N' LOGIN ' + QUOTENAME(@login)
                + N' WITH PASSWORD = N''' + REPLACE(@password, N'''', N'''''') + N''''
                + CASE WHEN SUSER_ID(@login) IS NULL
                    THEN N', CHECK_POLICY = ON, DEFAULT_DATABASE = ' + QUOTENAME(DB_NAME())
                    ELSE N'' END;
            EXEC sys.sp_executesql @sql;

            IF DATABASE_PRINCIPAL_ID(@login) IS NULL
            BEGIN
                SET @sql = N'CREATE USER ' + QUOTENAME(@login) + N' FOR LOGIN ' + QUOTENAME(@login)
                    + N' WITH DEFAULT_SCHEMA = dbo';
                EXEC sys.sp_executesql @sql;
            END;

            IF IS_ROLEMEMBER(@role, @login) = 0
            BEGIN
                SET @sql = N'ALTER ROLE ' + QUOTENAME(@role) + N' ADD MEMBER ' + QUOTENAME(@login);
                EXEC sys.sp_executesql @sql;
            END;

            FETCH NEXT FROM principal_cursor INTO @login, @password, @role;
        END;
        CLOSE principal_cursor;
        DEALLOCATE principal_cursor;
        """;

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9_]{0,63}$")]
    private static partial Regex LoginName();

    /// <param name="ownerConnectionString">Connection to the custody database with ALTER ANY LOGIN and ALTER ANY USER.</param>
    /// <param name="app">Login for the API and workers (role <see cref="CustodySchema.AppRole"/>).</param>
    /// <param name="verifier">Login for the verifier (role <see cref="CustodySchema.VerifierRole"/>).</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    public static async Task ProvisionAsync(
        string ownerConnectionString,
        DatabaseLogin app,
        DatabaseLogin verifier,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(verifier);
        Validate(app, nameof(app));
        Validate(verifier, nameof(verifier));
        if (string.Equals(app.Name, verifier.Name, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("App and verifier logins must differ.", nameof(verifier));
        }

        await using var connection = new SqlConnection(ownerConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(Script, connection);
        command.Parameters.Add(new SqlParameter("@app_login", app.Name));
        command.Parameters.Add(new SqlParameter("@app_password", app.Password));
        command.Parameters.Add(new SqlParameter("@verifier_login", verifier.Name));
        command.Parameters.Add(new SqlParameter("@verifier_password", verifier.Password));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static void Validate(DatabaseLogin login, string parameterName)
    {
        if (!LoginName().IsMatch(login.Name))
        {
            throw new ArgumentException(
                $"Login name '{login.Name}' is not allowed.",
                parameterName
            );
        }

        if (string.IsNullOrEmpty(login.Password) || login.Password.Length > 128)
        {
            throw new ArgumentException(
                $"Password of '{login.Name}' must be 1-128 characters.",
                parameterName
            );
        }
    }
}
