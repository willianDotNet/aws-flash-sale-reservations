# ⚡ AWS Flash Sale Reservations (`aws-flash-sale-reservations`)

Realistic simulation of a **flash sale** platform for limited-stock products under high volumes of concurrent purchase attempts.

Accepted requests pass through concurrency control and idempotency checks at the API, enter a queue (**Amazon SQS** or a local channel), and are processed asynchronously by a worker (**AWS Lambda**), which enforces the transactional stock decision in **PostgreSQL** without *overselling* and writes the confirmation receipt to **Amazon S3**.

---

## 🎯 Why These Technologies Were Chosen

Short-lived promotions combine **bursty traffic** and **finite inventory**, creating an ideal scenario to compare *serverless* processing, queues, and persistent services:

- **Amazon SQS** absorbs traffic spikes and arrival bursts without overwhelming the database, though **the queue alone does not prevent *overselling*** (since multiple consumers operate in parallel).
- **AWS Lambda** (`FlashSale.Lambda`) processes work asynchronously in batches, routing invalid messages (*poison messages*) to the **DLQ** and storing receipts in **Amazon S3** under least-privilege **AWS IAM** policies.
- **PostgreSQL** enforces the transactional availability decision via an atomic conditional update (`available_units >= quantity`).
- **C# / .NET 10** powers the API (`FlashSale.Api`), the Lambda worker, and the xUnit test suite with **OpenTelemetry** for distributed tracing.
- **React + TypeScript + Vite** (`src/web`) delivers the flash-sale storefront with click-burst simulation, idempotent replay testing, and an operational dashboard.
- **Kubernetes / Minikube** (`infra/k8s/`) provides an alternative persistent-container execution environment to compare scalability, idle cost, and operational complexity against the *serverless* model.

---

## 📁 Repository Structure

```text
├── src/
│   ├── FlashSale.Domain/     # Entities (FlashCampaign, StockCounter, Reservation, IdempotencyKey, ExpirationPolicy)
│   ├── FlashSale.Api/        # .NET 10 API (Rate Limiting, Idempotency, SQS/Channel, OpenTelemetry)
│   ├── FlashSale.Lambda/     # Lambda Worker (Atomic EF Core/PostgreSQL, DLQ, S3 Receipts, TTL Sweeper)
│   └── web/                  # React + TypeScript + Vite storefront
├── tests/
│   └── FlashSale.Tests/      # xUnit tests (Concurrency/Overselling, Idempotency, TTL, DLQ)
├── infra/
│   ├── aws/                  # SAM/CloudFormation template (SQS + DLQ + Lambda + S3 + IAM)
│   └── k8s/                  # Kubernetes/Minikube manifests (Deployment, Service, ConfigMap, HPA)
├── docs/
│   ├── architecture.md       # Mermaid diagrams and data flow
│   ├── trade-offs.md         # Serverless (Lambda+SQS) vs Kubernetes comparison
│   ├── evolution.md          # Phases from MVP to evolution
│   └── adr/                  # Architecture Decision Records
├── samples/
│   └── flash-sale-seed.json  # Initial campaign seed and sample requests
├── docker-compose.yml        # PostgreSQL + LocalStack (SQS/S3) + API + Web
└── .github/workflows/ci.yml  # CI pipeline (.NET build/test + Web build)
```

---

## 🚀 How to Run

### 1. Local Mode (Zero external dependencies)
Ideal for rapid development and immediate validation. Without `POSTGRES_CONNECTION_STRING` and `SQS_QUEUE_URL`, the API uses **EF Core InMemory**, a **`Channel<T>`** queue, and an in-memory receipt store.

```bash
# Terminal 1 — Local API + Worker (.NET 10)
dotnet run --project src/FlashSale.Api --urls http://localhost:5080

# Terminal 2 — React + Vite Storefront
cd src/web
npm install
npm run dev
```
Open `http://localhost:5173`.

### 2. Docker Compose Mode (PostgreSQL + LocalStack SQS/S3)
Runs the full infrastructure locally with a real relational database and AWS emulation:

```bash
cp .env.example .env
docker compose up --build
```
- **Web:** `http://localhost:5173`
- **API:** `http://localhost:5080`
- **PostgreSQL:** `localhost:5432`
- **LocalStack (SQS/S3):** `http://localhost:4566`

### 3. Kubernetes / Minikube Mode (Containerized Alternative)
To compare persistent-container operation with CPU-based autoscaling (`HPA`):

```bash
minikube start
eval $(minikube docker-env)
docker build -t flash-sale-api:latest -f src/FlashSale.Api/Dockerfile .
kubectl apply -f infra/k8s/worker-deployment.yaml
kubectl get pods,hpa
```

### 4. Automated Tests (.NET xUnit)
```bash
dotnet test aws-flash-sale-reservations.sln
```
The tests cover:
- Transactional *overselling* prevention under high concurrency (30 simultaneous requests for 5 units).
- Idempotent deduplication without double stock deduction.
- TTL-based reservation expiration with stock return and campaign reactivation.
- Routing of *poison messages* and invalid payloads to the DLQ.
