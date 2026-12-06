using FluentAssertions;
using Juice.Audit.Domain.AccessLogAggregate;

namespace Juice.Audit.Scopes.Tests
{
    /// <summary>
    /// What another producer sends the collector (the trace id, the remote address, the zone) is cut to its column, as
    /// what a client sends is: a refused RequestInfo would lose the record's whole request part.
    /// </summary>
    public class RequestInfoTests
    {
        [Fact]
        public void Values_from_another_producer_are_cut_to_their_columns()
        {
            var request = new RequestInfo("POST", "/orders", null, null, null, "https", new string('1', 100),
                new string('t', 100), "host");
            request.SetAccessZone(new string('z', 300));

            request.TraceId.Should().HaveLength(64);
            request.RIPA.Should().HaveLength(64);
            request.Zone.Should().HaveLength(256);
        }
    }
}
