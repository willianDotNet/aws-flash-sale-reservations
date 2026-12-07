using System.Diagnostics;
using System.Text.Json;
using System.Threading.RateLimiting;
using FlashSale.Api.Services;
using FlashSale.Domain;
using FlashSale.Lambda;
using FlashSale.Lambda.Abstractions;
using FlashSale.Lambda.Data;
using FlashSale.Lambda.Services;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

var builder = WebApplication.CreateBuilder(args);

var postgresConn = builder.Configuration.GetConnectionString("Postgres")
    ?? Environment.GetEnvironmentVariable("POSTGRES_CONNECTION_STRING");

builder.Services.AddDbContext<FlashSaleDbContext>(options =>
{
    if (!string.IsNullOrWhiteSpace(postgresConn))
    {
        options.UseNpgsql(postgresConn);
    }
    else
    {
        options.UseInMemoryDatabase("FlashSaleLocal");
    }
});

builder.Services.AddSingleton(new ExpirationPolicy(TimeSpan.FromMinutes(5)));

var s3Endpoint = Environment.GetEnvironmentVariable("S3_ENDPOINT");
var s3Bucket = Environment.GetEnvironmentVariable("S3_RECEIPTS_BUCKET") ?? "flash-sale-receipts";
if (!string.IsNullOrWhiteSpace(s3Endpoint))
{
    builder.Services.AddSingleton<IReceiptStore>(_ =>
        new S3HttpReceiptStore(new HttpClient { BaseAddress = new Uri(s3Endpoint) }, s3Bucket));
}
else
{
    builder.Services.AddSingleton<IReceiptStore, InMemoryReceiptStore>();
}

builder.Services.AddSingleton<IDeadLetterQueueSink, InMemoryDeadLetterQueueSink>();
builder.Services.AddScoped<TransactionalReservationService>();
builder.Services.AddScoped<ReservationProcessorFunction>();

var channelQueue = new ChannelReservationQueue();
builder.Services.AddSingleton(channelQueue);
var sqsQueueUrl = Environment.GetEnvironmentVariable("SQS_QUEUE_URL");
if (!string.IsNullOrWhiteSpace(sqsQueueUrl))
{
    builder.Services.AddSingleton<IReservationQueue>(_ =>
        new SqsHttpReservationQueue(new HttpClient(), sqsQueueUrl, channelQueue));
}
else
{
    builder.Services.AddSingleton<IReservationQueue>(channelQueue);
}

builder.Services.AddHostedService<LocalQueueWorkerService>();
builder.Services.AddHostedService<ExpirationBackgroundService>();

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddConcurrencyLimiter("reservation-burst", opt =>
    {
        opt.PermitLimit = 32;
        opt.QueueProcessingOrder = QueueProcessingOrder.OldestFirst;
        opt.QueueLimit = 64;
    });
});

builder.Services.AddOpenTelemetry()
    .ConfigureResource(r => r.AddService("FlashSale.Api"))
    .WithTracing(tracing =>
    {
        tracing
            .AddSource("FlashSale.Api")
            .AddSource("FlashSale.Lambda")
            .AddAspNetCoreInstrumentation()
            .AddConsoleExporter();
    })
    .WithMetrics(metrics =>
    {
        metrics
            .AddAspNetCoreInstrumentation()
            .AddConsoleExporter();
    });

builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
        policy.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod());
});

var app = builder.Build();
app.UseCors();
app.UseRateLimiter();

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<FlashSaleDbContext>();
    await SeedDataInitializer.EnsureSeededAsync(db);
}

var apiActivitySource = new ActivitySource("FlashSale.Api");

app.MapGet("/health", () => Results.Ok(new
{
    status = "healthy",
    mode = string.IsNullOrWhiteSpace(postgresConn) ? "local-inmemory" : "postgresql",
    timestamp = DateTimeOffset.UtcNow
}));

app.MapGet("/api/campaigns", async (FlashSaleDbContext db, CancellationToken ct) =>
{
    var campaigns = await db.Campaigns.AsNoTracking().ToListAsync(ct);
    var counters = await db.StockCounters.AsNoTracking().ToDictionaryAsync(c => c.CampaignId, ct);

    var result = campaigns.Select(c =>
    {
        counters.TryGetValue(c.Id, out var stock);
        return new
        {
            c.Id,
            c.Sku,
            c.Title,
            c.Description,
            c.OriginalPriceCents,
            c.FlashPriceCents,
            c.ReservationTtlSeconds,
            c.StartsAtUtc,
            c.EndsAtUtc,
            Status = c.Status.ToString(),
            TotalUnits = stock?.TotalUnits ?? 0,
            AvailableUnits = stock?.AvailableUnits ?? 0,
            ReservedUnits = stock?.ReservedUnits ?? 0
        };
    });

    return Results.Ok(result);
});

