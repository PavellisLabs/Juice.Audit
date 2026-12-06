using System.Text;
using System.Text.RegularExpressions;
using Juice.Audit.AspNetCore.Middleware;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;

namespace Juice.Audit.Collector
{
    /// <summary>
    /// Masks, in an access record's request, the sensitive keys of a JSON object body (to depth 8), the query parameters
    /// and the query of a <c>Referer</c> header (<see cref="AuditCollectorOptions.MaskFields"/>), as <c>UseAudit()</c>
    /// does since 10.7.2, for records from older apps. A body that is not a JSON object is left as it is. Runs before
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

        /// <summary>Keys nested deeper than this (the body's own keys are depth 1) are copied unchanged.</summary>
        private const int MaxKeyDepth = 8;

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
        /// Rewrites a JSON object as it is read, so nothing is built in memory but the result. A body that is invalid or
        /// no object is returned unchanged.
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
                if (!reader.Read() || reader.TokenType != JsonToken.StartObject)
                {
                    return data;
                }
                var result = new StringBuilder(data.Length);
                using var writer = new JsonTextWriter(new StringWriter(result));
                var changed = MaskValue(reader, writer, fields);
                writer.Flush();
                // Anything after the object makes the body invalid: Read() throws.
                return !reader.Read() && changed ? result.ToString() : data;
            }
            catch (JsonException)
            {
                return data;
            }
        }

        /// <summary>
        /// Copies the value the reader is on, masking the sensitive keys and the URLs in string values inside it.
        /// Containers deeper than <see cref="MaxKeyDepth"/> are copied as they are, which bounds the recursion.
        /// </summary>
        private static bool MaskValue(JsonReader reader, JsonWriter writer, SensitiveFields fields)
        {
            var changed = false;
            switch (reader.TokenType)
            {
                case JsonToken.StartObject when reader.Depth < MaxKeyDepth:
                    writer.WriteStartObject();
                    while (reader.Read() && reader.TokenType == JsonToken.PropertyName)
                    {
                        var name = (string)reader.Value!;
                        writer.WritePropertyName(name);
                        reader.Read();
                        if (!fields.IsSensitive(name))
                        {
                            changed |= MaskValue(reader, writer, fields);
                            continue;
                        }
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
                    }
                    // A comment, say, ends the loop early: not a body to rewrite.
                    if (reader.TokenType != JsonToken.EndObject)
                    {
                        throw new JsonReaderException("Unexpected token " + reader.TokenType);
                    }
                    writer.WriteEndObject();
                    return changed;
                case JsonToken.StartArray when reader.Depth < MaxKeyDepth:
                    writer.WriteStartArray();
                    while (reader.Read() && reader.TokenType != JsonToken.EndArray)
                    {
                        changed |= MaskValue(reader, writer, fields);
                    }
                    writer.WriteEndArray();
                    return changed;
                case JsonToken.String:
                    var text = (string)reader.Value!;
                    var masked = fields.MaskNested(text);
                    writer.WriteValue(masked);
                    return masked != text;
                default:
                    writer.WriteToken(reader);
                    return false;
            }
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
