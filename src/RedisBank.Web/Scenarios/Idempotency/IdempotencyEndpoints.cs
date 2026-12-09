using RedisBank.Web.Infrastructure;

namespace RedisBank.Web.Scenarios.Idempotency;

public static class IdempotencyEndpoints
{
    public static void MapIdempotencyEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/idempotency");

        // Senaryo başında Ayşe'nin bakiyesini 10.000 TL'ye döndürür.
        group.MapPost("/reset", async (BankDatabase database, TransferService transfers) =>
        {
            await database.ResetDemoAccountsAsync();
            var (balance, count) = await transfers.GetAccountStateAsync(BankDatabase.AyseAccount);
            return Results.Ok(new { balanceKurus = balance, transactionCount = count });
        });

        group.MapGet("/state", async (TransferService transfers) =>
        {
            var (balance, count) = await transfers.GetAccountStateAsync(BankDatabase.AyseAccount);
            return Results.Ok(new { balanceKurus = balance, transactionCount = count });
        });

        // Ayşe'nin elektrik faturası ödemesi. Arayüz bu uç noktayı AYNI Idempotency-Key ile
        // art arda 5 kez çağırarak "ağ zaman aşımı → otomatik tekrar" durumunu taklit eder.
        group.MapPost("/pay-bill", async (
            [Microsoft.AspNetCore.Mvc.FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
            bool useRedis,
            TransferService transfers,
            IdempotencyStore store) =>
        {
            var trace = new OperationTrace();
            var request = new TransferRequest(
                From: BankDatabase.AyseAccount,
                To: BankDatabase.ElectricityAccount,
                AmountKurus: 250_00,
                Description: "Elektrik faturası - Eylül");

            if (!useRedis)
            {
                // Redis'siz akış: sunucu isteğin tekrar olup olmadığını bilemez. Her istek yeni havaledir.
                trace.Info("Idempotency kontrolü yok → istek doğrudan işleniyor");
                var receipt = await transfers.ExecuteAsync(request, trace);
                return Results.Ok(new { outcome = "processed", receipt, trace = trace.Snapshot() });
            }

            if (string.IsNullOrWhiteSpace(idempotencyKey))
            {
                return Results.BadRequest(new { error = "Idempotency-Key başlığı zorunludur." });
            }

            switch (await store.TryBeginAsync(idempotencyKey, trace))
            {
                case IdempotencyDecision.InProgress:
                    // 409 Conflict: "aynı istek şu an işleniyor, biraz sonra tekrar sor".
                    return Results.Json(new { outcome = "in-progress", trace = trace.Snapshot() },
                        statusCode: StatusCodes.Status409Conflict);

                case IdempotencyDecision.Completed completed:
                    // Para TEKRAR çekilmez; ilk işlemin dekontu aynen döndürülür.
                    return Results.Ok(new { outcome = "replayed", receipt = completed.Receipt, trace = trace.Snapshot() });
            }

            try
            {
                var receipt = await transfers.ExecuteAsync(request, trace);
                await store.CompleteAsync(idempotencyKey, receipt, trace);
                return Results.Ok(new { outcome = "processed", receipt, trace = trace.Snapshot() });
            }
            catch
            {
                await store.AbandonAsync(idempotencyKey, trace);
                throw;
            }
        });
    }
}
