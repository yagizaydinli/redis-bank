# 01 · Hesap özeti: Önbellek (cache-aside)

**Kod:** [`Scenarios/Caching/AccountSummaryService.cs`](../src/RedisBank.Web/Scenarios/Caching/AccountSummaryService.cs)

## Problem

Mobil bankacılığın ana ekranı açılır açılmaz hesap özeti gösterilir: bakiye, son 36 ayın gelir/gider
toplamları, kategori dağılımı ve son hareketler. Bu projede her hesapta 50.000 hareket var ve özet
5 ayrı SQL sorgusuyla hesaplanıyor.

Maaş günü sabahı müşterilerin büyük kısmı uygulamayı aynı saatlerde açar. Her açılış aynı ağır sorguları
yeniden çalıştırırsa veritabanı darboğaz olur ve **para transferi gibi kritik işlemler de yavaşlar**,
çünkü hepsi aynı veritabanını paylaşır.

## Çözüm: cache-aside

```mermaid
sequenceDiagram
    participant U as Uygulama
    participant R as Redis
    participant D as Veritabanı
    U->>R: GET bank:hesap-ozeti:HSP-1001
    alt cache hit
        R-->>U: JSON
    else cache miss
        R-->>U: (nil)
        U->>D: 5 SQL sorgusu
        D-->>U: sonuç
        U->>R: SET bank:hesap-ozeti:HSP-1001 {json} EX 60
    end
```

"Cache-aside" adı şuradan gelir: önbellek veritabanının önünde değil **yanında** durur. Uygulama
önce önbelleğe bakar, bulamazsa veritabanına gider ve sonucu önbelleğe kendisi yazar.

## Önbelleği geçersiz kılmak (invalidation)

Hesaba para girince özet değişir. Önbellekteki eski özetin gösterilmemesi için:

```
1. Veritabanını güncelle (INSERT + UPDATE)
2. DEL bank:hesap-ozeti:HSP-1001
```

**Sıra önemli.** Önce önbelleği silip sonra veritabanını güncellerseniz, bu iki adımın arasında gelen
bir istek eski veriyi okuyup önbelleğe yeniden yazabilir.

Panoda "+100 TL yatır" butonuyla bunu deneyebilirsiniz. Butona bastıktan sonra Redis'li istek yine
veritabanına gider (cache miss).

## TTL neden hâlâ gerekli?

`DEL` her şeyi çözüyorsa neden `EX 60`? Çünkü kodda silmeyi unuttuğunuz bir yol mutlaka olacaktır
(ör. gece çalışan bir faiz tahakkuk işi). TTL bir güvenlik ağıdır: en kötü durumda veri en fazla
60 saniye bayat kalır.

**Bankacılık notu:** Havale ekranındaki "kullanılabilir bakiye" hiçbir zaman önbellekten alınmaz.
Önbellek yalnızca gösterim amaçlı ekranlar (özet, grafik, kampanya listesi) içindir. Para hareketi
kararı her zaman veritabanındaki güncel bakiyeyle verilir.

## Yük testinde neye bakmalı?

- **p50 ile p95 arasındaki fark:** Redis'li testte p50 ~2 ms iken p95 daha yüksektir. Sebebi soğuk
  önbellektir: her hesabın ilk isteği veritabanına gider.
- **Veritabanına giden sorgu sayısı:** Redis'li testte bu sayı hesap sayısından (20) fazla çıkabilir.
  Aynı hesap için ilk yanıt gelmeden aynı anda birkaç istek daha gelirse hepsi "miss" görür ve hepsi
  veritabanına gider. Buna **cache stampede** (önbellek izdihamı) denir. Çözümleri (kısa süreli kilit,
  TTL'e rastgele sapma eklemek, süresi dolmadan önce arka planda yenilemek) ilerideki bir bölümün konusu.

## redis-cli alıştırmaları

Panoda Redis'li butona bastıktan sonra:

```
GET bank:hesap-ozeti:HSP-1001        → JSON (uzun bir metin)
TTL bank:hesap-ozeti:HSP-1001        → kalan saniye
STRLEN bank:hesap-ozeti:HSP-1001     → kaç bayt yer kapladığı
MEMORY USAGE bank:hesap-ozeti:HSP-1001
DEL bank:hesap-ozeti:HSP-1001        → panoda tekrar basın, yine "miss" olacak
```

## Kendinizi sınayın

1. TTL'i 60 sn yerine 1 saat yapsaydık ne kazanır, ne kaybederdik?
2. Özet JSON olarak tek bir String'de saklanıyor. Hangi durumda Hash veri tipi daha iyi olurdu?
3. Redis tamamen çökerse bu senaryoda müşteri ne yaşar? (İpucu: `Program.cs` içindeki `abortConnect=false`)
