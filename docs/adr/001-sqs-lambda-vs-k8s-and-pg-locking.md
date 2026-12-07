# ADR 001 — SQS + Lambda vs Kubernetes/Minikube and Transactional Locking in PostgreSQL

## Context

Flash sales generate short, intense spikes of concurrent requests competing for a few units of stock. It is tempting to assume that placing a queue (SQS) in front of the application solves *overselling* on its own, or that Kubernetes and Serverless are interchangeable without distinct operational costs.

## Decision

1. **The queue (SQS) absorbs the spike; PostgreSQL guarantees consistency:**
   - The SQS queue decouples the HTTP API from processing and buffers bursts, but **does not prevent *overselling*** because multiple workers/Lambdas consume messages in parallel and the queue has no knowledge of the transactional balance.
   - The final availability decision happens in PostgreSQL via an atomic conditional update (`UPDATE stock_counters SET available_units = available_units - qty WHERE campaign_id = @id AND available_units >= qty`) inside an ACID transaction.
2. **Idempotency at the edge and in the worker:**
   - The API deduplicates by `(CampaignId, IdempotencyKey)` before enqueuing.
   - The worker checks whether `Reservation.Status != Pending` before deducting stock, protecting against SQS *at-least-once* redeliveries.
3. **Alternative execution in Kubernetes/Minikube (`infra/k8s/`):**
   - We maintain `Deployment`, `Service`, `ConfigMap`, and `HPA` manifests to run the same code in persistent containers, enabling cost and operational comparisons against SQS + Lambda.

## Consequences

- **Positive:** Zero *overselling* even under high concurrency; fault tolerance via DLQ; portability across AWS cloud, LocalStack, and Minikube.
- **Negative / Trade-offs:** PostgreSQL becomes the contention point for the hot SKU; limiting `ReservedConcurrentExecutions` on Lambda or replicas in the HPA protects the database from connection exhaustion.
