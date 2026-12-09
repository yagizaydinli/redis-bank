using Dapper;
using RedisBank.Web.Infrastructure;

namespace RedisBank.Web.Scenarios.DistributedLock;

public sealed record WithdrawalAttempt(
    int Terminal, bool Approved, string Message, long BalanceSeenKurus, double LockWaitMs, double TotalMs);

/// <summary>
/// SENARYO 3 — EŞZAMANLI PARA ÇEKME (YARIŞ DURUMU / RACE CONDITION)
///
/// Problem: Mehmet'in hesabında 1.000 TL var. Aynı karta aynı saniye içinde 10 farklı
/// POS/ATM'den 300 TL'lik çekim isteği geliyor (kopyalanmış kart, ya da mobil + ATM aynı anda).
///
/// Her çekim şu adımları izler:
///   1. Bakiyeyi oku
///   2. Harici kontrolleri yap (fraud skoru, günlük limit servisi...) ← zaman alır
///   3. Bakiye yetiyorsa yeni bakiyeyi yaz
///
/// Kilit yoksa 10 istek de 1. adımda "1.000 TL" görür, hepsi onaylanır ve hepsi
/// "yeni bakiye = 700 TL" yazar. Banka 3.000 TL ödemiş olur, hesaptan sadece 300 TL düşer.
/// Buna "kayıp güncelleme" (lost update) denir.
///
/// Redis kilidiyle aynı hesap için 1-2-3 adımlarını aynı anda yalnızca bir istek çalıştırır.
/// Diğerleri sırasını bekler ve güncel bakiyeyi görür.
///
/// DÜRÜST NOT: Tek bir veritabanı içinde bu problem, "UPDATE ... SET bakiye = bakiye - @tutar
/// WHERE bakiye >= @tutar" gibi atomik bir sorguyla veya satır kilidiyle (SELECT ... FOR UPDATE)
/// de çözülür. Dağıtık kilit, korunan iş birden fazla sistemi kapsadığında (harici fraud servisi,
/// kart otorizasyon sistemi, core banking...) veya veritabanına dokunmadan önce
/// koordinasyon gerektiğinde gerçekten değer kazanır.
/// </summary>
public sealed class WithdrawalService(BankDatabase database, RedisLock redisLock)
{
    /// <summary>Harici kontrollerin (fraud, limit servisi) süresinin simülasyonu.</summary>
    public static readonly TimeSpan ExternalChecksDelay = TimeSpan.FromMilliseconds(50);

    public async Task<WithdrawalAttempt> WithdrawAsync(
        int terminal, long amountKurus, bool useRedis, OperationTrace trace)
    {
        var who = $"POS-{terminal:00}";
        var total = System.Diagnostics.Stopwatch.StartNew();
        var accountId = BankDatabase.WalletAccount;
        var lockKey = RedisLock.AccountLockKey(accountId);

        string? token = null;
        double waited = 0;

        if (useRedis)
        {
            (token, waited) = await redisLock.AcquireAsync(
                lockKey, lockTtl: TimeSpan.FromSeconds(5), maxWait: TimeSpan.FromSeconds(5), trace, who);

            if (token is null)
            {
                return new WithdrawalAttempt(terminal, false, "Kilit alınamadı (zaman aşımı)", 0, waited, total.Elapsed.TotalMilliseconds);
            }
        }

        try
        {
            await using var connection = await database.OpenAsync();

            // 1) Bakiyeyi oku
            var balance = await connection.ExecuteScalarAsync<long>(
                "SELECT balance_kurus FROM accounts WHERE id = @accountId", new { accountId });
            trace.Info($"{who}: SELECT bakiye → {balance / 100m:N2} TL");

            // 2) Harici kontroller
            await Task.Delay(ExternalChecksDelay);

            if (balance < amountKurus)
            {
                trace.Info($"{who}: bakiye yetersiz → REDDEDİLDİ");
                return new WithdrawalAttempt(terminal, false, "Yetersiz bakiye", balance, waited, total.Elapsed.TotalMilliseconds);
            }

            // 3) Yeni bakiyeyi yaz. Bilerek "okunan değer - tutar" yazıyoruz (klasik read-modify-write hatası).
            var newBalance = balance - amountKurus;
            await connection.ExecuteAsync("""
                UPDATE accounts SET balance_kurus = @newBalance WHERE id = @accountId;
                INSERT INTO transactions (account_id, amount_kurus, category, description, created_at)
                VALUES (@accountId, -@amountKurus, 'Nakit Çekim', @description, datetime('now', 'localtime'));
                """, new { newBalance, accountId, amountKurus, description = $"{who} nakit çekim" });
            trace.Info($"{who}: UPDATE bakiye = {newBalance / 100m:N2} TL → ONAYLANDI");

            return new WithdrawalAttempt(terminal, true, "Onaylandı", balance, waited, total.Elapsed.TotalMilliseconds);
        }
        finally
        {
            if (token is not null)
            {
                await redisLock.ReleaseAsync(lockKey, token, trace, who);
            }
        }
    }
}
