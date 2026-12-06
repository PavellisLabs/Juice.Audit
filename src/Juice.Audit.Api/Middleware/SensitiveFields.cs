namespace Juice.Audit.AspNetCore.Middleware
{
    /// <summary>
    /// The names of the form fields, route values and query parameters stored as <see cref="Mask"/>, and the
    /// helpers applying them to a query string or URL. Shared by <c>UseAudit()</c> and the audit collector.
    /// </summary>
    internal sealed class SensitiveFields
    {
        /// <summary>The value stored in place of a sensitive form field, route value or query parameter.</summary>
        internal const string Mask = "***";

        internal static readonly string[] DefaultNames = { "password", "passwd", "pwd", "secret", "token", "code",
            "verifier", "assertion", "otp", "apikey", "credential" };

        private string[] _masked;
        private string[] _unmasked = Array.Empty<string>();

        internal SensitiveFields(IEnumerable<string> masked) => _masked = masked.Select(Normalize).ToArray();

        internal void AddMasked(IEnumerable<string> names) => _masked = _masked.Concat(names.Select(Normalize)).ToArray();

        internal void AddUnmasked(IEnumerable<string> names) => _unmasked = _unmasked.Concat(names.Select(Normalize)).ToArray();

        internal bool IsSensitive(string name)
        {
            var normalized = Normalize(name);
            return !_unmasked.Contains(normalized) && _masked.Any(normalized.Contains);
        }

        /// <summary>
        /// The query string with the value of every sensitive parameter replaced by the mask. With <paramref name="nested"/>,
        /// a value holding a URL (<see cref="MaskNested"/>) is masked inside too, one level only.
        /// </summary>
        internal string MaskQuery(string query, bool nested = true)
        {
            var parameters = query.Substring(1).Split('&').Select(p =>
            {
                var separator = p.IndexOf('=');
                if (separator < 0)
                {
                    return p;
                }
                if (IsSensitive(Uri.UnescapeDataString(p.Substring(0, separator).Replace('+', ' '))))
                {
                    return p.Substring(0, separator + 1) + Mask;
                }
                if (!nested)
                {
                    return p;
                }
                var value = Uri.UnescapeDataString(p.Substring(separator + 1).Replace('+', ' '));
                var masked = MaskNested(value);
                return masked == value ? p : p.Substring(0, separator + 1) + Uri.EscapeDataString(masked);
            });
            return "?" + string.Join("&", parameters);
        }

        /// <summary>
        /// A value holding a <c>?</c> is taken for a URL, and its query masked by name (not looked into again); any other
        /// value is returned as it is. A value that is no URL may be over-masked.
        /// </summary>
        internal string MaskNested(string value) => value.Contains('?') ? MaskUrl(value, false) : value;

        /// <summary>The URL with the query's sensitive values masked; scheme, host, path and fragment are kept.</summary>
        internal string MaskUrl(string url, bool nested = true)
        {
            var queryStart = url.IndexOf('?');
            if (queryStart < 0)
            {
                return url;
            }
            var queryEnd = url.IndexOf('#', queryStart);
            if (queryEnd < 0)
            {
                queryEnd = url.Length;
            }
            return url.Substring(0, queryStart) + MaskQuery(url.Substring(queryStart, queryEnd - queryStart), nested) + url.Substring(queryEnd);
        }

        private static string Normalize(string name)
            => new string(name.Where(c => c is not ('_' or '-' or '.' or ' ')).ToArray()).ToLowerInvariant();
    }
}
