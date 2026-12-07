using System;
using System.Diagnostics;
using System.Security.Claims;
using Grpc.Core;
using Juice.Audit.Api.Extensions;
using Juice.Audit.Api.Scopes;
using Juice.Audit.Domain.AccessLogAggregate;
using Juice.Measurement;
using Juice.Measurement.Internal;
using Juice.MultiTenant;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using Newtonsoft.Json;

namespace Juice.Audit.AspNetCore.Middleware
{
    public class AuditMiddleware
    {
        private RequestDelegate _next;
        private string _appName;
        private AuditFilterOptions _filter;

        /// <summary>
        /// Set to <c>true</c> on a traced request's span when time logging matched (<c>[TimeLogging]</c> or
        /// <see cref="AuditFilterOptions.ExecutionTimeThreshold"/>), so these requests can be found by attribute.
        /// </summary>
        public const string TimeLoggedTag = "juice.audit.time_logged";

        /// <summary>
        /// The W3C trace id (32 hex characters) of the request's activity, the id tracing back ends such as Juice
        /// Observability show, so an audit record can be looked up there. Falls back to ASP.NET's request id when the
        /// request has no W3C activity.
        /// </summary>
        private string GetTraceId(HttpContext context)
            => AuditRecorder.TraceId(Activity.Current, context.TraceIdentifier);

        public AuditMiddleware(RequestDelegate next, string appName, AuditFilterOptions options)
        {
            _next = next;
            _appName = appName;
            _filter = options;
        }

