# 03 · Eşzamanlı çekim: Dağıtık kilit

**Kod:** [`Scenarios/DistributedLock/RedisLock.cs`](../src/RedisBank.Web/Scenarios/DistributedLock/RedisLock.cs),
[`WithdrawalService.cs`](../src/RedisBank.Web/Scenarios/DistributedLock/WithdrawalService.cs)

## Problem

Mehmet'in hesabında 1.000 TL var. Kopyalanmış kartla 10 farklı POS cihazından aynı saniye içinde
300'er TL çekim isteği geliyor. Her istek şu adımları izliyor:

```
1. Bakiyeyi oku                  → 1.000 TL
2. Fraud / limit kontrolü (50 ms)
3. Yeterliyse: yeni bakiye = okunan - 300 → yaz
```

Kilit olmadan 10 isteğin hepsi 1. adımda aynı anda "1.000 TL" görür. Hepsi onaylanır ve hepsi
"700 TL" yazar. Sonuç:

| | |
|---|---|
| Ödenen nakit | 3.000 TL |
| Hesaptan düşen | 300 TL |
| **Banka zararı** | **2.700 TL** |

Buna **kayıp güncelleme (lost update)** denir. Yarış durumunun (race condition) klasik örneğidir.

## Çözüm: aynı hesap için aynı anda tek işlem

### Kilidi almak

```
SET bank:kilit:hesap:DEMO-CUZDAN {rastgele-token} NX PX 5000
```

| Parça | Neden gerekli? |
|---|---|
| `NX` | Kilit boşsa al. Başkasındaysa `(nil)` döner. |
| `PX 5000` | Kilidi tutan sunucu çökerse hesap 5 sn sonra kendiliğinden açılır. **TTL'siz kilit yazılmaz.** |
| `token` | Kilidi **kimin** tuttuğunu bilmek için. Bırakırken kontrol edilir. |

Kilidi alamayan istek 10-30 ms rastgele bekleyip tekrar dener. Rastgele beklemeye **jitter** denir:
hepsi aynı anda tekrar denemesin diye kullanılır.

### Kilidi bırakmak (Lua betiği)

```lua
if redis.call('GET', KEYS[1]) == ARGV[1] then
    return redis.call('DEL', KEYS[1])
else
    return 0
end
```

**Neden doğrudan `DEL` kullanmıyoruz?**

```
t=0   A kilidi alır (5 sn)
t=5   A hâlâ çalışıyor, kilidin süresi doldu
t=5.1 B kilidi alır
t=6   A işini bitirir ve DEL yapar  ← B'nin kilidini sildi!
t=6.1 C kilidi alır, B ile aynı anda çalışır  ← koruma bozuldu
```

Token kontrolü bunu önler. `GET` ve `DEL` ayrı komutlar olarak gönderilseydi aralarına başka bir komut
girebilirdi. **Lua betiği Redis'te tek parça (atomik) çalışır.**

## Dürüst not: bu problemi veritabanı da çözer

Tek bir veritabanı söz konusuysa şu sorgu da doğru sonucu verir:

```sql
UPDATE accounts SET balance_kurus = balance_kurus - 30000
WHERE id = 'DEMO-CUZDAN' AND balance_kurus >= 30000;
-- etkilenen satır 0 ise → yetersiz bakiye
```

ya da `SELECT ... FOR UPDATE` ile satır kilidi kullanılır. **Mümkünse önce bunu tercih edin.**

Dağıtık kilit şu durumlarda gerçekten gerekir:

- Korunan iş **birden fazla sistemi** kapsıyorsa: kart otorizasyon sistemi, harici fraud servisi, core banking
- Veritabanına ulaşmadan **önce** koordinasyon gerekiyorsa: aynı müşteri için aynı anda iki kredi başvurusu açılmasın
- Tek seferlik işler: günsonu faiz tahakkuk işi 5 sunucudan yalnızca birinde çalışsın

## Bilmeniz gereken sınırlar

- **Tek Redis sunucusu:** Bu kilit tek bir Redis sunucusu için doğrudur. Redis çökerse ya da bir replikaya
  geçilirse (failover) kilit kaybolabilir. Birden fazla bağımsız Redis düğümü kullanan **Redlock**
  algoritması bu riski azaltır, ama tartışmalıdır (Martin Kleppmann'ın "How to do distributed locking" yazısı).
- **Fencing token:** Kilidi tutan süreç uzun bir GC duraklamasına girerse, kilit süresi dolup başkasına
  geçtikten sonra yazma yapabilir. Kesin çözüm, her kilitle artan bir sayı (fencing token) vermek ve
  veritabanının eski sayılı yazmaları reddetmesidir.
- **Hazır kütüphane:** StackExchange.Redis'te `LockTakeAsync` / `LockReleaseAsync` metotları aynı deseni
  uygular. Bu projede öğretmek için elle yazıldı.

## redis-cli alıştırmaları

İki ayrı terminalde `redis-cli` açın:

```
# Terminal 1
SET bank:kilit:test A-token NX PX 30000   → OK

# Terminal 2
SET bank:kilit:test B-token NX PX 30000   → (nil)   ← kilit A'da
PTTL bank:kilit:test                      → kalan milisaniye

# Terminal 2: yanlış token ile bırakmayı dene
EVAL "if redis.call('GET',KEYS[1])==ARGV[1] then return redis.call('DEL',KEYS[1]) else return 0 end" 1 bank:kilit:test B-token
→ (integer) 0   ← B, A'nın kilidini silemedi

# Terminal 1
EVAL "if redis.call('GET',KEYS[1])==ARGV[1] then return redis.call('DEL',KEYS[1]) else return 0 end" 1 bank:kilit:test A-token
→ (integer) 1
```

## Kendinizi sınayın

1. `PX 5000` yerine TTL hiç verilmeseydi ve kilidi alan sunucu çökseydi ne olurdu?
2. Kilit süresi (5 sn), korunan işin süresinden kısa olursa ne olur?
3. Panoda Redis'li testte "bekledi" süreleri neden 0'dan 500 ms'ye kadar dağılıyor?
