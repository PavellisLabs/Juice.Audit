using System.Diagnostics;

namespace Juice.Audit.Api
{
    /// <summary>
    /// Juice.Audit's spans: a mediator request's or message's audit scope, named after its action (outside any activity
    /// it is the root that keeps the work in one trace), and an <c>audit.persist</c> span around saving each record.
    /// Add the source to the tracer to record them:
    /// <c>.WithTracing(t =&gt; t.AddSource(AuditTracing.SourceName))</c>. Without a listener it costs nothing.
    /// </summary>
    public static class AuditTracing
    {
        public const string SourceName = "Juice.Audit";

        internal static readonly ActivitySource Source = new(SourceName, typeof(AuditTracing).Assembly.GetName().Version?.ToString());
    }
}
