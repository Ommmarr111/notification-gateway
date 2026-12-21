-- =============================================================================
-- Phase 1 schema CONTRACT.
-- EF Core migrations own the real DDL; the generated migration is reviewed
-- against this file. Keep the two in sync.
-- =============================================================================

-- ─────────────────────────────────────────────────────────────
-- Aggregate root
-- ─────────────────────────────────────────────────────────────
CREATE TABLE notifications (
    id               uuid          PRIMARY KEY,        -- UUIDv7, generated in the domain
    tenant_id        varchar(100)  NOT NULL,           -- scopes idempotency; Phase 2 quotas/rate limits
    idempotency_key  varchar(100)  NOT NULL,
    request_hash     bytea         NOT NULL,           -- SHA-256 of the canonical request body (32 bytes)
    channel          varchar(20)   NOT NULL,
    recipient        varchar(320)  NOT NULL,
    subject          varchar(500)  NOT NULL,
    body             text          NOT NULL,
    status           varchar(20)   NOT NULL,
    attempt_count    integer       NOT NULL DEFAULT 0,
    last_error       varchar(2000) NULL,
    created_at       timestamptz   NOT NULL,
    updated_at       timestamptz   NOT NULL,
    delivered_at     timestamptz   NULL,
    failed_at        timestamptz   NULL,
    -- optimistic concurrency: system column xmin mapped via IsRowVersion()

    CONSTRAINT uq_notifications_tenant_idempotency_key UNIQUE (tenant_id, idempotency_key),
    CONSTRAINT ck_notifications_request_hash  CHECK (octet_length(request_hash) = 32),
    CONSTRAINT ck_notifications_channel       CHECK (channel IN ('Email')),
    CONSTRAINT ck_notifications_status        CHECK (status IN ('Pending','Retrying','Delivered','Failed')),
    CONSTRAINT ck_notifications_attempts      CHECK (attempt_count >= 0),
    CONSTRAINT ck_notifications_delivered_at  CHECK ((status = 'Delivered') = (delivered_at IS NOT NULL)),
    CONSTRAINT ck_notifications_failed_at     CHECK ((status = 'Failed')    = (failed_at    IS NOT NULL))
);

-- ─────────────────────────────────────────────────────────────
-- Child of Notification: one row per delivery attempt
-- ─────────────────────────────────────────────────────────────
CREATE TABLE delivery_attempts (
    id               uuid          PRIMARY KEY,
    notification_id  uuid          NOT NULL REFERENCES notifications(id) ON DELETE CASCADE,
    attempt_number   integer       NOT NULL,
    message_id       uuid          NOT NULL,           -- AMQP message-id (same across retries of one outbox message)
    provider         varchar(50)   NOT NULL,
    outcome          varchar(20)   NOT NULL,
    error_code       varchar(50)   NULL,
    error_message    varchar(2000) NULL,
    started_at       timestamptz   NOT NULL,
    completed_at     timestamptz   NOT NULL,

    CONSTRAINT uq_delivery_attempts_notification_attempt UNIQUE (notification_id, attempt_number),
    CONSTRAINT ck_delivery_attempts_outcome CHECK (outcome IN ('Succeeded','TransientFailure','PermanentFailure')),
    CONSTRAINT ck_delivery_attempts_number  CHECK (attempt_number >= 1),
    CONSTRAINT ck_delivery_attempts_timing  CHECK (completed_at >= started_at),
    CONSTRAINT ck_delivery_attempts_error   CHECK ((outcome = 'Succeeded') = (error_code IS NULL))
);

-- ─────────────────────────────────────────────────────────────
-- Transactional outbox
-- ─────────────────────────────────────────────────────────────
CREATE TABLE outbox_messages (
    id                uuid          PRIMARY KEY,       -- becomes the AMQP message-id
    message_type      varchar(200)  NOT NULL,
    exchange          varchar(255)  NOT NULL,
    routing_key       varchar(255)  NOT NULL,
    payload           jsonb         NOT NULL,
    headers           jsonb         NULL,              -- W3C trace context (traceparent/tracestate) of the writing request
    occurred_at       timestamptz   NOT NULL,
    available_at      timestamptz   NOT NULL,
    processed_at      timestamptz   NULL,
    publish_attempts  integer       NOT NULL DEFAULT 0,
    last_error        varchar(2000) NULL,

    CONSTRAINT ck_outbox_publish_attempts CHECK (publish_attempts >= 0)
);
CREATE INDEX ix_outbox_messages_pending
    ON outbox_messages (available_at, id)
    WHERE processed_at IS NULL;

-- ─────────────────────────────────────────────────────────────
-- Consumer-side idempotency (inbox)
-- ─────────────────────────────────────────────────────────────
CREATE TABLE processed_messages (
    message_id    uuid          NOT NULL,
    consumer      varchar(100)  NOT NULL,
    processed_at  timestamptz   NOT NULL,
    CONSTRAINT pk_processed_messages PRIMARY KEY (message_id, consumer)
);
