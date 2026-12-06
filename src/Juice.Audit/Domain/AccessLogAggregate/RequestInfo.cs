using Juice.Domain;
using Newtonsoft.Json;

namespace Juice.Audit.Domain.AccessLogAggregate
{
    public class RequestInfo : ValueObject
    {
        public RequestInfo() { }
        public RequestInfo(string method, string path, string? data, string? queryString, string? headers, string? scheme, string? remoteIpAddress, string requestId, string? host)
        {
            // What a client sends (method, path, host, scheme) is cut to its column, not refused: a refused RequestInfo
            // would lose the whole request part of the record.
            Method = Validatable.TrimExceededLength(method, LengthConstants.IdentityLength) ?? "";
            Path = Validatable.TrimExceededLength(path, LengthConstants.NameLength) ?? "";
            Data = data;
            Query = Validatable.TrimExceededLength(queryString, LengthConstants.ShortDescriptionLength);
            Headers = Validatable.TrimExceededLength(headers, LengthConstants.ShortDescriptionLength);
            Scheme = Validatable.TrimExceededLength(scheme, LengthConstants.IdentityLength);
            RIPA = remoteIpAddress;
            TraceId = requestId;
            Host = Validatable.TrimExceededLength(host, LengthConstants.NameLength);

            this.NotExceededLength(Method, LengthConstants.IdentityLength);
            this.NotExceededLength(TraceId, LengthConstants.IdentityLength);
            this.NotExceededLength(Host, LengthConstants.NameLength);
            this.NotExceededLength(Path, LengthConstants.NameLength);
            this.NotExceededLength(Scheme, LengthConstants.IdentityLength);
            this.NotExceededLength(RIPA, LengthConstants.IdentityLength);

            this.ThrowIfHasErrors();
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

        public void SetAccessZone(string accessZone)
        {
            Zone = accessZone;
            this.NotExceededLength(Zone, LengthConstants.NameLength);
            this.ThrowIfHasErrors();
        }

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
