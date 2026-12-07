using System.Collections.Concurrent;
using System.Diagnostics;
using FluentAssertions;
using Juice.Audit.Api;
using Juice.Audit.AspNetCore.Middleware;
using Juice.Audit.Domain.AccessLogAggregate;
using Juice.Audit.Domain.DataAuditAggregate;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Juice.Audit.Tests
{
    /// <summary>Time logging is the trace (#55): the record keeps its duration, the span its tag and the save its own span.</summary>
    public class TimeLoggingTests
    {
        [Fact(DisplayName = "A time-logged request should be saved with its duration, and its traced span tagged")]
        public async Task Time_logged_request_should_be_saved_and_tagged_Async()
        {
            using var activity = new Activity("request").SetIdFormat(ActivityIdFormat.W3C).Start();
            activity.ActivityTraceFlags = ActivityTraceFlags.Recorded;

            var saved = await InvokeMiddlewareAsync(TimeSpan.FromMilliseconds(50));

            activity.GetTagItem(AuditMiddleware.TimeLoggedTag).Should().Be(true);
            saved.Should().ContainSingle().Which.Response!.ElapsedMs.Should().BeGreaterThanOrEqualTo(50);
        }

        [Fact(DisplayName = "Saving the record should be an audit.persist span of the Juice.Audit source, in the request's trace")]
        public async Task Persist_should_be_a_span_Async()
        {
            var spans = new ConcurrentQueue<Activity>();
            using var listener = new ActivityListener
            {
                ShouldListenTo = s => s.Name == AuditTracing.SourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = spans.Enqueue,
            };
            ActivitySource.AddActivityListener(listener);
            using var activity = new Activity("request").SetIdFormat(ActivityIdFormat.W3C).Start();

            await InvokeMiddlewareAsync(TimeSpan.Zero);

            // The listener is process-wide: keep only this request's trace, not spans of tests running in parallel.
            spans.Where(s => s.TraceId == activity.TraceId).Should().ContainSingle(s => s.OperationName == "audit.persist")
                .Which.ParentSpanId.Should().Be(activity.SpanId);
        }

        /// <summary>A request whose handler asks for time logging, as <c>[TimeLogging]</c> does; returns the saved records.</summary>
        private static async Task<IReadOnlyCollection<AccessLog>> InvokeMiddlewareAsync(TimeSpan work)
        {
            var audit = new CapturingAuditService();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddAuditContextAccessor();
            services.AddSingleton<IAuditService>(audit);
            using var sp = services.BuildServiceProvider();
            using var scope = sp.CreateScope();

            var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider, TraceIdentifier = "request-1" };
            context.Request.Method = "GET";
            context.Request.Path = "/api/test";

            var middleware = new AuditMiddleware(async ctx =>
            {
                ctx.RequestServices.GetRequiredService<IAuditContextAccessor>().AuditContext.RequestMeasureLog(null);
                await Task.Delay(work, TestContext.Current.CancellationToken);
            }, "test", new AuditFilterOptions());
            await middleware.InvokeAsync(context);

            return audit.Saved;
        }

        private class CapturingAuditService : IAuditService
        {
            public List<AccessLog> Saved { get; } = new();

            public Task<IOperationResult> PersistAuditInformationAsync(AccessLog accessLog, DataAudit[] auditEntries, CancellationToken token)
            {
                Saved.Add(accessLog);
                return Task.FromResult<IOperationResult>(OperationResult.Success);
            }
        }
    }
}
