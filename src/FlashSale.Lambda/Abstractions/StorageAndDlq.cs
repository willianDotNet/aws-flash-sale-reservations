using System.Collections.Concurrent;
using System.Text.Json;
using FlashSale.Domain;

namespace FlashSale.Lambda.Abstractions;

public interface IReceiptStore
{
    Task<string> SaveReceiptAsync(ReservationReceipt receipt, CancellationToken ct = default);
    Task<ReservationReceipt?> GetReceiptAsync(string key, CancellationToken ct = default);
}

public interface IDeadLetterQueueSink
{
    Task PublishAsync(DeadLetterMessage message, CancellationToken ct = default);
    IReadOnlyList<DeadLetterMessage> GetMessages();
}

public sealed record ReservationReceipt(
    Guid ReservationId,
    Guid CampaignId,
    string Sku,
    string CustomerId,
    int Quantity,
    string Status,
    DateTimeOffset ConfirmedAtUtc,
    DateTimeOffset ExpiresAtUtc);

public sealed class InMemoryReceiptStore : IReceiptStore
{
    private readonly ConcurrentDictionary<string, ReservationReceipt> _receipts = new();

    public Task<string> SaveReceiptAsync(ReservationReceipt receipt, CancellationToken ct = default)
    {
        var key = $"receipts/{receipt.CampaignId}/{receipt.ReservationId}.json";
        _receipts[key] = receipt;
        return Task.FromResult(key);
    }

    public Task<ReservationReceipt?> GetReceiptAsync(string key, CancellationToken ct = default)
    {
        _receipts.TryGetValue(key, out var receipt);
        return Task.FromResult(receipt);
    }
}

public sealed class S3HttpReceiptStore : IReceiptStore
{
    private readonly HttpClient _httpClient;
    private readonly string _bucketName;
    private readonly InMemoryReceiptStore _fallback = new();

    public S3HttpReceiptStore(HttpClient httpClient, string bucketName)
    {
        _httpClient = httpClient;
        _bucketName = bucketName;
    }

    public async Task<string> SaveReceiptAsync(ReservationReceipt receipt, CancellationToken ct = default)
    {
        var key = $"receipts/{receipt.CampaignId}/{receipt.ReservationId}.json";
        var json = JsonSerializer.Serialize(receipt);
        try
        {
            using var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
            var response = await _httpClient.PutAsync($"/{_bucketName}/{key}", content, ct);
            if (!response.IsSuccessStatusCode)
            {
                return await _fallback.SaveReceiptAsync(receipt, ct);
            }
            return $"s3://{_bucketName}/{key}";
        }
        catch
        {
            return await _fallback.SaveReceiptAsync(receipt, ct);
        }
    }

    public async Task<ReservationReceipt?> GetReceiptAsync(string key, CancellationToken ct = default)
    {
        var normalizedKey = key.StartsWith($"s3://{_bucketName}/", StringComparison.Ordinal)
            ? key.Substring($"s3://{_bucketName}/".Length)
            : key;
        try
        {
            var response = await _httpClient.GetAsync($"/{_bucketName}/{normalizedKey}", ct);
            if (response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(ct);
                return JsonSerializer.Deserialize<ReservationReceipt>(body);
            }
        }
        catch
        {
            // Fallback to local memory store when S3 endpoint is unavailable
        }

        return await _fallback.GetReceiptAsync(normalizedKey, ct);
    }
}

public sealed class InMemoryDeadLetterQueueSink : IDeadLetterQueueSink
{
    private readonly ConcurrentQueue<DeadLetterMessage> _messages = new();

    public Task PublishAsync(DeadLetterMessage message, CancellationToken ct = default)
    {
        _messages.Enqueue(message);
        return Task.CompletedTask;
    }

    public IReadOnlyList<DeadLetterMessage> GetMessages() => _messages.ToArray();
}