        public async Task InvokeAsync(HttpContext context)
        {
            if (_filter.IsCollectorCall(context.Request.Path.Value))
            {
                await _next(context);
                return;
            }
            // An error page re-executes the request through the pipeline: a first pass has audited it already.
            if (!context.Items.TryAdd(AuditedKey, true))
            {
                await _next(context);
                return;
            }
            var original = new Original(context);
            using var auditContextAccessor = context.RequestServices.GetRequiredService<IAuditContextAccessor>();
            var logger = context.RequestServices.GetRequiredService<ILogger<AuditMiddleware>>();

            using var tracker = context.RequestServices.GetService<ITimeTracker>() ?? new TimeTracker();
            // The request's span, captured before the tracker's scopes become the current activity.
            var activity = Activity.Current;
            try
            {
                InitAuditContext(auditContextAccessor, context, original);
                tracker.Checkpoint("InitAuditContext");
                if(logger.IsEnabled(LogLevel.Debug))
                {
                    logger.LogDebug("Version: {0}, TraceId: {1}", auditContextAccessor.AuditContext.Version, GetTraceId(context));
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Error while initializing the audit context");
            }

            try
            {
                PreRequestCollectInfo(auditContextAccessor, tracker, context, activity, original);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Error while collecting the request information");
            }

            // Per request: the middleware is one instance shared by concurrent requests.
            string? action = null;
            IDictionary<string, string>? routeValues = null;
            bool isMatch = false;
            bool isTimeExceeded = false;
            bool isMeasureRequested = false;
            try
            {
                using (tracker.BeginScope("Invoke"))
                {
                    await _next(context);
                }


                var status = context.RequestAborted.IsCancellationRequested
                    ? _filter.RequestAbortedStatusCode
                    : context.Response.StatusCode;

                isMeasureRequested = auditContextAccessor.AuditContext.IsRequestedForMeasureLog(tracker.ElapsedTime);
                isTimeExceeded = _filter.ExecutionTimeThreshold.HasValue && tracker.ElapsedTime.TotalMilliseconds > _filter.ExecutionTimeThreshold;

                var isRequested = auditContextAccessor.AuditContext.IsRequestedForAccessLog(status);
                var rule = string.Empty;
                var isFilterMatched = _filter.IsMatch(original.Path, context.Request.Method, status, out rule, out action, out routeValues);
                isMatch = isRequested
                    || original.Error != null
                    || auditContextAccessor.AuditContext.IsRequestedForAuditLog
                    || isTimeExceeded
                    || isMeasureRequested
                    || isFilterMatched;

                if (logger.IsEnabled(LogLevel.Debug))
                {
                    logger.LogDebug("Status: {0}; AccessLog requested: {1}; DataAudit requested: {2};  TimeExceeded: {3}; MeasureRequested {4}; FilterMatched {5} {6}",
                        status,
                        isRequested, auditContextAccessor.AuditContext.IsRequestedForAuditLog, isTimeExceeded, isMeasureRequested, isFilterMatched, rule
                        );
                }

                if (!isMatch)
                {
                    return;
                }
                AuditRecorder.SetReasons(auditContextAccessor.AuditContext, isFilterMatched, rule, isRequested,
                    isMeasureRequested, isTimeExceeded);
                try
                {
                    PostRequestColllectInfo(auditContextAccessor, context, tracker, original, action, routeValues, original.Error);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Error while collecting the response information");
                }
            }
            catch (Exception ex)
            {
                isMatch = true;
                try
                {
                    PostRequestColllectInfo(auditContextAccessor, context, tracker, original, action, routeValues, ex);
                }
                catch (Exception ex1)
                {
                    logger.LogWarning(ex1, "Error while collecting the response error");
                }
                throw;
            }
            finally
            {
                if (isMatch)
                {
                    await AuditRecorder.PersistAsync(context.RequestServices, auditContextAccessor.AuditContext, tracker, logger);
                }

                if (isTimeExceeded || isMeasureRequested)
                {
                    await AuditRecorder.SaveTimeAsync(context.RequestServices, auditContextAccessor.AuditContext, tracker,
                        activity, GetTraceId(context), logger);
                }
            }

        }

        private string? GetUser(HttpContext context)
        {
            return context.User.FindFirst("preferred_username")?.Value
                ?? context.User.FindFirst("name")?.Value
                ?? context.User.FindFirst(ClaimTypes.Name)?.Value;
        }

        /// <summary>
        /// The current tenant, if the app is multi-tenant (<see cref="ITenantAccessor"/> is registered).
        /// </summary>
        private string? GetTenantId(HttpContext context)
        {
            return context.RequestServices.GetService<ITenantAccessor>()?.Tenant?.Id;
        }

        private void InitAuditContext(IAuditContextAccessor auditContextAccessor,
            HttpContext context, Original original)
        {
            auditContextAccessor.Init(DefaultAction(original.Path),GetUser(context), GetTenantId(context));
            context.Response.Headers.TryAdd("X-Trace-Id", GetTraceId(context));
        }

        private void CollectRequestInfo(IAuditContextAccessor auditContextAccessor,
            HttpContext context, Activity? activity, Original original)
        {

            var requestInfo = new RequestInfo(
                context.Request.Method,
                original.Path,
                default,
                original.Query.HasValue ? _filter.MaskQuery(original.Query.Value!) : default,
                JsonConvert.SerializeObject(context.Request.Headers
                    .Where(h => _filter.IsReqHeaderMatch(h.Key))
                    .ToDictionary(x => x.Key, x => string.Equals(x.Key, "Referer", StringComparison.OrdinalIgnoreCase)
                        ? new StringValues(x.Value.Select(v => _filter.MaskUrl(v!)).ToArray())
                        : x.Value)),
                context.Request.Scheme,
                context.Connection.RemoteIpAddress?.ToString(),
                GetTraceId(context),
                context.Request.Host.ToString()
                )
            ;
            
            auditContextAccessor.AuditContext.SetRequestInfo(requestInfo);
            AuditRecorder.SetSpanId(auditContextAccessor.AuditContext, activity);
            if (original.ReExecutedAs != null)
            {
                auditContextAccessor.AuditContext.AccessRecord.SetMetadata("ReExecutedAs", original.ReExecutedAs);
            }
        }

        private void CollectServerInfo(IAuditContextAccessor auditContextAccessor)
            => auditContextAccessor.AuditContext.SetServerInfo(AuditRecorder.CreateServerInfo(_appName));

        private void PreRequestCollectInfo(IAuditContextAccessor auditContextAccessor,
            ITimeTracker tracker,
            HttpContext context, Activity? activity, Original original)
        {
            using var _ = tracker.BeginScope("PreRequestCollectInfo");
            CollectRequestInfo(auditContextAccessor, context, activity, original);
            tracker.Checkpoint("CollectRequestInfo");
            CollectServerInfo(auditContextAccessor);
            tracker.Checkpoint("CollectServerInfo");
        }

        private static string DefaultAction(PathString path)
            => StringUtils.PathToAction(path.GetPathComponents().path) ?? "Unknown";

        /// <summary>
        /// The path is recorded before routing runs, so a secret route value (<c>/reset/{token}</c>) is masked
        /// once the endpoint is known. A re-executed request that failed before routing has no endpoint to go by:
        /// every segment after the first is masked.
        /// </summary>
        /// <returns>The masked path, or <c>null</c> when it has nothing to mask.</returns>
        private string? MaskedPath(Original original, List<string> secrets, RequestInfo? request)
        {
            string path;
            if (original.Endpoint is RouteEndpoint { RoutePattern: var pattern })
            {
                if (secrets.Count == 0)
                {
                    return null;
                }
                path = MaskPath(pattern, original.Path, secrets);
            }
            else if (original.ReExecutedAs != null)
            {
                path = new PathString(string.Join('/', (original.Path.Value ?? string.Empty).Split('/')
                    .Select((s, i) => i < 2 || s.Length == 0 ? s : AuditFilterOptions.Mask))).ToString();
            }
            else
            {
                return null;
            }
            // Without request info (collecting it failed), the path is still masked for the action.
            return path == request?.Path ? null : path;
        }

        /// <summary>The route values of the endpoint's sensitive parameters, longest first.</summary>
        private List<string> SensitiveRouteValues(Original original)
            => original.Endpoint is RouteEndpoint { RoutePattern: var pattern }
                ? pattern.Parameters.Where(p => _filter.IsSensitiveField(p.Name))
                    .Select(p => original.RouteValues[p.Name]?.ToString())
                    .OfType<string>().Where(s => s.Length > 0).OrderByDescending(s => s.Length).ToList()
                : new List<string>();

        /// <returns>The path in the form it is stored in.</returns>
        private string MaskPath(RoutePattern pattern, PathString path, List<string> secrets)
        {
            var text = path.Value ?? string.Empty;
            var requestSegments = text.Split('/').Skip(1).ToArray();
            var segments = pattern.PathSegments;
            var hasCatchAll = segments[^1].Parts.Any(p => p is RoutePatternParameterPart { IsCatchAll: true });
            // An omitted trailing optional parameter leaves fewer segments; a path base or trailing slash leaves
            // more (a catch-all takes the rest), and then the pattern says nothing about which segment is which.
            if ((requestSegments.Length <= segments.Count || hasCatchAll)
                && requestSegments.Select((s, i) => LiteralsMatch(segments[Math.Min(i, segments.Count - 1)], s)).All(m => m))
            {
                var masked = new List<string>();
                for (var i = 0; i < requestSegments.Length; i++)
                {
                    // Segments past the pattern's end belong to its catch-all.
                    var sensitive = segments[Math.Min(i, segments.Count - 1)].Parts.OfType<RoutePatternParameterPart>()
                        .Where(p => _filter.IsSensitiveField(p.Name)).ToList();
                    masked.Add(sensitive.Count > 0 && requestSegments[i].Length > 0 ? AuditFilterOptions.Mask : requestSegments[i]);
                    if (sensitive.Any(p => p.IsCatchAll))
                    {
                        break;
                    }
                }
                text = "/" + string.Join('/', masked);
            }

            // Also the walk's backstop: a path base without literals can shift which segment is which.
            return new PathString(secrets.Aggregate(text, (p, s) => p.Replace(s, AuditFilterOptions.Mask))).ToString();
        }

        private static bool LiteralsMatch(RoutePatternPathSegment segment, string requestSegment)
            => segment.Parts.OfType<RoutePatternLiteralPart>().All(l => segment.IsSimple
                ? requestSegment.Equals(l.Content, StringComparison.OrdinalIgnoreCase)
                : requestSegment.Contains(l.Content, StringComparison.OrdinalIgnoreCase));

        private void PostRequestColllectInfo(IAuditContextAccessor auditContextAccessor,
            HttpContext context, ITimeTracker tracker, Original original, string? action,
            IDictionary<string, string>? routeValues, Exception? ex = default)
        {
            using var _ = tracker.BeginScope("PostRequestColllectInfo");
            if (auditContextAccessor.AuditContext.AccessRecord.User == null)
            {
                auditContextAccessor.AuditContext.SetUser(GetUser(context));
                tracker.Checkpoint("SetUser");
            }
            // The tenant may be resolved after UseAudit() (e.g. by a route strategy), so retry here
            if (auditContextAccessor.AuditContext.TenantId == null)
            {
                auditContextAccessor.AuditContext.SetTenant(GetTenantId(context));
                tracker.Checkpoint("SetTenant");
            }
            // An exception leaving the pipeline has not set a status yet: the exception handler outside
            // UseAudit() (or the server) answers 500 once it unwinds, so record that rather than the 200 default.
            var status = context.RequestAborted.IsCancellationRequested
                ? _filter.RequestAbortedStatusCode
                : ex != null && !context.Response.HasStarted
                    ? StatusCodes.Status500InternalServerError
                    : context.Response.StatusCode;
            var record = auditContextAccessor.AuditContext.AccessRecord;
            var secrets = SensitiveRouteValues(original);
            var maskedPath = MaskedPath(original, secrets, record.Request);
            if (maskedPath != null)
            {
                record.Request?.MaskPath(maskedPath);
                // The rule's action and groups came from the raw path: match the masked one instead.
                _filter.IsMatch(maskedPath, context.Request.Method, status, out var maskedRule, out var maskedAction, out routeValues);
                action = string.IsNullOrEmpty(action) ? null : maskedAction;
            }
            var dict = new Dictionary<string, object>();
            try
            {
                if (context.Request.HasFormContentType)
                {
                    dict = context.Request.Form.ToDictionary(kvp => kvp.Key,
                        kvp => (object)(_filter.IsSensitiveField(kvp.Key) ? new StringValues(AuditFilterOptions.Mask)
                            : new StringValues(kvp.Value.Select(v => _filter.MaskNested(v!)).ToArray())));
                }
                if (routeValues != null)
                {
                    foreach (var kvp in routeValues)
                    {
                        if (!dict.ContainsKey(kvp.Key))
                        {
                            dict.Add(kvp.Key, _filter.IsSensitiveField(kvp.Key) ? AuditFilterOptions.Mask : kvp.Value);
                        }
                    }
                }
                auditContextAccessor.AuditContext.AccessRecord.Request?.SetData(dict);
                tracker.Checkpoint("SetFormData");

            }
            catch { /* ignore */
                tracker.Checkpoint("SetFormDataFailure");
            }

            if (!string.IsNullOrEmpty(action))
            {
                auditContextAccessor.AuditContext.SetAction(action);
            }
            // The action the app named stays, unless it holds the secret.
            else if (maskedPath != null && (record.Action == DefaultAction(original.Path) || secrets.Any(record.Action.Contains)))
            {
                auditContextAccessor.AuditContext.SetAction(DefaultAction(new PathString(maskedPath)));
            }

            auditContextAccessor.AuditContext.UpdateResponseInfo(responseInfo =>
            {
                if (ex != null)
                {
                    // The type, never the message: it can carry input or secrets (W-62). Logs and traces keep the full error.
                    responseInfo.TrySetMessage(ex.GetType().ToString());
                    if (ex.StackTrace is { } trace)
                    {
                        responseInfo.TrySetError(trace);
                    }
                }
                else if (context.RequestAborted.IsCancellationRequested)
                {
                    responseInfo.TrySetMessage("Request aborted");
                }

                responseInfo.SetResponseInfo(status,
                    JsonConvert.SerializeObject(context.Response.Headers
                        .Where(h => _filter.IsResHeaderMatch(h.Key))
                        .ToDictionary(x => x.Key, x => x.Value)),
                        (long)tracker.ElapsedTime.TotalMilliseconds);
            });
            tracker.Checkpoint("UpdateResponseInfo");
            if (context.Response.StatusCode == StatusCodes.Status401Unauthorized
                || context.Response.StatusCode == StatusCodes.Status403Forbidden)
            {
                auditContextAccessor.AuditContext.AccessRecord.Restricted();
                tracker.Checkpoint("Restricted");
            }
        }

        private const string AuditedKey = "Juice.Audit.Audited";

        /// <summary>
        /// The request as the app received it. An error page that re-executes it (status code pages, exception
        /// handler) replaces the path, the query and the endpoint with its own, and keeps the originals in a feature.
        /// On any other request these are read from the context when asked, as routing or a rewriter set them.
        /// </summary>
        private sealed class Original
        {
            private readonly HttpContext _context;
            private readonly PathString _path;
            private readonly QueryString _query;
            private readonly Endpoint? _endpoint;
            private readonly RouteValueDictionary? _routeValues;
            private readonly EndpointCapture? _capture;

            public Original(HttpContext context)
            {
                _context = context;
                var status = context.Features.Get<IStatusCodeReExecuteFeature>();
                var handled = context.Features.Get<IExceptionHandlerPathFeature>();
                if (status == null && handled == null)
                {
                    _capture = new EndpointCapture(context.Features);
                    return;
                }
                // The handler's feature wins: an error page that fails too has re-executed the handler's own path.
                ReExecutedAs = context.Request.Path.Value;
                _path = new PathString(handled?.Path ?? status!.OriginalPath);
                _query = status != null ? new QueryString(status.OriginalQueryString) : context.Request.QueryString;
                Error = handled?.Error;
#if NET7_0_OR_GREATER
                (_endpoint, _routeValues) = handled != null ? (handled.Endpoint, handled.RouteValues) : (status!.Endpoint, status.RouteValues);
#else
                (_endpoint, _routeValues) = (handled?.Endpoint, handled?.RouteValues);
#endif
            }

            /// <summary>The error page's path; <c>null</c> when the request was not re-executed.</summary>
            public string? ReExecutedAs { get; }
            public Exception? Error { get; }
            public PathString Path => ReExecutedAs == null ? _context.Request.Path : _path;
            public QueryString Query => ReExecutedAs == null ? _context.Request.QueryString : _query;
            public Endpoint? Endpoint
                => ReExecutedAs != null ? _endpoint : _capture!.Cleared ? _capture.First : _context.GetEndpoint();
            public RouteValueDictionary RouteValues
                => ReExecutedAs != null ? _routeValues ?? new() : _capture!.FirstRouteValues ?? _context.Request.RouteValues;
        }

        /// <summary>
        /// Stands in for the request's <see cref="IEndpointFeature"/>, delegating every get and set, and keeps the first
        /// endpoint set. An error page middleware re-executing the request clears the endpoint (<c>SetEndpoint(null)</c>)
        /// and does not put it back, and the error page's routing sets its own. On that first clear the original endpoint
        /// and a copy of its route values are kept (status code pages on net6.0 empty the dictionary in place). An app
        /// that replaces an endpoint with another never clears it, so its current endpoint stays authoritative.
        /// </summary>
        private sealed class EndpointCapture : IEndpointFeature
        {
            private readonly IFeatureCollection _features;
            private readonly IEndpointFeature? _inner;
            private Endpoint? _own;

            public EndpointCapture(IFeatureCollection features)
            {
                _features = features;
                _inner = features.Get<IEndpointFeature>();
                features.Set<IEndpointFeature>(this);
                // Routing may already have run (WebApplication, UseRouting() before UseAudit()).
                First = _inner?.Endpoint;
            }

            /// <summary>The first endpoint set.</summary>
            public Endpoint? First { get; private set; }
            /// <summary>The first endpoint's route values, copied when it was cleared; <c>null</c> until then.</summary>
            public RouteValueDictionary? FirstRouteValues { get; private set; }
            public bool Cleared => FirstRouteValues != null;

            public Endpoint? Endpoint
            {
                get => _inner != null ? _inner.Endpoint : _own;
                set
                {
                    if (value == null && First != null && FirstRouteValues == null)
                    {
                        FirstRouteValues = _features.Get<IRouteValuesFeature>()?.RouteValues is { } values ? new(values) : new();
                    }
                    First ??= value;
                    if (_inner != null) { _inner.Endpoint = value; } else { _own = value; }
                }
            }
        }

    }
}
