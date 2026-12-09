using System.Collections.Concurrent;
using System.Security.Cryptography;
using RedisBank.Web.Infrastructure;
using StackExchange.Redis;

namespace RedisBank.Web.Scenarios.RateLimiting;

public sealed record OtpVerifyResult(bool Success, bool Locked, string Message, long Attempts, long RemainingAttempts, long LockSeconds);

/// <summary>
/// SENARYO 4 — OTP (TEK KULLANIMLIK ŞİFRE) VE HIZ SINIRI (RATE LIMITING)
///
/// Bu senaryo Redis'in iki temel özelliğini birlikte gösterir:
///
/// 1) TTL ile kendiliğinden silinen veri — SMS doğrulama kodu:
///        SET bank:otp:kod:{telefon} 4821 EX 180
///    Kod 180 sn sonra Redis'ten kendiliğinden silinir. Süresi dolan kodları temizleyen
///    zamanlanmış bir iş (cron job) yazmaya gerek kalmaz.
///
/// 2) INCR ile sayaç — deneme sınırı:
///        INCR   bank:otp:deneme:{telefon}        → (integer) 1, 2, 3...
///        EXPIRE bank:otp:deneme:{telefon} 900    → ilk denemede 15 dk süre başlat
///    INCR atomiktir: 1.000 istek aynı anda gelse bile sayaç tam 1.000 artar, hiçbiri kaybolmaz.
///    5 hatalı denemeden sonra telefon 15 dk kilitlenir.
///
/// Problem: 4 haneli bir kodun yalnızca 10.000 olasılığı var. Deneme sınırı yoksa bir bot
/// saniyeler içinde tüm kodları dener ve hesabı ele geçirir. (Demo hızlı bitsin diye kod 4
/// hanelidir; bankalar genelde 6 hane kullanır ama sınır olmadan 6 hane de dayanmaz.)
/// </summary>
public sealed class OtpService(IConnectionMultiplexer redis, InMemoryOtpStore memoryStore)
{
    public const int MaxAttempts = 5;
    public static readonly TimeSpan CodeTtl = TimeSpan.FromSeconds(180);
    public static readonly TimeSpan LockWindow = TimeSpan.FromMinutes(15);

    public static RedisKey CodeKey(string phone) => $"bank:otp:kod:{phone}";
    public static RedisKey AttemptsKey(string phone) => $"bank:otp:deneme:{phone}";

    /// <summary>Yeni kod üretip "SMS olarak gönderir" (demo: arayüzde telefon ekranında gösterilir).</summary>
    public async Task<string> SendAsync(string phone, bool useRedis, OperationTrace trace)
    {
        // Güvenli rastgele sayı üreteci. OTP gibi güvenlik kodlarında Random yerine bu kullanılmalı.
        var code = RandomNumberGenerator.GetInt32(0, 10_000).ToString("0000");

        if (!useRedis)
        {
            memoryStore.Save(phone, code, CodeTtl);
            trace.Info($"Kod sunucu belleğine (Dictionary) yazıldı: {code}");
            return code;
        }

        var key = CodeKey(phone);
        await trace.RedisAsync($"SET {key} {code} EX {CodeTtl.TotalSeconds}",
            () => redis.GetDatabase().StringSetAsync(key, code, CodeTtl), ok => ok ? "OK" : "(nil)");
        return code;
    }

