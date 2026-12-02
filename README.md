# HealthBridge

**Healthcare EDI integration platform in .NET 10.** It covers real-time eligibility checks (X12 270/271), professional claim submission (837P), 999 acknowledgments, SFTP batch exchange, and a tamper-evident HIPAA-style audit trail.

[![CI](https://github.com/IbadWaheed/healthbridge/actions/workflows/ci.yml/badge.svg)](https://github.com/IbadWaheed/healthbridge/actions/workflows/ci.yml)
![.NET 10](https://img.shields.io/badge/.NET-10-512BD4)
![License: MIT](https://img.shields.io/badge/license-MIT-green)

> All data in this repository is synthetic. No real patients, providers or payers are used.

---

## What it does

| Capability | Details |
|---|---|
| **X12 engine** (`HealthBridge.X12`) | Dependency-free parser and writer. Reads delimiters from the ISA, builds the ISA/GS/ST envelope tree, and keeps control numbers and segment counts automatically. |
| **Eligibility 270/271** | Builds 005010X279A1 inquiries and turns 271 responses into a clean model: active coverage, copays, deductibles, coinsurance, out-of-pocket, and AAA rejections with readable reasons. |
| **Claims 837P** | Generates 005010X222A1 professional claims (billing provider, subscriber, payer, CLM, HI, LX/SV1/DTP). Business rules (NPI check digit, diagnosis pointers, line limits) run before anything is sent. |
| **Validation + 999** | Checks envelopes (IEA/GE/SE counts and control numbers), required segments, claim balancing and NPIs. Produces a 999 whose IK3/IK4 point to the exact segment and element. |
| **Batch worker** | A background service batches queued claims into one 837P file, sends it over SFTP (or a local folder), reads the 999s back, and updates each claim's status. |
| **Audit trail** (`HealthBridge.Audit`) | Middleware records who accessed which patient record, when, and with what result. Each entry is SHA-256 chained to the previous one, so any edit or deletion is detectable (`GET /api/audit/verify`). |
| **Security** | JWT bearer auth with roles (Admin, Biller, FrontDesk). Secrets come from configuration, never from source. |

## Architecture

```mermaid
flowchart LR
    UI[Client / UI] -->|JWT| API[HealthBridge.Api<br/>ASP.NET Core 10]
    API -->|270| GW[Eligibility gateway]
    GW -->|271| API
    API --> DB[(SQL Server / SQLite<br/>EF Core)]
    API -. every request .-> AUD[Audit middleware]
    AUD -->|channel| AW[Audit writer<br/>hash chain]
    AW --> DB
    W[Claim submission worker] -->|queued claims| DB
    W -->|837P batch| SFTP[(SFTP / folder)]
    SFTP -->|999| W
    API --- X12[HealthBridge.X12<br/>parse · build · validate]
    W --- X12
```

Design notes:
- **The API never waits on a clearinghouse.** Submitting a claim only queues it. The worker owns batching, control numbers (the batch id is used as ISA13/GS06, so a 999's AK1 maps straight back to its batch) and acknowledgment handling.
- **Audit writes are off the request path.** The middleware writes to a bounded channel that waits instead of dropping when full. A single writer keeps the hash chain in order.
- **Uploads are atomic.** SFTP uploads go to `*.part` and are renamed when complete, so the trading partner never reads a half-written file.
- **Pluggable storage.** SQLite runs it with zero setup; switch `Database:Provider` to `SqlServer` for production.

## Quick start

```bash
git clone https://github.com/IbadWaheed/healthbridge.git
cd healthbridge
dotnet run --project src/HealthBridge.Api --environment Development
```

Then open **http://localhost:5000/scalar** (or the port shown in the console) for interactive API docs.

Demo accounts (Development only): `admin`, `biller`, `frontdesk`, password `demo`.

### Walkthrough

```bash
# 1. Log in as the billing user
TOKEN=$(curl -s localhost:5000/auth/token -H "Content-Type: application/json" \
  -d '{"username":"biller","password":"demo"}' | jq -r .accessToken)
AUTH="Authorization: Bearer $TOKEN"

# 2. Find a patient and check eligibility (270 -> 271)
PID=$(curl -s localhost:5000/api/patients -H "$AUTH" | jq -r '.[0].id')
curl -s -X POST localhost:5000/api/patients/$PID/eligibility -H "$AUTH" | jq

# 3. Create a claim, then queue it for submission
CID=$(curl -s localhost:5000/api/claims -H "$AUTH" -H "Content-Type: application/json" -d '{
  "patientId":"'$PID'", "diagnosisCodes":["J06.9","R05.9"],
  "lines":[{"procedureCode":"99213","charge":125,"units":1,"serviceDate":"2026-03-10","diagnosisPointers":[1,2],"modifiers":["25"]},
           {"procedureCode":"87880","charge":40,"units":1,"serviceDate":"2026-03-10","diagnosisPointers":[1]}]}' | jq -r .id)
curl -s -X POST localhost:5000/api/claims/$CID/submit -H "$AUTH"

# 4. About 15 seconds later the worker has sent the 837P and processed the simulated 999
curl -s localhost:5000/api/claims/$CID -H "$AUTH" | jq '{status, batchId, statusDetail}'
```

As `admin`, `GET /api/audit?patientId=...` lists every access to that patient's data, and `GET /api/audit/verify` proves the log has not been altered.

### X12 command-line tool

```bash
dotnet run --project src/HealthBridge.X12.Cli -- validate samples/837P-unbalanced-claim.x12
# Error   CLM02_BALANCE    CLM@20  Claim PCN0001 total 170 does not equal service line sum 165.

dotnet run --project src/HealthBridge.X12.Cli -- ack samples/837P-unbalanced-claim.x12
dotnet run --project src/HealthBridge.X12.Cli -- eligibility samples/271-eligibility-response.x12
```

The [`samples/`](samples) folder holds a 270, 271, a valid and an unbalanced 837P, and the 999 that rejects it.

### Using the X12 library directly

```csharp
var doc = X12Parser.Parse(File.ReadAllText("response.271"));
var eligibility = Eligibility271.Parse(doc);
Console.WriteLine($"{eligibility.SubscriberName}: active = {eligibility.IsActive}");

var result = X12Validator.Validate(X12Parser.Parse(claimFile));
var ack999 = Ack999.Build(doc, result, new X12EnvelopeOptions { SenderId = "ME", ReceiverId = "PARTNER" });
```

## Configuration

| Key | Default | Purpose |
|---|---|---|
| `Database:Provider` | `Sqlite` | `Sqlite` or `SqlServer` |
| `ConnectionStrings:Default` | `Data Source=healthbridge.db` | |
| `Auth:SigningKey` | random per run | JWT key (32+ chars). Set it with `dotnet user-secrets` or an environment variable. |
| `Auth:EnableDemoUsers` | `true` in Development only | Built-in demo accounts |
| `Transport:Mode` | `Local` | `Local` folders or `Sftp` (`Host`, `Port`, `Username`, `Password`, `OutboundPath`, `InboundPath`) |
| `Transport:SimulateClearinghouse` | `true` | In Local mode, answers each 837 with a 999 |
| `Edi:SubmissionIntervalSeconds` | `10` | Worker cycle |

With SQL Server, using Docker:

```bash
echo "SA_PASSWORD=<your-strong-password>" > .env
echo "AUTH_SIGNING_KEY=<random-32+-characters>" >> .env
docker compose up --build
```

## Tests

```bash
dotnet test
```

- **X12 unit tests:** round trips, delimiter detection, 270/271/837P content, validation errors, and accepted and rejected 999s.
- **API integration tests** (`WebApplicationFactory`):
  - authentication and role checks
  - eligibility, active and not-found
  - claim validation
  - the full claim lifecycle: draft → queued → 837P file → 999 → accepted
  - audit capture and hash-chain verification
- **Audit chain tests:** an edited or deleted record is detected.

## Project layout

```
src/
  HealthBridge.X12/        X12 parser, writer, validator, 270/271, 837P, 999
  HealthBridge.Audit/      audit middleware, background writer, hash chain
  HealthBridge.Api/        ASP.NET Core 10 minimal API, EF Core, JWT, workers, SFTP
  HealthBridge.X12.Cli/    `x12` command-line tool
tests/
  HealthBridge.X12.Tests/
  HealthBridge.Api.Tests/
samples/                   synthetic X12 files
```

## Scope

This is a portfolio project that shows how I design healthcare integrations. Validation covers the structural and business checks clearinghouses reject most often; it is not a full SNIP 1–7 certification engine. The eligibility gateway is a deterministic simulator, so the project runs offline.

## Author

**Ibad Ur Rehman**: .NET backend engineer (ASP.NET Core, SQL Server, Azure, healthcare EDI).
Open to remote contract and full-time work: ibadwaheeddev@gmail.com
