# Redis Bank 🏦

> 🇬🇧 English: [README.md](README.md)

**Bankacılık senaryolarıyla Redis öğrenme projesi.** Her senaryoda aynı işlem iki kez çalıştırılır:
bir kez Redis'siz, bir kez Redis'li. Sonuçlar bir web panosunda yan yana gösterilir.

.NET 10 · ASP.NET Core Minimal API · StackExchange.Redis · SQLite · Docker

> 🎯 **Kimler için?** Redis'i hiç kullanmamış ama "Redis gerçek bir sistemde ne işe yarar?"
> sorusuna somut cevap arayan .NET geliştiricileri. Kodun tüm açıklama satırları Türkçedir.

---

## Ne gösteriyor?

| # | Senaryo | Redis'siz ne olur? | Redis'li ne olur? | Redis özelliği |
|---|---|---|---|---|
| 1 | **Hesap özeti** (maaş günü yoğunluğu) | Her istek veritabanında 50.000 hareketi yeniden hesaplar | İlk istekten sonra cevap bellekten gelir | `GET` / `SET EX` / `DEL`: cache-aside |
| 2 | **Çift ödeme** (ağ zaman aşımı, otomatik tekrar) | Fatura **5 kez** ödenir | Fatura **1 kez** ödenir, tekrarlar aynı dekontu alır | `SET NX EX`: idempotency key |
| 3 | **Eşzamanlı çekim** (1.000 TL'lik hesaptan 10 × 300 TL) | 10 çekim onaylanır, banka **2.700 TL zarar** eder | Tam 3 çekim onaylanır | `SET NX PX` + Lua: dağıtık kilit |
| 4 | **OTP saldırısı** (4 haneli kodu kaba kuvvetle deneme) | Kod milisaniyeler içinde bulunur | 5 denemeden sonra 15 dk kilit, doğru kod bile reddedilir | `INCR` / `EXPIRE` / `TTL`: hız sınırı |

Her panelin altında bir **"arka planda ne oldu?" konsolu** var. Burada o istek sırasında Redis'e giden
komutları (`SET bank:idem:... NX EX 86400 → OK`) ve veritabanına giden sorguları süreleriyle birlikte görürsünüz.

### Örnek ölçüm (yük testi, 1.000 istek, 16 eşzamanlı)

| | Redis'siz | Redis'li |
|---|---|---|
| Saniyede istek | 28 | **525** |
| Ortalama yanıt | 364 ms | **30 ms** |
| Medyan (p50) | 345 ms | **1,7 ms** |
| Veritabanına giden sorgu | 1.000 | **50** |

<sub>Windows geliştirme makinesinde Redis uyumlu Garnet sunucusuyla ölçüldü, sonuçlar makineye göre değişir. Veritabanında yapay gecikme yoktur;
süreler 1 milyon satırlık tabloda çalışan gerçek sorguların maliyetidir.</sub>

---

## Hızlı başlangıç

### Seçenek A: Her şey Docker'da (önerilen)

```bash
docker compose up -d --build
```

- Pano: <http://localhost:5080>
- RedisInsight (Redis'in içini görsel incelemek için): <http://localhost:5540>
  → "Add Redis database" → host: `redis`, port: `6379`

İlk açılışta uygulama 1 milyon satırlık örnek veri üretir. Bu yaklaşık 10-20 saniye sürer ve yalnızca bir kez yapılır.

### Seçenek B: Redis Docker'da, uygulama kendi makinenizde

```bash
docker compose up -d redis redisinsight
dotnet run --project src/RedisBank.Web
```

Ardından <http://localhost:5080> adresini açın.

### Docker yoksa (Windows)

Redis'in resmi sürümü Windows'u doğrudan desteklemez. Seçenekler:

1. **WSL2 + Docker Desktop**: en gerçekçi ortam.
2. **Garnet**: Microsoft'un .NET ile yazılmış, Redis protokolüyle uyumlu sunucusu. Bu projenin dört senaryosu Garnet ile de test edildi:
   ```powershell
   dotnet tool install -g garnet-server
   garnet-server --port 6379 --lua
   ```
   `--lua` parametresi 3. senaryodaki Lua betiği için gereklidir.

Bağlantı adresi `src/RedisBank.Web/appsettings.json` içindeki `ConnectionStrings:Redis` alanından değiştirilir.

---

## Proje yapısı

```
redis-bank/
├── docker-compose.yml            Redis + RedisInsight + uygulama
├── Dockerfile
├── docs/                         Senaryo senaryo Türkçe anlatım ve redis-cli alıştırmaları
│   ├── 00-redis-nedir.md
│   ├── 01-onbellek.md
│   ├── 02-idempotency.md
│   ├── 03-dagitik-kilit.md
│   └── 04-otp-hiz-siniri.md
└── src/RedisBank.Web/
    ├── Program.cs                Redis bağlantısı ve servis kayıtları
    ├── Infrastructure/
    │   ├── BankDatabase.cs       SQLite: paranın asıl kaydı + örnek veri üretimi
    │   ├── OperationTrace.cs     Arayüzdeki "arka planda ne oldu?" konsolunun kaynağı
    │   └── DemoEndpoints.cs      Durum, sıfırlama (SCAN ile)
    ├── Scenarios/
    │   ├── Caching/              1 · Cache-aside
    │   ├── Idempotency/          2 · Idempotency key
    │   ├── DistributedLock/      3 · Dağıtık kilit
    │   └── RateLimiting/         4 · OTP + hız sınırı
    └── wwwroot/                  Karşılaştırma panosu (HTML + CSS + JS, framework yok)
```

## Mimari

```mermaid
flowchart LR
    UI[Karşılaştırma panosu<br/>wwwroot] -->|HTTP| API[ASP.NET Core<br/>Minimal API]
    API -->|"?useRedis=false"| DB[(SQLite<br/>ledger)]
    API -->|"?useRedis=true"| R[(Redis)]
    R -.->|cache miss| DB
```

**Temel ilke:** Paranın asıl kaydı (ledger) her zaman işlem destekli bir veritabanındadır. Redis bu
projede hiçbir yerde paranın tek kaydı değildir. Hız (önbellek), koordinasyon (kilit, idempotency) ve
kısa ömürlü durum (OTP, sayaçlar) için kullanılır. Redis'teki her veri kaybolsa bile hiçbir müşterinin
bakiyesi değişmez.

## Nereden başlamalı?

1. [docs/00-redis-nedir.md](docs/00-redis-nedir.md): Redis nedir, neden hızlıdır, ne zaman kullanılmaz?
2. Panoyu açın ve senaryoları sırayla çalıştırın.
3. Her senaryonun dokümanındaki `redis-cli` alıştırmalarını kendiniz yazın:
   ```bash
   docker exec -it redis-bank-redis redis-cli
   ```
4. Kodu okuyun. Her senaryonun servis sınıfı, üst kısmındaki açıklama bloğuyla başlar.

## Yol haritası

Sonraki bölümler için planlanan konular:

- [ ] **Sorted Set** ile kayan pencere fraud kuralı: "son 10 dakikada 5'ten fazla işlem varsa şüpheli"
- [ ] **Streams + Consumer Groups** ile işlem olaylarının fraud, bildirim ve denetim servislerine dağıtılması
- [ ] **Pub/Sub** ile canlı döviz kuru yayını
- [ ] **Geo** ile en yakın ATM
- [ ] **HyperLogLog / Bitmap** ile günlük aktif müşteri sayımı
- [ ] Testcontainers ile entegrasyon testleri

## Lisans

MIT
