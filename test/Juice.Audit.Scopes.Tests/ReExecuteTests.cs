using System.Diagnostics;
using FluentAssertions;
using Juice.Audit.AspNetCore.Extensions;
using Juice.Audit.AspNetCore.Middleware;
using Juice.Audit.Domain.AccessLogAggregate;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.AspNetCore.Routing.Template;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using static Juice.Audit.Scopes.Tests.AuditScopeFixture;

namespace Juice.Audit.Scopes.Tests
{
    /// <summary>
    /// An error page that re-executes the request (<c>UseStatusCodePagesWithReExecute</c>, <c>UseExceptionHandler</c>)
    /// runs the pipeline again, so <c>UseAudit()</c> behind it can see the request twice.
    /// </summary>
    public class ReExecuteTests
    {
        /// <summary>Where <c>UseAudit()</c> sits, and whether it sees the first pass.</summary>
        public enum Order
        {
            /// <summary>Before the error page middleware: one pass.</summary>
            Outside,
            /// <summary>Behind it, before the app: audits the first pass and the error page.</summary>
            Inside,
            /// <summary>Behind it and behind whatever fails the request: audits the error page only.</summary>
            ErrorPageOnly
        }

        public static TheoryData<Order> Orders => new() { Order.Outside, Order.Inside, Order.ErrorPageOnly };

        [Theory]
        [MemberData(nameof(Orders))]
        public async Task A_status_page_re_execute_is_one_record_of_the_original_request_Async(Order order)
        {
            var run = await RunAsync(order, exceptionHandler: false, "POST", "/missing?x=1");

            var log = run.Records.Should().ContainSingle().Subject.AccessLog;
            log.Request!.Method.Should().Be("POST");
            log.Request.Path.Should().Be("/missing");
            log.Request.Query.Should().Be("?x=1");
            log.Action.Should().Be("missing");
            log.Response!.Status.Should().Be(404);
            ReExecutedAs(log).Should().Be(order == Order.ErrorPageOnly ? "/error/404" : null);
        }

        [Theory]
        [MemberData(nameof(Orders))]
        public async Task An_exception_handler_re_execute_is_one_record_of_the_original_request_Async(Order order)
        {
            var run = await RunAsync(order, exceptionHandler: true, "POST", "/boom?x=1");

            var log = run.Records.Should().ContainSingle().Subject.AccessLog;
            log.Request!.Path.Should().Be("/boom");
            log.Request.Query.Should().Be("?x=1");
            log.Action.Should().Be("boom");
            log.Response!.Status.Should().Be(500);
            log.Response.Msg.Should().Be(order == Order.Outside ? null : "System.InvalidOperationException");
            ReExecutedAs(log).Should().Be(order == Order.ErrorPageOnly ? "/error" : null);
        }

        [Theory]
        [InlineData(Order.Inside, false)]
        [InlineData(Order.ErrorPageOnly, false)]
        [InlineData(Order.Inside, true)]
        [InlineData(Order.ErrorPageOnly, true)]
        public async Task The_original_path_and_query_are_masked_Async(Order order, bool exceptionHandler)
        {
            var name = exceptionHandler ? "boom" : "reset";
            var run = await RunAsync(order, exceptionHandler, "POST", $"/{name}/abc123?code=s", extraPattern: $"/{name}/{{token}}");

            var log = run.Records.Should().ContainSingle().Subject.AccessLog;
            log.Request!.Path.Should().Be($"/{name}/***");
            log.Request.Query.Should().Be("?code=***");
            log.Action.Should().Be($"{name}_***");
            JsonConvert.SerializeObject(log).Should().NotContain("abc123");
        }

        // Outside, the error page middleware clears the endpoint and does not restore it: the original one is masked from its capture.
        // The MVC default and the catch-all route match any error page path, so the masking cannot come from matching the path.
        [Theory]
        [InlineData(false, "reset", 404, null)]
        [InlineData(true, "boom", 500, null)]
        [InlineData(false, "reset", 404, "{controller=Home}/{action=Index}/{id?}")]
        [InlineData(true, "boom", 500, "{controller=Home}/{action=Index}/{id?}")]
        [InlineData(false, "reset", 404, "{*path}")]
        [InlineData(true, "boom", 500, "/{slug}")]
        public async Task Outside_the_error_page_the_request_is_one_masked_record_Async(bool exceptionHandler, string name, int status, string? errorPattern)
        {
            var run = await RunAsync(Order.Outside, exceptionHandler, "POST", $"/{name}/abc123?code=s",
                extraPattern: $"/{name}/{{token}}", errorPattern: errorPattern);

            var log = run.Records.Should().ContainSingle().Subject.AccessLog;
            log.Request!.Path.Should().Be($"/{name}/***");
            log.Request.Query.Should().Be("?code=***");
            log.Action.Should().Be($"{name}_***");
            log.Response!.Status.Should().Be(status);
            ReExecutedAs(log).Should().BeNull();
            JsonConvert.SerializeObject(log).Should().NotContain("abc123");
        }

