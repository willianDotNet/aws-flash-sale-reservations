# Trade-offs — Serverless (AWS SQS + Lambda) vs Kubernetes (Minikube/EKS)

## Why Compare Both Architectures?

Flash sales have **extremely irregular traffic**: 99% idle time and 1% intense peaks. Comparing **Lambda + SQS** with **Kubernetes** avoids choosing technology based on hype without evaluating fixed vs. elastic cost.

| Dimension | AWS SQS + Lambda | Kubernetes (Minikube / EKS) |
| :--- | :--- | :--- |
| **Idle cost** | Near zero (pay per invocation and message) | Continuous fixed cost for 24/7 active nodes/pods |
| **Peak elasticity** | Automatic scaling per SQS batch in seconds | Depends on HPA (CPU/memory) and *node autoscaler* (slower) |
| **PostgreSQL protection** | `ReservedConcurrentExecutions` caps exact concurrency | Requires *connection pooling* (PgBouncer) and `maxReplicas` limit on HPA |
| **Cold Start** | Present in .NET without *Provisioned Concurrency* | Zero *cold start* (always-warm containers) |
| **Operations** | Smaller operational surface (no cluster management) | Higher complexity (Ingress, HPA, probes, cluster upgrades) |

## Other Project Trade-offs

- **Local InMemory Mode vs PostgreSQL:** To simplify testing and immediate evaluation, the API starts in `local-inmemory` mode when `POSTGRES_CONNECTION_STRING` is not configured. In production, only PostgreSQL mode provides atomicity across multiple processes.
- **Receipts in S3:** Writing JSON receipts to S3 keeps the database lean and auditable, at the cost of an additional I/O call after confirmation.
