using Grpc.Net.ClientFactory;
using Juice.Audit.Messaging.Outbox;
using Juice.EF;
using Juice.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

// AuditMode moved to Juice.Audit.Api (10.7.1), with AddJuiceAudit; apps built against 10.7.0 still find it here.
[assembly: System.Runtime.CompilerServices.TypeForwardedTo(typeof(Microsoft.Extensions.DependencyInjection.AuditMode))]

namespace Microsoft.Extensions.DependencyInjection
{
    /// <summary>The optional parts of <see cref="AuditPipelineExtensions.AddAuditPipeline{TContext}"/>.</summary>
    public sealed class AuditPipelineOptions
    {
        /// <summary>In-process only: the audit database (provider, schema, connection name).</summary>
        public Action<DbOptions>? ConfigureDb { get; set; }

        /// <summary>Remote only: the gRPC client, applied after <c>Audit:Grpc:Address</c>; it may set the address.</summary>
        public Action<GrpcClientFactoryOptions>? ConfigureGrpcClient { get; set; }

        /// <summary>Both modes: the outbox options, applied after <c>Audit:Outbox</c>.</summary>
        public Action<AuditOutboxOptions>? ConfigureOutbox { get; set; }

        /// <summary>
        /// In-process only: registers the outbox delivery processor of <c>TContext</c> for the <c>local</c> publisher.
        /// Set it to <c>false</c> when the app already calls <c>AddDeliveryProcessor&lt;TContext&gt;("local")</c>:
        /// two would deliver the same outbox twice over.
        /// </summary>
        public bool AddLocalDeliveryProcessor { get; set; } = true;
    }

    public static class AuditPipelineExtensions
    {
        /// <summary>The configuration key that picks the mode. It has no default.</summary>
        public const string ModeKey = ApiAuditServiceCollectionExtensions.AuditModeKey;

        /// <summary>The collector's address in remote mode, unless <see cref="AuditPipelineOptions.ConfigureGrpcClient"/> sets it.</summary>
        public const string GrpcAddressKey = ApiAuditServiceCollectionExtensions.AuditGrpcAddressKey;

        /// <summary>
        /// Remote only: the key sent in the <c>x-api-key</c> header of every call, for a collector that requires one
        /// (<c>Collector:Grpc:ApiKeys</c>).
        /// </summary>
        public const string GrpcApiKeyKey = ApiAuditServiceCollectionExtensions.AuditGrpcApiKeyKey;

        /// <summary>
        /// The whole audit pipeline for an app whose data changes run in <typeparamref name="TContext"/>'s transactions,
        /// in the mode <c>Audit:Mode</c> names (FR-022): <c>Remote</c> or <c>InProcess</c>. Switching needs no code
        /// change. The mode has no default: a missing or unknown value fails here, so a remote app can't fall into
        /// in-process mode by a missing setting.
        /// <para>The app still adds its outbox (<c>AddOutbox()</c>), <c>UseAudit()</c>, and the route of domain
        /// <c>juice.audit</c> in its publishing policy: to <c>local</c> in-process, to its broker remotely.</para>
        /// </summary>
        public static MessagingBuilder AddAuditPipeline<TContext>(this MessagingBuilder messaging,
            IConfiguration configuration, Action<AuditPipelineOptions>? configure = default)
            where TContext : DbContext
        {
            var options = new AuditPipelineOptions();
            configure?.Invoke(options);
            var services = messaging.Services;

            services.AddJuiceAudit(configuration, options.ConfigureDb, options.ConfigureGrpcClient);
            if (ReadMode(configuration) == AuditMode.InProcess)
            {
                messaging.AddLocalPublisher();
                messaging.AddLocalConsumer(c => c.SubscribeAuditDataChanges());
                if (options.AddLocalDeliveryProcessor)
                {
                    messaging.AddDelivery(d =>
                    {
                        d.AddDeliveryPolicies(_ => { });
                        d.AddDeliveryProcessor<TContext>("local");
                    });
                }
            }

            services.AddAuditOutbox<TContext>(options.ConfigureOutbox);
            return messaging;
        }

        /// <summary>The mode <c>Audit:Mode</c> names; throws when it is missing or unknown.</summary>
        public static AuditMode ReadMode(IConfiguration configuration) =>
            ApiAuditServiceCollectionExtensions.ReadAuditMode(configuration);
    }
}