app.MapGet("/api/campaigns/{id:guid}", async (Guid id, FlashSaleDbContext db, CancellationToken ct) =>
{
    var campaign = await db.Campaigns.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, ct);
    if (campaign is null) return Results.NotFound();

    var stock = await db.StockCounters.AsNoTracking().FirstOrDefaultAsync(s => s.CampaignId == id, ct);
    return Results.Ok(new
    {
        campaign.Id,
        campaign.Sku,
        campaign.Title,
        campaign.Description,
        campaign.OriginalPriceCents,
        campaign.FlashPriceCents,
        campaign.ReservationTtlSeconds,
        campaign.StartsAtUtc,
        campaign.EndsAtUtc,
        Status = campaign.Status.ToString(),
        TotalUnits = stock?.TotalUnits ?? 0,
        AvailableUnits = stock?.AvailableUnits ?? 0,
        ReservedUnits = stock?.ReservedUnits ?? 0
    });
});

app.MapPost("/api/campaigns/{id:guid}/reset", async (
    Guid id,
    ResetCampaignRequest? request,
    FlashSaleDbContext db,
    CancellationToken ct) =>
{
    var campaign = await db.Campaigns.FirstOrDefaultAsync(c => c.Id == id, ct);
    var stock = await db.StockCounters.FirstOrDefaultAsync(s => s.CampaignId == id, ct);
    if (campaign is null || stock is null) return Results.NotFound();

    var units = request?.TotalUnits is > 0 ? request.TotalUnits.Value : stock.TotalUnits;
    stock.TotalUnits = units;
    stock.AvailableUnits = units;
    stock.ReservedUnits = 0;
    stock.Version++;

    var existingReservations = await db.Reservations.Where(r => r.CampaignId == id).ToListAsync(ct);
    var existingKeys = await db.IdempotencyKeys.Where(k => k.CampaignId == id).ToListAsync(ct);
    db.Reservations.RemoveRange(existingReservations);
    db.IdempotencyKeys.RemoveRange(existingKeys);

    campaign.Status = CampaignStatus.Active;
    campaign.StartsAtUtc = DateTimeOffset.UtcNow.AddMinutes(-1);
    campaign.EndsAtUtc = DateTimeOffset.UtcNow.AddHours(4);
    await db.SaveChangesAsync(ct);

    return Results.Ok(new { campaign.Id, stock.TotalUnits, stock.AvailableUnits });
});

app.MapPost("/api/reservations", async (
    CreateReservationRequest request,
    HttpContext httpContext,
    FlashSaleDbContext db,
    IReservationQueue queue,
    ExpirationPolicy expirationPolicy,
    CancellationToken ct) =>
{
    using var activity = apiActivitySource.StartActivity("EnqueueReservation");

    var idempotencyKey = httpContext.Request.Headers["Idempotency-Key"].FirstOrDefault()
        ?? request.IdempotencyKey;

    if (string.IsNullOrWhiteSpace(idempotencyKey))
    {
        return Results.BadRequest(new { error = "Idempotency-Key header or idempotencyKey field is required." });
    }

    if (request.Quantity <= 0 || string.IsNullOrWhiteSpace(request.CustomerId))
    {
        return Results.BadRequest(new { error = "customerId and positive quantity are required." });
    }

    var campaign = await db.Campaigns.AsNoTracking().FirstOrDefaultAsync(c => c.Id == request.CampaignId, ct);
    if (campaign is null)
    {
        return Results.NotFound(new { error = "Campaign not found." });
    }

    var existingKey = await db.IdempotencyKeys
        .AsNoTracking()
        .FirstOrDefaultAsync(k => k.CampaignId == request.CampaignId && k.Key == idempotencyKey, ct);

    if (existingKey is not null)
    {
        var existingReservation = await db.Reservations
            .AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == existingKey.ReservationId, ct);

        return Results.Ok(new
        {
            idempotentReplay = true,
            reservationId = existingKey.ReservationId,
            status = existingReservation?.Status.ToString() ?? nameof(ReservationStatus.Pending),
            existingReservation?.FailureReason,
            existingReservation?.ReceiptS3Key
        });
    }

    var now = DateTimeOffset.UtcNow;
    var reservationId = Guid.NewGuid();
    var reservation = new Reservation
    {
        Id = reservationId,
        CampaignId = campaign.Id,
        Sku = campaign.Sku,
        CustomerId = request.CustomerId,
        Quantity = request.Quantity,
        IdempotencyKey = idempotencyKey,
        Status = ReservationStatus.Pending,
        CreatedAtUtc = now,
        ExpiresAtUtc = expirationPolicy.ComputeExpiration(campaign, now)
    };

    var keyRecord = new IdempotencyKey
    {
        Key = idempotencyKey,
        CampaignId = campaign.Id,
        CustomerId = request.CustomerId,
        ReservationId = reservationId,
        CreatedAtUtc = now
    };

    db.Reservations.Add(reservation);
    db.IdempotencyKeys.Add(keyRecord);
    await db.SaveChangesAsync(ct);

    var queueMessage = new ReservationQueueMessage(
        reservationId,
        campaign.Id,
        campaign.Sku,
        request.CustomerId,
        request.Quantity,
        idempotencyKey,
        now,
        Activity.Current?.Id);

    await queue.EnqueueAsync(queueMessage, ct);

    return Results.Accepted($"/api/reservations/{reservationId}", new
    {
        idempotentReplay = false,
        reservationId,
        status = reservation.Status.ToString(),
        expiresAtUtc = reservation.ExpiresAtUtc
    });
}).RequireRateLimiting("reservation-burst");

