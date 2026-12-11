using System.Security.Claims;
using CustodyLog.Core.Handovers;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;

namespace CustodyLog.Api;

/// <summary>Names used in configuration.</summary>
internal static class ApiSettings
{
    /// <summary><c>ConnectionStrings:Custody</c>: the app login (role <c>custody_app</c>), never the owner.</summary>
    public const string ConnectionStringName = "Custody";
}

/// <summary>
/// JWT bearer authentication. The token settings (issuer, audiences, signing keys) are bound from
/// <c>Authentication:Schemes:Bearer</c>, which <c>dotnet user-jwts</c> writes for local development.
/// Claim names are used as sent (<c>sub</c>, <c>unit</c>, <c>role</c>); a token whose <c>sub</c> is not a
/// valid person id is rejected with 401.
/// </summary>
internal static class Authentication
{
    public const string SubjectClaim = "sub";
    public const string UnitClaim = "unit";
    public const string RoleClaim = "role";
    public const string AuditorRole = "auditor";

    public static IServiceCollection AddCustodyAuthentication(this IServiceCollection services)
    {
        services
            .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options =>
            {
                options.MapInboundClaims = false;
                options.TokenValidationParameters.NameClaimType = SubjectClaim;
                options.TokenValidationParameters.RoleClaimType = RoleClaim;
                options.Events = new JwtBearerEvents
                {
                    OnTokenValidated = context =>
                    {
                        if (context.Principal is null || !TryGetCaller(context.Principal, out _))
                        {
                            context.Fail("The sub claim is not a valid person id.");
                        }

                        return Task.CompletedTask;
                    },
                };
            });
        services.AddAuthorization(options =>
            options.FallbackPolicy = new AuthorizationPolicyBuilder()
                .RequireAuthenticatedUser()
                .Build()
        );
        return services;
    }

    /// <summary>
    /// The caller: exactly one <c>sub</c> that matches the person id pattern, and the <c>unit</c> claims that
    /// match the unit id pattern (others are ignored). Comparisons are ordinal and case-sensitive.
    /// </summary>
    public static bool TryGetCaller(ClaimsPrincipal user, out Caller caller)
    {
        ArgumentNullException.ThrowIfNull(user);
        caller = Caller.Person("");
        var subjects = user.FindAll(SubjectClaim).ToList();
        if (subjects.Count != 1 || !HandoverTargetKinds.IsValidId(subjects[0].Value))
        {
            return false;
        }

        var units = new HashSet<string>(StringComparer.Ordinal);
        foreach (var unit in user.FindAll(UnitClaim))
        {
            if (HandoverTargetKinds.IsValidId(unit.Value))
            {
                units.Add(unit.Value);
            }
        }

        caller = new Caller(subjects[0].Value, units);
        return true;
    }

    /// <summary>The caller of an authenticated request (the token was checked by <see cref="TryGetCaller"/>).</summary>
    public static Caller GetCaller(this ClaimsPrincipal user) =>
        TryGetCaller(user, out var caller)
            ? caller
            : throw new InvalidOperationException("The request has no valid subject.");

    /// <summary>True when a <c>role</c> claim equals <c>auditor</c> (ordinal, case-sensitive).</summary>
    public static bool IsAuditor(this ClaimsPrincipal user)
    {
        ArgumentNullException.ThrowIfNull(user);
        return user.FindAll(RoleClaim)
            .Any(claim => string.Equals(claim.Value, AuditorRole, StringComparison.Ordinal));
    }
}
