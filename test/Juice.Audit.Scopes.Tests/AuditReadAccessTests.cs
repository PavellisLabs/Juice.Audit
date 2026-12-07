using System.Security.Claims;
using Finbuckle.MultiTenant;
using Finbuckle.MultiTenant.Abstractions;
using FluentAssertions;
using Juice.Audit.Api.Query;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Juice.Audit.Scopes.Tests
{
    /// <summary>
    /// Who may read audit records (W-63): the read access filter in front of a probe endpoint that answers the tenant it reads as.
    /// That <c>AuditDbContext</c> then filters every read by that tenant is <c>Juice.Audit.Tests.AuditQueryTests</c>' (a real database).
    /// </summary>
    public class AuditReadAccessTests
    {
        private const string Root = "(root)";

        private static AuditReadAccess Access(Action<AuditReadAccess>? configure = null)
        {
            var access = new AuditReadAccess { RequiredRoles = ["admin"], AllTenantsRoles = ["platform-admin"] };
            configure?.Invoke(access);
            return access;
        }

        /// <summary>The probe's answer: the status, and for 200 the tenant it read as.</summary>
        private static async Task<(int Status, string? Tenant)> ReadAsync(AuditReadAccess access, ClaimsPrincipal user, string query = "")
        {
            var builder = WebApplication.CreateBuilder();
            builder.Services.AddAuditReadTenant();
            await using var app = builder.Build();
            app.MapGet("/probe", (IMultiTenantContextAccessor tenant) => tenant.MultiTenantContext.TenantInfo?.Id ?? Root)
                .RequireReadAccess(access);
            var endpoint = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>().Single();
            using var scope = app.Services.CreateScope();
            var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider, User = user };
            http.Request.Method = "GET";
            http.Request.Path = "/probe";
            http.Request.QueryString = new QueryString(query);
            http.SetEndpoint(endpoint);
            http.Response.Body = new MemoryStream();
            await endpoint.RequestDelegate!(http);
            http.Response.Body.Position = 0;
            var body = await new StreamReader(http.Response.Body).ReadToEndAsync();
            return (http.Response.StatusCode, http.Response.StatusCode == 200 ? body : null);
        }

        private static ClaimsPrincipal User(params (string Type, string Value)[] claims)
            => new(new ClaimsIdentity(claims.Select(c => new Claim(c.Type, c.Value)), "test"));

        [Fact]
        public async Task A_caller_without_a_required_role_is_refused()
        {
            (await ReadAsync(Access(), User(("roles", "viewer"), ("platform_tenant", "a")))).Status.Should().Be(403);
            (await ReadAsync(Access(), User(("roles", "admin"), ("platform_tenant", "a")))).Should().Be((200, "a"));
        }

        [Fact]
        public async Task Client_roles_are_read_from_a_path_into_a_json_claim_and_another_clients_dont_count()
        {
            var access = Access(a => a.RoleClaim = "resource_access.juice-platform.roles");
            static ClaimsPrincipal WithClientRoles(string client, string role)
                => User(("resource_access", System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    [client] = new { roles = new[] { role } },
                    ["account"] = new { roles = new[] { "manage-account" } },
                })), ("platform_tenant", "a"));

            (await ReadAsync(access, WithClientRoles("juice-platform", "admin"))).Should().Be((200, "a"));
            (await ReadAsync(access, WithClientRoles("grafana", "admin"))).Status.Should().Be(403);
            (await ReadAsync(access, User(("resource_access", "not json"), ("platform_tenant", "a")))).Status.Should().Be(403);
            // A path found only part way yields no roles, not the array it stopped at.
            (await ReadAsync(access, User(("resource_access", """{"juice-platform":["admin"]}"""), ("platform_tenant", "a")))).Status.Should().Be(403);
            (await ReadAsync(access, User(("resource_access", """["admin"]"""), ("platform_tenant", "a")))).Status.Should().Be(403);
        }

        [Fact]
        public async Task A_caller_reads_its_own_tenant_and_may_not_ask_for_another()
        {
            var user = User(("roles", "admin"), ("platform_tenant", "a"));

            (await ReadAsync(Access(), user, "?tenant=a")).Should().Be((200, "a"));
            (await ReadAsync(Access(), user, "?tenant=b")).Status.Should().Be(403);
        }

        [Fact]
        public async Task A_token_naming_no_tenant_reads_every_tenant_only_with_an_all_tenants_role()
        {
            (await ReadAsync(Access(), User(("roles", "admin")))).Status.Should().Be(403);
            (await ReadAsync(Access(), User(("roles", "admin"), ("roles", "platform-admin")))).Should().Be((200, Root));
        }

        [Fact]
        public async Task A_single_tenant_deployment_checks_the_role_only()
        {
            var access = Access(a => a.SingleTenant = true);

            (await ReadAsync(access, User(("roles", "admin")))).Should().Be((200, Root));
            (await ReadAsync(access, User(("roles", "admin"), ("platform_tenant", "a")))).Should().Be((200, Root));
            (await ReadAsync(access, User(("roles", "viewer")))).Status.Should().Be(403);
        }

        [Fact]
        public async Task Without_required_roles_nothing_is_checked_as_before()
        {
            var access = Access(a => a.RequiredRoles = []);

            (await ReadAsync(access, User())).Should().Be((200, Root));
            (await ReadAsync(access, User(("platform_tenant", "a")), "?tenant=b")).Should().Be((200, Root));
        }
    }
}
