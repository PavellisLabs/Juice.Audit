using static Juice.Audit.Scopes.Tests.ExportTestHelpers;
using System.Diagnostics;
using FluentAssertions;
using Juice.Audit.Api.Scopes;
using Juice.Audit.Commands;
using Juice.Audit.Domain.AccessLogAggregate;
using Juice.Audit.Export;
using Juice.Audit.Api;
using Juice.MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Juice.Audit.Scopes.Tests
{
    /// <summary>
    /// An idle export worker leaves no trace, and the export and scope spans are kept. Spans are sampled as the
    /// OpenTelemetry SDK's default does: a root is recorded, a child follows its parent.
    /// </summary>
    public sealed class IdleTraceTests
    {
        private static readonly ActivitySource Test = new("Juice.Audit.Tests.Idle");

        private static CancellationToken Cancel => TestContext.Current.CancellationToken;

        private static ServiceProvider Build(IAuditExporter exporter)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddMediatR();
            services.AddSingleton(exporter);
            services.AddAuditExport(o =>
            {
                o.MaxBatchSize = 10;
                o.MaxBatchAge = TimeSpan.FromMilliseconds(20);
                o.InitialBackoff = TimeSpan.FromMilliseconds(10);
                o.MaxBackoff = TimeSpan.FromMilliseconds(20);
                o.ShutdownFlushTimeout = TimeSpan.FromMilliseconds(500);
            });
            services.AddAuditContextAccessor().AddDataEventHandler().AddMediatorAudit();
            return services.BuildServiceProvider();
        }

        private static async Task EnqueueAsync(IServiceProvider provider)
        {
            using var scope = provider.CreateScope();
            await scope.ServiceProvider.GetRequiredService<IAuditService>()
                .PersistAuditInformationAsync(new AccessLog("action", "user"), Array.Empty<Domain.DataAuditAggregate.DataAudit>(), Cancel);
        }

        [Fact(DisplayName = "An idle export worker records no span")]
        public async Task Idle_export_worker_records_no_span_Async()
        {
            using var spans = new SpanRecorder();
            using var provider = Build(new ScriptedExporter());
            var worker = Worker(provider);

            await worker.StartAsync(Cancel);
            await Task.Delay(300, Cancel); // many batch ages: a poll every 20 ms would show
            await worker.StopAsync(Cancel);

            spans.Stopped.Should().BeEmpty();
        }

        [Fact(DisplayName = "An export keeps its spans, even outside any request")]
        public async Task Export_keeps_its_spans_Async()
        {
            using var spans = new SpanRecorder();
            var exporter = new ScriptedExporter { Source = Test };
            using var provider = Build(exporter);
            var worker = Worker(provider);
            await EnqueueAsync(provider);

            await worker.StartAsync(Cancel);
            await EventuallyAsync(() => exporter.Calls == 1);
            await worker.StopAsync(Cancel);

            spans.Stopped.Select(s => s.OperationName).Should().Equal("export");
        }

        [Fact(DisplayName = "A failed export is counted and retried as before")]
        public async Task Failed_export_is_counted_and_retried_Async()
        {
            var exporter = new ScriptedExporter { FailFirst = 1 };
            using var provider = Build(exporter);
            using var meter = new MeterRecorder(provider.GetRequiredService<AuditExportMetrics>().Meter);
            var worker = Worker(provider);
            await EnqueueAsync(provider);

            await worker.StartAsync(Cancel);
            await EventuallyAsync(() => meter.Sum("juice.audit.export.records", ("outcome", "exported")) == 1);
            await worker.StopAsync(Cancel);

            meter.Sum("juice.audit.export.batches.failed", ("error", nameof(TimeoutException))).Should().Be(1);
            meter.Sum("juice.audit.export.retries").Should().Be(1);
        }

        [Fact(DisplayName = "A background scope outside any activity keeps the spans of its work in one trace under its root")]
        public async Task Background_scope_keeps_its_work_in_one_trace_Async()
        {
            using var spans = new SpanRecorder();
            using var provider = Build(new ScriptedExporter());
            Activity.Current.Should().BeNull();

            await RunScopeAsync(provider, () =>
            {
                using (Test.StartActivity("select"))
                {
                }
                using (Test.StartActivity("update"))
                {
                }
                return ValueTask.FromResult(true);
            });

            var invoke = spans.Stopped.Single(s => s.Source.Name == AuditTracing.SourceName && s.OperationName == "work");
            invoke.ParentId.Should().BeNull("outside an activity the scope is the root");
            var calls = spans.Stopped.Where(s => s.Source == Test).ToList();
            calls.Select(s => s.OperationName).Should().BeEquivalentTo("select", "update");
            calls.Should().OnlyContain(s => s.TraceId == invoke.TraceId && s.ParentSpanId == invoke.SpanId);
        }

        [Fact(DisplayName = "An audit scope inside an activity keeps its scope spans")]
        public async Task Scope_inside_an_activity_keeps_its_spans_Async()
        {
            using var spans = new SpanRecorder();
            using var provider = Build(new ScriptedExporter());

            ActivitySpanId requestSpan;
            ActivityTraceId requestTrace;
            using (var request = Test.StartActivity("request"))
            {
                request.Should().NotBeNull();
                (requestSpan, requestTrace) = (request!.SpanId, request.TraceId);
                await RunScopeAsync(provider);
            }

            spans.Stopped.Where(s => s.TraceId == requestTrace)
                .Should().ContainSingle(s => s.Source.Name == AuditTracing.SourceName && s.OperationName == "work")
                .Which.ParentSpanId.Should().Be(requestSpan, "the scope span is a child of the request's");
        }

        private static async Task RunScopeAsync(IServiceProvider provider, Func<ValueTask<bool>>? work = null)
        {
            using var scope = provider.CreateScope();
            await scope.ServiceProvider.GetRequiredService<AuditScopeRunner>().RunAsync(
                new AuditScopeRequest("work", AuditScopeMethods.Request, "work", null),
                work ?? (() => ValueTask.FromResult(true)), _ => AuditScopeOutcome.Ok,
                auditContext => auditContext.RequestAccessLog());
        }

        private sealed class ScriptedExporter : IAuditExporter
        {
            private int _calls;
            public int FailFirst { get; set; }
            public ActivitySource? Source { get; init; }
            public int Calls => _calls;

            public Task<AuditBatchResult> ExportAsync(IReadOnlyList<AuditExportItem> batch, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref _calls);
                using var span = Source?.StartActivity("export");
                if (FailFirst > 0)
                {
                    FailFirst--;
                    throw new TimeoutException("collector unavailable");
                }
                return Task.FromResult(new AuditBatchResult(batch
                    .Select(i => new AuditRecordResult(i.AccessRecord.Id, AuditRecordKind.Access, AuditRecordOutcome.Stored))
                    .ToList()));
            }
        }
    }

    /// <summary>
    /// The spans started in the test's own async flow, sampled like the OpenTelemetry SDK's default: a root is recorded,
    /// a child follows its parent. Other tests run in parallel, so spans from their flows are not sampled.
    /// </summary>
    internal sealed class SpanRecorder : IDisposable
    {
        private const string Key = "idle-trace-owner";
        private static readonly AsyncLocal<bool> Mine = new();
        private readonly ActivityListener _listener;
        private readonly List<Activity> _stopped = new();

        public SpanRecorder()
        {
            Mine.Value = true;
            _listener = new ActivityListener
            {
                ShouldListenTo = _ => true,
                Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                    !Mine.Value ? ActivitySamplingResult.None
                    : options.Parent.TraceId == default || options.Parent.TraceFlags.HasFlag(ActivityTraceFlags.Recorded)
                        ? ActivitySamplingResult.AllDataAndRecorded
                        : ActivitySamplingResult.None,
                // Every listener is told of every activity created, whoever sampled it: keep this flow's only.
                ActivityStarted = activity =>
                {
                    if (Mine.Value)
                    {
                        activity.SetCustomProperty(Key, this);
                    }
                },
                ActivityStopped = activity =>
                {
                    if (activity.GetCustomProperty(Key) == this)
                    {
                        lock (_stopped)
                        {
                            _stopped.Add(activity);
                        }
                    }
                },
            };
            ActivitySource.AddActivityListener(_listener);
        }

        public IReadOnlyList<Activity> Stopped
        {
            get { lock (_stopped) { return _stopped.ToList(); } }
        }

        public void Dispose()
        {
            _listener.Dispose();
            Mine.Value = false;
        }
    }
}
