# Notification Platform

A production-style, multi-tenant **email notification service** in .NET 10: an idempotent HTTP API, a
**transactional outbox**, **RabbitMQ** with delayed retries and a DLQ, a **Polly** circuit breaker in front
of SMTP, **Redis** per-tenant rate limits, and **OpenTelemetry** tracing of every request from HTTP to SMTP
— providing **at-least-once delivery with idempotent processing**. A load/chaos runner checks the result:
**0 lost, 0 duplicates** in the measured runs below, even with RabbitMQ or the SMTP server stopped mid-load.

```
1,200 req/min · RabbitMQ stopped for 20s mid-run · API never stopped accepting (202)
Accepted 1,200 · Emails 1,200 · DUPLICATES 0 · LOST 0 → PASS
```

---

## Architecture

```mermaid
flowchart LR
    client([Client]) -- "POST /api/notifications<br/>X-Tenant-Id · Idempotency-Key · traceparent" --> api

    subgraph API["notification-api"]
        api[Minimal API] --> rl{{"Rate limiter<br/>(token bucket + daily quota)"}}
        api --> submit[SubmitNotification handler]
    end

    rl <-. "Lua script (atomic)" .-> redis[(Redis)]
    submit -- "ONE transaction:<br/>notification + outbox row (+ traceparent)" --> pg[(PostgreSQL)]

    subgraph Worker["notification-worker"]
        disp["OutboxDispatcher<br/>FOR UPDATE SKIP LOCKED · batch 30<br/>concurrent publish + confirms · 3s timeout"]
        cons["EmailNotificationConsumer<br/>manual ACK · prefetch · inbox dedup"]
        cb{{"Polly circuit breaker<br/>+ timeout"}}
    end

    pg -- poll --> disp
    disp -- "publish (traceparent header)" --> ex{{"exchange: notifications"}}
    ex --> q[[notifications.email]]
    q --> cons
    cons -- "transient failure<br/>(TTL backoff + jitter)" --> rq[["retry.1 … retry.N"]]
    cons -- "circuit open<br/>(no attempt consumed)" --> dq[[deferred]]
    rq -. "TTL expiry" .-> q
    dq -. "TTL expiry" .-> q
    cons -- "permanent / exhausted" --> dlq[[notifications.email.dlq]]
    cons --> cb --> smtp[(SMTP · Mailpit)]
    cons -- "attempt + inbox row" --> pg

    api & disp & cons -. OTLP .-> aspire[[Aspire Dashboard]]
```

**One trace covers the whole async flow** — the `traceparent` travels HTTP → `outbox_messages.headers` →
AMQP headers → consumer → SMTP:

```mermaid
sequenceDiagram
    autonumber
    participant C as Client
    participant A as API
    participant P as PostgreSQL
    participant D as Outbox dispatcher
    participant R as RabbitMQ
    participant W as Consumer
    participant S as SMTP
    C->>A: POST /api/notifications (traceparent)
    A->>P: INSERT notification + outbox row (headers = traceparent) — one tx
    A-->>C: 202 Accepted + Location
    D->>P: SELECT … FOR UPDATE SKIP LOCKED (batch)
    D->>R: publish (message-id = outbox id, traceparent)
    R-->>D: publisher confirm
    D->>P: mark processed, COMMIT
    R->>W: deliver
    W->>P: inbox check (message-id)
    W->>S: send (Message-ID = notification id)
    W->>P: record attempt + status + inbox row — one tx
    W->>R: ACK
```

## Guarantees and how they're achieved

Delivery is **at-least-once with idempotent processing**, not exactly-once: SMTP can't take part in a database
transaction. If the worker dies after the server accepts an email but before that is committed, the email is
sent again, with the same `Message-ID` so the receiving side can drop it.

| Guarantee | Mechanism |
|---|---|
| **No lost notifications** | Transactional outbox (state change and "to publish" are one commit) · publisher confirms · durable quorum queues · manual ACK *after* commit |
| **Duplicates are prevented where possible, and detectable otherwise** | Idempotency-Key per tenant (+ request fingerprint → `422` on reuse) · consumer **inbox** (`processed_messages`) · terminal-state guard · `xmin` optimistic concurrency · deterministic SMTP `Message-ID` so receivers can drop the rare double send |
| **API stays up when the broker is down** | The API only talks to Postgres; RabbitMQ is not in its readiness check |
| **A dead SMTP provider isn't hammered** | Polly circuit breaker, opened only by provider failures (connection, timeout, auth, `421`, provider-level `5xx`), not by rejected recipients such as greylisting; while open, messages are **deferred** (parked, *no attempt consumed*) instead of failing |
| **Transient failures heal on their own** | Per-attempt retry queues with exponential backoff + jitter (TTL → dead-letter back to the work queue) |
| **Poison messages can't loop forever** | Quorum `x-delivery-limit` → DLQ; a failed message redelivered after a crash is dead-lettered again, never dropped; operator-driven, idempotent **DLQ replay** |
| **Fair use across tenants** | Redis token bucket + daily quota per tenant & channel, atomic in one Lua script → `429` + `Retry-After`; fails open immediately if Redis is down |

