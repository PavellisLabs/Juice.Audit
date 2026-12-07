# Juice.Audit

## What `UseAudit()` records

By default, an access log is recorded for:

- POST, PUT, PATCH and DELETE requests (`AuditFilterOptions.DefaultMethods`);
- any request whose action or page is marked `[AccessLogging]`, or that asks for one in code
  (`IAuditContextAccessor.AuditContext.RequestAccessLog()`), optionally only for the given status codes and, with
  `[AccessLogging(Methods = new[] { "GET" })]`, only for the given HTTP methods;
- any request that changed audited data, threw an exception, or ran past a time threshold (`[TimeLogging]`,
  `ExecutionTimeThreshold`).

Other requests, GETs included, are not recorded. Rules added in `UseAudit(appName, options => ...)` take precedence
over the default one; `options.Clear()` drops it, and with no rules at all every request is recorded.

```csharp
app.UseAudit("billing-api", options =>
{
    options.Include("/reports", "GET");     // also record report reads
    options.Exclude("/#/negotiate");        // never record SignalR negotiation
});
```

### Sensitive fields

Before a record is queued, the value of every form field, route value and query-string parameter whose name contains
`password`, `passwd`, `pwd`, `secret`, `token`, `code`, `verifier`, `assertion`, `otp`, `apikey` or `credential` is
replaced by `***` (names are compared ignoring case, `_`, `-`, `.` and spaces, so `client_secret` and `X-Api-Key`
match). Matching is by substring, so a name such as `zipcode` is masked too; exempt it with `UnmaskFields`.

```csharp
app.UseAudit("billing-api", options =>
{
    options.MaskFields("ssn");       // also mask ssn, user_ssn, ...
    options.UnmaskFields("code");    // keep the exact field name "code" as is
});
```

The query of a recorded `Referer` header is masked the same way. Values in the URL path (such as `/reset/{token}`) are
not masked in the record's path, and JSON bodies are never read. Masking is by name. A form field or query
parameter whose value contains a `?` or `#` is taken for a URL, and its query and fragment are masked one level in:
`returnUrl=%2Fcb%3Fcode%3Dabc` is stored as `returnUrl=%2Fcb%3Fcode%3D%2A%2A%2A`. A URL nested a second level (inside
that inner query) is not looked into. A value that is no URL may be over-masked, for example `code_challenge_method` in
an OpenID Connect `ReturnUrl`.

An exception (a 500) is stored as its type and stack trace, never its message, which can carry input or secrets: logs and
traces, linked by the trace id, keep the full error. A failed result without an exception (a 400) keeps its message.

### Error pages

`UseStatusCodePagesWithReExecute` and `UseExceptionHandler` run the pipeline a second time for the error page, so
`UseAudit()` placed behind them sees one request twice. It records the request once, as the app received it: the
original method, path, query, route values and action, with the sensitive values masked as above, and the final status
code. Where `UseAudit()` sits decides which pass it audits:

- behind the error page middleware and behind whatever failed the request (the usual case when the status comes from
  the endpoint): the first pass is recorded, with the exception if there was one; the error page is not recorded;
- behind the error page middleware, but the request failed before reaching `UseAudit()` (a 401 or 404 from an earlier
  middleware, an exception thrown before it): the error page pass is recorded, with the original request and the
  exception, and the metadata `ReExecutedAs` holds the error page's path, for example `/error/404`;
- in front of it: the request is seen once, as before.

When the error page pass is the one recorded and the original endpoint is not known (the request failed before routing,
and always on net6.0 for status code pages), the path is stored with every segment after the first replaced by `***`.

Put `UseAudit()` inside `UseExceptionHandler` and `UseStatusCodePagesWithReExecute` (after them in the pipeline). That
order records the original request once, with full masking. The stored status of an exception is then 500, even if the
handler answers another status.

With `UseAudit()` outside them, the request is recorded once, with the final status, and route values in the path are
masked as well: the error middleware clears the endpoint before it re-executes the request, and `UseAudit()` keeps the
first endpoint routing assigned and its route values. Inside is still recommended: there an exception keeps its message
in the record.

Prefer `UseStatusCodePagesWithReExecute` to `UseStatusCodePagesWithRedirects`: a redirect makes the browser send a
second, separate request to the error page, which is recorded as a request of its own. Keep it out of the records with
`options.Exclude("/error/*")`.

