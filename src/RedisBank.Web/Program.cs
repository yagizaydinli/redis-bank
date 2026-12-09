using RedisBank.Web.Infrastructure;
using RedisBank.Web.Scenarios.Caching;
using RedisBank.Web.Scenarios.DistributedLock;
using RedisBank.Web.Scenarios.Idempotency;
using RedisBank.Web.Scenarios.RateLimiting;
using StackExchange.Redis;

var builder = WebApplication.CreateBuilder(args);

// ---------------------------------------------------------------------------
// Redis bağlantısı
// ---------------------------------------------------------------------------
// ConnectionMultiplexer uygulama boyunca TEK örnek (singleton) olarak kullanılmalıdır.
// İçinde tek bir TCP bağlantısı üzerinden binlerce eşzamanlı komutu "çoklayarak" (multiplex)
// gönderir. Her istekte yeni bağlantı açmak en yaygın ve en pahalı hatadır.
//
// abortConnect=false: Redis kapalıyken uygulama yine de ayağa kalksın ve bağlantıyı
// arka planda denemeye devam etsin. (Arayüz üst barda "Redis bağlı değil" gösterir.)
//
// allowAdmin=true: INFO gibi "yönetici" komutlarına izin verir (üst bardaki sürüm bilgisi için).
// Kütüphane FLUSHALL gibi tehlikeli komutları kazara çalıştırmamak için bunları varsayılan olarak
// kapatır. Üretim uygulamasında gerekmedikçe açılmamalıdır.
var redisConnectionString = builder.Configuration.GetConnectionString("Redis") ?? "localhost:6379";
builder.Services.AddSingleton<IConnectionMultiplexer>(_ =>
    ConnectionMultiplexer.Connect($"{redisConnectionString},abortConnect=false,allowAdmin=true"));

// ---------------------------------------------------------------------------
// Uygulama servisleri
// ---------------------------------------------------------------------------
builder.Services.AddSingleton<BankDatabase>();

// Senaryo 1 — Önbellek
builder.Services.AddSingleton<AccountSummaryService>();
// Senaryo 2 — Idempotency
builder.Services.AddSingleton<TransferService>();
builder.Services.AddSingleton<IdempotencyStore>();
// Senaryo 3 — Dağıtık kilit
builder.Services.AddSingleton<RedisLock>();
builder.Services.AddSingleton<WithdrawalService>();
// Senaryo 4 — OTP ve hız sınırı
builder.Services.AddSingleton<InMemoryOtpStore>();
builder.Services.AddSingleton<OtpService>();

var app = builder.Build();

// İlk çalıştırmada tabloları oluştur ve örnek veriyi üret.
await app.Services.GetRequiredService<BankDatabase>().InitializeAsync();

// Redis'e ulaşılamazsa anlaşılır bir hata mesajı dön (arayüz bunu kırmızı kutuda gösterir).
app.Use(async (context, next) =>
{
    try
    {
        await next(context);
    }
    catch (Exception ex) when (ex is RedisConnectionException or RedisTimeoutException)
    {
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        await context.Response.WriteAsJsonAsync(new
        {
            error = "Redis'e bağlanılamadı. 'docker compose up -d redis' ile Redis'i başlattığınızdan emin olun.",
            detail = ex.Message,
        });
    }
    catch (InsufficientFundsException ex)
    {
        context.Response.StatusCode = StatusCodes.Status422UnprocessableEntity;
        await context.Response.WriteAsJsonAsync(new { error = "Yetersiz bakiye", balanceKurus = ex.BalanceKurus });
    }
});

// wwwroot/index.html → görsel karşılaştırma panosu
app.UseDefaultFiles();
app.UseStaticFiles();

app.MapDemoEndpoints();
app.MapCachingEndpoints();
app.MapIdempotencyEndpoints();
app.MapLockEndpoints();
app.MapOtpEndpoints();

app.Run();