## Quick start

Prerequisites: Docker Desktop and the .NET 10 SDK (only needed for the tests and the load test).

```bash
docker compose up -d --build
```

| What | URL |
|---|---|
| API | http://localhost:5080 |
| Aspire Dashboard (traces · metrics · logs) | http://localhost:18888 |
| Mailpit (every email sent) | http://localhost:8025 |
| RabbitMQ management (`notifications` / `notifications`) | http://localhost:15672 |

> Prefer running the API/Worker from your IDE? Start only the infrastructure:
> `docker compose up -d postgres rabbitmq redis mailpit aspire-dashboard`, then
> `dotnet run --project src/NotificationPlatform.Api` and `dotnet run --project src/NotificationPlatform.Worker`
> (stop the `api` / `worker` containers first: they use the same ports and queues).

## Try it

```bash
# Submit (202 Accepted + Location)
curl -i -X POST http://localhost:5080/api/notifications \
  -H "Content-Type: application/json" \
  -H "X-Tenant-Id: acme" \
  -H "Idempotency-Key: order-1001-welcome" \
  -d '{"recipient":"jane@example.com","subject":"Welcome!","body":"Hello Jane, thanks for signing up."}'

# Status + every delivery attempt
curl http://localhost:5080/api/notifications/<id> -H "X-Tenant-Id: acme"

# Same key + same body  → 202 again, same id, header Idempotent-Replayed: true
# Same key + other body → 422 notification.idempotency_key_mismatch

# Rate limiting: tenant "demo-limited" allows a burst of 3, then 0.5/s, max 10/day
for i in 1 2 3 4 5; do
  curl -s -o /dev/null -w "%{http_code} " -X POST http://localhost:5080/api/notifications \
    -H "Content-Type: application/json" -H "X-Tenant-Id: demo-limited" -H "Idempotency-Key: rl-$i-$RANDOM" \
    -d '{"recipient":"a@example.com","subject":"hi","body":"hi"}'
done   # → 202 202 202 429 429   (429s carry Retry-After)

# Operations (admin key from config Admin:ApiKey; "dev-admin-key" in docker compose)
curl http://localhost:5080/api/admin/queues -H "X-Admin-Key: dev-admin-key"
curl -X POST "http://localhost:5080/api/admin/dlq/replay?limit=100" -H "X-Admin-Key: dev-admin-key"
```

Then open the **Aspire Dashboard → Traces** and pick `POST /api/notifications`: one trace spans
`notification-api` and `notification-worker` (HTTP → DB insert → `notifications publish` →
`notifications.email process` → `smtp send`). **Metrics** shows `np.notifications.submissions`,
`np.outbox.lag`, `np.email.deliveries`, `np.email.send.duration`, `np.dlq.replay` and Polly's circuit events.

## Load & chaos demo

The runner fires requests at a fixed rate (open loop), retries network errors **with the same
Idempotency-Key**, optionally stops a Compose service mid-run, then reads Mailpit's API and checks every
accepted notification arrived **exactly once** (by `Message-ID`). Exit code `0` = pass.

```bash
# Baseline: 20 req/s = 1,200/min for 60s
dotnet run --project tools/NotificationPlatform.LoadTest -c Release -- --rate 20 --duration 60

# Chaos 1 — broker outage: stop RabbitMQ at +15s for 20s
dotnet run --project tools/NotificationPlatform.LoadTest -c Release -- --rate 20 --duration 60 --chaos rabbitmq --chaos-at 15 --chaos-for 20

# Chaos 2 — SMTP outage: stop Mailpit at +10s for 25s (watch the circuit open)
dotnet run --project tools/NotificationPlatform.LoadTest -c Release -- --rate 20 --duration 45 --chaos mailpit --chaos-at 10 --chaos-for 25

# Chaos 3 — worker crash/restart mid-load
dotnet run --project tools/NotificationPlatform.LoadTest -c Release -- --chaos worker --chaos-for 10
```

Run it from the repo root (it calls `docker compose stop/start <service>`). You can also do it by hand:
start a run, then `docker compose stop rabbitmq` … `docker compose start rabbitmq` in another terminal.

**What to point out while it runs**

- *RabbitMQ down:* the API keeps answering `202` — new notifications pile up safely in `outbox_messages`.
  The dispatcher backs off; the consumer's connection auto-recovers; the backlog drains on restart.
