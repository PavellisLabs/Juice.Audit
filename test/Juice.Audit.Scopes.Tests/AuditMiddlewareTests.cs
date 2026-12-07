using System.Diagnostics;
using FluentAssertions;
using Juice.Audit.AspNetCore.Middleware;
using Juice.MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;
using static Juice.Audit.Scopes.Tests.AuditScopeFixture;

namespace Juice.Audit.Scopes.Tests
{
    /// <summary>
    /// <c>AuditMiddleware</c> after its saving steps moved to <c>AuditRecorder</c>, without the database the
    /// integration tests need; and mediator audit inside a request.
    /// </summary>
    public class AuditMiddlewareTests
    {
        [Fact]
        public async Task Request_that_sends_a_command_is_one_record_Async()
        {
            // AddMediatorAudit() too: the command joins the request's scope.
            using var provider = Build(mediatorAudit: true);
            using var request = new Activity("POST orders").SetIdFormat(ActivityIdFormat.W3C).Start();

            var context = await InvokeAsync(provider, "POST", "/orders/1/pay",
                c => c.RequestServices.GetRequiredService<IMediator>().Send(new ChangeOrder()).AsTask());

            var saved = provider.Records().Should().ContainSingle().Subject;
            saved.AccessLog.Request!.Method.Should().Be("POST");
            saved.AccessLog.Request.Path.Should().Be("/orders/1/pay");
            saved.AccessLog.TraceId.Should().Be(request.TraceId.ToHexString());
            saved.AccessLog.Metadata["SpanId"]!.ToString().Should().Be(request.SpanId.ToHexString());
            saved.AccessLog.Server!.App.Should().Be("orders-api");
            saved.AccessLog.Response!.Status.Should().Be(200);
            ((bool)saved.AccessLog.Metadata["DataAuditRequest"]!).Should().BeTrue();
            saved.DataAudits.Should().ContainSingle().Which.TraceId.Should().Be(request.TraceId.ToHexString());
            context.Response.Headers["X-Trace-Id"].ToString().Should().Be(request.TraceId.ToHexString());
        }

        [Fact]
        public async Task Slow_request_is_time_logged_on_its_span_Async()
        {
            using var provider = Build();
            using var request = new Activity("GET orders").SetIdFormat(ActivityIdFormat.W3C).Start();
            request.ActivityTraceFlags = ActivityTraceFlags.Recorded;

            await InvokeAsync(provider, "GET", "/orders", async _ => await Task.Delay(5),
                o => o.ExecutionTimeThreshold = 1);

            ((bool)provider.Records().Should().ContainSingle().Subject.AccessLog.Metadata["TimeExceeded"]!)
                .Should().BeTrue();
            request.GetTagItem(AuditMiddleware.TimeLoggedTag).Should().Be(true);
        }

        [Fact]
        public async Task Failed_request_is_saved_with_the_error_Async()
        {
            using var provider = Build();

            var invoke = () => InvokeAsync(provider, "POST", "/orders", _ => throw new InvalidOperationException("no stock"));

            await invoke.Should().ThrowAsync<InvalidOperationException>();
            var saved = provider.Records().Should().ContainSingle().Subject;
            saved.AccessLog.Response!.Msg.Should().Be("System.InvalidOperationException");
            saved.AccessLog.Response.Err.Should().NotContain("no stock");
            // The exception handler outside UseAudit() answers 500; the record says so, not the 200 it had when thrown.
            saved.AccessLog.Response.Status.Should().Be(500);
        }

        [Fact]
        public async Task Excluded_request_is_not_saved_Async()
        {
            using var provider = Build();

            await InvokeAsync(provider, "GET", "/health", _ => Task.CompletedTask, o => o.Exclude("/health"));

            provider.Records().Should().BeEmpty();
        }

        [Theory]
        [InlineData("POST")]
        [InlineData("PUT")]
        [InlineData("PATCH")]
        [InlineData("DELETE")]
        public async Task Default_records_state_changing_requests_Async(string method)
        {
            using var provider = Build();

            await InvokeAsync(provider, method, "/orders/1", _ => Task.CompletedTask, defaults: true);

            provider.Records().Should().ContainSingle()
                .Which.AccessLog.Request!.Method.Should().Be(method);
        }

        [Theory]
        [InlineData("GET")]
        [InlineData("HEAD")]
        [InlineData("OPTIONS")]
        public async Task Default_skips_other_requests_Async(string method)
        {
            using var provider = Build();

            await InvokeAsync(provider, method, "/orders/1", _ => Task.CompletedTask, defaults: true);

            provider.Records().Should().BeEmpty();
        }

