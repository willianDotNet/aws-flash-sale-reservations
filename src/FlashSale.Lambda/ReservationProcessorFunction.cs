using System.Text.Json;
using FlashSale.Domain;
using FlashSale.Lambda.Abstractions;
using FlashSale.Lambda.Services;
using Microsoft.Extensions.Logging;

namespace FlashSale.Lambda;

public sealed record SqsRecord(
    string MessageId,
    string Body,
    int ApproximateReceiveCount = 1);

public sealed record SqsEventEnvelope(IReadOnlyList<SqsRecord> Records);

public sealed record SqsBatchItemFailure(string ItemIdentifier);

public sealed record SqsBatchResponse(IReadOnlyList<SqsBatchItemFailure> BatchItemFailures);

public interface ILambdaContext
{
    string AwsRequestId { get; }
    string FunctionName { get; }
}

public sealed record LocalLambdaContext(string AwsRequestId, string FunctionName = "ReservationProcessorFunction") : ILambdaContext;

public sealed class ReservationProcessorFunction
{
    private readonly TransactionalReservationService _processor;
    private readonly IDeadLetterQueueSink _dlqSink;
    private readonly ILogger<ReservationProcessorFunction> _logger;

    public ReservationProcessorFunction(
        TransactionalReservationService processor,
        IDeadLetterQueueSink dlqSink,
        ILogger<ReservationProcessorFunction> logger)
    {
        _processor = processor;
        _dlqSink = dlqSink;
        _logger = logger;
    }

    public async Task<SqsBatchResponse> FunctionHandlerAsync(
        SqsEventEnvelope sqsEvent,
        ILambdaContext context,
        CancellationToken ct = default)
    {
        var failures = new List<SqsBatchItemFailure>();

        foreach (var record in sqsEvent.Records)
        {
            try
            {
                var message = JsonSerializer.Deserialize<ReservationQueueMessage>(record.Body);
                if (message is null ||
                    message.CampaignId == Guid.Empty ||
                    message.ReservationId == Guid.Empty ||
                    message.Quantity <= 0 ||
                    string.IsNullOrWhiteSpace(message.CustomerId) ||
                    string.IsNullOrWhiteSpace(message.IdempotencyKey))
                {
                    await RouteToDlqAsync(record, "Invalid reservation payload fields.", ct);
                    failures.Add(new SqsBatchItemFailure(record.MessageId));
                    continue;
                }

                await _processor.ProcessReservationAsync(message, ct: ct);
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex, "Malformed JSON in SQS message {MessageId}; routing to DLQ", record.MessageId);
                await RouteToDlqAsync(record, $"Malformed JSON: {ex.Message}", ct);
                failures.Add(new SqsBatchItemFailure(record.MessageId));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to process SQS message {MessageId} on request {RequestId}", record.MessageId, context.AwsRequestId);
                await RouteToDlqAsync(record, ex.Message, ct);
                failures.Add(new SqsBatchItemFailure(record.MessageId));
            }
        }

        return new SqsBatchResponse(failures);
    }

    private Task RouteToDlqAsync(SqsRecord record, string reason, CancellationToken ct)
    {
        var dlq = new DeadLetterMessage(
            record.MessageId,
            record.Body,
            reason,
            DateTimeOffset.UtcNow,
            record.ApproximateReceiveCount);
        return _dlqSink.PublishAsync(dlq, ct);
    }
}
