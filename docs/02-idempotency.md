# 02 · Çift ödeme: Idempotency key

**Kod:** [`Scenarios/Idempotency/IdempotencyStore.cs`](../src/RedisBank.Web/Scenarios/Idempotency/IdempotencyStore.cs)

## Problem

Ayşe 250 TL'lik elektrik faturasını ödemek için "Öde"ye basıyor. İstek sunucuya ulaşıyor ve havale
başlıyor, ama cevap mobil ağda kayboluyor. Uygulama zaman aşımına düşüyor ve isteği otomatik olarak
**tekrar gönderiyor.** Sunucu açısından bu yeni bir havale isteğidir.

Sonuç: Ayşe'nin hesabından 250 TL yerine 1.250 TL çıkar. Panoda Redis'siz tarafta bunu görürsünüz.

Bu sorun gerçek hayatta en sık şu durumlarda görülür:

- Mobil ağ kopması ve otomatik yeniden deneme (retry)
- Kullanıcının butona iki kez basması
- Mesaj kuyruğunun aynı mesajı iki kez teslim etmesi (at-least-once delivery)

## "Idempotent" ne demek?

Bir işlem **kaç kez tekrarlanırsa tekrarlansın sonucu bir kez yapılmış gibi** oluyorsa o işlem idempotenttir.
`GET` ve `PUT` doğası gereği idempotenttir. Para gönderen bir `POST` ise değildir; onu idempotent
**yapmamız** gerekir.

## Çözüm

1. İstemci her ödeme **niyeti** için bir kimlik üretir (GUID) ve `Idempotency-Key` başlığında gönderir.
   Aynı ödemenin tüm tekrarları **aynı** anahtarı taşır.
2. Sunucu anahtarı atomik olarak Redis'e yazar:

```
SET bank:idem:{anahtar} PROCESSING NX EX 86400
```

| Parça | Anlamı |
|---|---|
| `NX` | Yalnızca anahtar **yoksa** yaz. Aynı anda gelen 5 istekten yalnızca biri `OK` alır. |
| `EX 86400` | 24 saat sonra otomatik sil. Anahtarlar sonsuza kadar yer kaplamasın. |
| `PROCESSING` | "İşlem şu an sürüyor" işareti |

3. Sonuca göre:

```mermaid
flowchart TD
    A[SET ... NX] -->|OK| B[Havaleyi yap]
    B --> C["SET ... dekont XX EX 86400"]
    C --> D[200 · dekont]
    A -->|nil| E[GET anahtar]
    E -->|PROCESSING| F[409 · ilk istek sürüyor]
    E -->|dekont JSON| G[200 · AYNI dekont, para çekilmez]
```

4. Havale **hata** ile biterse (yetersiz bakiye, veritabanı hatası) anahtar silinir (`DEL`). Böylece
   müşteri sorunu giderip aynı anahtarla tekrar deneyebilir.

## Neden sunucu belleğindeki bir Dictionary yetmez?

Canlı ortamda uygulamanın birden fazla kopyası (pod) çalışır ve istekler aralarında dağıtılır. İlk istek
A sunucusuna, tekrarı B sunucusuna düşebilir. A'nın belleğindeki sözlüğü B göremez. Redis tüm kopyaların
**ortak hafızasıdır.**

## İnce noktalar

- **Aynı anahtar, farklı içerik:** Kötü niyetli ya da hatalı bir istemci aynı anahtarla farklı tutar
  gönderebilir. Üretimde isteğin gövdesinin özeti (hash) de anahtarla birlikte saklanır ve uyuşmazsa
  `422` döndürülür.
- **İşlem sürerken sunucu çökerse:** Anahtar `PROCESSING` durumunda kalır. Gerçek sistemlerde
  `PROCESSING` işaretine kısa bir TTL verilir (ör. 30 sn) ya da işlemin veritabanındaki durumu sorgulanır.
- **Redis'teki kayıt tek güvence değildir:** Veritabanında da `idempotency_key` sütununa `UNIQUE`
  kısıt konur. Redis hızlı ön kontrol yapar, veritabanı son savunma hattıdır.
- **`SET` komutu TTL'i siler:** Dekontu yazarken `EX` tekrar verilmezse anahtar süresiz kalır. Redis 6.0+
  bunun için `KEEPTTL` seçeneği de sunar.

## redis-cli alıştırmaları

```
SET bank:idem:test-1 PROCESSING NX EX 60   → OK
SET bank:idem:test-1 PROCESSING NX EX 60   → (nil)    ← ikinci deneme reddedildi
GET bank:idem:test-1                       → "PROCESSING"
SET bank:idem:test-1 '{"dekont":"DK-1"}' XX EX 60  → OK
TTL bank:idem:test-1
SET bank:idem:yok-1 deger XX               → (nil)    ← XX: yalnızca varsa yaz
```

## Kendinizi sınayın

1. İstemci her tekrarda **yeni** bir GUID üretseydi ne olurdu?
2. 24 saatlik TTL'i 10 saniyeye düşürürsek hangi senaryoda çift ödeme geri gelir?
3. Neden önce `SET NX` yapıp sonra `GET` yapıyoruz da önce `GET` yapıp sonra `SET` yapmıyoruz?
