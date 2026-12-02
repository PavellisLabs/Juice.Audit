using Grpc.Core;
using Juice.Audit.Commands;
using Juice.Audit.Grpc;
using Juice.Audit.Services;
using Juice.MultiTenant;
using Microsoft.Extensions.Logging;
using GrpcBatchResult = Juice.Audit.Grpc.AuditBatchResult;
using GrpcRecordResult = Juice.Audit.Grpc.AuditRecordResult;

namespace Juice.Audit.Api.Grpc.Services
{
    internal class AuditGrpcServer : AuditGrpcService.AuditGrpcServiceBase
    {
        private readonly IMediator _mediator;
        private readonly ITenantAccessor? _tenantAccessor;
        private readonly ILogger _logger;
        private static int s_tenantWarned;

        public AuditGrpcServer(IMediator mediator, ILogger<AuditGrpcServer> logger, ITenantAccessor? tenantAccessor = null)
        {
            _mediator = mediator;
            _logger = logger;
            _tenantAccessor = tenantAccessor;
        }

        /// <summary>
        /// Access records in batches (10.7). Written as the root tenant, each record under its own tenant; the result
        /// tells, per record, whether it was stored, was already stored, was refused, or can be retried.
        /// </summary>
        public override async Task<GrpcBatchResult> LogBatch(AuditBatchRequest request, ServerCallContext context)
        {
            var reply = new GrpcBatchResult();
            var items = new List<AuditBatchItem>(request.Items.Count);
            // The batch is meant to be written as the root tenant. A host that resolves a tenant for this call can only
            // write that tenant's records: the others are refused here, by name, instead of failing the whole save
            // and being retried until the app gives up on them.
            var callTenant = _tenantAccessor?.Tenant?.Id;
            foreach (var message in request.Items)
            {
                try
                {
                    var item = AuditMessageMapper.FromMessage(message);
                    if (!string.IsNullOrEmpty(callTenant) && OtherTenant(item, callTenant) is { } other)
                    {
                        if (Interlocked.Exchange(ref s_tenantWarned, 1) == 0)
                        {
                            _logger.LogWarning("Audit records of tenant {Other} were refused: this gRPC call was resolved " +
                                "as tenant {Tenant}. Leave the audit gRPC path out of tenant resolution, so batches are " +
                                "written as the root tenant.", other, callTenant);
                        }
                        foreach (var id in Ids(message))
                        {
                            reply.Results.Add(new GrpcRecordResult
                            {
                                Id = id,
                                Outcome = GrpcRecordResult.Types.Outcome.Rejected,
                                Reason = $"The call was resolved as tenant {callTenant}; the record is tenant {other}'s."
                            });
                        }
                        continue;
                    }
                    items.Add(item);
                }
                catch (Exception ex)
                {
                    // An invalid record is refused alone; retrying it won't help.
                    foreach (var id in Ids(message))
                    {
                        reply.Results.Add(new GrpcRecordResult
                        {
                            Id = id,
                            Outcome = GrpcRecordResult.Types.Outcome.Rejected,
                            Reason = ex.Message
                        });
                    }
                }
            }
            if (items.Count > 0)
            {
                var result = await _mediator.Send(new SaveAuditBatchCommand(items), context.CancellationToken);
                reply.Results.AddRange(result.Results.Select(AuditMessageMapper.ToMessage));
            }
            return reply;
        }

        private static string? OtherTenant(AuditBatchItem item, string tenant)
            => item.DataAudits.Select(d => d.TenantId).Prepend(item.AccessLog?.TenantId)
                .FirstOrDefault(t => !string.IsNullOrEmpty(t) && t != tenant);

        private static IEnumerable<string> Ids(AuditRequest message)
            => message.AuditEntries.Select(e => e.Id).Prepend(message.AccessLog?.Id)
                .Where(id => !string.IsNullOrEmpty(id))!;

        /// <summary>One record per call, for clients before 10.7.</summary>
        public override async Task<AuditOperationResult> Log(AuditRequest request, ServerCallContext context)
        {
            try
            {
                var item = AuditMessageMapper.FromMessage(request);
                var saveAuditCommand = new SaveAuditInfoCommand(item.AccessLog!, item.DataAudits.ToArray());
                var rs = await _mediator.Send(saveAuditCommand, context.CancellationToken);
                if (!rs.Succeeded)
                {
                    return new AuditOperationResult()
                    {
                        Succeeded = false,
                        Message = rs.Message
                    };
                }
                return new AuditOperationResult()
                {
                    Succeeded = true
                };
            }
            catch (Exception ex)
            {
                return new AuditOperationResult()
                {
                    Succeeded = false,
                    Message = ex.Message
                };
            }
        }
    }
}