## Trace id

Every access log (`Req_TraceId`) and data change (`TraceId`) records the W3C trace id of the request that wrote it:
32 hexadecimal characters, the id OpenTelemetry back ends such as Juice Observability show. The response carries the
same id in the `X-Trace-Id` header, and the access log's metadata holds the request span's id under `SpanId`. Open
`{console}/traces/{traceId}` in the Juice Observability Console to see the request's spans and logs.

Without an active W3C activity, the id falls back to ASP.NET's `HttpContext.TraceIdentifier`. Before 10.4 the id was
the whole `traceparent` (`00-<trace id>-<span id>-01`); the Juice Observability Console accepts that form as well.

## Work outside an HTTP request: messages and mediator

`UseAudit()` opens an audit scope around each HTTP request. Two more scopes cover the work that runs without one, with
the same saving rules:

```csharp
services.ConfigureAuditDefault(configuration); // or ConfigureAuditGrpcClient(...)

// Mediator requests and notifications outside an audited request or message: background jobs, scheduled tasks,
// local-channel notifications. Works with any Juice.MediatR.
services.AddMediatorAudit(o => o.AppName = "billing-api");

// Integration event handlers: one record per message. Juice.Audit.Messaging package, Juice.Messaging 10.9 or later.
services.AddMessageAudit();
```

| Scope | Opened by | `Req_Method` | `Action`, `Req_Path` |
|---|---|---|---|
| HTTP request | `AuditMiddleware` (`UseAudit()`) | the HTTP method | the route |
| message | `MessageAuditBehavior`, an integration event pipeline behavior, around the event's handlers after the inbox check | `MESSAGE` | the event name |
| mediator request | `AuditRequestBehavior`, a mediator pipeline behavior outside idempotency and the transaction | `REQUEST` | the request type |
| notification | `AuditNotificationBehavior` | `NOTIFICATION` | the notification type |

Only the outermost scope opens: a command sent inside an HTTP request or a message joins its scope, so a message whose
handler sends two commands is one record with both commands' changes. Data change notifications (`AuditEvent`,
`DataEvent`) never open one: they report changes to the scope that is open.

A scope outside an HTTP request records:

