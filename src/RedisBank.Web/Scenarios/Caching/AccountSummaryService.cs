using System.Text.Json;
using Dapper;
using RedisBank.Web.Infrastructure;
using StackExchange.Redis;

namespace RedisBank.Web.Scenarios.Caching;

// Hesap özeti ekranında gösterilen veriler.
// Not: Dapper, sorgu sütunlarını bu record'ların kurucu parametrelerine eşler.
// SQLite tam sayıları Int64 döndürdüğü için sayaçlar da "long" tanımlandı.
public sealed record MonthlyTotal(string Month, long IncomeKurus, long ExpenseKurus, long TransactionCount);
public sealed record CategoryTotal(string Category, long ExpenseKurus, long TransactionCount);
public sealed record RecentTransaction(string CreatedAt, string Description, string Category, long AmountKurus);

public sealed record AccountSummary(
    string AccountId,
    string Owner,
    long BalanceKurus,
    long TotalTransactionCount,
    IReadOnlyList<MonthlyTotal> Months,
    IReadOnlyList<CategoryTotal> Categories,
    IReadOnlyList<RecentTransaction> Recent,
    DateTime GeneratedAtUtc);

public sealed record AccountRow(string Id, string Owner, long BalanceKurus);

/// <summary>Özetin nereden geldiğini de söyleyen sonuç.</summary>
public sealed record SummaryResult(AccountSummary Summary, string Source);

/// <summary>
/// SENARYO 1 — ÖNBELLEK (CACHE-ASIDE DESENİ)
///
/// Problem: Mobil uygulamanın ana ekranı açılır açılmaz "hesap özeti" gösterilir:
/// bakiye, son 36 ayın gelir/gider toplamları, kategori dağılımı, son hareketler.
/// Bunu her seferinde veritabanında hesaplamak pahalıdır. Maaş günü sabahı milyonlarca
/// müşteri aynı anda uygulamayı açtığında veritabanı darboğaz olur.
///
/// Çözüm (cache-aside / "yanda önbellek"):
///   1. Önce Redis'e sor:        GET bank:hesap-ozeti:{hesap}
///   2. Varsa (cache hit)  → doğrudan dön. Veritabanına hiç gidilmez.
///   3. Yoksa (cache miss) → veritabanından hesapla,
///                           SET bank:hesap-ozeti:{hesap} {json} EX 60 ile Redis'e yaz, dön.
///   4. Hesapta para hareketi olunca anahtarı sil (DEL) → bir sonraki istek taze veriyi hesaplar.
///
/// "EX 60" = anahtar 60 saniye sonra kendiliğinden silinir (TTL, time-to-live).
/// TTL bir güvenlik ağıdır: silmeyi unuttuğumuz bir yol olsa bile veri en fazla 60 sn bayat kalır.
/// </summary>
public sealed class AccountSummaryService(BankDatabase database, IConnectionMultiplexer redis)
{
    public static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(60);

    // Anahtar isimlendirme geleneği: "uygulama:tür:kimlik". İki nokta üst üste Redis'te
    // özel bir anlam taşımaz ama RedisInsight gibi araçlar anahtarları buna göre klasörler.
    public static RedisKey CacheKey(string accountId) => $"bank:hesap-ozeti:{accountId}";

    private static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;

    /// <summary>Yük testinde "kaç istek gerçekten veritabanına gitti" sorusunu yanıtlamak için sayaç.</summary>
    private long _databaseLoads;
    public long DatabaseLoads => Interlocked.Read(ref _databaseLoads);

    public async Task<SummaryResult> GetAsync(string accountId, bool useRedis, OperationTrace trace)
    {
        if (!useRedis)
        {
            // Redis'siz akış: her istek veritabanında baştan hesaplanır.
            return new SummaryResult(await LoadFromDatabaseAsync(accountId, trace), "veritabanı");
        }

        var db = redis.GetDatabase();
        var key = CacheKey(accountId);

        // 1) Önbelleğe bak.
        var cached = await trace.RedisAsync(
            $"GET {key}",
            () => db.StringGetAsync(key),
            value => value.IsNull ? "(nil) → cache miss" : $"{value.Length()} bayt JSON → cache hit");

        if (!cached.IsNull)
        {
            var fromCache = JsonSerializer.Deserialize<AccountSummary>((string)cached!, Json)!;
            return new SummaryResult(fromCache, "redis");
        }

        // 2) Önbellekte yok: veritabanından hesapla.
        var summary = await LoadFromDatabaseAsync(accountId, trace);

        // 3) Sonraki istekler için Redis'e yaz. JSON metni tek bir "string" değer olarak saklanır.
        //    (Alternatif: alanları ayrı ayrı güncellemek gerekseydi HASH veri tipi daha uygun olurdu.)
        var json = JsonSerializer.Serialize(summary, Json);
        await trace.RedisAsync(
            $"SET {key} <{json.Length} bayt JSON> EX {CacheTtl.TotalSeconds}",
            () => db.StringSetAsync(key, json, CacheTtl));

        return new SummaryResult(summary, "veritabanı → redis'e yazıldı");
    }