        // WebApplication runs UseRouting() at the start unless the app calls it, so routing has set the endpoint before UseAudit() runs.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task A_web_app_with_routing_before_UseAudit_masks_route_values_Async(bool explicitRouting)
        {
            IServiceCollection? services = null;
            Build(extra: s => services = s).Dispose();
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            foreach (var descriptor in services!) { builder.Services.Add(descriptor); }
            await using var app = builder.Build();
            if (explicitRouting) { app.UseRouting(); }
            app.UseAudit("test");
            app.UseExceptionHandler("/error");
            app.UseStatusCodePagesWithReExecute("/error/{0}");
            app.MapPost("/boom/{token}", (string token) => { throw new InvalidOperationException("boom"); });
            app.MapPost("/reset/{token}", (string token) => Results.NotFound());
            app.MapMethods("/error", new[] { "POST" }, () => "error");
            app.MapMethods("/error/{status}", new[] { "POST" }, (string status) => "error");
            await app.StartAsync(TestContext.Current.CancellationToken);

            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
            (await client.PostAsync("/boom/abc111?code=s", null, TestContext.Current.CancellationToken)).StatusCode.Should().Be(System.Net.HttpStatusCode.InternalServerError);
            (await client.PostAsync("/reset/abc222?code=s", null, TestContext.Current.CancellationToken)).StatusCode.Should().Be(System.Net.HttpStatusCode.NotFound);
            for (var i = 0; i < 100 && app.Services.Records().Count < 2; i++) { await Task.Delay(20, TestContext.Current.CancellationToken); }

            var logs = app.Services.Records().Select(r => r.AccessLog).ToList();
            logs.Select(l => l.Request!.Path.ToString()).Should().BeEquivalentTo("/boom/***", "/reset/***");
            JsonConvert.SerializeObject(logs).Should().NotContain("abc111").And.NotContain("abc222");
        }

        [Fact]
        public async Task An_endpoint_replaced_by_the_app_without_an_error_page_is_kept_Async()
        {
            using var provider = Build(extra: s => s.AddMetrics().AddSingleton(new DiagnosticListener("test")));
            var app = new ApplicationBuilder(provider);
            app.UseAudit("test");
            app.Run(context =>
            {
                context.SetEndpoint(new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse("/plain"), 0, null, null));
                context.SetEndpoint(new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse("/reset/{token}"), 0, null, null));
                context.Request.RouteValues["token"] = "abc123";
                return Task.CompletedTask;
            });
            var pipeline = app.Build();
            using var scope = provider.CreateScope();
            var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
            http.Request.Method = "POST";
            http.Request.Path = "/reset/abc123";

            await pipeline(http);

