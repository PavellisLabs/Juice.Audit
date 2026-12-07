using Grpc.Net.ClientFactory;
using Juice.Audit.Api.NotificationHandlers;
using Juice.Audit.Collector;
using Juice.Audit.Domain;
using Juice.Audit.Api.Scopes;
using Juice.Domain.Events;
using Juice.EF;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection
{
    /// <summary>Where the audit records go, as <c>Audit:Mode</c> names it.</summary>
    public enum AuditMode
    {
        /// <summary>To a separate audit service: access records over gRPC, data changes through the app's broker.</summary>
        Remote,

        /// <summary>
        /// To the app's own audit database, with no broker and no separate service: access records by the in-process
        /// exporter, data changes through the outbox and the local transport.
        /// </summary>
        InProcess
    }

    public static class ApiAuditServiceCollectionExtensions
    {
        /// <summary>The configuration key that picks the mode. It has no default.</summary>
        public const string AuditModeKey = "Audit:Mode";

        /// <summary>The collector's address in remote mode, unless the gRPC client options set it.</summary>
        public const string AuditGrpcAddressKey = "Audit:Grpc:Address";

        /// <summary>
        /// Remote only: the key sent in the <c>x-api-key</c> header of every call, for a collector that requires one
        /// (<c>Collector:Grpc:ApiKeys</c>). Empty means none.
        /// </summary>
        public const string AuditGrpcApiKeyKey = "Audit:Grpc:ApiKey";

        /// <summary>
        /// Audit in the mode <c>Audit:Mode</c> names, so an app switches by configuration, with no code change:
        /// <c>InProcess</c> is <see cref="ConfigureAuditDefault"/> (the app's audit database); <c>Remote</c> is
        /// <see cref="ConfigureAuditGrpcClient"/> with the collector at <c>Audit:Grpc:Address</c> and the key in
        /// <c>Audit:Grpc:ApiKey</c>. The mode has no default: a missing or unknown value fails here, so a remote app
        /// can't fall into in-process mode by a missing setting. Use with <c>UseAudit()</c>.
        /// <para>An app whose data changes go through its outbox uses <c>AddAuditPipeline&lt;TContext&gt;()</c>
        /// (Juice.Audit.Messaging) instead, which calls this: use one or the other, not both.</para>
        /// </summary>
        /// <param name="configureDb">In-process only: the audit database (provider, schema, connection name).</param>
        /// <param name="configureGrpcClient">Remote only: applied after <c>Audit:Grpc:*</c>; it may set the address.</param>
        public static IServiceCollection AddJuiceAudit(this IServiceCollection services, IConfiguration configuration,
            Action<DbOptions>? configureDb = default, Action<GrpcClientFactoryOptions>? configureGrpcClient = default)
        {
            if (ReadAuditMode(configuration) == AuditMode.InProcess)
            {
                return services.ConfigureAuditDefault(configuration, configureDb);
            }

            var address = configuration[AuditGrpcAddressKey];
            var apiKey = configuration[AuditGrpcApiKeyKey];
            void Client(GrpcClientFactoryOptions o)
            {
                if (!string.IsNullOrWhiteSpace(address))
                {
                    o.Address = new Uri(address);
                }
                // Empty means no key; anything else must be usable, blanks included (a secret left unfilled).
                if (!string.IsNullOrEmpty(apiKey))
                {
                    o.AddAuditApiKey(apiKey);
                }
                configureGrpcClient?.Invoke(o);
            }
            // The client options are applied when the client is made; check the address now, at startup.
            var check = new GrpcClientFactoryOptions();
            Client(check);
            if (check.Address == null)
            {
                throw new InvalidOperationException(
                    $"{AuditModeKey} is Remote but the audit collector has no address: set {AuditGrpcAddressKey} " +
                    "(e.g. https://audit:7285), or the Address in ConfigureGrpcClient.");
            }
            return services.ConfigureAuditGrpcClient(Client);
        }

        /// <summary>The mode <c>Audit:Mode</c> names; throws when it is missing or unknown.</summary>
        public static AuditMode ReadAuditMode(IConfiguration configuration)
        {
            var value = configuration[AuditModeKey];
            // By name only: "1" would otherwise parse as a mode.
            var name = Enum.GetNames(typeof(AuditMode))
                .FirstOrDefault(n => string.Equals(n, value?.Trim(), StringComparison.OrdinalIgnoreCase));
            if (name != null)
            {
                return Enum.Parse<AuditMode>(name);
            }
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(value)
                ? $"{AuditModeKey} is not set. Set it to {nameof(AuditMode.Remote)} (a separate audit service) or " +
                  $"{nameof(AuditMode.InProcess)} (this app's own audit database), in the \"Audit\" section."
                : $"{AuditModeKey} is '{value}', which is not a mode. Set it to {nameof(AuditMode.Remote)} or " +
                  $"{nameof(AuditMode.InProcess)}, in the \"Audit\" section.");
        }

        /// <summary>
        /// Handle DataEvent from <c>INotificationHandler<DataEvent></c> to fulfill audit information
        /// </summary>
        /// <param name="services"></param>
        /// <returns></returns>
        public static IServiceCollection AddDataEventHandler(this IServiceCollection services)
        {
            services.AddScoped(typeof(INotificationHandler<>), typeof(DataEvenNotificationtHandler<>));
            services.AddScoped<INotificationHandler<TransactionCommitted>, TransactionCommittedHandler>();
            return services;
        }

        /// <summary>
        /// Opens an audit scope around mediator requests and notifications that run outside an audited HTTP request or
        /// message: background jobs, scheduled tasks, local-channel notifications. The data they change is saved under
        /// the current trace id, by <c>UseAudit()</c>'s rules (see <see cref="AuditScopeOptions"/>). Inside an audited
        /// request or message they join its scope. Use with <c>ConfigureAuditDefault()</c> or
        /// <c>ConfigureAuditGrpcClient()</c>.
        /// </summary>
        public static IServiceCollection AddMediatorAudit(this IServiceCollection services,
            Action<AuditScopeOptions>? configure = default)
        {
            services.AddAuditScopeRunner(configure);
            services.TryAddEnumerable(ServiceDescriptor.Scoped(typeof(IPipelineBehavior<,>), typeof(AuditRequestBehavior<,>)));
            services.TryAddEnumerable(ServiceDescriptor.Scoped(typeof(IPipelineBehavior<>), typeof(AuditRequestBehavior<>)));
            services.TryAddEnumerable(ServiceDescriptor.Scoped(typeof(INotificationPipelineBehavior<>),
                typeof(AuditNotificationBehavior<>)));
            return services;
        }

        /// <summary>
        /// Adds the <see cref="AuditScopeRunner"/> that opens audit scopes outside an HTTP request, for
        /// <see cref="AddMediatorAudit"/> and <c>AddMessageAudit()</c> (Juice.Audit.Messaging). Each call's
        /// <paramref name="configure"/> applies to the same <see cref="AuditScopeOptions"/>.
        /// </summary>
        public static IServiceCollection AddAuditScopeRunner(this IServiceCollection services,
            Action<AuditScopeOptions>? configure = default)
        {
            services.AddOptions<AuditScopeOptions>();
            if (configure != null)
            {
                services.Configure(configure);
            }
            services.TryAddScoped<AuditScopeRunner>();
            return services;
        }

        /// <summary>
        /// Use with <c>MapAuditGrpcServer()</c> to handle audit data from gRPC client
        /// </summary>
        /// <param name="services"></param>
        /// <param name="configuration"></param>
        /// <param name="configureDb"></param>
        /// <returns></returns>
        public static IServiceCollection ConfigureAuditGrpcHost(this IServiceCollection services,
            IConfiguration configuration,
            Action<DbOptions>? configureDb = default)
        {
            services.AddDefaultAuditService()
                .AddAuditCommandHandlers()
                .AddAuditCollectorMetrics()
                .AddAuditDbContext(configuration, configureDb)
                .AddEFAuditRepos();
            return services;
        }

        /// <summary>
        /// The collector's processing of every new record before it is stored (<c>Audit:Collector</c> options): the
        /// configured headers masked (<see cref="HeaderRedactionProcessor"/>), sensitive fields masked
        /// (<see cref="FieldMaskingProcessor"/>), long bodies and changes cut
        /// (<see cref="TruncationProcessor"/>), then the app's own processors, added with
        /// <see cref="AuditCollectorBuilder.AddProcessor{T}"/>. Also adds the collector's metrics.
        /// Use with <see cref="ConfigureAuditGrpcHost"/>, or with <see cref="ConfigureAuditDefault"/> in-process (which redacts headers only).
        /// </summary>
        public static AuditCollectorBuilder AddAuditCollector(this IServiceCollection services,
            Action<AuditCollectorOptions>? configure = default)
        {
            services.AddAuditCollectorOptions();
            if (configure != null)
            {
                services.Configure(configure);
            }
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IAuditRecordProcessor, HeaderRedactionProcessor>());
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IAuditRecordProcessor, FieldMaskingProcessor>());
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IAuditRecordProcessor, TruncationProcessor>());
            services.AddAuditCollectorMetrics();
            return new AuditCollectorBuilder(services);
        }

        /// <summary>
        /// Binds <c>Audit:Collector</c> once, however often it's asked for, so options set in code after it aren't bound over again.
        /// </summary>
        private static void AddAuditCollectorOptions(this IServiceCollection services)
        {
            services.AddOptions();
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IConfigureOptions<AuditCollectorOptions>, BindAuditCollectorOptions>());
        }

        private sealed class BindAuditCollectorOptions : IConfigureOptions<AuditCollectorOptions>
        {
            private readonly IConfiguration? _configuration;

            public BindAuditCollectorOptions(IServiceProvider services) => _configuration = services.GetService<IConfiguration>();

            public void Configure(AuditCollectorOptions options) => _configuration?.GetSection("Audit:Collector").Bind(options);
        }

        /// <summary>
        /// The collector's metrics (<c>juice.audit.collector.*</c> on meter <c>Juice.Audit</c>), recorded for every
        /// batch the audit database is written with.
        /// </summary>
        public static IServiceCollection AddAuditCollectorMetrics(this IServiceCollection services)
        {
            services.TryAddSingleton<AuditCollectorMetrics>();
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IAuditBatchObserver, AuditCollectorMetrics>(
                sp => sp.GetRequiredService<AuditCollectorMetrics>()));
            return services;
        }

        /// <summary>
        /// Use with <c>UseAudit()</c> to enable audit for specific paths
        /// <para>Remote mode: access records are queued and sent in batches to the gRPC Audit service by a background
        /// worker (<c>Audit:Export</c> options). Requests no longer wait for the audit service.</para>
        /// </summary>
        public static IServiceCollection ConfigureAuditGrpcClient(this IServiceCollection services, Action<GrpcClientFactoryOptions> configure)
        {
            services.AddGrpcAuditExporter(configure)
                .AddAuditContextAccessor()
                .AddDataEventHandler();
            return services;
        }

        /// <summary>
        /// Use with <c>UseAudit()</c> to enable audit for specific paths
        /// <para>In-process mode: access records are queued and written in batches to the app's audit database by a
        /// background worker (<c>Audit:Export</c> options). Requests no longer wait for the write.</para>
        /// <para>The configured headers are redacted before a record is stored (<see cref="HeaderRedactionProcessor"/>,
        /// <c>Audit:Collector:RedactHeaders</c>), as a collector does: the middleware stores the headers it's told to as they are. Fields need
        /// no second line here: the middleware masks every one it records, with the app's own exemptions.</para>
        /// </summary>
        /// <param name="services"></param>
        /// <param name="configuration"></param>
        /// <param name="configureDb"></param>
        /// <returns></returns>
        public static IServiceCollection ConfigureAuditDefault(this IServiceCollection services,
                       IConfiguration configuration,
                       Action<DbOptions>? configureDb = default)
        {
            services.AddDefaultAuditService()
                .AddAuditCommandHandlers()
                .AddAuditCollectorMetrics()
                .AddAuditDbContext(configuration, configureDb)
                .AddEFAuditRepos()
                .AddInProcessAuditExporter()
                .AddAuditContextAccessor()
                .AddDataEventHandler();
            services.AddAuditCollectorOptions();
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IAuditRecordProcessor, HeaderRedactionProcessor>());
            return services;
        }
    }
}
