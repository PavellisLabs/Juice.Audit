using System.Data;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Routing;

namespace Juice.Audit.AspNetCore.Middleware
{
    public class AuditFilterOptions
    {
        /// <summary>
        /// The HTTP methods <c>UseAudit()</c> records by default: the ones that change state. Other requests are
        /// recorded only when asked (<c>[AccessLogging]</c>, <c>AuditContext.RequestAccessLog()</c>), when they changed
        /// data, failed with an exception, or ran past a time threshold.
        /// </summary>
        public static readonly string[] DefaultMethods = { "POST", "PUT", "PATCH", "DELETE" };

        /// <summary>
        /// The audit collector's own gRPC calls (<c>Log</c>, <c>LogBatch</c>): a collector running <c>UseAudit()</c>
        /// must not record an access log for every batch it is sent.
        /// </summary>
        public const string CollectorGrpcPath = "/juice.audit.grpc.AuditGrpcService/*";

        /// <summary>
        /// The options <c>UseAudit()</c> starts from: one rule including <see cref="DefaultMethods"/> on every path,
        /// and one excluding <see cref="CollectorGrpcPath"/> above every other rule. Rules added after them take
        /// precedence over the first; <see cref="Clear"/> removes both, and with no rules at all every request is
        /// recorded.
        /// </summary>
        public static AuditFilterOptions CreateDefault()
        {
            var options = new AuditFilterOptions().Include(string.Empty, DefaultMethods);
            options.Filters = options.Filters.Append(new PathFilterEntry
            {
                Path = CollectorGrpcPath,
                IsExcluded = true,
                Priority = int.MaxValue
            }).ToArray();
            return options;
        }

        /// <summary>
        /// A call to the collector's own gRPC service while the rule excluding <see cref="CollectorGrpcPath"/> is kept:
        /// not audited at all. An exclusion only stops the rules matching; a slow or failing batch would still be
        /// recorded, an access log per batch. Removing the rule (<see cref="Clear"/>) audits them again.
        /// </summary>
        public bool IsCollectorCall(string? path)
            => path != null
                && path.StartsWith(CollectorGrpcPath.TrimEnd('*'), StringComparison.OrdinalIgnoreCase)
                && Filters.Any(f => f.IsExcluded && f.Path == CollectorGrpcPath);

        public int? ExecutionTimeThreshold { get; set; }
        public int RequestAbortedStatusCode { get; set; } = 408;
        public PathFilterEntry[] Filters { get; set; } = Array.Empty<PathFilterEntry>();

        public AuditFilterOptions Clear()
        {
            Filters = Array.Empty<PathFilterEntry>();
            return this;
        }

        public AuditFilterOptions Include(string path, params string[] methods)
        {
            var newFilters = new List<PathFilterEntry>(Filters)
            {
                new() {
                    Path = path,
                    Methods = methods,
                    Priority = Filters.Length
                }
            };
            Filters = newFilters.ToArray();
            return this;
        }

        public AuditFilterOptions Include(string path, int[] statusCodes, params string[] methods)
        {
            var newFilters = new List<PathFilterEntry>(Filters)
            {
                new() {
                    Path = path,
                    Methods = methods,
                    StatusCodes = statusCodes,
                    Priority = Filters.Length
                }
            };
            Filters = newFilters.ToArray();
            return this;
        }

        public AuditFilterOptions Exclude(string path, params string[] methods)
        {
            var newFilters = new List<PathFilterEntry>(Filters)
            {
                new() {
                    Path = path,
                    Methods = methods,
                    Priority = Filters.Length,
                    IsExcluded = true
                }
            };
            Filters = newFilters.ToArray();
            return this;
        }

        public AuditFilterOptions Exclude(string path, int[] statusCodes, params string[] methods)
        {
            var newFilters = new List<PathFilterEntry>(Filters)
            {
                new() {
                    Path = path,
                    Methods = methods,
                    StatusCodes = statusCodes,
                    Priority = Filters.Length,
                    IsExcluded = true
                }
            };
            Filters = newFilters.ToArray();
            return this;
        }

        public AuditFilterOptions Merge(params PathFilterEntry[] entries)
        {
            var newFilters = new List<PathFilterEntry>(Filters);
            newFilters.AddRange(entries.Where(e => !IsExists(e) || e.Priority != 0).ToArray());
            Filters = newFilters.ToArray();
            return this;
        }

        public bool IsMatch(string path, string method, int? statusCode, out string? rule, out string? action, out IDictionary<string, string>? routeValues)
        {
            if (Filters.Length == 0)
            {
                rule = null;
                action = null;
                routeValues = null;
                return true;
            }
            foreach (var filter in Filters.OrderByDescending(f => f.Priority))
            {
                if (filter.IsMatch(path, method, statusCode, out var route, out routeValues))
                {
                    rule = filter.ToString();
                    action = StringUtils.PathToAction(route);
                    return !filter.IsExcluded;
                }
            }
            rule = null;
            action = null;
            routeValues = null;
            return false;
        }
        public bool IsMatch(string path, string method, out string? rule, out string? action, out IDictionary<string, string>? routeValues)
            => IsMatch(path, method, null, out rule, out action, out routeValues);
        public bool IsExists(PathFilterEntry entry)
        {
            return Filters.Any(f => (f.Path == entry.Path || (f.IsGlobal && entry.IsGlobal))
                           && f.Methods.Length == entry.Methods.Length
                                          && f.Methods.All(m => entry.Methods.Contains(m, new StringComparer()))
                                                         && f.StatusCodes.Length == entry.StatusCodes.Length
                                                                        && f.StatusCodes.All(s => entry.StatusCodes.Contains(s))
                                                                                       && f.IsExcluded == entry.IsExcluded);
        }

