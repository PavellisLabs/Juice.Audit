using System.Diagnostics;
using FluentAssertions;
using Juice.Audit.Api.Scopes;
using Juice.Audit.AspNetCore.Middleware;
using Juice.Audit.Commands;
using Juice.Audit.Domain.AccessLogAggregate;
using Juice.Audit.Domain.DataAuditAggregate;
using Juice.MediatR;
using Microsoft.Extensions.DependencyInjection;
using static Juice.Audit.Scopes.Tests.AuditScopeFixture;

namespace Juice.Audit.Scopes.Tests
{
    /// <summary>
    /// <c>AddMediatorAudit()</c>: mediator requests and notifications outside an audited request or message (a
    /// background job) run in their own audit scope; inside one they join it.
    /// </summary>
    public class MediatorAuditTests
    {
        [Fact]
        public async Task Command_outside_any_scope_is_saved_under_the_current_trace_Async()
        {
            using var provider = Build(mediatorAudit: true);
            using var job = new Activity("job").SetIdFormat(ActivityIdFormat.W3C).Start();
            using var scope = provider.CreateScope();

            await scope.ServiceProvider.GetRequiredService<IMediator>().Send(new ChangeOrder(), TestContext.Current.CancellationToken);

            var saved = provider.Records().Should().ContainSingle().Subject;
            saved.AccessLog.TraceId.Should().Be(job.TraceId.ToHexString());
            saved.AccessLog.Request!.Method.Should().Be(AuditScopeMethods.Request);
            saved.AccessLog.Request.Path.Should().Be(nameof(ChangeOrder));
            saved.AccessLog.Response!.Status.Should().Be(200);
            saved.DataAudits.Should().ContainSingle().Which.TraceId.Should().Be(job.TraceId.ToHexString());
        }

        [Fact]
        public async Task Commands_in_one_DI_scope_get_a_record_each_Async()
        {
            using var provider = Build(mediatorAudit: true);
            using var scope = provider.CreateScope();
            var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();

            await mediator.Send(new ChangeOrder(), TestContext.Current.CancellationToken);
            await mediator.Send(new ChangeOrder(), TestContext.Current.CancellationToken);

            var records = provider.Records();
            records.Should().HaveCount(2);
            records.Should().OnlyContain(r => r.DataAudits.Length == 1);
        }

        [Fact]
        public async Task Command_inside_an_open_scope_joins_it_Async()
        {
            using var provider = Build(mediatorAudit: true);
            using var scope = provider.CreateScope();
            // As AuditMiddleware opens one for an HTTP request.
            var accessor = scope.ServiceProvider.GetRequiredService<IAuditContextAccessor>();
            accessor.Init("orders_pay", "alice");

            await scope.ServiceProvider.GetRequiredService<IMediator>().Send(new ChangeOrder(), TestContext.Current.CancellationToken);

            provider.Records().Should().BeEmpty();
            accessor.AuditContext.AuditEntries.Should().ContainSingle();
        }

        [Fact]
        public async Task Change_without_a_user_takes_the_user_of_its_scope_Async()
        {
            using var provider = Build(mediatorAudit: true);
            using var scope = provider.CreateScope();
            var accessor = scope.ServiceProvider.GetRequiredService<IAuditContextAccessor>();
            accessor.Init("orders_pay", "alice");

            await scope.ServiceProvider.GetRequiredService<IMediator>().Send(new ChangeOrder(), TestContext.Current.CancellationToken);

            accessor.AuditContext.AuditEntries.Should().ContainSingle().Which.User.Should().Be("alice");
        }

        [Fact]
        public async Task Failed_command_is_saved_with_the_error_Async()
        {
            using var provider = Build(mediatorAudit: true);
            using var scope = provider.CreateScope();

            var send = async () => await scope.ServiceProvider.GetRequiredService<IMediator>().Send(new ChangeOrder(Fail: true));

            await send.Should().ThrowAsync<InvalidOperationException>().WithMessage("order is locked");
            var saved = provider.Records().Should().ContainSingle().Subject;
            saved.AccessLog.Response!.Status.Should().Be(500);
            saved.AccessLog.Response.Msg.Should().Be("System.InvalidOperationException");
            saved.AccessLog.Response.Err.Should().NotContain("order is locked");
            saved.DataAudits.Should().ContainSingle();
        }

        [Fact]
        public async Task Notification_that_changes_data_is_saved_Async()
        {
            using var provider = Build(mediatorAudit: true);
            using var scope = provider.CreateScope();

            await scope.ServiceProvider.GetRequiredService<IMediator>().Publish(new OrderShipped(), TestContext.Current.CancellationToken);

            var saved = provider.Records().Should().ContainSingle().Subject;
            saved.AccessLog.Request!.Method.Should().Be(AuditScopeMethods.Notification);
            saved.AccessLog.Request.Path.Should().Be(nameof(OrderShipped));
            saved.DataAudits.Should().ContainSingle();
        }

