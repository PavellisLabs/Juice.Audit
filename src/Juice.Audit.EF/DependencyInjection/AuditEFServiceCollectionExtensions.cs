using Juice.Audit.Domain;
using Juice.Audit.Domain.AccessLogAggregate;
using Juice.Audit.Domain.DataAuditAggregate;
using Juice.Audit.EF;
using Juice.Audit.EF.Repositories;
using Juice.EF;
using Juice.EF.Migrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;

namespace Microsoft.Extensions.DependencyInjection
{
    public static class AuditEFServiceCollectionExtensions
    {
        /// <summary>
        /// GSS encryption off unless the connection string sets it. Npgsql's default (Prefer) asks the native GSSAPI library for a Kerberos
        /// context on every new physical connection, and that call has crashed .NET hosts with SIGSEGV on Alpine with krb5-libs, which the
        /// collector image installs (#71). Npgsql 10 added the probe. Kerberos authentication, if the server asks for it, is unaffected.
        /// </summary>
        internal static string? WithoutGssProbe(string? connectionString)
        {
#if NET10_0_OR_GREATER
            if (string.IsNullOrEmpty(connectionString))
            {
                return connectionString;
            }
            var given = new System.Data.Common.DbConnectionStringBuilder { ConnectionString = connectionString };
            if (given.Keys.Cast<string>().Any(k => k.Replace(" ", "").Equals("GssEncryptionMode", StringComparison.OrdinalIgnoreCase)))
            {
                return connectionString;
            }
            return new Npgsql.NpgsqlConnectionStringBuilder(connectionString) { GssEncryptionMode = Npgsql.GssEncryptionMode.Disable }.ConnectionString;
#else
            // Npgsql before 10 has no GSS encryption, and so no probe.
            return connectionString;
#endif
        }

        public static IServiceCollection AddAuditDbContext(this IServiceCollection services, IConfiguration configuration,
            Action<DbOptions>? configureOptions = default)
        {
            services.AddScoped(p =>
            {
                var options = new DbOptions<AuditDbContext> { DatabaseProvider = "SqlServer", Schema = "Audit" };
                configureOptions?.Invoke(options);
                return options;
            });

            var dbOptions = services.BuildServiceProvider().GetRequiredService<DbOptions<AuditDbContext>>();
            var provider = dbOptions.DatabaseProvider;
            var schema = dbOptions.Schema;
            var connectionName = dbOptions.ConnectionName ??
                provider switch
                {
                    "PostgreSQL" => "PostgreConnection",
                    "SqlServer" => "SqlServerConnection",
                    _ => throw new NotSupportedException($"Unsupported provider: {provider}")
                };

            services.AddPooledDbContextFactory<AuditDbContext>((serviceProvider, options) =>
            {
                switch (provider)
                {
                    case "PostgreSQL":
                        AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);
                        options.UseNpgsql(
                           WithoutGssProbe(configuration.GetConnectionString(connectionName)),
                            x =>
                            {
                                x.MigrationsHistoryTable("__EFAuditMigrationsHistory", schema);
                                x.MigrationsAssembly("Juice.Audit.EF.PostgreSQL");
                            });
                        break;

                    case "SqlServer":
                        options.UseSqlServer(
                            configuration.GetConnectionString(connectionName),
                        x =>
                        {
                            x.MigrationsHistoryTable("__EFAuditMigrationsHistory", schema);
                            x.MigrationsAssembly("Juice.Audit.EF.SqlServer");
                            // The collector writes batches of hundreds of rows: SQL Server's default of 42 rows per
                            // command would take a dozen round trips for one batch. EF still splits a command at the
                            // provider's 2100 parameter limit (SC-003).
                            x.MaxBatchSize(1000);
                        });
                        break;
                    default:
                        throw new NotSupportedException($"Unsupported provider: {provider}");
                }
                options
                    .ReplaceService<IMigrationsAssembly, DbSchemaAwareMigrationAssembly>()
                ;
#if NET9_0_OR_GREATER
                // Intentionally ignore this warning as we are aware of the pending model changes and will handle them appropriately.
                options.ConfigureWarnings(warnings =>
                {
                    warnings.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.PendingModelChangesWarning);
                });
#endif
            });

            services.AddScoped<AuditDbContextScopedFactory>();
            services.AddScoped(sp => sp.GetRequiredService<AuditDbContextScopedFactory>().CreateDbContext());

            return services;
        }

        public static IServiceCollection AddEFAuditRepos(this IServiceCollection services)
        {
            services.AddScoped<IDataAuditRepository, DataAuditRepository>();
            services.AddScoped<IAccessLogRepository, AccessLogRepository>();
            services.AddScoped<IAuditBatchStore, AuditBatchStore>();
            services.AddSingleton<IAuditWriteErrorClassifier, AuditWriteErrorClassifier>();
            return services;
        }
    }
}
