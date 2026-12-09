# 00 · Redis nedir?

## Tek cümlede

Redis, verileri **RAM'de** tutan, ağ üzerinden erişilen bir **anahtar-değer (key-value)** veri deposudur.
Tek bir okuma/yazma genellikle **1 milisaniyenin altında** tamamlanır.

```
SET musteri:42:ad "Ayşe"      → OK
GET musteri:42:ad             → "Ayşe"
```

## Neden bu kadar hızlı?

1. **Veri RAM'de durur.** Diskten okuma yapılmaz. (Kalıcılık için ayrıca diske de yazabilir, aşağıya bakın.)
2. **Komutlar tek iş parçacığında sırayla işlenir.** Kilit (lock) yönetimi yükü yoktur. Bunun önemli
   bir sonucu var: **her komut atomiktir.** `INCR sayac` komutunu 1.000 istemci aynı anda gönderse
   bile sayaç tam 1.000 artar. Bu projedeki idempotency, kilit ve hız sınırı senaryoları bu özelliğe dayanır.
3. **Basit veri yapıları.** SQL sorgu planlayıcısı, join, index taraması yoktur. Ne istediğinizi anahtarla söylersiniz.

## Veri tipleri (bu projede kullanılanlar kalın)

| Tip | Ne işe yarar? | Bankacılık örneği |
|---|---|---|
| **String** | Metin, sayı, JSON | Hesap özeti önbelleği, OTP kodu, deneme sayacı |
| Hash | Alan-değer grubu (küçük bir nesne) | Müşteri profili: ad, segment, şube |
| List | Sıralı liste / kuyruk | Bekleyen bildirimler |
| Set | Tekrarsız küme | Kara listedeki IBAN'lar |
| Sorted Set | Puana göre sıralı küme | Zaman damgalı işlemler (fraud penceresi) |
| Stream | Kalıcı olay günlüğü, tüketici grupları | İşlem olayları → fraud / bildirim / denetim |
| Geo | Koordinat ve mesafe sorgusu | En yakın ATM |
| HyperLogLog | Yaklaşık tekil sayım, çok az bellekle | Günlük aktif müşteri |

## TTL: Redis'in süper gücü

Her anahtara bir "yaşam süresi" verilebilir. Süre dolunca Redis anahtarı **kendisi siler**:

```
SET bank:otp:kod:905550000000 4821 EX 180    → 180 sn sonra kaybolur
TTL bank:otp:kod:905550000000                → (integer) 173   (kalan saniye)
```

Süresi dolan kayıtları temizleyen bir zamanlanmış iş (cron job) yazmanız gerekmez.

## Redis ne zaman KULLANILMAZ?

- **Paranın asıl kaydı için.** Redis'in işlem (transaction) modeli, ilişkisel veritabanlarındaki
  ACID garantilerini ve geri alma (rollback) özelliğini vermez. Bakiye, hareket ve sözleşme verisi
  PostgreSQL / Oracle / SQL Server gibi bir veritabanında durur.
- **Karmaşık sorgular için.** "Son 3 ayda 10.000 TL üzeri harcaması olan İstanbul'daki müşteriler"
  gibi sorgular SQL'in işidir.
- **RAM'e sığmayacak kadar büyük veri için.** Redis'te tüm veri bellekte durur, bu yüzden bellek maliyeti belirleyicidir.

## Kalıcılık: Redis kapanırsa veri gider mi?

İki mekanizma vardır:

| | RDB (snapshot) | AOF (append-only file) |
|---|---|---|
| Nasıl çalışır? | Belirli aralıklarla tüm veriyi diske döker | Her yazma komutunu bir dosyanın sonuna ekler |
| Kayıp riski | Son snapshot'tan sonraki her şey | En fazla ~1 sn (`appendfsync everysec`) |
| Bu projede | – | `docker-compose.yml` içinde `--appendonly yes` |

Bu projede Redis'teki her veri **yeniden üretilebilir**. Önbellek veritabanından yeniden hesaplanır,
OTP yeniden gönderilir, kilitler zaten kısa ömürlüdür. İyi bir Redis tasarımının ölçütü şudur:
"Redis'i şimdi silsem hangi müşteri zarar görür?" Cevap "hiçbiri" olmalı.

## .NET'ten bağlanmak

```csharp
// Uygulama boyunca TEK örnek! Her istekte yeni bağlantı açmayın.
var redis = ConnectionMultiplexer.Connect("localhost:6379");
var db = redis.GetDatabase();

await db.StringSetAsync("selam", "dünya", TimeSpan.FromSeconds(60));
string? deger = await db.StringGetAsync("selam");
```

Bkz. [`Program.cs`](../src/RedisBank.Web/Program.cs).

## redis-cli ile ilk adımlar

```bash
docker exec -it redis-bank-redis redis-cli
```

```
PING                          → PONG
SET deneme merhaba            → OK
GET deneme                    → "merhaba"
EXPIRE deneme 10              → (integer) 1
TTL deneme                    → (integer) 8
# 10 sn bekleyin
GET deneme                    → (nil)
INCR sayac                    → (integer) 1
INCR sayac                    → (integer) 2
SCAN 0 MATCH bank:* COUNT 100 → Pano'nun oluşturduğu anahtarlar
```

> ⚠️ Canlı sistemlerde `KEYS *` kullanmayın. Tüm anahtarları tek seferde tarar ve bu sürede Redis
> başka hiçbir isteğe cevap veremez. Onun yerine `SCAN` kullanın. Bkz. `DemoEndpoints.cs` içindeki sıfırlama kodu.
