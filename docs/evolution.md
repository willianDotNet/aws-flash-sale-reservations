# Project Evolution

## Phase 1 — MVP (Implemented)
- Flash sale campaign for a single SKU (`FLASH-OLED-2026`).
- `.NET 10` API accepting reservation requests and returning confirmation or unavailability (`Confirmed` / `RejectedSoldOut`).
- React + TypeScript storefront with countdown timer and status polling.

## Phase 2 — Reliability and Concurrency (Implemented)
- Idempotency via `Idempotency-Key` at the API and state checking in the worker.
- Concurrency limiting (`ConcurrencyLimiter` -> HTTP 429) at the API edge.
- Transactional *overselling* prevention in PostgreSQL / serialized lock in InMemory mode.
- Automatic TTL-based reservation expiration (`ExpirationPolicy` + `ExpirationBackgroundService`) with stock return.
- Routing of *poison messages* to DLQ (`IDeadLetterQueueSink` / SQS RedrivePolicy).
- JSON receipt export to Amazon S3 (`S3HttpReceiptStore`).
- OpenTelemetry instrumentation in `FlashSale.Api` and `FlashSale.Lambda`.

## Phase 3 — Suggested Next Steps
- Customer authentication with **AWS Cognito** (JWT Bearer at the API).
- Automated load tests with **k6** comparing p95 latency between Lambda (LocalStack) and Minikube.
- *Outbox Pattern* to guarantee atomicity between the initial PostgreSQL write and SQS dispatch.
