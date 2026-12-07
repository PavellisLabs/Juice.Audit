using FluentAssertions;
using Juice.Audit.Collector;
using Juice.Audit.Commands;
using Juice.Audit.Domain;
using Juice.Audit.Domain.AccessLogAggregate;
using Juice.MediatR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;

namespace Juice.Audit.Scopes.Tests
{
    /// <summary>
    /// Apps older than 10.7.2 send form, route and query values unmasked: the collector masks them before storage.
    /// </summary>
    public sealed class FieldMaskingProcessorTests
    {
        private static async Task<AccessLog> StoreAsync(AccessLog access, Action<AuditCollectorOptions>? configure = null,
            int maxBodyLength = 64 * 1024)
        {
            var store = new MemoryAuditStore();
            var services = new ServiceCollection();
            services.AddMediatR();
            services.AddSingleton<IAuditBatchStore>(store);
            services.AddAuditCommandHandlers();
            services.AddAuditCollector(o =>
            {
                o.MaxBodyLength = maxBodyLength;
                configure?.Invoke(o);
            });
            using var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();
            await scope.ServiceProvider.GetRequiredService<IRequestHandler<SaveAuditBatchCommand, AuditBatchResult>>()
                .Handle(new SaveAuditBatchCommand(new[] { new AuditBatchItem(access) }), TestContext.Current.CancellationToken);
            return store.AccessLogs.Should().ContainSingle().Subject;
        }

        private static AccessLog Access(string? body = null, string? query = null, string? headers = null)
        {
            var access = new AccessLog("action", "user");
            access.SetRequestInfo(new RequestInfo("POST", "/login", body, query, headers, "https", null, "trace", "localhost"));
            access.UpdateResponseInfo(r => r.SetResponseInfo(200, "{}", 5));
            return access;
        }

        [Fact(DisplayName = "Form fields, query parameters and the Referer's query from an old app are stored masked")]
        public async Task Old_app_values_are_masked_Async()
        {
            var stored = await StoreAsync(Access(
                body: "{\"username\":[\"a\"],\"password\":[\"p\"],\"client_secret\":\"s\"}",
                query: "?access_token=x&page=2",
                headers: "{\"Referer\":[\"https://id.example/cb?code=y&state=z#top\"],\"Accept\":[\"*/*\"]}"));

            var request = stored.Request!;
            JObject.Parse(request.Data!).ToString(Newtonsoft.Json.Formatting.None)
                .Should().Be("{\"username\":[\"a\"],\"password\":[\"***\"],\"client_secret\":\"***\"}");
            request.Query.Should().Be("?access_token=***&page=2");
            request.Headers.Should().Contain("https://id.example/cb?code=***&state=z#top").And.Contain("*/*");
            request.Headers.Should().NotContain("code=y");
        }

        [Fact(DisplayName = "A password near the end of a body longer than MaxBodyLength is masked before the body is cut")]
        public async Task Masking_runs_before_truncation_Async()
        {
            // Cut at 100 characters before masking, the password's first characters would be kept.
            var body = "{\"note\":\"" + new string('n', 60) + "\",\"password\":\"hunter2hunter2\",\"x\":\"" + new string('x', 60) + "\"}";

            var stored = await StoreAsync(Access(body: body), maxBodyLength: 100);

            stored.Request!.Data!.Length.Should().BeLessThanOrEqualTo(100);
            stored.Request.Data.Should().NotContain("hunter");
            stored.Metadata["Truncated"]!["Req_Data"]!.Value<int>().Should().BeLessThan(body.Length, "the masked body is what is cut");
        }

        [Fact(DisplayName = "A Referer cut to the column's length, so no longer JSON, is still masked")]
        public async Task Cut_referer_is_masked_Async()
        {
            var cut = "{\"Accept\":[\"*/*\"],\"Referer\":[\"https://id.example/cb?state=z&code=SECRET";

            var stored = await StoreAsync(Access(headers: cut));

            stored.Request!.Headers.Should().Be("{\"Accept\":[\"*/*\"],\"Referer\":[\"https://id.example/cb?state=z&code=***");
        }

