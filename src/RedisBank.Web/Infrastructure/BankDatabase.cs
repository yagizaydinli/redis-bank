using System.Diagnostics;
using Dapper;
using Microsoft.Data.Sqlite;

namespace RedisBank.Web.Infrastructure;

/// <summary>
/// Bankanın "asıl kayıt sistemi" (system of record).
///
/// ÖNEMLİ FİKİR: Bankacılıkta paranın gerçek kaydı (defter / ledger) her zaman kalıcı,
/// işlem (transaction) destekli bir veritabanında tutulur. Redis bu projede ASLA paranın
/// tek kaydı değildir; hız, koordinasyon ve geçici durum için kullanılır.
///
/// Kurulum kolay olsun diye veritabanı olarak SQLite seçildi (tek dosya, sunucu gerekmez).
/// Gerçek bir bankada bunun yerini PostgreSQL / Oracle / SQL Server alır; anlatılan
/// Redis desenleri aynen geçerlidir.
///
/// Para birimi notu: Tutarlar KURUŞ cinsinden tam sayı (long) olarak saklanır.
/// 12,50 TL = 1250 kuruş. Ondalıklı sayılar (double/float) para için kullanılmaz,
/// çünkü 0.1 + 0.2 gibi işlemlerde yuvarlama hatası üretir.
/// </summary>
public sealed class BankDatabase(IConfiguration configuration, IWebHostEnvironment environment, ILogger<BankDatabase> logger)
{
    // Senaryolarda kullanılan küçük demo hesapları. Her senaryo başında bu bakiyelere sıfırlanırlar.
    public const string AyseAccount = "DEMO-AYSE";
    public const string ElectricityAccount = "DEMO-ELEKTRIK";
    public const string WalletAccount = "DEMO-CUZDAN";

    public const long AyseInitialBalance = 10_000_00;   // 10.000,00 TL
    public const long WalletInitialBalance = 1_000_00;  // 1.000,00 TL

    private readonly string _connectionString = BuildConnectionString(configuration, environment);

