using System.Diagnostics;
using FluentAssertions;
using Juice.Audit.Api.Scopes;
using Juice.Audit.Commands;
using Juice.Audit.Domain.AccessLogAggregate;
using Juice.Audit.Export;
using Juice.Measurement;
using Juice.MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Juice.Audit.Scopes.Tests
{
    /// <summary>
    /// Background work with nothing to do, or outside a request, leaves no trace: no span per idle cycle and no root
    /// trace per audit scope. Spans are sampled as the OpenTelemetry SDK's default does: a root is recorded, a child
    /// follows its parent.
    /// </summary>
    public sealed class IdleTraceTests
    {
        private static readonly ActivitySource Test = new("Juice.Audit.Tests.Idle");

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
                .PersistAuditInformationAsync(new AccessLog("action", "user"), Array.Empty<Domain.DataAuditAggregate.DataAudit>(), default);
        }

        private static async Task EventuallyAsync(Func<bool> condition)
        {
            var watch = Stopwatch.StartNew();
            while (!condition())
            {
                watch.ElapsedMilliseconds.Should().BeLessThan(5000, "the condition should hold by then");
                await Task.Delay(10);
            }
        }

        private static IHostedService Worker(IServiceProvider provider)
            => provider.GetServices<IHostedService>().OfType<AuditExportWorker>().Single();

        [Fact(DisplayName = "An idle export worker records no span")]
        public async Task Idle_export_worker_records_no_span_Async()
        {
            using var spans = new SpanRecorder();
            using var provider = Build(new ScriptedExporter());
            var worker = Worker(provider);

            await worker.StartAsync(default);
            await Task.Delay(300); // many batch ages: a poll every 20 ms would show
            await worker.StopAsync(default);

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

            await worker.StartAsync(default);
            await EventuallyAsync(() => exporter.Calls == 1);
            await worker.StopAsync(default);

            spans.Stopped.Select(s => s.OperationName).Should().Equal("export");
        }

        [Fact(DisplayName = "A failed export is counted and logged as before, and leaves no span of its own")]
        public async Task Failed_export_leaves_no_span_Async()
        {
            using var spans = new SpanRecorder();
            var exporter = new ScriptedExporter { FailFirst = 1 };
            using var provider = Build(exporter);
            using var meter = new MeterRecorder(provider.GetRequiredService<AuditExportMetrics>().Meter);
            var worker = Worker(provider);
            await EnqueueAsync(provider);

            await worker.StartAsync(default);
            await EventuallyAsync(() => meter.Sum("juice.audit.export.records", ("outcome", "exported")) == 1);
            await worker.StopAsync(default);

            meter.Sum("juice.audit.export.batches.failed", ("error", nameof(TimeoutException))).Should().Be(1);
            spans.Stopped.Should().BeEmpty();
        }

        [Fact(DisplayName = "An audit scope outside any activity does not start a root span per scope")]
        public async Task Scope_outside_an_activity_records_no_root_span_Async()
        {
            using var spans = new SpanRecorder();
            using var provider = Build(new ScriptedExporter());
            Activity.Current.Should().BeNull();

            await RunScopeAsync(provider);

            spans.Stopped.Should().BeEmpty();
        }

        [Fact(DisplayName = "An audit scope inside an activity keeps its scope spans")]
        public async Task Scope_inside_an_activity_keeps_its_spans_Async()
        {
            using var spans = new SpanRecorder();
            using var provider = Build(new ScriptedExporter());

            using (var request = Test.StartActivity("request"))
            {
                request.Should().NotBeNull();
                await RunScopeAsync(provider);
            }

            var scopes = spans.Stopped.Where(s => s.Source.Name == TimeTrackerActivitySource.Name).ToList();
            scopes.Should().Contain(s => s.OperationName == "Invoke");
            scopes.Should().OnlyContain(s => s.ParentId != null, "each scope span is a child, none a root");
        }

        private static async Task RunScopeAsync(IServiceProvider provider)
        {
            using var scope = provider.CreateScope();
            await scope.ServiceProvider.GetRequiredService<AuditScopeRunner>().RunAsync(
                new AuditScopeRequest("work", AuditScopeMethods.Request, "work", null),
                () => ValueTask.FromResult(true), _ => AuditScopeOutcome.Ok,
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
