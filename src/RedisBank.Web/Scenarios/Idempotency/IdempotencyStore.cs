using System.Text.Json;
using RedisBank.Web.Infrastructure;
using StackExchange.Redis;

namespace RedisBank.Web.Scenarios.Idempotency;

/// <summary>IdempotencyStore'un bir istek için verdiği karar.</summary>
public abstract record IdempotencyDecision
{
    /// <summary>Bu anahtarı ilk kez görüyoruz; işlemi yapma hakkı bu isteğe ait.</summary>
    public sealed record Proceed : IdempotencyDecision;

    /// <summary>Aynı anahtarlı ilk istek hâlâ işleniyor; bu tekrar isteği beklemeli.</summary>
    public sealed record InProgress : IdempotencyDecision;

    /// <summary>İşlem daha önce tamamlanmış; aynı dekont tekrar döndürülür, para tekrar çekilmez.</summary>
    public sealed record Completed(TransferReceipt Receipt) : IdempotencyDecision;
}

/// <summary>
/// SENARYO 2 — IDEMPOTENCY (TEKRAR EDİLEBİLİR İSTEK)
///
/// Problem: Müşteri "Gönder"e bastı, ağ yavaş, uygulama cevap alamadı ve isteği otomatik
/// tekrar gönderdi (ya da müşteri butona iki kez bastı). Sunucu her isteği yeni bir havale
/// sanarsa, müşterinin hesabından aynı para birden fazla kez çıkar.
///
/// Çözüm: İstemci her "niyet" için bir kimlik üretir (Idempotency-Key başlığı, genellikle GUID).
/// Aynı ödemenin tüm tekrarları AYNI anahtarla gelir. Sunucu anahtarı Redis'e atomik olarak yazar:
///
///     SET bank:idem:{anahtar} PROCESSING NX EX 86400
///
///   NX    = "yalnızca anahtar yoksa yaz". Redis tek iş parçacıklı komut işlediği için
///           aynı anda gelen 5 istekten SADECE BİRİ "OK" alır, diğerleri "(nil)" alır.
///   EX    = anahtar 24 saat sonra kendiliğinden silinsin (sonsuza kadar yer kaplamasın).
///
/// Kazanan istek havaleyi yapar ve sonucu (dekontu) aynı anahtara yazar.
/// Kaybedenler anahtarı okur: "PROCESSING" ise 409 döner, dekont varsa aynı dekontu döner.
///
/// Neden Redis? Uygulama birden fazla sunucuda (pod) çalışır. Bellekteki bir Dictionary
/// yalnızca kendi sunucusunu görür; Redis ise tüm sunucuların ortak hafızasıdır.
/// </summary>
public sealed class IdempotencyStore(IConnectionMultiplexer redis)
{
    public static readonly TimeSpan KeyTtl = TimeSpan.FromHours(24);
    private const string ProcessingMarker = "PROCESSING";
    private static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;

    private static RedisKey Key(string idempotencyKey) => $"bank:idem:{idempotencyKey}";

    public async Task<IdempotencyDecision> TryBeginAsync(string idempotencyKey, OperationTrace trace)
    {
        var db = redis.GetDatabase();
        var key = Key(idempotencyKey);

        // Atomik "yer ayırma": yalnızca bir istek başarılı olur.
        var acquired = await trace.RedisAsync(
            $"SET {key} {ProcessingMarker} NX EX {KeyTtl.TotalSeconds}",
            () => db.StringSetAsync(key, ProcessingMarker, KeyTtl, When.NotExists),
            ok => ok ? "OK → ilk istek bu, işlem yapılacak" : "(nil) → bu anahtar daha önce görülmüş");

        if (acquired)
        {
            return new IdempotencyDecision.Proceed();
        }

        var existing = await trace.RedisAsync(
            $"GET {key}",
            () => db.StringGetAsync(key),
            value => value == ProcessingMarker ? "\"PROCESSING\" → ilk istek hâlâ sürüyor" : "dekont JSON → işlem zaten tamamlanmış");

        if (existing.IsNull || existing == ProcessingMarker)
        {
            return new IdempotencyDecision.InProgress();
        }

        return new IdempotencyDecision.Completed(JsonSerializer.Deserialize<TransferReceipt>((string)existing!, Json)!);
    }

    /// <summary>
    /// İşlem bitti: "PROCESSING" işaretinin yerine dekontu yaz.
    /// XX = "yalnızca anahtar varsa yaz". EX'i tekrar veriyoruz; çünkü SET komutu süre
    /// belirtilmezse anahtarın mevcut TTL'ini SİLER ve anahtar sonsuza kadar kalır.
    /// (Redis 6.0+ bunun için KEEPTTL seçeneğini de sunar; bazı Redis uyumlu sunucular
    /// XX ile birlikte desteklemediği için burada açık EX kullanıyoruz.)
    /// </summary>
    public Task CompleteAsync(string idempotencyKey, TransferReceipt receipt, OperationTrace trace)
    {
        var key = Key(idempotencyKey);
        var json = JsonSerializer.Serialize(receipt, Json);
        return trace.RedisAsync(
            $"SET {key} <dekont JSON> XX EX {KeyTtl.TotalSeconds}",
            () => redis.GetDatabase().StringSetAsync(key, json, KeyTtl, When.Exists),
            ok => ok ? "OK" : "(nil)");
    }

    /// <summary>
    /// İşlem HATA ile bittiyse (ör. yetersiz bakiye, veritabanı hatası) anahtarı sil.
    /// Böylece müşteri sorunu giderip aynı anahtarla tekrar deneyebilir.
    /// </summary>
    public Task AbandonAsync(string idempotencyKey, OperationTrace trace)
    {
        var key = Key(idempotencyKey);
        return trace.RedisAsync($"DEL {key}", () => redis.GetDatabase().KeyDeleteAsync(key),
            deleted => deleted ? "(integer) 1" : "(integer) 0");
    }
}
