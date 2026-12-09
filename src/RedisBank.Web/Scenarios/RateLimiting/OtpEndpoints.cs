using System.Diagnostics;
using RedisBank.Web.Infrastructure;

namespace RedisBank.Web.Scenarios.RateLimiting;

public sealed record OtpVerifyRequest(string Code);

public static class OtpEndpoints
{
    // Demo telefon numarası. Gerçek sistemde oturumdaki müşterinin kayıtlı numarası kullanılır.
    public const string DemoPhone = "905550000000";

    public static void MapOtpEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/otp");

        group.MapPost("/send", async (bool useRedis, OtpService otp) =>
        {
            var trace = new OperationTrace();
            if (useRedis)
            {
                await otp.ResetAsync(DemoPhone);
            }

            var code = await otp.SendAsync(DemoPhone, useRedis, trace);
            return Results.Ok(new { phone = DemoPhone, code, ttlSeconds = OtpService.CodeTtl.TotalSeconds, trace = trace.Snapshot() });
        });

        group.MapPost("/verify", async (OtpVerifyRequest request, bool useRedis, OtpService otp) =>
        {
            var trace = new OperationTrace();
            var result = await otp.VerifyAsync(DemoPhone, request.Code, useRedis, trace);
            return Results.Ok(new { result, trace = trace.Snapshot() });
        });

        group.MapGet("/status", async (OtpService otp) => Results.Ok(await otp.GetStatusAsync(DemoPhone)));

        // KABA KUVVET (BRUTE FORCE) SALDIRISI
        // Bir bot 0000'dan 9999'a kadar tüm kodları sırayla dener.
        group.MapPost("/attack", async (bool useRedis, OtpService otp) =>
        {
            // Saldırının hedefi: yeni gönderilmiş bir kod.
            var setupTrace = new OperationTrace { Enabled = false };
            if (useRedis)
            {
                await otp.ResetAsync(DemoPhone);
            }

            var realCode = await otp.SendAsync(DemoPhone, useRedis, setupTrace);

            var trace = new OperationTrace { Limit = 30 };
            var stopwatch = Stopwatch.StartNew();
            var attempts = 0;
            var rejectedWhileLocked = 0;
            var correctCodeRejected = false;
            string? foundCode = null;

            for (var guess = 0; guess < 10_000; guess++)
            {
                var candidate = guess.ToString("0000");
                attempts++;
                var result = await otp.VerifyAsync(DemoPhone, candidate, useRedis, trace);

                if (result.Success)
                {
                    foundCode = candidate;
                    break;
                }

                if (result.Locked)
                {
                    rejectedWhileLocked++;
                    // Saldırgan doğru koda ulaştığında bile içeri giremediğini göstermek önemli.
                    if (candidate == realCode)
                    {
                        correctCodeRejected = true;
                    }
                }
            }

            stopwatch.Stop();

            return Results.Ok(new
            {
                useRedis,
                realCode,
                found = foundCode is not null,
                foundCode,
                attempts,
                rejectedWhileLocked,
                correctCodeRejected,
                elapsedMs = Math.Round(stopwatch.Elapsed.TotalMilliseconds, 1),
                trace = trace.Snapshot(),
            });
        });
    }
}
