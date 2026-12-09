using System.Diagnostics;
using RedisBank.Web.Infrastructure;
using StackExchange.Redis;

namespace RedisBank.Web.Scenarios.DistributedLock;

/// <summary>
/// Redis ile basit bir DAĞITIK KİLİT (distributed lock).
///
/// "Dağıtık" demek: kilit tek bir sunucunun belleğinde değil, tüm sunucuların eriştiği
/// Redis'te durur. Böylece uygulamanın 10 kopyası çalışıyor olsa bile aynı hesap üzerinde
/// aynı anda yalnızca BİR işlem yürür.
///
/// Kilidi almak:
///     SET bank:kilit:hesap:{id} {rastgele-token} NX PX 5000
///   NX      → anahtar yoksa yaz (kilit boşsa al). Varsa (nil) döner = kilit başkasında.
///   PX 5000 → 5 sn sonra kilit kendiliğinden düşer. Kilidi tutan sunucu çökerse hesap
///             sonsuza kadar kilitli kalmasın diye bu ŞARTTIR.
///   token   → kilidi kimin aldığını bilmek için rastgele değer.
///
/// Kilidi bırakmak (Lua betiği ile, atomik):
///     if GET(anahtar) == token then DEL(anahtar)
///   Neden sadece DEL değil? Senaryo: A kilidi aldı, işlemi uzadı, 5 sn doldu ve kilit düştü.
///   B kilidi aldı. A işini bitirip DEL yaparsa B'nin kilidini siler! Token kontrolü bunu önler.
///   Kontrol ve silme tek Lua betiğinde olduğu için arada başka komut araya giremez.
///
/// Not: Bu, tek Redis sunucusu için yeterli ve anlaşılır bir kilittir. Birden fazla bağımsız
/// Redis düğümünde çalışan "Redlock" algoritması ve "fencing token" konuları dokümanda anlatılıyor.
/// </summary>
public sealed class RedisLock(IConnectionMultiplexer redis)
{
    private const string ReleaseScript = """
        if redis.call('GET', KEYS[1]) == ARGV[1] then
            return redis.call('DEL', KEYS[1])
        else
            return 0
        end
        """;

    public static RedisKey AccountLockKey(string accountId) => $"bank:kilit:hesap:{accountId}";

    /// <summary>
    /// Kilidi almaya çalışır; alamazsa kısa aralıklarla tekrar dener.
    /// Başarılıysa token döner, süre dolarsa null döner.
    /// </summary>
    public async Task<(string? Token, double WaitedMs)> AcquireAsync(
        RedisKey key, TimeSpan lockTtl, TimeSpan maxWait, OperationTrace trace, string who)
    {
        var db = redis.GetDatabase();
        var token = Guid.NewGuid().ToString("N");
        var stopwatch = Stopwatch.StartNew();
        var attempt = 0;

        while (true)
        {
            attempt++;
            var acquired = await db.StringSetAsync(key, token, lockTtl, When.NotExists);

            // İzi okunur tutmak için yalnızca ilk denemeyi ve başarılı denemeyi yazıyoruz.
            if (acquired || attempt == 1)
            {
                trace.Info($"{who}: SET {key} {token[..6]}… NX PX {lockTtl.TotalMilliseconds} → " +
                           (acquired ? $"OK (kilit alındı, {attempt}. deneme)" : "(nil) → kilit başkasında, bekleniyor"));
            }

            if (acquired)
            {
                return (token, stopwatch.Elapsed.TotalMilliseconds);
            }

            if (stopwatch.Elapsed >= maxWait)
            {
                trace.Info($"{who}: {maxWait.TotalSeconds} sn içinde kilit alınamadı, vazgeçildi");
                return (null, stopwatch.Elapsed.TotalMilliseconds);
            }

            // Hepsi aynı anda tekrar denemesin diye küçük rastgele bekleme (jitter).
            await Task.Delay(Random.Shared.Next(10, 30));
        }
    }

    public async Task ReleaseAsync(RedisKey key, string token, OperationTrace trace, string who)
    {
        var result = await redis.GetDatabase().ScriptEvaluateAsync(ReleaseScript, [key], [token]);
        trace.Info($"{who}: EVAL <kilidi-bırak.lua> 1 {key} {token[..6]}… → (integer) {result}");
    }
}