app.MapGet("/api/reservations", async (Guid? campaignId, FlashSaleDbContext db, CancellationToken ct) =>
{
    var query = db.Reservations.AsNoTracking();
    if (campaignId.HasValue)
    {
        query = query.Where(r => r.CampaignId == campaignId.Value);
    }

    var items = await query
        .OrderByDescending(r => r.CreatedAtUtc)
        .Take(50)
        .Select(r => new
        {
            r.Id,
            r.CampaignId,
            r.Sku,
            r.CustomerId,
            r.Quantity,
            r.IdempotencyKey,
            Status = r.Status.ToString(),
            r.FailureReason,
            r.ReceiptS3Key,
            r.CreatedAtUtc,
            r.ExpiresAtUtc,
            r.ProcessedAtUtc
        })
        .ToListAsync(ct);

    return Results.Ok(items);
});

app.MapGet("/api/reservations/{id:guid}", async (Guid id, FlashSaleDbContext db, CancellationToken ct) =>
{
    var r = await db.Reservations.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
    if (r is null) return Results.NotFound();

    return Results.Ok(new
    {
        r.Id,
        r.CampaignId,
        r.Sku,
        r.CustomerId,
        r.Quantity,
        r.IdempotencyKey,
        Status = r.Status.ToString(),
        r.FailureReason,
        r.ReceiptS3Key,
        r.CreatedAtUtc,
        r.ExpiresAtUtc,
        r.ProcessedAtUtc
    });
});

app.MapGet("/api/reservations/{id:guid}/receipt", async (
    Guid id,
    FlashSaleDbContext db,
    IReceiptStore receiptStore,
    CancellationToken ct) =>
{
    var r = await db.Reservations.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
    if (r is null || string.IsNullOrWhiteSpace(r.ReceiptS3Key))
    {
        return Results.NotFound(new { error = "Receipt not available for this reservation." });
    }

    var receipt = await receiptStore.GetReceiptAsync(r.ReceiptS3Key, ct);
    return receipt is null ? Results.NotFound() : Results.Ok(receipt);
});

app.MapGet("/api/dlq", (IDeadLetterQueueSink dlq) => Results.Ok(dlq.GetMessages()));

app.MapPost("/api/dlq/simulate-poison", async (
    ReservationProcessorFunction handler,
    CancellationToken ct) =>
{
    var poisonRecord = new SqsRecord(
        MessageId: $"poison-{Guid.NewGuid():N}",
        Body: "{ invalid-json-payload ",
        ApproximateReceiveCount: 3);

    var response = await handler.FunctionHandlerAsync(
        new SqsEventEnvelope([poisonRecord]),
        new LocalLambdaContext(Guid.NewGuid().ToString("N")),
        ct);

    return Results.Ok(response);
});

app.MapPost("/api/admin/expire-stale", async (
    TransactionalReservationService processor,
    CancellationToken ct) =>
{
    var expiredCount = await processor.ExpireStaleReservationsAsync(ct: ct);
    return Results.Ok(new { expiredCount });
});

app.Run();

public sealed record CreateReservationRequest(
    Guid CampaignId,
    string CustomerId,
    int Quantity,
    string? IdempotencyKey = null);

public sealed record ResetCampaignRequest(int? TotalUnits);

public partial class Program;