        [Fact(DisplayName = "A mask that makes the query or headers longer is cut to the column's length")]
        public async Task Growing_masks_stay_within_the_column_Async()
        {
            var query = "?code=1&pad=" + new string('p', 2048 - 12);
            var headers = "{\"Referer\":[\"https://x.example/?code=1&" + new string('p', 2048 - 40);

            var stored = await StoreAsync(Access(query: query, headers: headers));

            stored.Request!.Query.Should().HaveLength(2048).And.StartWith("?code=***&pad=");
            stored.Request.Headers.Should().HaveLength(2048).And.Contain("?code=***&");
        }

        [Theory(DisplayName = "A query without its leading question mark is masked too")]
        [InlineData("access_token=x&page=2", "access_token=***&page=2")]
        [InlineData("?access_token=x&page=2", "?access_token=***&page=2")]
        public async Task Query_without_question_mark_is_masked_Async(string query, string expected)
        {
            var stored = await StoreAsync(Access(query: query));

            stored.Request!.Query.Should().Be(expected);
        }

        [Fact(DisplayName = "A large body, and one nested deeper than 64 levels, are masked")]
        public async Task Large_and_deep_bodies_are_masked_Async()
        {
            var large = "{" + string.Join(",", Enumerable.Range(0, 200_000).Select(i => $"\"k{i}\":\"v\"")) + ",\"password\":\"p\"}";
            var deep = "{\"deep\":" + new string('[', 100) + new string(']', 100) + ",\"password\":[\"p\"]}";

            var storedLarge = await StoreAsync(Access(body: large), maxBodyLength: 10_000_000);
            var storedDeep = await StoreAsync(Access(body: deep));

            storedLarge.Request!.Data.Should().EndWith(",\"password\":\"***\"}").And.Contain("\"k199999\":\"v\"");
            storedDeep.Request!.Data.Should().Be("{\"deep\":" + new string('[', 100) + new string(']', 100) + ",\"password\":[\"***\"]}");
        }

        [Fact(DisplayName = "A record that is already masked keeps its strings, the same instances")]
        public async Task Masked_record_is_unchanged_Async()
        {
            var body = "{\"password\":[\"***\"],\"token\":\"***\",\"user\":\"a\"}";
            var query = "?code=***&page=2";
            var headers = "{\"Referer\":[\"https://x.example/?token=***\"]}";
            var access = Access(body, query, headers);
            var processor = new FieldMaskingProcessor(Options.Create(new AuditCollectorOptions()));

            await processor.ProcessAsync(new AuditRecordEnvelope(access), TestContext.Current.CancellationToken);

            access.Request!.Data.Should().BeSameAs(body);
            access.Request.Query.Should().BeSameAs(query);
            access.Request.Headers.Should().BeSameAs(headers);
        }

        [Fact(DisplayName = "UnmaskFields keeps a field visible; MaskFields set in code replaces the list, empty turns it off")]
        public async Task Code_settings_apply_Async()
        {
            var body = "{\"code\":\"c\",\"ssn\":\"1\",\"password\":\"p\"}";

            var unmasked = await StoreAsync(Access(body, "?code=q&ssn=1"), o => { o.MaskFields = new[] { "ssn", "code" }; o.UnmaskFields = new[] { "Code" }; });
            unmasked.Request!.Data.Should().Be("{\"code\":\"c\",\"ssn\":\"***\",\"password\":\"p\"}");
            unmasked.Request.Query.Should().Be("?code=q&ssn=***");

            var off = await StoreAsync(Access(body, "?code=q"), o => o.MaskFields = Array.Empty<string>());
            off.Request!.Data.Should().Be(body);
            off.Request.Query.Should().Be("?code=q");
        }

        [Fact(DisplayName = "Configuration adds to the default fields; the processor sits between header redaction and truncation")]
        public void Configuration_adds_and_order_is_between_Async()
        {
            var services = new ServiceCollection();
            services.AddSingleton<IConfiguration>(
                new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Audit:Collector:MaskFields:0"] = "ssn",
                    ["Audit:Collector:UnmaskFields:0"] = "code"
                }).Build());
            services.AddAuditCollector();
            using var provider = services.BuildServiceProvider();

