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

        /// <summary>The query string with the value of every sensitive parameter replaced by the mask.</summary>
        internal string MaskQuery(string query)
        {
            var parameters = query.Substring(1).Split('&').Select(p =>
            {
                var separator = p.IndexOf('=');
                return separator < 0 || !IsSensitive(Uri.UnescapeDataString(p.Substring(0, separator).Replace('+', ' ')))
                    ? p
                    : p.Substring(0, separator + 1) + Mask;
            });
            return "?" + string.Join("&", parameters);
        }

        /// <summary>The URL with the query's sensitive values masked; scheme, host, path and fragment are kept.</summary>
        internal string MaskUrl(string url)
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
            return url.Substring(0, queryStart) + MaskQuery(url.Substring(queryStart, queryEnd - queryStart)) + url.Substring(queryEnd);
        }

        private static string Normalize(string name)
            => new string(name.Where(c => c is not ('_' or '-' or '.' or ' ')).ToArray()).ToLowerInvariant();
    }
}