        [Fact]
        public async Task Data_change_notification_does_not_open_a_scope_Async()
        {
            using var provider = Build(mediatorAudit: true);
            using var scope = provider.CreateScope();

            // A SaveChanges outside any scope: the change has no record to join.
            await ChangeAsync(scope.ServiceProvider.GetRequiredService<IMediator>());

            provider.Records().Should().BeEmpty();
        }

        [Fact(DisplayName = "Writing audit records is not audited, even when every request is: it would loop")]
        public async Task Audit_writes_are_not_audited_Async()
        {
            // A filter that matches every request: a control request is saved, the audit writes are not.
            using var provider = Build(mediatorAudit: true, configure: o => o.Filter = new AuditFilterOptions(),
                extra: services =>
                {
                    services.AddScoped<IRequestHandler<Ping>, PingHandler>();
                    services.AddScoped<IRequestHandler<SaveAuditBatchCommand, AuditBatchResult>, NoBatchStore>();
                    services.AddScoped<IRequestHandler<SaveAuditInfoCommand, IOperationResult>, NoInfoStore>();
                });
            using var scope = provider.CreateScope();
            var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();

            await mediator.Send(new SaveAuditBatchCommand(Array.Empty<AuditBatchItem>()), TestContext.Current.CancellationToken);
            await mediator.Send(new SaveAuditInfoCommand(new AccessLog("a", "u"), Array.Empty<DataAudit>()), TestContext.Current.CancellationToken);
            await mediator.Send(new Ping(), TestContext.Current.CancellationToken);

            provider.Records().Should().ContainSingle().Which.AccessLog.Request!.Path.Should().Be(nameof(Ping));
        }

        [Theory(DisplayName = "A failed result keeps its message as a 400, and only the exception's type as a 500 (W-62)")]
        [InlineData(Failure.Message, 400, "out of stock")]
        [InlineData(Failure.Exception, 500, "System.InvalidOperationException")]
        [InlineData(Failure.ExceptionAndMessage, 500, "System.InvalidOperationException")]
        public async Task Failed_result_keeps_the_message_unless_it_is_a_server_error_Async(Failure failure, int status, string msg)
        {
            using var provider = Build(mediatorAudit: true, configure: o => o.Filter = new AuditFilterOptions(),
                extra: services => services.AddScoped<IRequestHandler<Reject, IOperationResult>, RejectHandler>());
            using var scope = provider.CreateScope();

            await scope.ServiceProvider.GetRequiredService<IMediator>().Send(new Reject(failure), TestContext.Current.CancellationToken);

            var response = provider.Records().Should().ContainSingle().Which.AccessLog.Response!;
            response.Status.Should().Be(status);
            response.Msg.Should().Be(msg);
            // An exception that was never thrown has no stack trace; its text (message included) isn't stored instead.
            response.Err.Should().BeNull();
        }

        public enum Failure { Message, Exception, ExceptionAndMessage }

        public sealed record Reject(Failure Failure) : MessageBase, IRequest<IOperationResult>;

        private sealed class RejectHandler : IRequestHandler<Reject, IOperationResult>
        {
            public ValueTask<IOperationResult> Handle(Reject request, CancellationToken cancellationToken)
                => ValueTask.FromResult(request.Failure switch
                {
                    Failure.Message => OperationResult.Failed("out of stock"),
                    Failure.Exception => OperationResult.Failed(new InvalidOperationException("card 4111 1111 1111 1111 declined")),
                    // As Juice's OperationExceptionBehavior words it: the message repeats the exception's.
                    _ => OperationResult.Failed(new InvalidOperationException("card 4111 declined"), "Failed to handle command Reject. card 4111 declined"),
                });
        }

        public sealed record Ping : MessageBase, IRequest;

        private sealed class PingHandler : IRequestHandler<Ping>
        {
            public ValueTask Handle(Ping request, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        }

        private sealed class NoBatchStore : IRequestHandler<SaveAuditBatchCommand, AuditBatchResult>
        {
            public ValueTask<AuditBatchResult> Handle(SaveAuditBatchCommand request, CancellationToken cancellationToken)
                => ValueTask.FromResult(new AuditBatchResult(Array.Empty<AuditRecordResult>()));
        }

        private sealed class NoInfoStore : IRequestHandler<SaveAuditInfoCommand, IOperationResult>
        {
            public ValueTask<IOperationResult> Handle(SaveAuditInfoCommand request, CancellationToken cancellationToken)
                => ValueTask.FromResult<IOperationResult>(OperationResult.Success);
        }
    }
}
