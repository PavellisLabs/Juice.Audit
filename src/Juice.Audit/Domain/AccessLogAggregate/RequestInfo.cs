using Juice.Domain;
using Newtonsoft.Json;

namespace Juice.Audit.Domain.AccessLogAggregate
{
    public class RequestInfo : ValueObject
    {
        // EF Core's: it sets every column.
        private RequestInfo() { Method = TraceId = Path = ""; }
        public RequestInfo(string method, string path, string? data, string? queryString, string? headers, string? scheme, string? remoteIpAddress, string requestId, string? host)
        {
            // Every value comes from a client or another producer: each is cut to its column, not refused, since a
            // refused RequestInfo would lose the whole request part of the record.
            Method = Validatable.TrimExceededLength(method, LengthConstants.IdentityLength) ?? "";
            Path = Validatable.TrimExceededLength(path, LengthConstants.NameLength) ?? "";
            Data = data;
            Query = Validatable.TrimExceededLength(queryString, LengthConstants.ShortDescriptionLength);
            Headers = Validatable.TrimExceededLength(headers, LengthConstants.ShortDescriptionLength);
            Scheme = Validatable.TrimExceededLength(scheme, LengthConstants.IdentityLength);
            RIPA = Validatable.TrimExceededLength(remoteIpAddress, LengthConstants.IdentityLength);
            TraceId = Validatable.TrimExceededLength(requestId, LengthConstants.IdentityLength) ?? "";
            Host = Validatable.TrimExceededLength(host, LengthConstants.NameLength);
        }
        public string Method { get; private set; }
        public string TraceId { get; private set; }
        public string? Host { get; private set; }
        public string Path { get; private set; }
        public string? Data { get; private set; }
        public string? Query { get; private set; }
        public string? Headers { get; private set; }
        public string? Scheme { get; private set; }
        public string? RIPA { get; private set; }
        public string? Zone { get; private set; }

        public void SetAccessZone(string accessZone) => Zone = Validatable.TrimExceededLength(accessZone, LengthConstants.NameLength);

        public void SetData(Dictionary<string, object>? data) => Data = data == null ? null : JsonConvert.SerializeObject(data);

        /// <summary>Replaces the recorded path, once the route shows which parts are secrets.</summary>
        public void MaskPath(string path) => Path = Validatable.TrimExceededLength(path, LengthConstants.NameLength) ?? "";

        /// <summary>
        /// Replaces the recorded body and headers, for the collector's processors (masking, truncation) before the
        /// record is stored.
        /// </summary>
        public void Rewrite(string? data, string? headers)
        {
            Data = data;
            Headers = Validatable.TrimExceededLength(headers, LengthConstants.ShortDescriptionLength);
        }

        public void RewriteQuery(string? query)
            => Query = Validatable.TrimExceededLength(query, LengthConstants.ShortDescriptionLength);

        protected override IEnumerable<object> GetEqualityComponents() => new []{TraceId};
    }
}
