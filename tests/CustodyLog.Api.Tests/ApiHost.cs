using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using CustodyLog.Adapters.Sql;
using CustodyLog.Adapters.Sql.Commands;
using CustodyLog.Testing;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

[assembly: AssemblyFixture(typeof(DatabaseFixture))]

namespace CustodyLog.Api.Tests;

/// <summary>
/// The API hosted in memory against one test database, connected as the app login (role
/// <c>custody_app</c>, not sa). Tokens are signed with a key generated for this test run only.
/// </summary>
internal sealed class ApiHost : WebApplicationFactory<Program>
{
    private const string Issuer = "custody-log-tests";
    private const string Audience = "custody-log-api";
    private static readonly SymmetricSecurityKey SigningKey = new(
        RandomNumberGenerator.GetBytes(32)
    );

    private readonly string _connectionString;
    private readonly IInterceptor? _interceptor;

    /// <param name="database">The test database (app login).</param>
    /// <param name="interceptor">Test-only EF Core interceptor added to the API's context (never in Program).</param>
    public ApiHost(CustodyDatabase database, IInterceptor? interceptor = null)
    {
        ArgumentNullException.ThrowIfNull(database);
        Database = database;
        _connectionString = database.AppConnectionString;
        _interceptor = interceptor;
    }

    /// <summary>A host without a database (enough for the OpenAPI document).</summary>
    public ApiHost() => _connectionString = "Server=localhost,1;Connect Timeout=1";

    public CustodyDatabase? Database { get; }

    /// <summary>A client whose requests carry a token for <paramref name="sub"/>.</summary>
    public HttpClient ClientFor(string? sub, IEnumerable<string>? units = null, string? role = null)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            Token(sub, units, role)
        );
        return client;
    }

    /// <summary>A signed token with the given claims.</summary>
    public static string Token(string? sub, IEnumerable<string>? units = null, string? role = null)
    {
        var claims = new List<Claim>();
        if (sub is not null)
        {
            claims.Add(new Claim("sub", sub));
        }

        claims.AddRange((units ?? []).Select(unit => new Claim("unit", unit)));
        if (role is not null)
        {
            claims.Add(new Claim("role", role));
        }

        return new JsonWebTokenHandler().CreateToken(
            new SecurityTokenDescriptor
            {
                Issuer = Issuer,
                Audience = Audience,
                Subject = new ClaimsIdentity(claims),
                SigningCredentials = new SigningCredentials(
                    SigningKey,
                    SecurityAlgorithms.HmacSha256
                ),
            }
        );
    }

    /// <summary>The application transactions over a fresh app-login context (the expiry worker's path).</summary>
    public CustodyCommands Commands(out CustodyDbContext context)
    {
        context = Database!.CreateAppContext();
        return new CustodyCommands(context);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.UseEnvironment("Testing");
        builder.UseSetting("ConnectionStrings:Custody", _connectionString);
        builder.ConfigureTestServices(services =>
        {
            services.PostConfigure<JwtBearerOptions>(
                JwtBearerDefaults.AuthenticationScheme,
                options =>
                {
                    options.TokenValidationParameters.ValidIssuer = Issuer;
                    options.TokenValidationParameters.ValidAudience = Audience;
                    options.TokenValidationParameters.IssuerSigningKey = SigningKey;
                }
            );
            if (_interceptor is { } interceptor)
            {
                services.ConfigureDbContext<CustodyDbContext>(options =>
                    options.AddInterceptors(interceptor)
                );
            }
        });
    }
}
