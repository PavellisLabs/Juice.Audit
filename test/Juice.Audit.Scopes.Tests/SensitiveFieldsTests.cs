using FluentAssertions;
using Juice.Audit.AspNetCore.Middleware;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.AspNetCore.Routing.Template;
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
        [InlineData("/reset/{token}", "/reset/abc123", "/reset/***", "abc123")]
        [InlineData("/users/{id}/codes/{code}", "/users/42/codes/777", "/users/42/codes/***", "777")]
        [InlineData("/files/{*secret}", "/files/a/b/c", "/files/***", "a_b_c")]
        [InlineData("/k/{a}-{token}/x", "/k/1-abc/x", "/k/***/x", "abc")]
        [InlineData("/orders/{id}", "/orders/42", "/orders/42", "none")]
        [InlineData("/my docs/{token}", "/my docs/abc", "/my%20docs/***", "abc")]
        [InlineData("/reset/{token}/{page?}", "/reset/abc123", "/reset/***", "abc123")]
        [InlineData("/reset/{token?}", "/reset", "/reset", "none")]
        [InlineData("/reset/{token?}", "/reset/", "/reset/", "none")]
        public async Task Sensitive_route_values_are_masked_in_the_path_Async(string pattern, string path, string expected, string secret)
        {
            using var provider = Build();

            await InvokeAsync(provider, path: path, pattern: pattern);

            var log = provider.Records().Single().AccessLog;
            log.Request!.Path.Should().Be(expected);
            log.Action.Should().NotContain(secret);
        }

        [Theory]
        [InlineData("/reset/*", "/reset/abc123")]
        [InlineData("/api/#", "/api/reset/abc123")]
        public async Task A_filter_rules_action_is_masked_too_Async(string rule, string path)
        {
            using var provider = Build();

            await InvokeAsync(provider, path: path, pattern: path.Replace("abc123", "{token}"),
                filter: o => o.Clear().Include(rule));

            provider.Records().Single().AccessLog.Action.Should().NotContain("abc123").And.Contain("***");
        }

        [Theory]
        [InlineData("/accounts/{id}/reset/{token}", "/accounts/5/reset/5839201", null, "accounts_{id}_reset_***")]
        [InlineData("/users/{u}/reset/{token}", "/users/ab/reset/abcdef", "/users/{u}/reset/*", "users_{u}_reset_***")]
        public async Task The_action_is_derived_from_the_masked_path_Async(string pattern, string path, string? rule, string expected)
        {
            using var provider = Build();

            await InvokeAsync(provider, path: path, pattern: pattern, filter: rule == null ? null : o => o.Clear().Include(rule));

            provider.Records().Single().AccessLog.Action.Should().Be(expected);
        }

        [Fact]
        public async Task Filter_group_holding_a_secret_inside_a_segment_is_masked_in_the_data_Async()
        {
            using var provider = Build();

            await InvokeAsync(provider, path: "/k/1-abc/x", pattern: "/k/{a}-{token}/x",
                filter: o => o.Clear().Include("/k/{seg}/x"));

            provider.Records().Single().AccessLog.Request!.Data.Should().Be("{\"seg\":\"***\"}");
        }

        [Theory]
        [InlineData("/k/{**token}", "/k/abc/def", "/k/{p1}/{p2}")]
        [InlineData("/r/{token}", "/r/abc-def", "/r/{x}-{y}")]
        public async Task A_secret_split_across_filter_groups_is_not_stored_in_pieces_Async(string pattern, string path, string rule)
        {
            using var provider = Build();

            await InvokeAsync(provider, path: path, pattern: pattern, filter: o => o.Clear().Include(rule));

            provider.Records().Single().AccessLog.Request!.Data.Should().NotContain("abc").And.NotContain("def");
        }

        [Fact]
        public async Task The_rule_is_matched_again_with_the_response_status_Async()
        {
            using var provider = Build();

            await InvokeAsync(provider, path: "/reset/abc123", pattern: "/reset/{token}",
                filter: o => o.Clear().Include("/reset/{id}").Include("/reset/*", new[] { 500 }));

            var log = provider.Records().Single().AccessLog;
            log.Action.Should().Be("reset_{id}");
            log.Request!.Data.Should().Be("{\"id\":\"***\"}");
        }

        [Fact]
        public async Task An_action_named_by_the_app_is_kept_Async()
        {
            using var provider = Build();

            await InvokeAsync(provider, path: "/reset/abc123", pattern: "/reset/{token}", appAction: "ResetPassword");

            provider.Records().Single().AccessLog.Action.Should().Be("ResetPassword");
        }

        [Fact]
        public async Task An_action_named_by_the_app_with_the_secret_in_it_is_masked_Async()
        {
            using var provider = Build();

            await InvokeAsync(provider, path: "/reset/abc123", pattern: "/reset/{token}", appAction: "Reset_abc123");

            provider.Records().Single().AccessLog.Action.Should().Be("reset_***");
        }

        [Fact]
        public async Task Path_base_without_literal_segments_does_not_leave_the_secret_Async()
        {
            using var provider = Build();

            await InvokeAsync(provider, path: "/app/t1/s3cr3tval", pattern: "/{tenant}/{token}/{page?}",
                routeValues: new() { ["tenant"] = "t1", ["token"] = "s3cr3tval" });

            provider.Records().Single().AccessLog.Request!.Path.Should().Be("/app/***/***");
        }

        [Fact]
        public async Task Route_value_under_a_filter_groups_name_is_masked_in_the_data_Async()
        {
            using var provider = Build();

            await InvokeAsync(provider, path: "/reset/abc123", pattern: "/reset/{token}",
                filter: o => o.Clear().Include("/reset/{id}"));

            provider.Records().Single().AccessLog.Request!.Data.Should().Be("{\"id\":\"***\"}");
        }

        [Fact]
        public async Task Path_base_in_front_of_the_pattern_does_not_shift_the_masking_Async()
        {
            using var provider = Build();

            await InvokeAsync(provider, path: "/app/reset/abc123", pattern: "/reset/{token}/{page?}",
                routeValues: new() { ["token"] = "abc123" });

            provider.Records().Single().AccessLog.Request!.Path.Should().Be("/app/reset/***");
        }

        [Fact]
        public async Task Overlapping_values_are_masked_whole_in_the_fallback_Async()
        {
            using var provider = Build();

            await InvokeAsync(provider, path: "/x/abc/abcdef/", pattern: "/x/{token}/{secret}",
                routeValues: new() { ["token"] = "abc", ["secret"] = "abcdef" });

            provider.Records().Single().AccessLog.Request!.Path.Should().Be("/x/***/***/");
        }

        [Fact]
        public async Task Percent_encoded_value_is_masked_Async()
        {
            using var provider = Build();

            await InvokeAsync(provider, path: "/reset/a%2Fb", pattern: "/reset/{token}");

            var log = provider.Records().Single().AccessLog;
            log.Request!.Path.Should().Be("/reset/***");
            log.Action.Should().NotContain("a%2Fb");
        }

        [Fact]
        public async Task A_failing_request_is_recorded_masked_Async()
        {
            using var provider = Build();

            var act = () => InvokeAsync(provider, path: "/reset/abc123", pattern: "/reset/{token}", fail: true);

            await act.Should().ThrowAsync<InvalidOperationException>();
            var log = provider.Records().Single().AccessLog;
            log.Request!.Path.Should().Be("/reset/***");
            log.Action.Should().NotContain("abc123");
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

        [Fact]
        public async Task A_secret_inside_a_url_valued_query_parameter_is_masked_Async()
        {
            using var provider = Build();

            await InvokeAsync(provider, query: "?returnUrl=%2Fcb%3Fcode%3Dabc%26state%3Dx&lang=en");

            var query = provider.Records().Single().AccessLog.Request!.Query!;
            query.Should().EndWith("&lang=en").And.NotContain("abc");
            Uri.UnescapeDataString(query.Split('&')[0]).Should().Be("?returnUrl=/cb?code=***&state=x");
        }

        [Fact]
        public async Task A_token_in_a_url_valued_parameters_fragment_is_masked_Async()
        {
            using var provider = Build();

            await InvokeAsync(provider, query: "?returnUrl=%2Fcb%23access_token%3Dabc%26state%3Dx");

            Uri.UnescapeDataString(provider.Records().Single().AccessLog.Request!.Query!).Should().Be("?returnUrl=/cb#access_token=***&state=x");
        }

        [Theory]
        [InlineData("?r=%2Fa%3Fnext%3D%252Fb%253Fcode%253Dabc")]
        [InlineData("?r=%2Fdocs%23intro")]
        [InlineData("?q=a%20b+c&returnUrl=%2Fhome")]
        public async Task Only_one_level_is_looked_into_and_unchanged_values_keep_their_encoding_Async(string query)
        {
            using var provider = Build();

            await InvokeAsync(provider, query: query);

            provider.Records().Single().AccessLog.Request!.Query.Should().Be(query);
        }

        [Fact]
        public async Task A_secret_inside_the_referers_url_valued_parameter_is_masked_Async()
        {
            using var provider = Build();

            await InvokeAsync(provider, referer: "https://app/login?ReturnUrl=%2Fconnect%2Fauthorize%3Fcode%3Dabc");

            provider.Records().Single().AccessLog.Request!.Headers.Should().NotContain("abc").And.Contain("https://app/login?ReturnUrl=");
        }

        [Fact]
        public async Task A_secret_inside_a_url_valued_form_field_is_masked_Async()
        {
            using var provider = Build();

            await InvokeAsync(provider, form: new() { ["ReturnUrl"] = "/cb?code=abc", ["Password"] = "p" });

            provider.Records().Single().AccessLog.Request!.Data.Should().Be("{\"ReturnUrl\":[\"/cb?code=***\"],\"Password\":[\"***\"]}");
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
            RouteValueDictionary? routeValues = default, bool fail = false,
            string? appAction = default)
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
            // What routing would have matched, unless the test says otherwise (a path base, for one).
            if (routeValues == null && pattern != null)
            {
                routeValues = new RouteValueDictionary();
                new TemplateMatcher(TemplateParser.Parse(pattern), new RouteValueDictionary())
                    .TryMatch(context.Request.Path, routeValues);
            }
            foreach (var (key, value) in routeValues ?? [])
            {
                context.Request.RouteValues[key] = value;
            }
            if (form != null)
            {
                context.Request.ContentType = "application/x-www-form-urlencoded";
                context.Request.Form = new FormCollection(form);
            }
            var options = new AuditFilterOptions();
            filter?.Invoke(options);
            await new AuditMiddleware(c =>
            {
                if (appAction != null)
                {
                    c.RequestServices.GetRequiredService<IAuditContextAccessor>().AuditContext.SetAction(appAction);
                }
                return fail ? throw new InvalidOperationException() : Task.CompletedTask;
            }, "orders-api", options).InvokeAsync(context);
        }
    }
}
