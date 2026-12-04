using Juice.Audit.AspNetCore.Middleware;

namespace Juice.Audit.Collector
{
    /// <summary>
    /// What the collector's built-in processors do to a record before it is stored. Bound from <c>Audit:Collector</c>,
    /// then <c>AddAuditCollector(configure)</c>.
    /// </summary>
    public sealed class AuditCollectorOptions
    {
        /// <summary>
        /// Request and response headers whose value is replaced by <see cref="RedactMask"/>, by name, ignoring case.
        /// Configuration adds to this list; set the property in code to replace it.
        /// </summary>
        public string[] RedactHeaders { get; set; } = { "Authorization", "Cookie", "Set-Cookie", "X-Api-Key" };

        public string RedactMask { get; set; } = "***";

        /// <summary>
        /// Names, as in <c>AuditFilterOptions.MaskFields</c>, of the form fields, query parameters (also in a
        /// <c>Referer</c>) and other top-level keys of a JSON request body whose value is stored as <c>***</c>: it
        /// covers apps older than 10.7.2, which send them unmasked. Configuration adds to this list; set the property
        /// in code to replace it, and empty to turn the masking off.
        /// </summary>
        public string[] MaskFields { get; set; } = SensitiveFields.DefaultNames.ToArray();

        /// <summary>Names stored as they are, though <see cref="MaskFields"/> would mask them.</summary>
        public string[] UnmaskFields { get; set; } = Array.Empty<string>();

        /// <summary>
        /// The longest request body, response body and response error kept, in characters, and the largest
        /// <c>DataAudit.Changes</c>, in UTF-8 bytes. Longer values are cut, and the original sizes noted.
        /// </summary>
        public int MaxBodyLength { get; set; } = 64 * 1024;
    }
}