            var options = provider.GetRequiredService<IOptions<AuditCollectorOptions>>().Value;
            options.MaskFields.Should().Contain(new[] { "password", "token", "ssn" });
            options.UnmaskFields.Should().Equal("code");
            provider.GetServices<IAuditRecordProcessor>().OrderBy(p => p.Order).Select(p => p.GetType())
                .Should().Equal(typeof(HeaderRedactionProcessor), typeof(FieldMaskingProcessor), typeof(TruncationProcessor));
        }

        [Theory(DisplayName = "Sensitive keys are masked at any depth, arrays and objects included")]
        [InlineData("{\"user\":{\"name\":\"a\",\"password\":\"x\"}}", "{\"user\":{\"name\":\"a\",\"password\":\"***\"}}")]
        [InlineData("{\"items\":[{\"token\":\"t\"},{\"id\":1}]}", "{\"items\":[{\"token\":\"***\"},{\"id\":1}]}")]
        [InlineData("{\"a\":{\"secret\":{\"k\":1}}}", "{\"a\":{\"secret\":\"***\"}}")]
        [InlineData("{\"a\":{\"codes\":[1,2]}}", "{\"a\":{\"codes\":[\"***\"]}}")]
        [InlineData("{\"ReturnUrl\":[\"/cb?code=abc\"],\"n\":\"a?b=1\"}", "{\"ReturnUrl\":[\"/cb?code=***\"],\"n\":\"a?b=1\"}")]
        [InlineData("{\"next\":\"/cb?code=abc\"}", "{\"next\":\"/cb?code=***\"}")]
        [InlineData("[{\"password\":\"p\"},{\"a\":[{\"token\":[\"t\"]}]}]", "[{\"password\":\"***\"},{\"a\":[{\"token\":[\"***\"]}]}]")]
        [InlineData("{\"ReturnUrl\":[\"/cb#access_token=abc&state=x\"]}", "{\"ReturnUrl\":[\"/cb#access_token=***&state=x\"]}")]
        public async Task Nested_keys_and_url_values_are_masked_Async(string body, string expected)
        {
            var stored = await StoreAsync(Access(body: body));

            stored.Request!.Data.Should().Be(expected);
        }

        [Theory(DisplayName = "A key nested at any depth is masked, in objects and in arrays (#33)")]
        [InlineData(9)]
        [InlineData(1000)]
        public async Task No_depth_cap_Async(int keyDepth)
        {
            var body = string.Concat(Enumerable.Repeat("{\"a\":[", keyDepth - 1)) + "{\"password\":\"x\"}"
                + string.Concat(Enumerable.Repeat("]}", keyDepth - 1));

            var stored = await StoreAsync(Access(body: body), maxBodyLength: 10_000_000);

            stored.Request!.Data.Should().Be(body.Replace("\"x\"", "\"***\""));
        }

        [Fact(DisplayName = "A body with nested masks already in place, invalid, or with trailing content is the same instance")]
        public async Task Nested_unchanged_bodies_keep_their_instance_Async()
        {
            var processor = new FieldMaskingProcessor(Options.Create(new AuditCollectorOptions()));
            foreach (var body in new[] { "{\"a\":{\"password\":\"***\",\"c\":[{\"token\":\"***\"}]}}", "{\"a\":{\"password\":\"x\"}", "{\"a\":{\"password\":\"x\"}} {}",
                "[{\"a\":{\"password\":\"***\"}}]" })
            {
                var access = Access(body);

                await processor.ProcessAsync(new AuditRecordEnvelope(access), TestContext.Current.CancellationToken);

                access.Request!.Data.Should().BeSameAs(body);
            }
        }

        [Fact(DisplayName = "A Referer's URL-valued parameter is masked one level in")]
        public async Task Referer_nested_url_is_masked_Async()
        {
            var stored = await StoreAsync(Access(headers: "{\"Referer\":[\"https://app/login?ReturnUrl=%2Fconnect%2Fauthorize%3Fcode%3Dabc\"]}"));

            stored.Request!.Headers.Should().NotContain("abc").And.Contain("https://app/login?ReturnUrl=");
        }

        [Theory(DisplayName = "A body that is not a JSON object or array, or not valid JSON, is stored as it came")]
        [InlineData("password=p&user=a")]
        [InlineData("\"password=p\"")]
        [InlineData("{\"password\":\"p\"")]
        [InlineData("[{\"password\":\"p\"}")]
        [InlineData("[{\"password\":\"p\"}] x")]
        public async Task Other_bodies_are_unchanged_Async(string body)
        {
            var stored = await StoreAsync(Access(body: body));

            stored.Request!.Data.Should().Be(body);
        }
    }
}
