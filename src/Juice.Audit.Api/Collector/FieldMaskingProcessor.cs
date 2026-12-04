using Juice.Audit.AspNetCore.Middleware;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Juice.Audit.Collector
{
    /// <summary>
    /// Masks, in an access record's request, the sensitive top-level keys of a JSON object body, the query parameters
    /// and the query of a <c>Referer</c> header (<see cref="AuditCollectorOptions.MaskFields"/>), as <c>UseAudit()</c>
    /// does since 10.7.2, for records from older apps. A body that is not a JSON object is left as it is. Runs before
    /// <see cref="TruncationProcessor"/>, which could cut a secret in two.
    /// </summary>
    public sealed class FieldMaskingProcessor : IAuditRecordProcessor
    {
        private readonly SensitiveFields? _fields;

        public FieldMaskingProcessor(IOptions<AuditCollectorOptions> options)
        {
            var o = options.Value;
            if (o.MaskFields is { Length: > 0 })
            {
                _fields = new SensitiveFields(o.MaskFields);
                _fields.AddUnmasked(o.UnmaskFields ?? Array.Empty<string>());
            }
        }

        public int Order => 150;

        public ValueTask<ProcessorResult> ProcessAsync(AuditRecordEnvelope record, CancellationToken cancellationToken)
        {
            if (_fields == null || record.Access?.Request is not { } request)
            {
                return new(ProcessorResult.Continue);
            }
            var data = MaskData(request.Data);
            var headers = MaskReferer(request.Headers);
            if (!ReferenceEquals(data, request.Data) || !ReferenceEquals(headers, request.Headers))
            {
                request.Rewrite(data, headers);
            }
            if (request.Query is { Length: > 0 } query && query[0] == '?')
            {
                var masked = _fields.MaskQuery(query);
                if (masked != query)
                {
                    request.RewriteQuery(masked);
                }
            }
            return new(ProcessorResult.Continue);
        }

        private string? MaskData(string? data)
        {
            if (!TryParse(data, out var json))
            {
                return data;
            }
            var changed = false;
            foreach (var property in json.Properties().Where(p => _fields!.IsSensitive(p.Name)))
            {
                // Keeps the shape UseAudit() writes: ["***"] for form fields, "***" for route values.
                JToken masked = property.Value is JArray ? new JArray(SensitiveFields.Mask) : SensitiveFields.Mask;
                if (!JToken.DeepEquals(property.Value, masked))
                {
                    property.Value = masked;
                    changed = true;
                }
            }
            return changed ? json.ToString(Formatting.None) : data;
        }

        private string? MaskReferer(string? headers)
        {
            if (!TryParse(headers, out var json) || json.Property("Referer", StringComparison.OrdinalIgnoreCase) is not { } referer)
            {
                return headers;
            }
            var changed = false;
            IEnumerable<JToken> values = referer.Value is JArray array ? array : new[] { referer.Value };
            foreach (var value in values.OfType<JValue>().Where(v => v.Type == JTokenType.String))
            {
                var url = (string)value!;
                var masked = _fields!.MaskUrl(url);
                if (masked != url)
                {
                    value.Value = masked;
                    changed = true;
                }
            }
            return changed ? json.ToString(Formatting.None) : headers;
        }

        /// <summary>
        /// Date-like strings are kept as written. Invalid or deeply nested JSON (Newtonsoft stops at 64 levels) is no
        /// object to mask: the caller keeps the text.
        /// </summary>
        private static bool TryParse(string? text, out JObject json)
        {
            json = null!;
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }
            try
            {
                using var reader = new JsonTextReader(new StringReader(text)) { DateParseHandling = DateParseHandling.None };
                json = JObject.Load(reader);
                return true;
            }
            catch (JsonException)
            {
                return false;
            }
        }
    }
}
