using Dapper;
using RedisBank.Web.Infrastructure;
using RedisBank.Web.Scenarios.Caching;
using StackExchange.Redis;

namespace RedisBank.Web.Scenarios.Idempotency;

public sealed record TransferRequest(string From, string To, long AmountKurus, string Description);

/// <summary>Başarılı bir havalenin dekontu.</summary>
public sealed record TransferReceipt(
    string ReceiptNo, string From, string To, long AmountKurus, long FromBalanceAfterKurus, DateTime CompletedAtUtc);

public sealed class InsufficientFundsException(long balanceKurus)
    : Exception("Yetersiz bakiye")
{
    public long BalanceKurus { get; } = balanceKurus;
}

/// <summary>
/// Havale/EFT işlemini veritabanında gerçekleştirir. Bu sınıf Redis'ten habersizdir;
/// "aynı istek iki kez gelirse ne olur?" sorusunu çözmek IdempotencyStore'un işidir.
/// </summary>
public sealed class TransferService(BankDatabase database, IConnectionMultiplexer redis)
{
    /// <summary>
    /// Karşı bankaya/ödeme sistemine iletim süresinin simülasyonu.
    /// Gerçek hayatta bir havale birkaç yüz milisaniye sürebilir; mobil uygulama bu sırada
    /// zaman aşımına düşüp isteği tekrar gönderir. Çift ödeme hatası tam bu pencerede doğar.
    /// </summary>
    public static readonly TimeSpan ProcessingDelay = TimeSpan.FromMilliseconds(400);

    public async Task<TransferReceipt> ExecuteAsync(TransferRequest request, OperationTrace trace)
    {
        trace.Info($"Havale işleniyor: karşı bankaya iletim (~{ProcessingDelay.TotalMilliseconds} ms simülasyon)");
        await Task.Delay(ProcessingDelay);

        await using var connection = await database.OpenAsync();

        // Veritabanı işlemi (transaction): borç ve alacak kaydı ya birlikte yazılır ya hiç yazılmaz.
        await using var transaction = connection.BeginTransaction();

        var balance = await connection.ExecuteScalarAsync<long>(
            "SELECT balance_kurus FROM accounts WHERE id = @From", request, transaction);

        if (balance < request.AmountKurus)
        {
            throw new InsufficientFundsException(balance);
        }

        await trace.SqlAsync(
            "BEGIN; UPDATE accounts (-borç, +alacak); INSERT INTO transactions ×2; COMMIT",
            async () =>
            {
                await connection.ExecuteAsync("""
                    UPDATE accounts SET balance_kurus = balance_kurus - @AmountKurus WHERE id = @From;
                    UPDATE accounts SET balance_kurus = balance_kurus + @AmountKurus WHERE id = @To;

                    INSERT INTO transactions (account_id, amount_kurus, category, description, created_at)
                    VALUES (@From, -@AmountKurus, 'Havale', @Description, datetime('now', 'localtime')),
                           (@To,    @AmountKurus, 'Havale', @Description, datetime('now', 'localtime'));
                    """, request, transaction);
                transaction.Commit();
                return "OK";
            });

        var receipt = new TransferReceipt(
            ReceiptNo: $"DK-{Guid.NewGuid().ToString("N")[..10].ToUpperInvariant()}",
            From: request.From,
            To: request.To,
            AmountKurus: request.AmountKurus,
            FromBalanceAfterKurus: balance - request.AmountKurus,
            CompletedAtUtc: DateTime.UtcNow);

        // Bakiye değişti → iki hesabın önbellekteki özeti artık bayat. (Bkz. Senaryo 1)
        await redis.GetDatabase().KeyDeleteAsync(
            [AccountSummaryService.CacheKey(request.From), AccountSummaryService.CacheKey(request.To)]);

        return receipt;
    }

    public async Task<(long Balance, long TransactionCount)> GetAccountStateAsync(string accountId)
    {
        await using var connection = await database.OpenAsync();
        var balance = await connection.ExecuteScalarAsync<long>(
            "SELECT balance_kurus FROM accounts WHERE id = @accountId", new { accountId });
        var count = await connection.ExecuteScalarAsync<long>(
            "SELECT COUNT(*) FROM transactions WHERE account_id = @accountId", new { accountId });
        return (balance, count);
    }
}
