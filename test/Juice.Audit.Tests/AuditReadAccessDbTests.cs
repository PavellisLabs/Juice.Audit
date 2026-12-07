using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using FluentAssertions;
using Juice.Audit.Api.Query;
using Juice.Audit.Domain.AccessLogAggregate;
using Juice.Audit.Domain.DataAuditAggregate;
using Juice.Audit.EF;
using Juice.EF.Extensions;
using Juice.XUnit;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Juice.Audit.Tests
{
    /// <summary>
    /// The read access (W-63) over a real database: a caller whose token names tenant A reads A's records only, on every endpoint
    /// (lists, details by id, traces, overview); a caller with an all-tenants role reads both. Requires
    /// <c>ConnectionStrings__PostgreConnection</c>, like <see cref="AuditQueryTests"/>.
    /// </summary>
    [Collection(DatabaseCollection.Name)]
    public class AuditReadAccessDbTests
    {
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        [IgnoreOnCIFact(DisplayName = "A caller reads its tenant's records only, on every read endpoint")]
        public async Task A_tenant_reads_only_its_records_on_every_endpointAsync()
        {
            await using var app = await StartAsync();
            var run = Guid.NewGuid().ToString("N")[..12];
            var user = $"t-{run}";
            var trace = Guid.NewGuid().ToString("N");
            var at = DateTimeOffset.UtcNow.AddMinutes(-5);
            Guid aLog, bLog, bChange;
            using (var scope = app.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
                AccessLog Log(string tenant)
                {
                    var log = new AccessLog("GET /orders", user, tenant) { DateTime = at };
                    log.SetRequestInfo(new RequestInfo("GET", "/orders", null, null, null, "https", null, trace, "localhost"));
                    log.SetServerInfo(new ServerInfo("machine", "os", "1.0", $"app-{run}"));
                    log.UpdateResponseInfo(r => r.SetResponseInfo(200, "", 5));
                    return log;
                }
                DataAudit Change(string tenant) => new(user, at, "Inserted", "db", "app", $"orders_{run}", "{}", "{}", trace, tenant);
                var a = Log("a");
                var b = Log("b");
                var bData = Change("b");
                db.AccessLogs.AddRange(a, b);
                db.AuditEntries.AddRange(Change("a"), bData);
                await db.SaveChangesAsync();
                (aLog, bLog, bChange) = (a.Id, b.Id, bData.Id);
            }
            var window = $"from={Uri.EscapeDataString(at.AddMinutes(-1).ToString("O"))}&to={Uri.EscapeDataString(at.AddMinutes(1).ToString("O"))}";

            using var tenantA = Client(app, "roles=admin;platform_tenant=a");
            Ids(await GetAsync(tenantA, $"/api/audit/access-logs?{window}&user={user}")).Should().Equal(aLog);
            (await GetAsync(tenantA, $"/api/audit/data-changes?{window}&table=orders_{run}")).GetProperty("items").GetArrayLength().Should().Be(1);
            (await tenantA.GetAsync($"/api/audit/access-logs/{bLog}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await tenantA.GetAsync($"/api/audit/data-changes/{bChange}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            var traced = await GetAsync(tenantA, $"/api/audit/traces/{trace}");
            traced.GetProperty("accessLogs").GetArrayLength().Should().Be(1);
            traced.GetProperty("dataChanges").GetArrayLength().Should().Be(1);
            (await GetAsync(tenantA, $"/api/audit/overview?{window}")).GetProperty("apps").EnumerateArray()
                .Should().Contain(x => x.GetProperty("name").GetString() == $"app-{run}" && x.GetProperty("count").GetInt32() == 1);

            using var everyTenant = Client(app, "roles=admin,platform-admin");
            Ids(await GetAsync(everyTenant, $"/api/audit/access-logs?{window}&user={user}")).Should().BeEquivalentTo(new[] { aLog, bLog });
            (await everyTenant.GetAsync($"/api/audit/access-logs/{bLog}")).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        private static Guid[] Ids(JsonElement page) => page.GetProperty("items").EnumerateArray().Select(r => r.GetProperty("id").GetGuid()).ToArray();

        private static HttpClient Client(WebApplication app, string claims)
        {
            var client = app.GetTestClient();
            client.DefaultRequestHeaders.Add(ClaimsHandler.Header, claims);
            return client;
        }

        private static async Task<JsonElement> GetAsync(HttpClient client, string url)
        {
            var response = await client.GetAsync(url);
            var body = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.OK, body);
            return JsonSerializer.Deserialize<JsonElement>(body, Json);
        }

        private static async Task<WebApplication> StartAsync()
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            builder.Services.AddAuditDbContext(builder.Configuration, options => options.DatabaseProvider = "PostgreSQL");
            builder.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, ClaimsHandler>("test", _ => { });
            builder.Services.AddAuthorization();
            builder.Services.AddAuditReadTenant();

            var app = builder.Build();
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapJuiceAudit().RequireReadAccess(new AuditReadAccess { RequiredRoles = ["admin"], AllTenantsRoles = ["platform-admin"] });

            using (var scope = app.Services.CreateScope())
            {
                await scope.ServiceProvider.GetRequiredService<AuditDbContext>().MigrateAsync();
            }
            await app.StartAsync();
            return app;
        }

        /// <summary>The caller's claims from a header: <c>roles=a,b;platform_tenant=t</c>.</summary>
        private sealed class ClaimsHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
            : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
        {
            public const string Header = "X-Test-Claims";

            protected override Task<AuthenticateResult> HandleAuthenticateAsync()
            {
                var claims = Request.Headers[Header].ToString().Split(';', StringSplitOptions.RemoveEmptyEntries)
                    .Select(pair => pair.Split('=', 2))
                    .SelectMany(pair => pair[1].Split(',').Select(value => new Claim(pair[0], value)));
                return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(
                    new ClaimsPrincipal(new ClaimsIdentity(claims, "test")), "test")));
            }
        }
    }
}