- *SMTP down:* after a handful of transient failures the circuit opens; the worker log shows
  `Delivery deferred … Circuit open` and messages wait in `notifications.email.deferred` **without
  using up their retry budget**. When Mailpit is back, a half-open probe succeeds and everything is delivered.
- *Afterwards:* `GET /api/admin/queues` is back to zero, and the result box says `DUPLICATES 0 · LOST 0`.

Measured on a laptop (Docker Desktop):

| Scenario | Accepted | Delivered | Duplicates | Lost | Notes |
|---|---|---|---|---|---|
| 1,200/min, no chaos | 1,200 | 1,200 | 0 | 0 | p50 submit→inbox ≈ 0.7 s |
| RabbitMQ stopped 20 s | 1,200 | 1,200 | 0 | 0 | 0 client errors during the outage |
| Mailpit stopped 25 s | 900 | 900 | 0 | 0 | 8 transient attempts, 867 deferred by the open circuit |
| Worker stopped 10 s | 1,200 | 1,200 | 0 | 0 | in-flight messages drained or redelivered + deduplicated |

**DLQ replay demo:** stop Mailpit for a few minutes, longer than the whole retry schedule, so notifications
exhaust their retries and land in the DLQ. Start it again, then
`POST /api/admin/dlq/replay`. The replay is safe:

- **Exhausted notifications:** reopened and given one more attempt.
- **Already-delivered notifications:** their dead letters are discarded, never re-sent.
- **Permanent failures:** stay in the DLQ.

Replay message ids are derived from the dead letter, so a crashed replay retried later is deduplicated.

## Tests

```bash
dotnet build      # warnings are errors
dotnet test       # unit + Testcontainers integration (needs Docker running)
```

- **Domain / Application unit tests:** invariants, idempotency, rate-limit and replay decisions, and deferral semantics.
- **Infrastructure unit tests:**
  - circuit breaker driven by a fake clock
  - timeout handling
  - backoff and jitter
  - deterministic replay ids
  - W3C trace-context round-trips
- **Integration tests:** real **Postgres, RabbitMQ, Redis, Mailpit** via Testcontainers. They cover:
  - happy path, retries, permanent failure and DLQ, exhausted budget
  - inbox deduplication, deferral, idempotency races, 422
  - Lua limiter atomicity under concurrency, 429 + `Retry-After`, fail-open
  - single-trace propagation, admin auth, DLQ replay
  - host composition for every worker role

## Project layout

```
src/
  NotificationPlatform.Domain          Aggregate (Notification, DeliveryAttempt), value objects. Zero dependencies.
  NotificationPlatform.Application     Use cases: Submit, DeliverEmail, Get, PrepareReplay + ports (IRateLimiter, IEmailSender, IOutbox, …)
  NotificationPlatform.Infrastructure  EF Core/Npgsql, outbox dispatcher, RabbitMQ topology/consumer, MailKit + Polly, Redis limiter, OpenTelemetry
  NotificationPlatform.Api             Minimal API: notifications + admin endpoints
  NotificationPlatform.Worker          Outbox dispatcher + email consumer (Workers:*:Enabled flags to scale them separately)
tests/                                 Unit + Testcontainers integration tests
tools/NotificationPlatform.LoadTest    Load & chaos runner
docs/schema.sql                        Schema contract the EF migration is reviewed against
```

## Production Considerations

- **Tenant identity:** `X-Tenant-Id` is trusted as sent, which keeps the demo simple. In production the tenant
  would be derived from an authenticated API key or JWT, so a caller can't impersonate another tenant or
  sidestep its rate limits.

## Key configuration

| Setting | Default | Meaning |
|---|---|---|
| `RateLimiting:Defaults:Email` | 100/s, burst 200, 1M/day | Per-tenant default; override under `RateLimiting:Tenants:<tenant>:Email`. A rate or burst of `0` (or left out of an override) **blocks** the tenant; a quota of `0` means no quota |
| `Delivery:MaxAttempts` | 5 | Attempt budget per notification (first try included) |
| `Messaging:Retry:BaseDelay` / `MaxDelay` / `JitterFactor` | 5 s / 10 min / 0.2 | Exponential retry schedule |
| `ConnectionStrings:Redis` | 500 ms timeouts | Append e.g. `,connectTimeout=2000` to override |
| `Smtp:Resilience:*` | provider failures: 50% of ≥5 sends in 10 s → open 15 s | Circuit breaker; `AttemptTimeout` 30 s |
| `Outbox:BatchSize` / `PublishTimeout` | 30 / 3 s | Dispatcher batch and its single deadline |
| `Workers:OutboxDispatcher:Enabled`, `Workers:EmailConsumer:Enabled` | true | Run roles in separate deployments |
| `Admin:ApiKey` | empty (admin endpoints disabled) | Shared key for `/api/admin/*` |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | — | OTLP target (Aspire Dashboard) |
