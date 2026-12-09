using Dapper;
using RedisBank.Web.Infrastructure;

namespace RedisBank.Web.Scenarios.DistributedLock;

public sealed record RaceRequest(int Terminals = 10, long AmountKurus = 300_00);

public static class LockEndpoints
{
    public static void MapLockEndpoints(this IEndpointRouteBuilder app)
    {
        // 10 POS cihazından aynı anda çekim isteği gönderir ve sonucu özetler.
        app.MapPost("/api/lock/race", async (RaceRequest request, bool useRedis,
            WithdrawalService withdrawals, BankDatabase database) =>
        {
            var terminals = Math.Clamp(request.Terminals, 2, 30);
            var amount = Math.Clamp(request.AmountKurus, 1_00, 1_000_00);

            // Her çalıştırma aynı başlangıçtan başlasın: cüzdan 1.000 TL.
            await database.ResetDemoAccountsAsync();

            var trace = new OperationTrace { Limit = 120 };

            // Task.WhenAll: 10 isteği gerçekten aynı anda başlatır (her biri ayrı bağlantı kullanır).
            var attempts = await Task.WhenAll(Enumerable.Range(1, terminals)
                .Select(terminal => Task.Run(() => withdrawals.WithdrawAsync(terminal, amount, useRedis, trace))));

            await using var connection = await database.OpenAsync();
            var finalBalance = await connection.ExecuteScalarAsync<long>(
                "SELECT balance_kurus FROM accounts WHERE id = @id", new { id = BankDatabase.WalletAccount });

            var initial = BankDatabase.WalletInitialBalance;
            var paidOut = attempts.Where(a => a.Approved).Sum(_ => amount);
            var expectedBalance = initial - paidOut;

            return Results.Ok(new
            {
                useRedis,
                initialBalanceKurus = initial,
                amountKurus = amount,
                approvedCount = attempts.Count(a => a.Approved),
                paidOutKurus = paidOut,
                finalBalanceKurus = finalBalance,
                expectedBalanceKurus = expectedBalance,
                // Bankanın cebinden çıkan ama hesaptan düşmeyen para:
                bankLossKurus = finalBalance - expectedBalance,
                attempts = attempts.OrderBy(a => a.Terminal),
                trace = trace.Snapshot(),
            });
        });
    }
}