        public string[] ReqHeaders = new string[] {
            ":authority:",
            "accept-#",
            "content-*",
            "x-forwarded-#",
            "referer",
            "user-agent"
        };

        public string[] ResHeaders = new string[]
        {
            "content-*"
        };

        public AuditFilterOptions StoreEmptyRequestHeaders()
        {
            ReqHeaders = Array.Empty<string>();
            return this;
        }

        public AuditFilterOptions StoreRequestHeaders(params string[] headers)
        {
            var newHeaders = new List<string>(ReqHeaders);
            newHeaders.AddRange(headers);
            ReqHeaders = newHeaders.ToArray();
            return this;
        }

        public AuditFilterOptions StoreEmptyResponseHeaders()
        {
            ResHeaders = Array.Empty<string>();
            return this;
        }

        public AuditFilterOptions StoreResponseHeaders(params string[] headers)
        {
            var newHeaders = new List<string>(ResHeaders);
            newHeaders.AddRange(headers);
            ResHeaders = newHeaders.ToArray();
            return this;
        }


        /// <summary>The value stored in place of a sensitive form field, route value or query parameter.</summary>
        internal const string Mask = "***";

        private string[] _maskedFields = { "password", "passwd", "pwd", "secret", "token", "code", "verifier",
            "assertion", "otp", "apikey", "credential" };
        private string[] _unmaskedFields = Array.Empty<string>();

        /// <summary>
        /// Also masks the form fields, route values and query parameters whose name contains one of <paramref name="names"/>
        /// (ignoring case, <c>_ - .</c> and spaces). The defaults cover passwords, secrets, tokens, codes, verifiers,
        /// assertions, one-time passwords, API keys and credentials.
        /// </summary>
        public AuditFilterOptions MaskFields(params string[] names)
        {
            _maskedFields = _maskedFields.Concat(names.Select(Normalize)).ToArray();
            return this;
        }

        /// <summary>Stores the fields named exactly <paramref name="names"/> (normalised as in <see cref="MaskFields"/>) as they are.</summary>
        public AuditFilterOptions UnmaskFields(params string[] names)
        {
            _unmaskedFields = _unmaskedFields.Concat(names.Select(Normalize)).ToArray();
            return this;
        }

        internal bool IsSensitiveField(string name)
        {
            var normalized = Normalize(name);
            return !_unmaskedFields.Contains(normalized) && _maskedFields.Any(normalized.Contains);
        }

        /// <summary>The query string with the value of every sensitive parameter replaced by the mask.</summary>
        internal string MaskQuery(string query)
        {
            var parameters = query.Substring(1).Split('&').Select(p =>
            {
                var separator = p.IndexOf('=');
                return separator < 0 || !IsSensitiveField(Uri.UnescapeDataString(p.Substring(0, separator).Replace('+', ' ')))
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

        public bool IsReqHeaderMatch(string header)
        {
            return ReqHeaders.Any(h =>
                StringUtils.IsHeaderMatch(header, h));
        }

        public bool IsResHeaderMatch(string header)
        {
            return ResHeaders.Any(h =>
                StringUtils.IsHeaderMatch(header, h));
        }

    }

    public class PathFilterEntry
    {
        public int Priority { get; set; } = 0;
        public bool IsExcluded { get; set; } = false;
        public string Path { get; set; } = string.Empty;
        public string[] Methods { get; set; } = Array.Empty<string>();
        public int[] StatusCodes { get; set; } = Array.Empty<int>();
        public bool IsGlobal => Path == string.Empty;

        private bool IsMatch(string path, string method, out string? action, out IDictionary<string, string>? routeValues)
        {
            var match = StringUtils.IsPathMatch(path, Path, out action, out routeValues);
            return (IsGlobal || match)
                && (Methods.Length == 0 || Methods.Contains(method, new StringComparer()));
        }

        public bool IsMatch(string path, string method, int? statusCode, out string? action, out IDictionary<string, string>? routeValues)
        {
            return IsMatch(path, method, out action, out routeValues)
                && (!statusCode.HasValue || StatusCodes.Length == 0 || StatusCodes.Contains(statusCode.Value));
        }

        override public string ToString()
        {
            var methods = Methods.Length > 0 ? string.Join(",", Methods) : "All";
            var statusCodes = StatusCodes.Length > 0 ? string.Join(",", StatusCodes) : "All";
            var path = IsGlobal ? "*" : Path;
            return $"{(IsExcluded ? "Exclude" : "Include")} {path} [{methods}] [{statusCodes}] (Priority: {Priority})";
        }
    }

    internal class StringComparer : IEqualityComparer<string>
    {
        public bool Equals(string? x, string? y)
        {
            return string.Equals(x, y, StringComparison.OrdinalIgnoreCase);
        }
        public int GetHashCode(string obj)
        {
            return obj.GetHashCode();
        }
    }
}
