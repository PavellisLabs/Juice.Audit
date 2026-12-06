using FluentAssertions;
using Juice.Audit.Api.Query;
using Juice.Audit.Domain.AccessLogAggregate;

namespace Juice.Audit.Scopes.Tests
{
    /// <summary>
    /// The access log detail of a record stored without request or server info (both column groups are nullable):
    /// the read gives nulls. Juice's <c>ValueObject ==</c> treats null == null as false, so an <c>== null</c> check
    /// there throws a NullReferenceException instead.
    /// </summary>
    public class AuditQueriesDetailTests
    {
        [Fact]
        public void A_record_without_request_info_reads_with_a_null_request()
        {
            var log = new AccessLog("POST /orders", "u");
            log.SetServerInfo(new ServerInfo("m", "os", "1.0", "orders-api"));

            var detail = AuditQueries.DetailOf(log, 0);

            detail.Request.Should().BeNull();
            detail.Server!.App.Should().Be("orders-api");
        }

        [Fact]
        public void A_record_without_server_info_reads_with_a_null_server()
        {
            var log = new AccessLog("POST /orders", "u");
            log.SetRequestInfo(new RequestInfo("POST", "/orders", null, null, null, "https", null, "trace", "host"));

            var detail = AuditQueries.DetailOf(log, 0);

            detail.Server.Should().BeNull();
            detail.Request!.Path.Should().Be("/orders");
        }
    }
}
