extern alias api;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using OpenTelemetry.Trace;
using ApiProgram = api::Program;

namespace CustodyLog.Proof.Scenarios.Support;

/// <summary>
/// The API with the same wiring as its Program, on Kestrel at a random loopback port, connected as the app
/// login. Tokens are signed with a key generated for this run only (the stand-in for the identity provider).
/// With <c>captureSpans</c>, the API's tracer provider also exports every finished span to <see cref="Spans"/>.
/// </summary>
internal sealed class ApiHost : WebApplicationFactory<ApiProgram>
{
    private const string Issuer = "custody-log-proof";
    private const string Audience = "custody-log-api";

    private readonly SymmetricSecurityKey _signingKey = new(RandomNumberGenerator.GetBytes(32));
    private readonly string _connectionString;
    private readonly bool _captureSpans;

    public ApiHost(string connectionString, bool captureSpans)
    {
        _connectionString = connectionString;
        _captureSpans = captureSpans;
    }

    /// <summary>Finished spans of the API process (only with <c>captureSpans</c>).</summary>
    public SpanSink Spans { get; } = new();

    /// <summary>Starts Kestrel on a random port.</summary>
    public void Start()
    {
        UseKestrel(0);
        StartServer();
    }

    /// <summary>A client whose requests carry a token for <paramref name="sub"/> with the given units.</summary>
    public HttpClient ClientFor(string sub, params string[] units)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            Token(sub, units)
        );
        return client;
    }

    private string Token(string sub, IEnumerable<string> units)
    {
        var claims = new List<Claim> { new("sub", sub) };
        claims.AddRange(units.Select(unit => new Claim("unit", unit)));
        return new JsonWebTokenHandler().CreateToken(
            new SecurityTokenDescriptor
            {
                Issuer = Issuer,
                Audience = Audience,
                Subject = new ClaimsIdentity(claims),
                SigningCredentials = new SigningCredentials(
                    _signingKey,
                    SecurityAlgorithms.HmacSha256
                ),
            }
        );
    }

    // The factory looks for its manifest in the current directory (the repository root here, as for every
    // scenario), so it would guess a wrong content root; point it at the project folder instead.
    protected override IHost CreateHost(IHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.UseContentRoot(Path.GetFullPath(Path.Combine("app", "CustodyLog.Api")));
        return base.CreateHost(builder);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.UseEnvironment("Proof");
        builder.UseSetting("ConnectionStrings:Custody", _connectionString);
        builder.UseSetting("Logging:LogLevel:Default", "Warning");
        builder.ConfigureTestServices(services =>
        {
            services.PostConfigure<JwtBearerOptions>(
                JwtBearerDefaults.AuthenticationScheme,
                options =>
                {
                    options.TokenValidationParameters.ValidIssuer = Issuer;
                    options.TokenValidationParameters.ValidAudience = Audience;
                    options.TokenValidationParameters.IssuerSigningKey = _signingKey;
                }
            );
            if (_captureSpans)
            {
                services.ConfigureOpenTelemetryTracerProvider(tracing =>
                    tracing.AddInMemoryExporter(Spans)
                );
            }
        });
    }
}

/// <summary>A thread-safe collection the in-memory exporter adds finished spans to.</summary>
internal sealed class SpanSink : ICollection<Activity>
{
    private readonly List<Activity> _spans = [];
    private readonly Lock _lock = new();

    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _spans.Count;
            }
        }
    }

    public bool IsReadOnly => false;

    /// <summary>A copy of the spans finished so far.</summary>
    public IReadOnlyList<Activity> Snapshot()
    {
        lock (_lock)
        {
            return [.. _spans];
        }
    }

    public void Add(Activity item)
    {
        lock (_lock)
        {
            _spans.Add(item);
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _spans.Clear();
        }
    }

    public bool Contains(Activity item)
    {
        lock (_lock)
        {
            return _spans.Contains(item);
        }
    }

    public void CopyTo(Activity[] array, int arrayIndex)
    {
        lock (_lock)
        {
            _spans.CopyTo(array, arrayIndex);
        }
    }

    public bool Remove(Activity item)
    {
        lock (_lock)
        {
            return _spans.Remove(item);
        }
    }

    public IEnumerator<Activity> GetEnumerator() => Snapshot().GetEnumerator();

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() =>
        GetEnumerator();
}
