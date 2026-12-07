using System.Text;
using System.Text.RegularExpressions;
using Juice.Audit.AspNetCore.Middleware;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;

namespace Juice.Audit.Collector
{
    /// <summary>
    /// Masks, in an access record's request, the sensitive keys of a JSON object or array body at any depth, the query
    /// parameters and the query of a <c>Referer</c> header (<see cref="AuditCollectorOptions.MaskFields"/>), as
    /// <c>UseAudit()</c> does since 10.7.2, for records from older apps. Any other body, or invalid JSON, is left as it is. Runs before
    /// <see cref="TruncationProcessor"/>, which could cut a secret in two.
    /// </summary>
    public sealed class FieldMaskingProcessor : IAuditRecordProcessor
    {
        /// <summary>A JSON string, or the start of one that was cut off.</summary>
        private const string JsonString = @"""(?:[^""\\]|\\.)*(?:""|\\?$)";

        // The Referer's value, a string or an array of them, in headers that may have been cut to the column's length.
        private static readonly Regex RefererValue = new(
            $@"(?<=""Referer""\s*:\s*)(?:{JsonString}|\[\s*(?:{JsonString}\s*,?\s*)*(?:\]|$))",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture);

        private static readonly Regex StringValue = new(@"""((?:[^""\\]|\\.)*)(""|\\?$)",RegexOptions.CultureInvariant);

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
            var data = MaskData(request.Data, _fields);
            var headers = MaskReferer(request.Headers, _fields);
            if (!ReferenceEquals(data, request.Data) || !ReferenceEquals(headers, request.Headers))
            {
                request.Rewrite(data, headers);
            }
            if (request.Query is { Length: > 0 } query)
            {
                var masked = MaskQuery(query, _fields);
                if (masked != query)
                {
                    request.RewriteQuery(masked);
                }
            }
            return new(ProcessorResult.Continue);
        }

        /// <summary>A query string from other producers may come without its leading question mark.</summary>
        private static string MaskQuery(string query, SensitiveFields fields)
            => query[0] == '?' ? fields.MaskQuery(query) : fields.MaskQuery("?" + query).Substring(1);

        /// <summary>
        /// Rewrites a JSON object or array as it is read, so nothing is built in memory but the result. A body that is
        /// invalid, or another JSON value, is returned unchanged.
        /// </summary>
        private static string? MaskData(string? data, SensitiveFields fields)
        {
            if (string.IsNullOrWhiteSpace(data))
            {
                return data;
            }
            try
            {
                using var reader = new JsonTextReader(new StringReader(data)) { DateParseHandling = DateParseHandling.None, MaxDepth = null };
                if (!reader.Read() || reader.TokenType is not (JsonToken.StartObject or JsonToken.StartArray))
                {
                    return data;
                }
                var result = new StringBuilder(data.Length);
                using var writer = new JsonTextWriter(new StringWriter(result));
                var changed = MaskTokens(reader, writer, fields);
                writer.Flush();
                // Anything after the body's value makes the body invalid: Read() throws.
                return !reader.Read() && changed ? result.ToString() : data;
            }
            catch (JsonException)
            {
                return data;
            }
        }

        /// <summary>
        /// Copies the container the reader is on, token by token, masking the sensitive keys at any depth and the URLs in
        /// string values. A loop, not recursion: no nesting can exhaust the stack or be skipped.
        /// </summary>
        private static bool MaskTokens(JsonReader reader, JsonWriter writer, SensitiveFields fields)
        {
            var changed = false;
            do
            {
                switch (reader.TokenType)
                {
                    case JsonToken.PropertyName:
                        var name = (string)reader.Value!;
                        writer.WritePropertyName(name);
                        if (!fields.IsSensitive(name))
                        {
                            break;
                        }
                        reader.Read();
                        // Keeps the shape UseAudit() writes: ["***"] for form fields, "***" for route values.
                        var isArray = reader.TokenType == JsonToken.StartArray;
                        changed |= !IsMask(reader);
                        reader.Skip();
                        if (isArray)
                        {
                            writer.WriteStartArray();
                        }
                        writer.WriteValue(SensitiveFields.Mask);
                        if (isArray)
                        {
                            writer.WriteEndArray();
                        }
                        break;
                    case JsonToken.String:
                        var text = (string)reader.Value!;
                        var masked = fields.MaskNested(text);
                        writer.WriteValue(masked);
                        changed |= masked != text;
                        break;
                    default:
                        writer.WriteToken(reader, false);
                        break;
                }
                if (reader.Depth == 0 && reader.TokenType is JsonToken.EndObject or JsonToken.EndArray)
                {
                    return changed;
                }
            }
            while (reader.Read());
            throw new JsonReaderException("Unexpected end of the body");
        }

        /// <summary>Whether the value is <c>"***"</c> or <c>["***"]</c>; leaves the reader inside the value.</summary>
        private static bool IsMask(JsonReader reader)
        {
            if (reader.TokenType == JsonToken.String)
            {
                return (string?)reader.Value == SensitiveFields.Mask;
            }
            if (reader.TokenType != JsonToken.StartArray)
            {
                return false;
            }
            var depth = reader.Depth;
            var masked = reader.Read() && reader.TokenType == JsonToken.String && (string?)reader.Value == SensitiveFields.Mask
                && reader.Read() && reader.TokenType == JsonToken.EndArray;
            while (reader.Depth > depth && reader.Read())
            {
            }
            return masked;
        }

        /// <summary>
        /// Works on the text, not the parsed JSON: the headers are cut to the column's length, which leaves them
        /// invalid more often than not, and a long OAuth callback would keep its code.
        /// </summary>
        private static string? MaskReferer(string? headers, SensitiveFields fields)
        {
            if (string.IsNullOrEmpty(headers))
            {
                return headers;
            }
            var masked = RefererValue.Replace(headers, value => StringValue.Replace(value.Value,
                url => "\"" + fields.MaskUrl(url.Groups[1].Value) + url.Groups[2].Value));
            return masked == headers ? headers : masked;
        }
    }
}
