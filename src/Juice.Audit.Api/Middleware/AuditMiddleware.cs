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
using Microsoft.AspNetCore.Http;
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
            using var auditContextAccessor = context.RequestServices.GetRequiredService<IAuditContextAccessor>();
            var logger = context.RequestServices.GetRequiredService<ILogger<AuditMiddleware>>();

            using var tracker = context.RequestServices.GetService<ITimeTracker>() ?? new TimeTracker();
            // The request's span, captured before the tracker's scopes become the current activity.
            var activity = Activity.Current;
            try
            {
                InitAuditContext(auditContextAccessor, context);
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
                PreRequestCollectInfo(auditContextAccessor, tracker, context, activity);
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
                var isFilterMatched = _filter.IsMatch(context.Request.Path, context.Request.Method, status, out rule, out action, out routeValues);
                isMatch = isRequested
                    || auditContextAccessor.AuditContext.IsRequestedForAuditLog
                    || isTimeExceeded
                    || isMeasureRequested
                    || isFilterMatched;

                if (logger.IsEnabled(LogLevel.Debug))
                {
                    logger.LogDebug("Path {0}. Status: {1}; AccessLog requested: {2}; DataAudit requested: {3};  TimeExceeded: {4}; MeasureRequested {5}; FilterMatched {6} {7}",
                        context.Request.Path, status,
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
                    PostRequestColllectInfo(auditContextAccessor, context, tracker, action, routeValues);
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
                    PostRequestColllectInfo(auditContextAccessor, context, tracker, action, routeValues, ex);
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
            HttpContext context)
        {
            var (path, id) = context.Request.Path.GetPathComponents();

            var action = StringUtils.PathToAction(path) ?? "Unknown";

            auditContextAccessor.Init(action, GetUser(context), GetTenantId(context));
            context.Response.Headers.TryAdd("X-Trace-Id", GetTraceId(context));
        }

        private void CollectRequestInfo(IAuditContextAccessor auditContextAccessor,
            HttpContext context, Activity? activity)
        {

            var requestInfo = new RequestInfo(
                context.Request.Method,
                context.Request.Path,
                default,
                context.Request.QueryString.HasValue ? _filter.MaskQuery(context.Request.QueryString.Value!) : default,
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
        }

        private void CollectServerInfo(IAuditContextAccessor auditContextAccessor)
            => auditContextAccessor.AuditContext.SetServerInfo(AuditRecorder.CreateServerInfo(_appName));

        private void PreRequestCollectInfo(IAuditContextAccessor auditContextAccessor,
            ITimeTracker tracker,
            HttpContext context, Activity? activity)
        {
            using var _ = tracker.BeginScope("PreRequestCollectInfo");
            CollectRequestInfo(auditContextAccessor, context, activity);
            tracker.Checkpoint("CollectRequestInfo");
            CollectServerInfo(auditContextAccessor);
            tracker.Checkpoint("CollectServerInfo");
        }

        /// <summary>
        /// The path and the action derived from it are recorded before routing runs, so a secret route value
        /// (<c>/reset/{token}</c>) is masked here, once the endpoint is known.
        /// </summary>
        private void MaskSensitiveRouteValues(AuditContext auditContext, HttpContext context)
        {
            if (context.GetEndpoint() is not RouteEndpoint { RoutePattern: var pattern }
                || !pattern.Parameters.Any(p => _filter.IsSensitiveField(p.Name))
                || auditContext.AccessRecord.Request is not { } request)
            {
                return;
            }
            var path = MaskPath(pattern, context.Request.Path.Value ?? string.Empty, context.Request.RouteValues);
            if (path == request.Path)
            {
                return;
            }
            request.MaskPath(path);
            // The action came from the raw path, unless a filter rule names it (the caller then sets that).
            auditContext.SetAction(StringUtils.PathToAction(new PathString(path).GetPathComponents().path)!);
        }

        private string MaskPath(RoutePattern pattern, string path, RouteValueDictionary routeValues)
        {
            var requestSegments = path.Split('/').Skip(1).ToArray();
            var segments = pattern.PathSegments;
            var hasCatchAll = segments[^1].Parts.Any(p => p is RoutePatternParameterPart { IsCatchAll: true });
            if (requestSegments.Length == segments.Count || hasCatchAll && requestSegments.Length >= segments.Count - 1)
            {
                var masked = new List<string>();
                for (var i = 0; i < requestSegments.Length; i++)
                {
                    // Segments past the pattern's end belong to its catch-all.
                    var sensitive = segments[Math.Min(i, segments.Count - 1)].Parts.OfType<RoutePatternParameterPart>()
                        .Where(p => _filter.IsSensitiveField(p.Name)).ToList();
                    masked.Add(sensitive.Count > 0 ? AuditFilterOptions.Mask : requestSegments[i]);
                    if (sensitive.Any(p => p.IsCatchAll))
                    {
                        break;
                    }
                }
                return "/" + string.Join('/', masked);
            }

            // Optional or defaulted parameters: the segments don't line up, so mask the values' text.
            foreach (var parameter in pattern.Parameters.Where(p => _filter.IsSensitiveField(p.Name)))
            {
                if (routeValues.TryGetValue(parameter.Name, out var value) && value?.ToString() is { Length: > 0 } text)
                {
                    path = path.Replace(text, AuditFilterOptions.Mask);
                }
            }
            return path;
        }

        private void PostRequestColllectInfo(IAuditContextAccessor auditContextAccessor,
            HttpContext context, ITimeTracker tracker, string? action, IDictionary<string, string>? routeValues,
            Exception? ex = default)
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
            MaskSensitiveRouteValues(auditContextAccessor.AuditContext, context);
            var dict = new Dictionary<string, object>();
            try
            {
                if (context.Request.HasFormContentType)
                {
                    dict = context.Request.Form.ToDictionary(kvp => kvp.Key,
                        kvp => (object)(_filter.IsSensitiveField(kvp.Key) ? new StringValues(AuditFilterOptions.Mask) : kvp.Value));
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
            
            auditContextAccessor.AuditContext.UpdateResponseInfo(responseInfo =>
            {
                if (ex != null)
                {
                    responseInfo.TrySetMessage(ex.Message);
                    responseInfo.TrySetError(ex.StackTrace ?? ex.ToString());
                }
                else if (context.RequestAborted.IsCancellationRequested)
                {
                    responseInfo.TrySetMessage("Request aborted");
                }

                // An exception leaving the pipeline has not set a status yet: the exception handler outside
                // UseAudit() (or the server) answers 500 once it unwinds, so record that rather than the 200 default.
                var status = context.RequestAborted.IsCancellationRequested
                    ? _filter.RequestAbortedStatusCode
                    : ex != null && !context.Response.HasStarted
                        ? StatusCodes.Status500InternalServerError
                        : context.Response.StatusCode;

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

    }
}
