# Redis Bank 🏦

[![build](https://github.com/yagizaydinli/redis-bank/actions/workflows/build.yml/badge.svg)](https://github.com/yagizaydinli/redis-bank/actions/workflows/build.yml)
![.NET 10](https://img.shields.io/badge/.NET-10-512BD4)
![Redis](https://img.shields.io/badge/Redis-8-DC382D)
![License: MIT](https://img.shields.io/badge/license-MIT-green)

> 🇹🇷 Türkçe: [README.tr.md](README.tr.md)

**Learning Redis through real banking problems.** Every scenario runs the same operation twice, once without Redis and once with Redis, and shows the results side by side on a web dashboard.

.NET 10 · ASP.NET Core Minimal API · StackExchange.Redis · SQLite · Docker

## What it shows

| # | Scenario | Without Redis | With Redis | Redis feature |
|---|---|---|---|---|
| 1 | **Account summary** (payday traffic) | Every request recalculates 50,000 transactions in the database | After the first request the answer comes from memory | `GET` / `SET EX` / `DEL`: cache-aside |
| 2 | **Double payment** (network timeout, automatic retry) | The bill is paid **5 times** | The bill is paid **once**; retries get the same receipt | `SET NX EX`: idempotency key |
| 3 | **Concurrent withdrawals** (10 × 300 from an account with 1,000) | All 10 are approved, the bank **loses 2,700** | Exactly 3 are approved | `SET NX PX` + Lua: distributed lock |
| 4 | **OTP brute force** (guessing a 4-digit code) | The code is found in milliseconds | After 5 attempts a 15-minute lock; even the right code is rejected | `INCR` / `EXPIRE` / `TTL`: rate limiting |

Under every panel there is a **"what happened behind the scenes?" console**. It lists the commands sent to Redis (`SET bank:idem:... NX EX 86400 → OK`) and the database queries for that request, with timings.

### Sample measurement (load test, 1,000 requests, 16 concurrent)

| | Without Redis | With Redis |
|---|---|---|
| Requests per second | 28 | **525** |
| Average response | 364 ms | **30 ms** |
| Median (p50) | 345 ms | **1.7 ms** |
| Database queries | 1,000 | **50** |

<sub>Measured on a Windows development machine with the Redis-compatible Garnet server; results vary by machine. There is no artificial delay in the database: the times are the real cost of queries on a 1-million-row table.</sub>

## Architecture

```mermaid
flowchart LR
    UI[Comparison dashboard<br/>wwwroot] -->|HTTP| API[ASP.NET Core<br/>Minimal API]
    API -->|"?useRedis=false"| DB[(SQLite<br/>ledger)]
    API -->|"?useRedis=true"| R[(Redis)]
    R -.->|cache miss| DB
```

**Core rule:** the ledger (the real record of money) always lives in a transactional database. Redis is never the only record of money in this project. It is used for speed (cache), coordination (locks, idempotency) and short-lived state (OTP, counters). If every key in Redis were lost, no customer balance would change.

## Quick start

### Option A: everything in Docker (recommended)

```bash
docker compose up -d --build
```

- Dashboard: <http://localhost:5080>
- RedisInsight: <http://localhost:5540> → "Add Redis database" → host `redis`, port `6379`

On first start the app generates 1 million rows of sample data. This takes about 10–20 seconds and happens only once.

### Option B: Redis in Docker, app on your machine

```bash
docker compose up -d redis redisinsight
dotnet run --project src/RedisBank.Web
```

Then open <http://localhost:5080>.

### Without Docker (Windows)

Use [Garnet](https://github.com/microsoft/garnet), Microsoft's Redis-compatible server written in .NET. All four scenarios were tested with it:

```powershell
dotnet tool install -g garnet-server
garnet-server --port 6379 --lua
```

`--lua` is needed for the Lua script in scenario 3. The connection string is `ConnectionStrings:Redis` in `src/RedisBank.Web/appsettings.json`.

## Project structure

```
redis-bank/
├── docker-compose.yml            Redis + RedisInsight + app
├── Dockerfile
├── docs/                         Scenario guides and redis-cli exercises (Turkish)
└── src/RedisBank.Web/
    ├── Program.cs                Redis connection and service registration
    ├── Infrastructure/
    │   ├── BankDatabase.cs       SQLite ledger + sample data generation
    │   ├── OperationTrace.cs     Source of the "behind the scenes" console
    │   └── DemoEndpoints.cs      Status and reset (using SCAN)
    ├── Scenarios/
    │   ├── Caching/              1 · Cache-aside
    │   ├── Idempotency/          2 · Idempotency key
    │   ├── DistributedLock/      3 · Distributed lock
    │   └── RateLimiting/         4 · OTP + rate limiting
    └── wwwroot/                  Comparison dashboard (HTML + CSS + JS, no framework)
```

## Roadmap

- [ ] **Sorted Set** sliding-window fraud rule: "more than 5 transactions in 10 minutes is suspicious"
- [ ] **Streams + consumer groups** to fan out transaction events to fraud, notification and audit services
- [ ] **Pub/Sub** for live exchange rates
- [ ] **Geo** for the nearest ATM
- [ ] **HyperLogLog / Bitmap** for daily active customers
- [ ] Integration tests with Testcontainers

## A note on language

Code identifiers are in English. Code comments and the scenario guides in `docs/` are in Turkish: the project was written as a teaching resource for Turkish-speaking .NET developers.

## Author

**Yağız Aydınlı** — Full-Stack .NET Developer, Budapest
[LinkedIn](https://www.linkedin.com/in/yagizaydinli/) · [YgzBank](https://github.com/yagizaydinli/YgzBank)

## License

[MIT](LICENSE)