    /// <summary>
    /// Hesaba para yatırır ve önbelleği geçersiz kılar (cache invalidation).
    /// Sıra önemlidir: ÖNCE veritabanı güncellenir, SONRA önbellek silinir.
    /// Tersi yapılırsa, arada gelen bir istek eski veriyi tekrar önbelleğe yazabilir.
    /// </summary>
    public async Task DepositAsync(string accountId, long amountKurus, OperationTrace trace)
    {
        await using (var connection = await database.OpenAsync())
        {
            await using var transaction = connection.BeginTransaction();
            await trace.SqlAsync(
                "INSERT INTO transactions (...) VALUES (...); UPDATE accounts SET balance_kurus = balance_kurus + @amount",
                async () =>
                {
                    await connection.ExecuteAsync("""
                        INSERT INTO transactions (account_id, amount_kurus, category, description, created_at)
                        VALUES (@accountId, @amountKurus, 'Tahsilat', 'Demo: para yatırma', datetime('now', 'localtime'));
                        UPDATE accounts SET balance_kurus = balance_kurus + @amountKurus WHERE id = @accountId;
                        """, new { accountId, amountKurus }, transaction);
                    transaction.Commit();
                    return "1 hareket eklendi, bakiye güncellendi";
                });
        }

        var key = CacheKey(accountId);
        await trace.RedisAsync(
            $"DEL {key}",
            () => redis.GetDatabase().KeyDeleteAsync(key),
            deleted => deleted ? "(integer) 1 → önbellek silindi" : "(integer) 0 → zaten önbellekte yoktu");
    }

    private async Task<AccountSummary> LoadFromDatabaseAsync(string accountId, OperationTrace trace)
    {
        Interlocked.Increment(ref _databaseLoads);
        await using var connection = await database.OpenAsync();
        var since = DateTime.Today.AddMonths(-36).ToString("yyyy-MM-dd");

        var account = await trace.SqlAsync(
            "SELECT id, owner, balance_kurus FROM accounts WHERE id = @id",
            () => connection.QuerySingleOrDefaultAsync<AccountRow>(
                "SELECT id AS Id, owner AS Owner, balance_kurus AS BalanceKurus FROM accounts WHERE id = @accountId",
                new { accountId }),
            row => row is null ? "0 satır" : "1 satır")
            ?? throw new KeyNotFoundException($"Hesap bulunamadı: {accountId}");

        var total = await trace.SqlAsync(
            "SELECT COUNT(*) FROM transactions WHERE account_id = @id",
            () => connection.ExecuteScalarAsync<long>(
                "SELECT COUNT(*) FROM transactions WHERE account_id = @accountId", new { accountId }),
            count => $"{count:N0} hareket");

        var months = await trace.SqlAsync(
            "SELECT ay, SUM(gelir), SUM(gider), COUNT(*) ... GROUP BY ay  -- son 36 ay",
            () => connection.QueryAsync<MonthlyTotal>("""
                SELECT strftime('%Y-%m', created_at)                                   AS Month,
                       SUM(CASE WHEN amount_kurus > 0 THEN amount_kurus ELSE 0 END)    AS IncomeKurus,
                       SUM(CASE WHEN amount_kurus < 0 THEN -amount_kurus ELSE 0 END)   AS ExpenseKurus,
                       COUNT(*)                                                        AS TransactionCount
                FROM transactions
                WHERE account_id = @accountId AND created_at >= @since
                GROUP BY Month
                ORDER BY Month
                """, new { accountId, since }),
            rows => $"{rows.Count()} satır");

        var categories = await trace.SqlAsync(
            "SELECT kategori, SUM(gider), COUNT(*) ... GROUP BY kategori",
            () => connection.QueryAsync<CategoryTotal>("""
                SELECT category          AS Category,
                       SUM(-amount_kurus) AS ExpenseKurus,
                       COUNT(*)          AS TransactionCount
                FROM transactions
                WHERE account_id = @accountId AND amount_kurus < 0 AND created_at >= @since
                GROUP BY category
                ORDER BY ExpenseKurus DESC
                """, new { accountId, since }),
            rows => $"{rows.Count()} satır");

        var recent = await trace.SqlAsync(
            "SELECT ... ORDER BY created_at DESC LIMIT 10",
            () => connection.QueryAsync<RecentTransaction>("""
                SELECT created_at   AS CreatedAt,
                       description  AS Description,
                       category     AS Category,
                       amount_kurus AS AmountKurus
                FROM transactions
                WHERE account_id = @accountId
                ORDER BY created_at DESC
                LIMIT 10
                """, new { accountId }),
            rows => $"{rows.Count()} satır");

        return new AccountSummary(account.Id, account.Owner, account.BalanceKurus, total,
            months.ToList(), categories.ToList(), recent.ToList(), DateTime.UtcNow);
    }
}