    /// <summary>Havuzdan (connection pool) bir bağlantı açar. Kullanan kod "await using" ile kapatmalı.</summary>
    public async Task<SqliteConnection> OpenAsync()
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        return connection;
    }

    /// <summary>Tabloları oluşturur, ilk çalıştırmada örnek veriyi üretir.</summary>
    public async Task InitializeAsync()
    {
        await using var connection = await OpenAsync();

        // WAL modu: okuyucular yazıcıyı beklemez. Eşzamanlı okumalarda SQLite'ı daha adil kılar.
        await connection.ExecuteAsync("PRAGMA journal_mode = WAL;");

        await connection.ExecuteAsync("""
            CREATE TABLE IF NOT EXISTS accounts (
                id            TEXT PRIMARY KEY,   -- hesap numarası
                owner         TEXT NOT NULL,      -- hesap sahibi
                balance_kurus INTEGER NOT NULL    -- güncel bakiye (kuruş)
            );

            CREATE TABLE IF NOT EXISTS transactions (
                id           INTEGER PRIMARY KEY AUTOINCREMENT,
                account_id   TEXT NOT NULL REFERENCES accounts(id),
                amount_kurus INTEGER NOT NULL,     -- + gelen para, - giden para
                category     TEXT NOT NULL,
                description  TEXT NOT NULL,
                created_at   TEXT NOT NULL         -- 'yyyy-MM-dd HH:mm:ss'
            );

            CREATE INDEX IF NOT EXISTS ix_transactions_account_date
                ON transactions (account_id, created_at);
            """);

        var accountCount = await connection.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM accounts");
        if (accountCount == 0)
        {
            await SeedAsync(connection);
        }

        await ResetDemoAccountsAsync();
    }

    /// <summary>Senaryo hesaplarını başlangıç bakiyelerine döndürür ve hareketlerini siler.</summary>
    public async Task ResetDemoAccountsAsync()
    {
        await using var connection = await OpenAsync();
        await using var transaction = connection.BeginTransaction();

        await connection.ExecuteAsync("""
            INSERT OR IGNORE INTO accounts (id, owner, balance_kurus) VALUES
                (@Ayse, 'Ayşe Yılmaz', 0),
                (@Electricity, 'Elektrik Dağıtım A.Ş.', 0),
                (@Wallet, 'Mehmet Kaya', 0);

            DELETE FROM transactions WHERE account_id IN (@Ayse, @Electricity, @Wallet);

            UPDATE accounts SET balance_kurus = @AyseBalance  WHERE id = @Ayse;
            UPDATE accounts SET balance_kurus = 0             WHERE id = @Electricity;
            UPDATE accounts SET balance_kurus = @WalletBalance WHERE id = @Wallet;
            """,
            new
            {
                Ayse = AyseAccount,
                Electricity = ElectricityAccount,
                Wallet = WalletAccount,
                AyseBalance = AyseInitialBalance,
                WalletBalance = WalletInitialBalance,
            },
            transaction);

        transaction.Commit();
    }

    /// <summary>
    /// Önbellek senaryosu için gerçekçi büyüklükte veri üretir:
    /// varsayılan olarak 20 ticari hesap × 50.000 hareket = 1.000.000 satır.
    /// Böylece "hesap özeti" sorgusu gerçekten iş yapan bir sorgu olur (yapay gecikme yok).
    /// </summary>
    private async Task SeedAsync(SqliteConnection connection)
    {
        var accountTotal = configuration.GetValue("Sqlite:SeedAccountCount", 20);
        var perAccount = configuration.GetValue("Sqlite:SeedTransactionsPerAccount", 50_000);

        logger.LogInformation("İlk çalıştırma: {Accounts} hesap × {PerAccount} hareket üretiliyor. Bu işlem bir kez yapılır...",
            accountTotal, perAccount);
        var stopwatch = Stopwatch.StartNew();

        // Sabit tohum (seed): herkes aynı veriyle çalışsın, sonuçlar karşılaştırılabilsin.
        var random = new Random(42);
        var end = DateTime.Today.AddDays(1);
        var start = end.AddYears(-3);
        var step = (end - start).TotalSeconds / perAccount;

        await using var transaction = connection.BeginTransaction();

        // Tek bir hazırlanmış (prepared) komutu tekrar tekrar çalıştırmak, her satır için
        // yeni komut oluşturmaktan çok daha hızlıdır.
        var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO transactions (account_id, amount_kurus, category, description, created_at)
            VALUES ($account, $amount, $category, $description, $createdAt)
            """;
        var pAccount = insert.Parameters.Add("$account", SqliteType.Text);
        var pAmount = insert.Parameters.Add("$amount", SqliteType.Integer);
        var pCategory = insert.Parameters.Add("$category", SqliteType.Text);
        var pDescription = insert.Parameters.Add("$description", SqliteType.Text);
        var pCreatedAt = insert.Parameters.Add("$createdAt", SqliteType.Text);
        insert.Prepare();

        for (var i = 0; i < accountTotal; i++)
        {
            var accountId = $"HSP-{1001 + i}";
            var owner = CompanyNames[i % CompanyNames.Length];
            await connection.ExecuteAsync(
                "INSERT INTO accounts (id, owner, balance_kurus) VALUES (@accountId, @owner, 0)",
                new { accountId, owner }, transaction);

            long balance = 0;
            pAccount.Value = accountId;

            for (var n = 0; n < perAccount; n++)
            {
                var (category, description, amount) = RandomMovement(random);
                balance += amount;

                pAmount.Value = amount;
                pCategory.Value = category;
                pDescription.Value = description;
                pCreatedAt.Value = start.AddSeconds(n * step + random.NextDouble() * step)
                    .ToString("yyyy-MM-dd HH:mm:ss");
                insert.ExecuteNonQuery();
            }

            await connection.ExecuteAsync(
                "UPDATE accounts SET balance_kurus = @balance WHERE id = @accountId",
                new { balance, accountId }, transaction);
        }

        transaction.Commit();
        logger.LogInformation("Örnek veri hazır ({Seconds:F1} sn).", stopwatch.Elapsed.TotalSeconds);
    }

    private static (string Category, string Description, long AmountKurus) RandomMovement(Random random)
    {
        var roll = random.Next(100);
        return roll switch
        {
            < 22 => ("Tahsilat", "Müşteriden gelen havale", random.Next(500_00, 25_000_00)),
            < 40 => ("Tedarikçi", "Tedarikçi ödemesi", -random.Next(300_00, 12_000_00)),
            < 55 => ("POS", "Kartlı satış tahsilatı", random.Next(50_00, 2_500_00)),
            < 65 => ("Akaryakıt", "Filo akaryakıt alımı", -random.Next(500_00, 4_000_00)),
            < 74 => ("Fatura", "Elektrik / su / doğalgaz", -random.Next(200_00, 6_000_00)),
            < 82 => ("Maaş", "Personel maaş ödemesi", -random.Next(2_000_00, 9_000_00)),
            < 88 => ("Vergi", "KDV / SGK ödemesi", -random.Next(1_000_00, 8_000_00)),
            < 94 => ("Kira", "İşyeri kira ödemesi", -random.Next(3_000_00, 7_000_00)),
            _ => ("Masraf", "Banka masraf / komisyon", -random.Next(5_00, 150_00)),
        };
    }

    private static readonly string[] CompanyNames =
    [
        "Anadolu Gıda Ltd.", "Ege Tekstil A.Ş.", "Karadeniz Lojistik", "Toros Yapı", "Marmara Elektronik",
        "Kapadokya Turizm", "Fırat Tarım", "Uludağ Otomotiv", "Boğaziçi Yazılım", "Akdeniz Mobilya",
        "Trakya Un Sanayi", "Van Gölü Balıkçılık", "Erciyes Makine", "Munzur Enerji", "Salda Kozmetik",
        "Kaçkar Kargo", "Palandöken Spor", "Sümela İnşaat", "Nemrut Medya", "Zigana Gıda",
    ];

    private static string BuildConnectionString(IConfiguration configuration, IWebHostEnvironment environment)
    {
        var path = configuration["Sqlite:Path"] ?? "App_Data/bank.db";
        if (!Path.IsPathRooted(path))
        {
            path = Path.Combine(environment.ContentRootPath, path);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        return new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Pooling = true,
            // Veritabanı başka bir yazıcı tarafından kilitliyse en fazla 30 sn bekle.
            DefaultTimeout = 30,
        }.ToString();
    }
}