            var log = provider.Records().Should().ContainSingle().Subject.AccessLog;
            log.Request!.Path.Should().Be("/reset/***");
            http.GetEndpoint().Should().BeOfType<RouteEndpoint>().Which.RoutePattern.RawText.Should().Be("/reset/{token}");
            http.Request.RouteValues["token"].Should().Be("abc123");
        }

        [Fact]
        public async Task A_failure_before_UseAudit_is_recorded_masked_with_its_exception_Async()
        {
            var run = await RunAsync(Order.ErrorPageOnly, exceptionHandler: true, "POST", "/boom/abc123?code=s",
                extraPattern: "/boom/{token}");

            var log = run.Records.Should().ContainSingle().Subject.AccessLog;
            log.Request!.Path.Should().Be("/boom/***");
            log.Request.Query.Should().Be("?code=***");
            log.Response!.Msg.Should().Be("System.InvalidOperationException");
            JsonConvert.SerializeObject(log).Should().NotContain("abc123");
        }

        [Fact]
        public async Task The_exclusion_of_the_original_path_applies_to_the_error_page_Async()
        {
            var run = await RunAsync(Order.ErrorPageOnly, exceptionHandler: false, "POST", "/missing?x=1",
                filter: o => o.Exclude("/missing"));

            run.Records.Should().BeEmpty();
        }

        [Theory]
        [MemberData(nameof(Orders))]
        public async Task A_request_without_re_execute_is_unchanged_Async(Order order)
        {
            var run = await RunAsync(order, exceptionHandler: false, "POST", "/ok?x=1");

            var log = run.Records.Should().ContainSingle().Subject.AccessLog;
            log.Request!.Path.Should().Be("/ok");
            log.Request.Query.Should().Be("?x=1");
            log.Response!.Status.Should().Be(200);
            ReExecutedAs(log).Should().BeNull();
        }

        [Fact]
        public async Task A_route_value_is_masked_when_UseAudit_runs_before_routing_Async()
        {
            using var provider = Build(extra: s => s.AddMetrics().AddRouting().AddSingleton(new DiagnosticListener("test")));
            var app = new ApplicationBuilder(provider);
            app.UseAudit("test");
            app.UseRouting();
            app.UseEndpoints(e => e.MapPost("/reset/{token}", (HttpContext c) => { c.Response.StatusCode = 404; }));
            var pipeline = app.Build();
            using var scope = provider.CreateScope();
            var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
            http.Request.Method = "POST";
            http.Request.Path = "/reset/abc123";
            http.Request.QueryString = new QueryString("?code=s");

            await pipeline(http);

            var log = provider.Records().Should().ContainSingle().Subject.AccessLog;
            log.Request!.Path.Should().Be("/reset/***");
            log.Request.Query.Should().Be("?code=***");
            log.Action.Should().Be("reset_***");
        }

        [Fact]
        public async Task Without_the_original_endpoint_every_segment_after_the_first_is_masked_Async()
        {
            var run = await RunAsync(Order.ErrorPageOnly, exceptionHandler: false, "POST", "/missing/abc123?code=s");

            var log = run.Records.Should().ContainSingle().Subject.AccessLog;
            log.Request!.Path.Should().Be("/missing/***");
            log.Request.Query.Should().Be("?code=***");
            log.Action.Should().Be("missing_***");
            ReExecutedAs(log).Should().Be("/error/404");
            JsonConvert.SerializeObject(log).Should().NotContain("abc123");
        }

        [Fact]
        public async Task An_error_page_that_fails_too_keeps_the_original_exception_and_endpoint_Async()
        {
            var run = await RunAsync(Order.ErrorPageOnly, exceptionHandler: false, "POST", "/boom/abc123?x=1",
                extraPattern: "/boom/{token}", nested: true);

            var log = run.Records.Should().ContainSingle().Subject.AccessLog;
            log.Request!.Path.Should().Be("/boom/***");
            log.Request.Query.Should().Be("?x=1");
            log.Response!.Msg.Should().Be("System.InvalidOperationException");
            ReExecutedAs(log).Should().Be("/error/404");
        }

        private static string? ReExecutedAs(AccessLog log) => log.Metadata["ReExecutedAs"]?.ToString();

        private static readonly string[] Patterns = { "/ok", "/reset/{token}", "/error/{status}", "/error", "/boom", "/missing" };

        private sealed record Run(List<Saved> Records);

        /// <summary>
        /// An app: the error page middleware, routing, <c>UseAudit()</c> and an endpoint behaviour that answers 404
        /// for <c>/missing</c> and <c>/reset/*</c> and throws for <c>/boom</c>; the error page answers 200.
        /// </summary>
        private static async Task<Run> RunAsync(Order order, bool exceptionHandler, string method, string pathAndQuery, string? extraPattern = default, bool nested = false,
            Action<AuditFilterOptions>? filter = default, string? errorPattern = default)
        {
            using var provider = Build(extra: s => s.AddMetrics().AddSingleton(new DiagnosticListener("test")));
            var app = new ApplicationBuilder(provider);
            if (order == Order.Outside) { app.UseAudit("test", filter); }
            if (exceptionHandler || nested) { app.UseExceptionHandler("/error"); }
            if (!exceptionHandler) { app.UseStatusCodePagesWithReExecute("/error/{0}"); }
            app.Use((context, next) =>
            {
                var patterns = errorPattern == null ? Patterns : Patterns.Where(p => !p.StartsWith("/error")).Append(errorPattern);
                foreach (var pattern in extraPattern == null ? patterns : patterns.Prepend(extraPattern))
                {
                    var values = new RouteValueDictionary();
                    if (new TemplateMatcher(TemplateParser.Parse(pattern), new()).TryMatch(context.Request.Path, values))
                    {
                        context.SetEndpoint(new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse(pattern), 0, null, null));
                        foreach (var (k, v) in values) { context.Request.RouteValues[k] = v; }
                        break;
                    }
                }
                return next(context);
            });
            Task Behave(HttpContext context, RequestDelegate next)
            {
                var path = context.Request.Path.Value!;
                if (nested && path == "/error") { context.Response.StatusCode = 404; return Task.CompletedTask; }
                if (path.StartsWith("/boom")) { throw new InvalidOperationException("boom"); }
                if (path.StartsWith("/missing") || path.StartsWith("/reset")) { context.Response.StatusCode = 404; return Task.CompletedTask; }
                return next(context);
            }
            if (order == Order.ErrorPageOnly) { app.Use(Behave); app.UseAudit("test", filter); }
            else
            {
                if (order == Order.Inside) { app.UseAudit("test", filter); }
                app.Use(Behave);
            }
            app.Run(_ => Task.CompletedTask);
            var pipeline = app.Build();

            using var scope = provider.CreateScope();
            var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
            http.Request.Method = method;
            var q = pathAndQuery.IndexOf('?');
            http.Request.Path = q < 0 ? pathAndQuery : pathAndQuery[..q];
            http.Request.QueryString = q < 0 ? default : new QueryString(pathAndQuery[q..]);
            try { await pipeline(http); } catch (InvalidOperationException) { }
            return new Run(provider.Records());
        }
    }
}
