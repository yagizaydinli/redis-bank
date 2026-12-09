# 04 · OTP saldırısı: TTL ve hız sınırı (rate limiting)

**Kod:** [`Scenarios/RateLimiting/OtpService.cs`](../src/RedisBank.Web/Scenarios/RateLimiting/OtpService.cs)

## Problem

Girişte müşteriye 4 haneli bir SMS kodu gönderiliyor. 4 hanenin yalnızca 10.000 olasılığı var.
Deneme sınırı yoksa bir bot tüm kodları sırayla dener. Panoda Redis'siz tarafta kodun
**milisaniyeler içinde** bulunduğunu görürsünüz.

> Demo hızlı bitsin diye kod 4 hanelidir. Bankalar genelde 6 hane kullanır, ama 1 milyon olasılık
> da deneme sınırı olmadan dakikalar içinde taranabilir. Güvenliği hane sayısı değil deneme sınırı sağlar.

## Bölüm 1: Kendiliğinden silinen kod (TTL)

```
SET bank:otp:kod:905550000000 4821 EX 180
```

Kod 180 saniye sonra Redis'ten kendiliğinden silinir. Veritabanında `expires_at` sütunu tutup her
sorguda kontrol etmek ve süresi dolanları temizleyen bir iş yazmak gerekmez.

Panodaki telefon ekranında `TTL` komutuyla kalan süre her saniye okunup gösterilir.

## Bölüm 2: Deneme sayacı (INCR + EXPIRE)

Her doğrulama denemesinde:

```
INCR bank:otp:deneme:905550000000            → (integer) 1
EXPIRE bank:otp:deneme:905550000000 900      → yalnızca ilk denemede (15 dk pencere)
```

- Sayaç 5'i geçerse kod **kontrol edilmeden** reddedilir. Doğru kod girilse bile!
- 15 dk sonra sayaç anahtarı kendiliğinden silinir ve kilit açılır.
- `INCR` atomiktir. 1.000 eşzamanlı istek de gelse sayaç tam 1.000 artar.

Panoda Redis'li saldırının sonucunda "Doğru kod denendi ama reddedildi mi? → **Evet**" satırını görürsünüz.
Saldırgan 10.000 kodun hepsini denedi, doğru kodu da denedi, ama içeri giremedi.

## Neden Redis? Sunucu belleğinde sayaç tutsak?

Canlı ortamda 10 sunucu varsa her biri kendi sayacını tutar ve saldırgan **10 kat** fazla deneme hakkı
kazanır. Uygulama yeniden başladığında da sayaçlar sıfırlanır. Redis'teki sayaç tüm sunucular için tektir.

## İnce noktalar

- **INCR ile EXPIRE arasındaki boşluk:** `INCR` çalışır, `EXPIRE` gönderilmeden sunucu çökerse sayaç
  süresiz kalır ve kullanıcı sonsuza kadar kilitlenir. Çözüm iki komutu tek Lua betiğinde birleştirmektir:
  ```lua
  local n = redis.call('INCR', KEYS[1])
  if n == 1 then redis.call('EXPIRE', KEYS[1], ARGV[1]) end
  return n
  ```
- **Sabit pencere (fixed window) ve kayan pencere (sliding window):** Buradaki sayaç sabit penceredir.
  "Son 60 saniyede en fazla 100 istek" gibi daha hassas API sınırları için Sorted Set ile kayan pencere
  kullanılır. Bu, yol haritasındaki fraud bölümünün konusu.
- **Sabit zamanlı karşılaştırma:** Kod `CryptographicOperations.FixedTimeEquals` ile karşılaştırılır.
  Böylece yanıt süresinden kaç hanenin doğru olduğu çıkarılamaz (timing attack).
- **Güvenli rastgele sayı:** OTP `Random` ile değil `RandomNumberGenerator` ile üretilir. `Random`
  tahmin edilebilir.
- **Kod tek kullanımlıktır:** Başarılı doğrulamadan sonra kod `DEL` ile silinir.

## redis-cli alıştırmaları

```
SET bank:otp:kod:test 1234 EX 30
TTL bank:otp:kod:test               → 30'dan geriye sayar
INCR bank:otp:deneme:test           → 1
EXPIRE bank:otp:deneme:test 60
INCR bank:otp:deneme:test           → 2
INCR bank:otp:deneme:test           → 3
TTL bank:otp:deneme:test            → pencerenin kalan süresi
# 30 sn sonra:
GET bank:otp:kod:test               → (nil)   ← kod kendiliğinden silindi
```

## Kendinizi sınayın

1. Saldırgan tek bir telefon yerine 10.000 farklı telefonu birer kez denerse bu sınır işe yarar mı?
   Ne eklemek gerekir? (İpucu: IP / cihaz bazlı ikinci bir sayaç)
2. Kilit penceresi 15 dk yerine 24 saat olsaydı meşru müşteri için ne değişirdi?
3. Neden sayacı kodla birlikte sıfırlamıyoruz da yeni kod gönderildiğinde sayaç eski değerinde kalıyor?
   (Not: Demodaki "Kod gönder" butonu kolaylık olsun diye sayacı sıfırlar. Gerçek sistemde bu yapılmaz.)
