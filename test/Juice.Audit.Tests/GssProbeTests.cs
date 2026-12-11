using Finbuckle.MultiTenant.Abstractions;
using Juice.Audit.EF;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Juice.Audit.Tests
{
    /// <summary>
    /// On PostgreSQL the collector connects without Npgsql's GSS encryption probe, which crashed .NET hosts on Alpine with krb5 (#71).
    /// No database: the connection string is read from the context EF builds, never opened.
    /// </summary>
    public class GssProbeTests
    {
        [Theory]
        [InlineData("Host=db;Database=audit;Username=audit;Password=secret", "Disable")]
#if NET10_0
        // A deployment that sets it keeps it (the key exists from Npgsql 10).
        [InlineData("Host=db;Database=audit;GSS Encryption Mode=Prefer", "Prefer")]
#endif
        public void PostgreSQL_connects_without_the_gss_probe_unless_the_connection_string_sets_it(string given, string expected)
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:PostgreConnection"] = given }).Build();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IMultiTenantContextAccessor>(new MultiTenantDbContextTests.StubMultiTenantContextAccessor());
            services.AddAuditDbContext(configuration, options => options.DatabaseProvider = "PostgreSQL");
            using var sp = services.BuildServiceProvider();
            using var scope = sp.CreateScope();

            var used = new NpgsqlConnectionStringBuilder(scope.ServiceProvider.GetRequiredService<AuditDbContext>().Database.GetConnectionString());
#if NET10_0
            Assert.Equal(expected, used.GssEncryptionMode.ToString());
#else
            // Npgsql before 10 has no GSS encryption: the string goes through unchanged.
            Assert.Equal(new NpgsqlConnectionStringBuilder(given).ConnectionString, used.ConnectionString);
            _ = expected;
#endif
            Assert.Equal("db", used.Host);
        }
    }
}