    public async Task<OtpVerifyResult> VerifyAsync(string phone, string code, bool useRedis, OperationTrace trace)
    {
        if (!useRedis)
        {
            // Redis'siz sürüm: deneme sayısı hiç tutulmuyor. (Tutulsaydı bile her sunucu kendi
            // sayacını tutacağı için, 10 sunuculu bir sistemde saldırgan 10 kat fazla deneme yapabilirdi.)
            var ok = memoryStore.Verify(phone, code);
            return new OtpVerifyResult(ok, false, ok ? "Kod doğru, giriş başarılı" : "Kod hatalı", 0, long.MaxValue, 0);
        }

        var db = redis.GetDatabase();
        var attemptsKey = AttemptsKey(phone);

        // 1) Deneme sayacını artır. Anahtar yoksa Redis onu 0 kabul edip 1 yapar.
        var attempts = await trace.RedisAsync($"INCR {attemptsKey}", () => db.StringIncrementAsync(attemptsKey));

        // 2) İlk denemede pencereyi başlat. (Not: INCR ile EXPIRE arasında sunucu çökerse sayaç
        //    süresiz kalır. Üretimde bu iki komut tek bir Lua betiğinde birleştirilebilir.
        //    Bkz. docs/04-otp-hiz-siniri.md)
        if (attempts == 1)
        {
            await trace.RedisAsync($"EXPIRE {attemptsKey} {LockWindow.TotalSeconds}",
                () => db.KeyExpireAsync(attemptsKey, LockWindow), ok => ok ? "(integer) 1" : "(integer) 0");
        }

        // 3) Sınır aşıldıysa kodu kontrol etmeden reddet. Kod doğru olsa bile!
        if (attempts > MaxAttempts)
        {
            var ttl = await trace.RedisAsync($"TTL {attemptsKey}", () => db.KeyTimeToLiveAsync(attemptsKey),
                t => $"(integer) {(long)(t?.TotalSeconds ?? -1)}");
            var lockSeconds = (long)(ttl?.TotalSeconds ?? 0);
            return new OtpVerifyResult(false, true,
                $"Çok fazla hatalı deneme. {lockSeconds / 60} dk {lockSeconds % 60} sn sonra tekrar deneyin.",
                attempts, 0, lockSeconds);
        }

        // 4) Kodu oku ve karşılaştır.
        var codeKey = CodeKey(phone);
        var stored = await trace.RedisAsync($"GET {codeKey}", () => db.StringGetAsync(codeKey));

        if (stored.IsNull)
        {
            return new OtpVerifyResult(false, false, "Kodun süresi dolmuş, yeni kod isteyin.", attempts, MaxAttempts - attempts, 0);
        }

        // Sabit zamanlı karşılaştırma: karşılaştırma süresinden kodun kaç hanesinin doğru olduğu
        // tahmin edilemesin (timing attack). OTP'de risk düşük ama doğru alışkanlık.
        var matches = CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.UTF8.GetBytes((string)stored!), System.Text.Encoding.UTF8.GetBytes(code));

        if (!matches)
        {
            return new OtpVerifyResult(false, false, "Kod hatalı", attempts, MaxAttempts - attempts, 0);
        }

        // 5) Başarılı: kod tek kullanımlık olduğu için silinir, sayaç sıfırlanır.
        await trace.RedisAsync($"DEL {codeKey} {attemptsKey}",
            () => db.KeyDeleteAsync([codeKey, attemptsKey]), n => $"(integer) {n}");
        return new OtpVerifyResult(true, false, "Kod doğru, giriş başarılı", attempts, 0, 0);
    }

    /// <summary>Arayüzdeki geri sayım için anahtarların kalan ömrünü okur.</summary>
    public async Task<object> GetStatusAsync(string phone)
    {
        var db = redis.GetDatabase();
        var codeTtl = await db.KeyTimeToLiveAsync(CodeKey(phone));
        var attemptsValue = await db.StringGetAsync(AttemptsKey(phone));
        var attemptsTtl = await db.KeyTimeToLiveAsync(AttemptsKey(phone));
        var attempts = attemptsValue.IsNull ? 0 : (long)attemptsValue;

        return new
        {
            codeTtlSeconds = (long?)codeTtl?.TotalSeconds,
            attempts,
            maxAttempts = MaxAttempts,
            lockSeconds = attempts > MaxAttempts ? (long?)attemptsTtl?.TotalSeconds : null,
        };
    }

    /// <summary>Demo tekrar oynanabilsin diye sayacı sıfırlar. (Gerçek saldırgan bunu yapamaz.)</summary>
    public Task ResetAsync(string phone) =>
        redis.GetDatabase().KeyDeleteAsync([CodeKey(phone), AttemptsKey(phone)]);
}

/// <summary>
/// Redis'siz sürüm için kodları sunucunun kendi belleğinde tutan basit depo.
/// Sorunları: (1) Uygulama yeniden başlarsa tüm kodlar kaybolur. (2) Birden fazla sunucu varsa
/// kodu A sunucusu üretir, doğrulama isteği B sunucusuna düşer ve kod bulunamaz.
/// </summary>
public sealed class InMemoryOtpStore
{
    private readonly ConcurrentDictionary<string, (string Code, DateTime ExpiresAt)> _codes = new();

    public void Save(string phone, string code, TimeSpan ttl) => _codes[phone] = (code, DateTime.UtcNow + ttl);

    public bool Verify(string phone, string code)
    {
        if (!_codes.TryGetValue(phone, out var entry) || entry.ExpiresAt < DateTime.UtcNow)
        {
            return false;
        }

        if (entry.Code != code)
        {
            return false;
        }

        _codes.TryRemove(phone, out _);
        return true;
    }
}
