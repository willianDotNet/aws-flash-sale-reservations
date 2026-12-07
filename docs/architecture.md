# Architecture — AWS Flash Sale Reservations

## Overview

The system separates **traffic-spike absorption** from the **transactional stock decision**:

1. **Storefront (React + TypeScript + Vite):** displays the promotional batch with a countdown timer, submits reservation requests with `Idempotency-Key`, and polls for status.
2. **Ingress API (`FlashSale.Api`, .NET 10):** applies concurrency limiting (`RateLimiter`), checks idempotency, records the `Pending` intent, and publishes the message to the queue (**Amazon SQS** or `Channel<T>` in local mode).
3. **Asynchronous Processor (`FlashSale.Lambda`):** consumes queue batches (`ReservationProcessorFunction`), executes the atomic conditional decrement in **PostgreSQL** to prevent *overselling*, writes the JSON receipt to **Amazon S3** (or in-memory store), and routes invalid messages to the **DLQ**.
4. **Observability:** OpenTelemetry instrumenting `FlashSale.Api` and `FlashSale.Lambda` with `traceparent` propagation through the queue message.

## Reservation Flow and Overselling Prevention

```mermaid
sequenceDiagram
    autonumber
    actor C as Client (React)
    participant API as FlashSale.Api (.NET 10)
    participant Q as Amazon SQS / Channel
    participant L as ReservationProcessorFunction (Lambda)
    participant PG as PostgreSQL (StockCounter)
    participant S3 as Amazon S3 (Receipts)
    participant DLQ as SQS DLQ

    C->>API: POST /api/reservations (Idempotency-Key)
    alt Idempotency-Key Replay
        API-->>C: 200 OK (existing reservation)
    else New request
        API->>PG: Save Reservation (Pending) + IdempotencyKey
        API->>Q: Enqueue ReservationQueueMessage
        API-->>C: 202 Accepted (reservationId)
    end

    Q->>L: Deliver SQS batch (BatchSize=10)
    alt Invalid payload / Poison message
        L->>DLQ: Publish DeadLetterMessage
        L-->>Q: ReportBatchItemFailures
    else Valid payload
        L->>PG: BEGIN TX + UPDATE stock_counters SET available_units = available_units - qty WHERE available_units >= qty
        alt Sufficient stock (1 row affected)
            L->>S3: PutObject receipts/{campaignId}/{reservationId}.json
            L->>PG: Update Reservation=Confirmed + ReceiptS3Key + COMMIT
        else Out of stock (0 rows affected)
            L->>PG: Update Reservation=RejectedSoldOut + COMMIT
        end
    end
```

## Reservation Expiration (TTL)

Confirmed reservations carry `ExpiresAtUtc`. A periodic job (`ExpirationBackgroundService`) sweeps expired reservations and returns `Quantity` to `AvailableUnits`, reactivating campaigns marked as `SoldOut` if units return to the pool.
