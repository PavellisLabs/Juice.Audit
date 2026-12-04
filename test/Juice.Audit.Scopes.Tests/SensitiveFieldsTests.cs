using FluentAssertions;
using Juice.Audit.AspNetCore.Middleware;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using Newtonsoft.Json;
using static Juice.Audit.Scopes.Tests.AuditScopeFixture;

namespace Juice.Audit.Scopes.Tests
{
    public class SensitiveFieldsTests
    {
        [Fact]
        public async Task Login_post_is_recorded_without_its_secrets_Async()
        {
            using var provider = Build();

            await InvokeAsync(provider, form: new()
            {
                ["username"] = "alice",
                ["password"] = "S3cret!",
                ["client_secret"] = "x",
                ["code_verifier"] = "y"
            });

            var request = provider.Records().Should().ContainSingle().Subject.AccessLog.Request!;
            var data = JsonConvert.DeserializeObject<Dictionary<string, string[]>>(request.Data!)!;
            data["username"].Should().Equal("alice");
            data["password"].Should().Equal("***");
            data["client_secret"].Should().Equal("***");
            data["code_verifier"].Should().Equal("***");
            JsonConvert.SerializeObject(request).Should().NotContain("S3cret!");
        }

        [Fact]
        public async Task Multi_value_field_has_one_mask_Async()
        {
            using var provider = Build();

            await InvokeAsync(provider, form: new() { ["token"] = new StringValues(new[] { "a", "b" }) });

            provider.Records().Single().AccessLog.Request!.Data.Should().Be("{\"token\":[\"***\"]}");
        }

        [Fact]
        public async Task Route_values_are_masked_Async()
        {
            using var provider = Build();

            await InvokeAsync(provider, path: "/reset/abc123", filter: o => o.Clear().Include("/reset/{token}"));

            provider.Records().Single().AccessLog.Request!.Data.Should().Be("{\"token\":\"***\"}");
        }

        [Theory]
        [InlineData("/reset/{token}", "/reset/abc123", "/reset/***")]
        [InlineData("/users/{id}/codes/{code}", "/users/42/codes/777", "/users/42/codes/***")]
        [InlineData("/files/{*secret}", "/files/a/b/c", "/files/***")]
        [InlineData("/k/{a}-{token}/x", "/k/1-abc/x", "/k/***/x")]
        [InlineData("/orders/{id}", "/orders/42", "/orders/42")]
        public async Task Sensitive_route_values_are_masked_in_the_path_Async(string pattern, string path, string expected)
        {
            using var provider = Build();

            await InvokeAsync(provider, path: path, pattern: pattern);

            var request = provider.Records().Single().AccessLog.Request!;
            request.Path.Should().Be(expected);
            provider.Records().Single().AccessLog.Action.Should().NotContain("abc123").And.NotContain("777");
        }

        [Fact]
        public async Task Path_without_an_endpoint_is_unchanged_Async()
        {
            using var provider = Build();

            await InvokeAsync(provider, path: "/reset/abc123", filter: o => o.Clear().Include("/reset/{token}"));

            provider.Records().Single().AccessLog.Request!.Path.Should().Be("/reset/abc123");
        }

        [Fact]
        public async Task Unmasked_route_value_stays_in_the_path_Async()
        {
            using var provider = Build();

            await InvokeAsync(provider, path: "/reset/abc123", pattern: "/reset/{token}", filter: o => o.UnmaskFields("token"));

            provider.Records().Single().AccessLog.Request!.Path.Should().Be("/reset/abc123");
        }

        [Fact]
        public async Task Path_that_does_not_line_up_with_the_pattern_masks_the_value_text_Async()
        {
            using var provider = Build();

            await InvokeAsync(provider, path: "/reset/abc123/", pattern: "/reset/{token}",
                routeValues: new() { ["token"] = "abc123" });

            provider.Records().Single().AccessLog.Request!.Path.Should().Be("/reset/***/");
        }

        [Fact]
        public async Task Query_parameters_are_masked_in_place_Async()
        {
            using var provider = Build();

            await InvokeAsync(provider, query: "?access_token=abc&page=2&code=q&flag&name=a+b%20c");

            provider.Records().Single().AccessLog.Request!.Query
                .Should().Be("?access_token=***&page=2&code=***&flag&name=a+b%20c");
        }

        [Fact]
        public async Task Encoded_and_duplicate_names_are_masked_Async()
        {
            using var provider = Build();

            await InvokeAsync(provider, query: "?pass%77ord=1&token=a&token=b&secret=");

            provider.Records().Single().AccessLog.Request!.Query
                .Should().Be("?pass%77ord=***&token=***&token=***&secret=***");
        }

        [Fact]
        public async Task Unmasked_field_stays_visible_and_added_rule_masks_Async()
        {
            using var provider = Build();

            await InvokeAsync(provider, query: "?code=q&ssn=1&user_ssn=2",
                filter: o => o.UnmaskFields("code").MaskFields("ssn"));

            provider.Records().Single().AccessLog.Request!.Query.Should().Be("?code=q&ssn=***&user_ssn=***");
        }

        [Fact]
        public async Task Referer_query_is_masked_too_Async()
        {
            using var provider = Build();

            await InvokeAsync(provider, query: "?code=XYZSECRET", referer: "https://id.example/reset?code=XYZSECRET#top");

            var request = provider.Records().Single().AccessLog.Request!;
            request.Query.Should().Be("?code=***");
            request.Headers.Should().NotContain("XYZSECRET").And.Contain("https://id.example/reset?code=***#top");
        }

        [Theory]
        [InlineData("Password", true)]
        [InlineData("CLIENT-SECRET", true)]
        [InlineData("api_key", true)]
        [InlineData("X.Api.Key", true)]
        [InlineData("username", false)]
        [InlineData("page", false)]
        public async Task Name_matching_ignores_case_and_separators_Async(string name, bool masked)
        {
            using var provider = Build();

            await InvokeAsync(provider, form: new() { [name] = "v" });

            provider.Records().Single().AccessLog.Request!.Data.Should().Be($"{{\"{name}\":[\"{(masked ? "***" : "v")}\"]}}");
        }

        private static async Task InvokeAsync(ServiceProvider provider, string path = "/login",
            Dictionary<string, StringValues>? form = default, string? query = default,
            string? referer = default, Action<AuditFilterOptions>? filter = default, string? pattern = default,
            RouteValueDictionary? routeValues = default)
        {
            using var scope = provider.CreateScope();
            var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
            context.Request.Method = "POST";
            context.Request.Path = path;
            if (query != null)
            {
                context.Request.QueryString = new QueryString(query);
            }
            if (referer != null)
            {
                context.Request.Headers.Referer = referer;
            }
            if (pattern != null)
            {
                context.SetEndpoint(new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse(pattern), 0, null, null));
            }
            if (routeValues != null)
            {
                foreach (var (key, value) in routeValues)
                {
                    context.Request.RouteValues[key] = value;
                }
            }
            if (form != null)
            {
                context.Request.ContentType = "application/x-www-form-urlencoded";
                context.Request.Form = new FormCollection(form);
            }
            var options = new AuditFilterOptions();
            filter?.Invoke(options);
            await new AuditMiddleware(_ => Task.CompletedTask, "orders-api", options).InvokeAsync(context);
        }
    }
}
