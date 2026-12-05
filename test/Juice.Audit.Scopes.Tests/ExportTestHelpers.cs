using System.Diagnostics;
using FluentAssertions;
using Juice.Audit.Export;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Juice.Audit.Scopes.Tests
{
    /// <summary>What the export tests share: the worker of a provider, and waiting for a condition.</summary>
    internal static class ExportTestHelpers
    {
        public static IHostedService Worker(IServiceProvider provider)
            => provider.GetServices<IHostedService>().OfType<AuditExportWorker>().Single();

        public static async Task EventuallyAsync(Func<bool> condition, int timeoutMs = 5000)
        {
            var watch = Stopwatch.StartNew();
            while (!condition())
            {
                watch.ElapsedMilliseconds.Should().BeLessThan(timeoutMs, "the condition should hold by then");
                await Task.Delay(10, TestContext.Current.CancellationToken);
            }
        }
    }
}
