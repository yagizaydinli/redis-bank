using System.Diagnostics;
using StackExchange.Redis;

namespace RedisBank.Web.Infrastructure;

/// <summary>
/// Tek bir satırlık iz kaydı.
/// Kind: "redis" (Redis'e giden komut), "sql" (veritabanı sorgusu) veya "info" (açıklama notu).
/// </summary>
public sealed record TraceEntry(string Kind, string Text, string? Result, double? ElapsedMs);

/// <summary>
/// Bir HTTP isteği boyunca yapılan işlemleri sırasıyla kaydeder.
///
/// Arayüzdeki "Arka planda ne oldu?" konsolu bu sınıfın ürettiği listeyi gösterir.
/// Amaç öğretmek: Redis'li ve Redis'siz akışta hangi komutların/sorguların
/// çalıştığını ve her birinin ne kadar sürdüğünü yan yana görebilmek.
///
/// Not: Buradaki komut metinleri (ör. "SET bank:otp:... EX 180 NX") StackExchange.Redis'in
/// arka planda Redis'e gönderdiği komutun okunabilir karşılığıdır. Kütüphane komutu
/// kendisi üretir; biz yalnızca kullanıcıya göstermek için metin olarak yazıyoruz.
/// </summary>
public sealed class OperationTrace
{
    private readonly List<TraceEntry> _entries = [];

    // Aynı istek içinde paralel görevler (ör. 10 eşzamanlı para çekme) aynı izi paylaşabilir,
    // bu yüzden listeye erişimi kilitliyoruz. (System.Threading.Lock .NET 9 ile geldi.)
    private readonly Lock _gate = new();
    private int _dropped;

    /// <summary>Yük testlerinde binlerce satır üretmemek için izleme kapatılabilir.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Konsolun şişmemesi için tutulacak en fazla satır sayısı.</summary>
    public int Limit { get; set; } = 80;

    /// <summary>Redis komutunu çalıştırır, süresini ölçer ve kaydeder.</summary>
    public Task<T> RedisAsync<T>(string command, Func<Task<T>> action, Func<T, string>? describe = null)
        => RunAsync("redis", command, action, describe);

    /// <summary>SQL sorgusunu çalıştırır, süresini ölçer ve kaydeder.</summary>
    public Task<T> SqlAsync<T>(string sql, Func<Task<T>> action, Func<T, string>? describe = null)
        => RunAsync("sql", sql, action, describe);

    /// <summary>Komut olmayan açıklama satırı ekler (ör. "Kilit alınamadı, 20 ms bekleniyor").</summary>
    public void Info(string text) => Add(new TraceEntry("info", text, null, null));

    public object Snapshot()
    {
        lock (_gate)
        {
            return new { entries = _entries.ToArray(), dropped = _dropped };
        }
    }

    private async Task<T> RunAsync<T>(string kind, string text, Func<Task<T>> action, Func<T, string>? describe)
    {
        if (!Enabled)
        {
            return await action();
        }

        var stopwatch = Stopwatch.StartNew();
        var result = await action();
        stopwatch.Stop();

        var resultText = describe is not null ? describe(result) : DescribeDefault(result);
        Add(new TraceEntry(kind, text, resultText, Math.Round(stopwatch.Elapsed.TotalMilliseconds, 2)));
        return result;
    }

    private void Add(TraceEntry entry)
    {
        if (!Enabled)
        {
            return;
        }

        lock (_gate)
        {
            if (_entries.Count >= Limit)
            {
                _dropped++;
                return;
            }

            _entries.Add(entry);
        }
    }

    /// <summary>
    /// Sonucu redis-cli'nin gösterdiği biçime benzeterek yazar:
    /// boş değer "(nil)", sayı "(integer) 5", metin "\"...\"".
    /// </summary>
    private static string DescribeDefault(object? result) => result switch
    {
        null => "(nil)",
        RedisValue { IsNull: true } => "(nil)",
        RedisValue value => $"\"{Shorten(value.ToString())}\"",
        long number => $"(integer) {number}",
        int number => $"(integer) {number}",
        _ => Shorten(result.ToString() ?? string.Empty),
    };

    private static string Shorten(string text) => text.Length <= 60 ? text : text[..57] + "...";
}
