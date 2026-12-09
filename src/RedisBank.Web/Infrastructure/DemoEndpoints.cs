using Dapper;
using StackExchange.Redis;

namespace RedisBank.Web.Infrastructure;

/// <summary>Senaryolardan bağımsız yardımcı uç noktalar: durum, hesap listesi, sıfırlama.</summary>
public static class DemoEndpoints
{
    public static void MapDemoEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/demo");

        // Üst bardaki "Redis bağlı mı?" göstergesi.
        group.MapGet("/status", async (IConnectionMultiplexer redis, BankDatabase database) =>
        {
            await using var connection = await database.OpenAsync();
            var transactionCount = await connection.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM transactions");

            if (!redis.IsConnected)
            {
                return Results.Ok(new { redis = new { connected = false }, transactionCount });
            }

            var server = GetServer(redis);
            var info = (await server.InfoAsync("server")).SelectMany(group => group).ToList();
            string? Info(string name) => info.FirstOrDefault(pair => pair.Key == name).Value;

            return Results.Ok(new
            {
                redis = new
                {
                    connected = true,
                    endpoint = server.EndPoint.ToString(),
                    // Garnet gibi Redis uyumlu sunucular kendi sürüm alanını da ekler.
                    version = Info("redis_version") ?? Info("garnet_version") ?? server.Version.ToString(),
                    keyCount = await server.DatabaseSizeAsync(),
                },
                transactionCount,
            });
        });

        group.MapGet("/accounts", async (BankDatabase database) =>
        {
            await using var connection = await database.OpenAsync();
            var accounts = await connection.QueryAsync(
                "SELECT id AS Id, owner AS Owner FROM accounts WHERE id LIKE 'HSP-%' ORDER BY id");
            return Results.Ok(accounts);
        });

        // Demoyu sıfırla: demo hesaplarını başlangıç bakiyesine döndür ve "bank:*" anahtarlarını sil.
        group.MapPost("/reset", async (IConnectionMultiplexer redis, BankDatabase database) =>
        {
            await database.ResetDemoAccountsAsync();

            // DİKKAT: Üretimde "KEYS bank:*" kullanılmaz! KEYS tüm anahtarları tek seferde tarar ve
            // tarama bitene kadar Redis başka hiçbir komuta cevap veremez. Bunun yerine SCAN,
            // anahtarları küçük parçalar halinde (imleç / cursor ile) gezer.
            // StackExchange.Redis'in KeysAsync metodu arka planda SCAN kullanır.
            var server = GetServer(redis);
            var keys = new List<RedisKey>();
            await foreach (var key in server.KeysAsync(pattern: "bank:*", pageSize: 250))
            {
                keys.Add(key);
            }

            if (keys.Count > 0)
            {
                await redis.GetDatabase().KeyDeleteAsync(keys.ToArray());
            }

            return Results.Ok(new { deletedKeys = keys.Count });
        });
    }

    public static async Task<IReadOnlyList<string>> GetSeedAccountIdsAsync(BankDatabase database)
    {
        await using var connection = await database.OpenAsync();
        return (await connection.QueryAsync<string>("SELECT id FROM accounts WHERE id LIKE 'HSP-%'")).ToList();
    }

    private static IServer GetServer(IConnectionMultiplexer redis) => redis.GetServer(redis.GetEndPoints()[0]);
}
