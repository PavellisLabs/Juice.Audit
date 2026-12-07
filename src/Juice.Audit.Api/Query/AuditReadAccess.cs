#if NET7_0_OR_GREATER
// Endpoint filters are ASP.NET Core 7+; the collector, the one user, is net10.
using System.Security.Claims;
using System.Text.Json;
using Finbuckle.MultiTenant;
using Finbuckle.MultiTenant.Abstractions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Juice.Audit.Api.Query
{
    /// <summary>
    /// Who may read the audit records the read API serves (W-63): one of <see cref="RequiredRoles"/>, and only the tenant the token names
    /// (<see cref="TenantClaim"/>), or every tenant with one of <see cref="AllTenantsRoles"/>. A single-tenant deployment
    /// (<see cref="SingleTenant"/>, W-60) checks the role only.
    /// </summary>
    internal class AuditReadAccess
    {
        /// <summary>
        /// The caller must hold one of these roles. None: no check at all, role or tenant, as before 10.8.0 (the collector warns at
        /// startup; required from 11.0).
        /// </summary>
        public string[] RequiredRoles { get; set; } = Array.Empty<string>();

        /// <summary>
        /// Where the roles are: a claim (<c>roles</c>), or a path into a JSON claim, such as Keycloak's client roles
        /// <c>resource_access.juice-platform.roles</c>.
        /// </summary>
        public string RoleClaim { get; set; } = "roles";

        /// <summary>The claim naming the caller's tenant.</summary>
        public string TenantClaim { get; set; } = "platform_tenant";

        /// <summary>A caller whose token names no tenant reads every tenant with one of these roles; without one, nothing.</summary>
        public string[] AllTenantsRoles { get; set; } = Array.Empty<string>();

        /// <summary>One tenant in the deployment, shown nowhere (W-60): no tenant check.</summary>
        public bool SingleTenant { get; set; }

        /// <summary>The caller's roles, from <see cref="RoleClaim"/>.</summary>
        internal IEnumerable<string> Roles(ClaimsPrincipal user)
        {
            var path = RoleClaim.Split('.');
            foreach (var claim in user.FindAll(path[0]))
            {
                if (path.Length == 1)
                {
                    yield return claim.Value;
                    continue;
                }
                JsonElement value;
                try
                {
                    value = JsonDocument.Parse(claim.Value).RootElement;
                }
                catch (JsonException)
                {
                    continue;
                }
                // Every step must be found: a path ending early yields nothing, never the array it stopped at.
                var found = path.Skip(1).All(name => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out value));
                if (found && value.ValueKind == JsonValueKind.Array)
                {
                    foreach (var role in value.EnumerateArray().Where(r => r.ValueKind == JsonValueKind.String))
                    {
                        yield return role.GetString() ?? "";
                    }
                }
            }
        }
    }

    internal static class AuditReadAccessExtensions
    {
        /// <summary>The read API's tenant, set per request by <see cref="RequireReadAccess{TBuilder}"/>; the root when unset.</summary>
        public static IServiceCollection AddAuditReadTenant(this IServiceCollection services)
            => services.AddScoped<IMultiTenantContextAccessor, ReadTenant>();

        /// <summary>
        /// Refuses (403) a caller without a required role, or a tenant it may not read; otherwise reads as the caller's tenant, so
        /// <c>AuditDbContext</c> filters every endpoint (lists, details, traces, overview). Needs <see cref="AddAuditReadTenant"/>.
        /// </summary>
        public static TBuilder RequireReadAccess<TBuilder>(this TBuilder builder, AuditReadAccess access)
            where TBuilder : IEndpointConventionBuilder
            => builder.AddEndpointFilter(async (context, next) =>
            {
                if (access.RequiredRoles.Length == 0)
                {
                    return await next(context);
                }
                var http = context.HttpContext;
                var roles = access.Roles(http.User).ToHashSet(StringComparer.Ordinal);
                if (!access.RequiredRoles.Any(roles.Contains))
                {
                    return Forbidden("The caller has no role that may read audit records.");
                }
                if (!access.SingleTenant)
                {
                    if (http.User.FindFirst(access.TenantClaim)?.Value is { Length: > 0 } tenant)
                    {
                        if (http.Request.Query["tenant"] is { Count: > 0 } asked && asked.ToString() != tenant)
                        {
                            return Forbidden("The caller may read its own tenant's records only.");
                        }
                        ((ReadTenant)http.RequestServices.GetRequiredService<IMultiTenantContextAccessor>()).Set(tenant);
                    }
                    else if (!access.AllTenantsRoles.Any(roles.Contains))
                    {
                        return Forbidden("The caller's token names no tenant, and it has no role that reads every tenant.");
                    }
                }
                return await next(context);
            });

        private static IResult Forbidden(string detail)
            => Results.Problem(title: "Forbidden", detail: detail, statusCode: StatusCodes.Status403Forbidden);

        private sealed class ReadTenant : IMultiTenantContextAccessor
        {
            public IMultiTenantContext MultiTenantContext { get; private set; } = new MultiTenantContext<TenantInfo>();

            public void Set(string tenant)
                => MultiTenantContext = new MultiTenantContext<TenantInfo> { TenantInfo = new TenantInfo { Id = tenant, Identifier = tenant } };
        }
    }
}
#endif