        [Fact]
        public async Task Default_records_a_get_asked_for_in_code_Async()
        {
            using var provider = Build();

            // What [AccessLogging] does from its action or page filter.
            await InvokeAsync(provider, "GET", "/orders/1", c =>
            {
                c.RequestServices.GetRequiredService<IAuditContextAccessor>().AuditContext.RequestAccessLog();
                return Task.CompletedTask;
            }, defaults: true);

            provider.Records().Should().ContainSingle();
        }

        [Fact]
        public async Task Default_skips_a_get_whose_status_was_not_asked_for_Async()
        {
            using var provider = Build();

            await InvokeAsync(provider, "GET", "/orders/1", c =>
            {
                c.RequestServices.GetRequiredService<IAuditContextAccessor>().AuditContext.RequestAccessLog(403);
                return Task.CompletedTask;
            }, defaults: true);

            provider.Records().Should().BeEmpty();
        }

        [Fact]
        public async Task Default_records_a_failed_get_Async()
        {
            using var provider = Build();

            var invoke = () => InvokeAsync(provider, "GET", "/orders/1", _ => throw new InvalidOperationException("boom"),
                defaults: true);

            await invoke.Should().ThrowAsync<InvalidOperationException>();
            provider.Records().Should().ContainSingle().Which.AccessLog.Response!.Status.Should().Be(500);
        }

        [Fact]
        public async Task Default_exclusion_wins_over_the_default_rule_Async()
        {
            using var provider = Build();

            await InvokeAsync(provider, "POST", "/orders/negotiate", _ => Task.CompletedTask,
                o => o.Exclude("/orders/negotiate"), defaults: true);

            provider.Records().Should().BeEmpty();
        }

        [Fact]
        public async Task Cleared_default_records_every_request_Async()
        {
            using var provider = Build();

            await InvokeAsync(provider, "GET", "/orders/1", _ => Task.CompletedTask, o => o.Clear(), defaults: true);

            provider.Records().Should().ContainSingle();
        }

        [Fact(DisplayName = "An over-long method, path and host are cut to their columns, and a route secret in a long path is still masked")]
        public async Task Long_request_values_are_cut_to_their_columns_Async()
        {
            using var provider = Build();
            var token = new string('s', 300);

            await InvokeAsync(provider, new string('P', 100), "/reset/" + token, _ => Task.CompletedTask, arrange: c =>
            {
                c.SetEndpoint(new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse("/reset/{token}"), 0, null, null));
                c.Request.RouteValues["token"] = token;
                c.Request.Host = new HostString(new string('h', 300));
            });

            var saved = provider.Records().Should().ContainSingle().Subject.AccessLog;
            saved.Request!.Method.Should().HaveLength(64);
            saved.Request.Host.Should().HaveLength(256);
            saved.Request.Path.Should().Be("/reset/***");
            saved.Action.Should().NotContain(token);
            saved.Response!.Status.Should().Be(200);
        }

        [Fact(DisplayName = "The collector's own gRPC calls aren't recorded, even slow ones, while the default rule is kept")]
        public async Task Collector_calls_are_not_audited_Async()
        {
            using var provider = Build();
            const string logBatch = "/juice.audit.grpc.AuditGrpcService/LogBatch";

            // Slower than the threshold: an exclusion alone would still record it.
            await InvokeAsync(provider, "POST", logBatch, async _ => await Task.Delay(5),
                o => o.ExecutionTimeThreshold = 1, defaults: true);
            provider.Records().Should().BeEmpty();

            // Without the rule, the app asked for them.
            await InvokeAsync(provider, "POST", logBatch, async _ => await Task.Delay(5),
                o => o.Clear().ExecutionTimeThreshold = 1, defaults: true);
            provider.Records().Should().ContainSingle();
        }

        private static async Task<HttpContext> InvokeAsync(ServiceProvider provider, string method, string path,
            RequestDelegate next, Action<AuditFilterOptions>? configure = default, bool defaults = false,
            Action<HttpContext>? arrange = default)
        {
            using var scope = provider.CreateScope();
            var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
            context.Request.Method = method;
            context.Request.Path = path;
            arrange?.Invoke(context);
            // defaults: what UseAudit() starts from; otherwise no rules, which records every request.
            var options = defaults ? AuditFilterOptions.CreateDefault() : new AuditFilterOptions();
            configure?.Invoke(options);
            await new AuditMiddleware(next, "orders-api", options).InvokeAsync(context);
            return context;
        }
    }
}
