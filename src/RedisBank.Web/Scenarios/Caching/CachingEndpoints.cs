using System.Diagnostics;
using RedisBank.Web.Infrastructure;
using StackExchange.Redis;

namespace RedisBank.Web.Scenarios.Caching;

public sealed record BenchmarkRequest(int Requests = 500, int Parallelism = 16);

public static class CachingEndpoints
{
    public static void MapCachingEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/cache");

        // Tek bir hesap özeti isteği. Arayüz bunu "Redis'siz" ve "Redis'li" butonlarından çağırır.
        group.MapGet("/summary/{accountId}", async (string accountId, bool useRedis, AccountSummaryService service) =>
        {
            var trace = new OperationTrace();
            var stopwatch = Stopwatch.StartNew();
            var result = await service.GetAsync(accountId, useRedis, trace);
            stopwatch.Stop();

            return Results.Ok(new
            {
                elapsedMs = Math.Round(stopwatch.Elapsed.TotalMilliseconds, 2),
                source = result.Source,
                summary = result.Summary,
                trace = trace.Snapshot(),
            });
        });

        // Hesaba para yatırıp önbelleği geçersiz kılar.
        group.MapPost("/summary/{accountId}/deposit", async (string accountId, AccountSummaryService service) =>
        {
            var trace = new OperationTrace();
            await service.DepositAsync(accountId, 100_00, trace);
            return Results.Ok(new { trace = trace.Snapshot() });
        });

        // YÜK TESTİ
        // Aynı anda çok sayıda müşterinin hesap özetini açtığı durumu taklit eder.
        // İstekler rastgele hesaplara dağıtılır; böylece Redis'li modda da ilk istekler
        // "cache miss" olur ve sonuç gerçekçi kalır.
        group.MapPost("/benchmark", async (BenchmarkRequest request, bool useRedis,
            AccountSummaryService service, BankDatabase database, IConnectionMultiplexer redis) =>
        {
            var requests = Math.Clamp(request.Requests, 10, 5000);
            var parallelism = Math.Clamp(request.Parallelism, 1, 64);
            var accountIds = await DemoEndpoints.GetSeedAccountIdsAsync(database);

            // Adil karşılaştırma için önbelleği boşaltarak başla (soğuk önbellek / cold cache).
            if (useRedis)
            {
                await redis.GetDatabase().KeyDeleteAsync(accountIds.Select(AccountSummaryService.CacheKey).ToArray());
            }

            var latencies = new double[requests];
            var loadsBefore = service.DatabaseLoads;
            var trace = new OperationTrace { Enabled = false }; // binlerce satır üretmesin
            var total = Stopwatch.StartNew();

            await Parallel.ForAsync(0, requests, new ParallelOptions { MaxDegreeOfParallelism = parallelism },
                async (i, _) =>
                {
                    var accountId = accountIds[Random.Shared.Next(accountIds.Count)];
                    var stopwatch = Stopwatch.StartNew();
                    await service.GetAsync(accountId, useRedis, trace);
                    latencies[i] = stopwatch.Elapsed.TotalMilliseconds;
                });

            total.Stop();
            Array.Sort(latencies);

            return Results.Ok(new
            {
                useRedis,
                requests,
                parallelism,
                totalMs = Math.Round(total.Elapsed.TotalMilliseconds, 1),
                requestsPerSecond = Math.Round(requests / total.Elapsed.TotalSeconds, 1),
                averageMs = Math.Round(latencies.Average(), 2),
                p50Ms = Math.Round(Percentile(latencies, 0.50), 2),
                p95Ms = Math.Round(Percentile(latencies, 0.95), 2),
                p99Ms = Math.Round(Percentile(latencies, 0.99), 2),
                databaseLoads = service.DatabaseLoads - loadsBefore,
            });
        });
    }

    private static double Percentile(double[] sorted, double percentile)
    {
        var index = (int)Math.Ceiling(percentile * sorted.Length) - 1;
        return sorted[Math.Clamp(index, 0, sorted.Length - 1)];
    }
}