| Field | Value |
|---|---|
| `Req_TraceId`, data change `TraceId` | the current W3C trace id. For a message, the trace of the request that raised the event, so the request in the first service and every consumer's changes share one id |
| `TenantId` | the event's tenant, or the current tenant (`ITenantAccessor`) |
| `User` | empty: a message or a job has no user; the first service's access record under the same trace id has it |
| `Res_Status` | 200; 500 when it threw (with `Res_Msg`, `Res_Err`), or for a message when no handler succeeded (with the first handler's exception); 400 for a failed `IOperationResult` |
| metadata | `SpanId`, the reasons it was saved (`DataAuditRequest`, `FilterMatched`, `TimeExceeded`, …); for a message `MessageId`, `Source`, `CorrelationId` |

It is saved, as a request is, when data changed, an access log or time log was requested through the
`IAuditContextAccessor`, `AuditScopeOptions.ExecutionTimeThreshold` was exceeded, or an `AuditScopeOptions.Filter` rule
matched its method and path, e.g. `o.Filter = new AuditFilterOptions().Include("OrderPlaced", "MESSAGE")`. Without a
filter, a scope that changed nothing saves nothing.

A data change with no scope open (an app without these scopes) is skipped, unless its transaction has an audited outbox
(see [Delivery guarantees](#delivery-guarantees)). Earlier versions threw there: the change was lost with a
`[DispatchAuditEvents] Error` warning, and the rest of that save's changes were not audited either.

A change made inside a transaction managed by Juice's `TransactionBehavior` is saved only if the transaction commits.
Otherwise it is dropped: the record of the attempt is still saved, with the number of dropped changes in its metadata
(`UncommittedChanges`). A transaction the app opens itself is not tracked: its changes are saved even if it rolls back.

A data change with no user of its own (a DbContext knows one only through `IHttpContextAccessor`) takes the user of its
scope.

## Delivery guarantees

Since 10.7 nothing is written inside the request. The app hands each record off and a collector (the audit service,
or the app itself in-process) stores it. The two kinds of record travel differently:

| Record | Transport | Guarantee |
|---|---|---|
| **Data change** (`DataAudit`) | Juice outbox, in the business transaction → broker (or the local transport) → collector | Stored if and only if the business change committed: at least once, deduplicated by id |
| **Access record** (`AccessLog`) | Bounded in-memory queue → background batches → collector | Best effort: lost when the process crashes or the queue is full, and every loss is counted |

Records get their id in the app (a time-ordered GUID), so a record sent twice is stored once. The collector writes a
batch in a few commands and skips the ids it already has.

### Choose the mode by configuration

An app that needs no outbox pipeline picks where its audit goes with configuration alone:
`services.AddJuiceAudit(configuration)` plus `app.UseAudit()`.

| Key | |
|---|---|
| `Audit:Mode` | `InProcess` (the app's own audit database) or `Remote` (a collector); required, no default |
| `Audit:Grpc:Address` | Remote: the collector, e.g. `http://audit-collector:8080` (the image's port, no TLS) or `https://audit.example.com:8443` ([TLS](#tls)) |
| `Audit:Grpc:ApiKey` | Remote: sent as `x-api-key`; empty means none |

```json
"Audit": { "Mode": "Remote", "Grpc": { "Address": "http://audit-collector:8080" } }
```

Keep the key out of appsettings: set `Audit__Grpc__ApiKey` in the environment, or `dotnet user-secrets set
Audit:Grpc:ApiKey ...` in development. `AddAuditPipeline<TContext>()` below already calls `AddJuiceAudit`: use one
or the other, not both. Upgrade `Juice.Audit.Api` and `Juice.Audit.Messaging` together: `AuditMode` moved to Api, and
10.7.1 Api with 10.7.0 Messaging gives CS0433 where code names `AuditMode`.

### Setting it up

One call, in the app's messaging setup. `Audit:Mode` picks the mode and has no default: a missing or unknown value
fails at startup.

```csharp
services.AddMessaging(m => m
    .AddOutbox()
    .AddIdempotencyInMemory()                          // or the app's own idempotency store
    .AddPublishingPolicies(configuration.GetSection("Messaging:PublishingPolicies"))
    .AddAuditPipeline<OrderingContext>(configuration, o =>
    {
        o.ConfigureDb = db => db.DatabaseProvider = "PostgreSQL";   // InProcess only
        o.ConfigureOutbox = outbox => outbox.AppName = "ordering-api";
    }));
app.UseMessageContext("ordering-api");
app.UseAudit("ordering-api");
```

| `Audit:Mode` | Access records | Data changes | The app also needs |
|---|---|---|---|
| `Remote` | gRPC `LogBatch` to `Audit:Grpc:Address` (or `ConfigureGrpcClient`) | its broker | a `juice.audit` route to its broker |
| `InProcess` | written to its own audit database | the outbox delivers them to its own consumer (`local`) | a `juice.audit` route to `local` |

```json
"Messaging": { "PublishingPolicies": { "Rules": [
  { "Priority": 100, "Match": { "Domain": "juice.audit" }, "Publishers": [ { "Key": "local", "Destination": "juice.audit" } ] }
] } }
```

`TContext` is the app's `DbContextBase` with an outbox (`IOutboxContext`), changed under `TransactionBehavior`. An app
with several contexts adds `AddAuditOutbox<TOther>()` for each other one. An app that already runs the delivery
processor of `TContext` for `local` sets `AddLocalDeliveryProcessor = false`.

A collector that requires a key ([Running the collector](#running-the-collector)) gets it from the app's
`Audit:Grpc:ApiKey`, sent in the `x-api-key` header of every call. An app on `ConfigureAuditGrpcClient()` adds it with
`o.AddAuditApiKey(key)` in the client options.

The collector is the image this repository builds ([Running the collector](#running-the-collector)), or your own host
(`src/Juice.Audit.Collector/Program.cs` is one):

```csharp
services.ConfigureAuditGrpcHost(configuration);
services.AddAuditCollector();                      // processors and metrics, "Audit:Collector"
services.AddMessaging(m => m.AddIdempotencyInMemory());
services.AddEventBus(bus => bus.AddRabbitMQ(r => r
    .AddConsumer("audit", "juice.audit", "rabbitmq", c => c.SubscribeAuditDataChanges())));
app.MapAuditGrpcServer();                          // Log and LogBatch
app.MapJuiceAudit("/api/audit");
```

`ConfigureAuditGrpcClient()` and `ConfigureAuditDefault()` keep working without `AddAuditPipeline`. They now queue the
access records too, and the data changes stay best effort until the app adds `AddAuditOutbox<TContext>()`.

In-process (`ConfigureAuditDefault()`, or `Audit:Mode` `InProcess`), the headers in `Audit:Collector:RedactHeaders`
are redacted before a record is stored, as a collector does, so a header added with `StoreRequestHeaders(...)`, such as
`Authorization`, isn't kept. Fields aren't masked a second time: `UseAudit()` masks every field it records, with the
app's own `UnmaskFields(...)` exemptions. Request data an app records itself (`Request.SetData`) is stored as given.

### Options

| Section | Option | Default | |
|---|---|---|---|
| `Audit:Export` | `QueueCapacity` | 10 000 | records waiting at most; a record that finds it full is dropped and counted |
| | `MaxBatchSize`, `MaxBatchAge` | 512, 2 s | a batch goes when it's full or its first record is that old |
| | `ExportTimeout` | 10 s | the deadline of every export call |
| | `MaxRetryAttempts`, `InitialBackoff`, `MaxBackoff` | 5, 1 s, 30 s | retries of a failed batch, doubling with ±20% jitter; an attempt that stores some records starts the count over |
| | `ShutdownFlushTimeout` | 5 s | how long the queue is sent at shutdown |
| | `DropWarningInterval` | 30 s | lost records are logged as one warning per interval |
| | `Synchronous` | `false` | export inside the request, for tests that read the database right after it |
| `Audit:Outbox` | `AppName` | entry assembly | the app name on each event |
| | `MaxEntriesPerEvent`, `MaxEventBytes` | 500, 512 KiB | larger sets are split; a larger change is cut (`$truncated`, `$originalSize`). The bytes of the event as the outbox stores and publishes it; keep it under the broker's message limit (NATS: 1 MiB) |
| | `RequireScope` | `false` | see below |
| `Audit:Collector` | `RedactHeaders`, `RedactMask` | `Authorization`, `Cookie`, `Set-Cookie`, `X-Api-Key`; `***` | headers masked before storage, named in the record's `Redacted` metadata |
| | `MaskFields` | `password`, `secret`, `token`, `code`, … (as `UseAudit()`) | names stored as `***` in a JSON request body's keys (to depth 8, an array counting as a level), in `Req_Query` and in a `Referer`'s query, for apps older than 10.7.2; configuration adds, code replaces, empty turns it off |
| | `UnmaskFields` | none | names kept as they are. Separate from the apps' `UnmaskFields(...)`: mirror their exemptions here, or the collector masks them again |
| | `MaxBodyLength` | 65 536 | longer bodies and errors are cut (`Truncated` metadata), and longer changes |

A collector adds its own processors with `AddAuditCollector().AddProcessor<T>()` (`IAuditRecordProcessor`, run in
`Order` with the built-ins at 100 and 200). One that throws or rejects fails only its record.

Its own gRPC calls are excluded from `UseAudit()` by default (`AuditFilterOptions.CollectorGrpcPath`), and handling
the outbox events opens no audit scope, so the collector doesn't audit itself.

A change made with no audit scope open (a background job without `AddMediatorAudit()`) now goes through the outbox
when its transaction has one, with the trace id of `Activity.Current`. Before 10.7 it was skipped. Set
`Audit:Outbox:RequireScope` to `true` to keep skipping it.

An app with its own polling loop (a queue table, a mediator-based job) should wrap the fetch in
`Juice.Messaging.Diagnostics.Polling.PollAsync`. Under the SDK's parent-based sampler it drops the spans of idle
cycles, and it records `juice.messaging.poll.cycles` and `juice.messaging.poll.duration`. The audit outbox delivery
already does this from Juice 10.17.

### Metrics

Meter `Juice.Audit`: collect it with `.WithMetrics(m => m.AddMeter("Juice.Audit"))`.

| Instrument | Where | Tags |
|---|---|---|
| `juice.audit.export.queue.size`, `.queue.capacity` | app | |
| `juice.audit.export.records` | app | `kind` = `access`, `data` (a data change carried with an access record, counted with it); `outcome` = `exported`, `duplicate`, `dropped`; `reason` = `queue_full`, `retries_exhausted`, `shutdown` (also a record offered after the shutdown flush), `rejected`, `unconfirmed` (a collector before 10.7), `no_scope` (a change made with no audit scope that the outbox couldn't take) |
| `juice.audit.export.retries`, `.batches.failed` (`error`), `.duration` (`outcome`) | app | |
| `juice.audit.outbox.entries` | app | `outcome` = `outboxed`, `best_effort`; `reason` = `no_transaction`, `no_binding`, `no_route`, `tenant_mismatch`, `unmanaged` (a transaction the app opened itself), `error` |
| `juice.audit.collector.records` | collector | `kind` = `access`, `data`; `outcome` = `received`, `stored`, `duplicate`, `rejected`, `failed` |
| `juice.audit.collector.write.duration`, `.batch.size` | collector | `kind` |

An access record's metadata says where its scope's changes went: `OutboxedChanges`, `BestEffortChanges`, and
`UncommittedChanges` for those of a rolled back transaction.

### Upgrading

Upgrade the collector first, or with the apps: a 10.7 app sends `LogBatch`, and falls back to one call per record,
with one warning, against an older collector. Such a collector can't tell a resent record from a new one, so a record
it may have stored is never sent again, as before 10.7: one it refuses is lost as `rejected`, and one whose call is cut
off as `unconfirmed`. Only a record it never received (the collector can't be reached) is retried. Then, app by app, add `AddAuditPipeline` (or `AddAuditOutbox<TContext>()`)
and the `juice.audit` route, and subscribe the collector to it.

## Running the collector

`src/Juice.Audit.Collector` is the collector as a service of its own, built into an image by the Dockerfile next to it.
It takes access records over gRPC, data changes from RabbitMQ when a broker is set, and writes both to the audit
database it owns. An app in `InProcess` mode needs none of this.

```bash
docker build -f src/Juice.Audit.Collector/Dockerfile -t juice-audit-collector .
docker compose -f deploy/collector/docker-compose.yml up -d --build --wait   # with PostgreSQL and RabbitMQ
```

The image builds against the released Juice packages on nuget.org. `--build-arg JUICE_PACKAGES=alpha`, with the
`gh_user` and `gh_token` build secrets, builds against the alphas on the GitHub feed instead.

| Port | Protocol | Serves |
|---|---|---|
| 8080 | HTTP/2 only (no TLS, see [TLS](#tls)) | gRPC `LogBatch` and `Log`: point the apps' `Audit:Grpc:Address` here |
| 8081 | HTTP/1.1 | `/health/live`, `/health/ready` (the audit database answers), the read API when enabled. The read API is kept to this port only while `Kestrel:Endpoints:Http:Url` names it, as the image does; otherwise it answers on every port and the collector logs a warning |

| Setting | Default | |
|---|---|---|
| `ConnectionStrings:Audit` | | the audit database; required |
| `Collector:Database:Provider` | | `PostgreSQL` or `SqlServer`; required |
| `Collector:Database:Schema`, `ConnectionName` | `Audit`, `Audit` | |
| `Collector:Database:Migrate` | `true` | brings the database to the current schema at startup. With several collectors, set it to `false` and run the image once with `--migrate` (an init container or a job), which migrates and exits |
| `Collector:RabbitMQ:Host` | | the broker. Without it, data changes aren't consumed: apps' changes then travel best effort with their access records |
| `Collector:RabbitMQ:Port`, `UserName`, `Password`, `VirtualHost` | 5672 | |
| `Collector:RabbitMQ:Exchange`, `Queue` | `juice.audit`, `juice.audit` | the topic exchange the apps publish `juice.audit` to, and the queue declared, bound to it and read |
| `Collector:RabbitMQ:RetryDelay`, `ParkAfter` | 30 s, 20 | a data change that can't be stored yet (the database is down) is moved to the exchange `{Queue}.retry`, waits `RetryDelay` on `{Queue}.delay` and comes back to `{Queue}` only. After `ParkAfter` attempts it is parked on `{Queue}.parking`, never discarded: move it back with the management UI's shovel once the cause is fixed. The main queue is declared as before, so an existing one is reused |
| `Collector:Grpc:ApiKeys` | none | keys the apps must send (`Audit:Grpc:ApiKey`): printable ASCII, no spaces. Several, to replace one without downtime. None: anyone who can reach port 8080 can write records, and the collector logs a warning |
| `Collector:ReadApi:Enabled` | `false` | maps the read API ([Reading the records](#reading-the-records-api-and-pages)) at `Collector:ReadApi:Path` (`/api/audit`) |
| `Collector:ReadApi:Jwt:Authority`, `Audience`, `MetadataAddress`, `RequireHttpsMetadata` | | bearer token sign-in for the read API. `Audience` is required with an `Authority`: without it a token the provider issued for any other API would read every record |
| `Collector:ReadApi:RequiredScopes` | none | the token must also grant one of these scopes (`scope` or `scp` claim); none: any token for the audience |
| `Collector:ReadApi:RequiredRoles` | none | the caller must hold one of these roles (`RoleClaim`). None: no role or tenant check, as before 10.8.0 (any signed-in caller reads every record), and the collector warns at startup; required from 11.0 (#48) |
| `Collector:ReadApi:RoleClaim` | `roles` | where the roles are: a claim, or a path into a JSON claim, such as Keycloak's client roles `resource_access.<client>.roles` |
| `Collector:ReadApi:TenantClaim` | `platform_tenant` | the claim naming the caller's tenant: the caller reads that tenant's records only, on every endpoint (a record of another tenant is 404, `tenant=` naming another is 403) |
| `Collector:ReadApi:AllTenantsRoles` | none | a caller whose token names no tenant reads every tenant with one of these roles, and is refused (403) without one |
| `Collector:ReadApi:SingleTenant` | `false` | one tenant in the deployment (a local console): no tenant check, the role check stays |
| `Collector:ReadApi:AllowAnonymous` | `false` | no sign-in, only where the network already limits who can reach port 8081. An enabled read API needs this or an authority, and it can't be combined with `RequiredScopes` |
| `Audit:Collector:*` | | the processors' options ([Options](#options)) |
| `OTEL_EXPORTER_OTLP_ENDPOINT`, `OTEL_SERVICE_NAME` | , `juice-audit-collector` | exports the `Juice.Audit` meter and the request spans over OTLP |

A setting that can't work (no provider, no connection string, a read API with no sign-in) stops the collector at
startup with a message naming each key.

### TLS

The image serves gRPC on 8080 without TLS. The API key and the records cross the network in clear text, which is
acceptable only inside a private network, such as one host or one Docker network. Anywhere else, use TLS in one of two
ways. Neither needs a new CA when the organisation already has certificates.

**At the collector**, with Kestrel's own settings: mount a certificate (PFX, or PEM with `Certificate:KeyPath`) and
point the gRPC endpoint at it.

```bash
Kestrel__Endpoints__Grpc__Url=https://+:8443
Kestrel__Endpoints__Grpc__Protocols=Http2
Kestrel__Endpoints__Grpc__Certificate__Path=/certs/collector.pfx
Kestrel__Endpoints__Grpc__Certificate__Password=<from a secret>
```

Publish 8443 instead of 8080, and set the apps' `Audit:Grpc:Address` to `https://<collector host>:8443`. The
certificate's name must match that host. The image runs as a non-root user (`APP_UID`, 1654), so the mounted files must
be readable by it. Kestrel reads the certificate at startup: restart the collector after renewing it.

**At a proxy you already run** (nginx, Traefik, an ingress): end TLS there and forward gRPC to port 8080 as HTTP/2
without TLS, for example nginx `grpc_pass grpc://audit-collector:8080;`. Don't publish 8080, so only the proxy reaches it.

**On the app side:** the apps check the certificate against the machine's trusted roots, and there is no
`Audit:Grpc` key for a CA file.
- A certificate from a public CA, or from a company CA the machines already trust, needs nothing more.
- With a private CA, add the CA to every app host's trust store. On Windows, that's the Local Machine store's
  *Trusted Root Certification Authorities*. On Linux, either set `SSL_CERT_FILE` to a bundle that includes the CA,
  which needs no image rebuild, or copy the CA to `/usr/local/share/ca-certificates/` and run `update-ca-certificates`
  (the `ca-certificates` package on Alpine).

Port 8081 (health, the read API) is plain HTTP as well. Before exposing it, put it behind the same proxy. Giving
`Kestrel:Endpoints:Http` an `https://` URL instead breaks the image's health check, which calls
`http://127.0.0.1:8081/health/ready`, so override the health check too.

Several collectors can read the same queue and write the same database: an id stored by one is skipped by the others.

The tests in `test/Juice.Audit.Tests/CollectorContainerTests.cs` run the sample app in remote mode against the compose
stack: committed and rolled back changes, header masking, the API key and deduplication, and a collector restart. They
skip themselves when the stack isn't up.

## Time logging

`[TimeLogging]` (optionally with a threshold in ms) and `AuditFilterOptions.ExecutionTimeThreshold` save the request's
record, with its duration (`ElapsedMs`), and tag its span `juice.audit.time_logged=true`. The timing itself is the
trace: find these requests in Pavellis Observability with the trace attribute filter `juice.audit.time_logged=true`.
Juice.Audit's own spans (a mediator request's or message's scope, and `audit.persist` around each save) come from the
`Juice.Audit` ActivitySource:

```csharp
builder.Services.AddOpenTelemetry().WithTracing(t => t.AddSource(AuditTracing.SourceName));
```

**Obsolete:** a Juice.Measurement time store (`ITimeRepository`, e.g. `AddMeasurementEFStores`) still gets the
records under the request's trace id, with the `ScopeId` as the root scope id, until the next major removes it (#55).
Without a store nothing is measured and no timing table is logged.

## Reading the records: API and pages

`MapJuiceAudit()` maps a read-only API over the audit records. The `@juice-js/audit` Angular pages
(`console/projects/juice-js/audit`) are built on it.

```csharp
app.MapJuiceAudit("/api/audit");                 // any authenticated user (the default policy)
app.MapJuiceAudit("/api/audit", "AuditReaders"); // or a policy of yours
```

| Endpoint | Returns |
|---|---|
| `GET access-logs` | access records, newest first; filters `user`, `action`, `path`, `method`, `status` (`404`, `4xx`, `error`), `app`, `tenant`, `traceId`, `minMs`, `restricted` |
| `GET access-logs/{id}` | one record: request, response, server, metadata, and how many data changes share its trace |
| `GET data-changes` | data changes, newest first; filters `table`, `schema`, `database`, `action`, `user`, `tenant`, `traceId`, `key` (text in the row's keys) |
| `GET data-changes/{id}` | one change, with its `OriginalValues` and `CurrentValues` |
| `GET traces/{traceId}` | the access records and data changes of one trace (a trace id, or a pre-10.4 `traceparent`) |
| `GET overview` | totals, status classes, top apps, users and tables, latest failures, slowest requests |

Lists and the overview take `from` and `to` (ISO 8601; the last 24 hours by default, at most 93 days). Lists also take
`limit` (1–200, default 50) and `cursor`, the `nextCursor` of the previous page. The records are read through
`AuditDbContext`. A single-tenant deployment shows no tenant; in a multi-tenant host a tenant sees its own records and
the root (no tenant) sees all. Map the API where that context is registered: in the app with `ConfigureAuditDefault()`,
or on the gRPC audit server (`ConfigureAuditGrpcHost()`).

## Building and releasing

`build.yml` builds and tests both sides on every push to `main`, `release/**` and `dev/**`. On a `release/*` branch,
once build and test pass, it publishes alphas of each side the push changed:

| Package | Alpha | Version from |
|---|---|---|
| `Juice.Audit.*` | `<VersionPrefix>-alpha.<run>` on GitHub Packages | `VersionPrefix` in `Directory.Build.props` |
| `@juice-js/audit` | `<version>-alpha.<run>` on npm, dist-tag `alpha` | `version` in `console/projects/juice-js/audit/package.json` |

Run Build by hand on a `release/*` branch to publish both. Releases come from a GitHub release on `main` or a
`release/*` branch (`release.yml`). The tag names the package and its version, without a "v":

| Tag | Publishes |
|---|---|
| `api-10.5.0` | `Juice.Audit.*` to nuget.org (trusted publishing) |
| `console-1.0.0` | `@juice-js/audit` to npm. Dist-tag `latest` from `main`, `release-1.x` from `release/1.x` |

A pre-release version (`api-10.5.0-beta.1`, `console-1.1.0-rc.1`) is published as a pre-release, with its label as the
npm dist-tag. A NuGet beta or rc references the Juice packages of the same stage.

## License

[MIT](LICENSE)
