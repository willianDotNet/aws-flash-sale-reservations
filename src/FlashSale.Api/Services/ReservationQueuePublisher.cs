using System.Text.Json;
using System.Threading.Channels;
using FlashSale.Domain;
using FlashSale.Lambda;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FlashSale.Api.Services;

public interface IReservationQueue
{
    ValueTask EnqueueAsync(ReservationQueueMessage message, CancellationToken ct = default);
}

public sealed class ChannelReservationQueue : IReservationQueue
{
    private readonly Channel<ReservationQueueMessage> _channel = Channel.CreateBounded<ReservationQueueMessage>(
        new BoundedChannelOptions(10_000)
        {
            FullMode = BoundedChannelFullMode.Wait
        });

    public ChannelReader<ReservationQueueMessage> Reader => _channel.Reader;

    public ValueTask EnqueueAsync(ReservationQueueMessage message, CancellationToken ct = default)
        => _channel.Writer.WriteAsync(message, ct);
}

public sealed class SqsHttpReservationQueue : IReservationQueue
{
    private readonly HttpClient _httpClient;
    private readonly string _queueUrl;
    private readonly ChannelReservationQueue? _localMirror;

    public SqsHttpReservationQueue(HttpClient httpClient, string queueUrl, ChannelReservationQueue? localMirror = null)
    {
        _httpClient = httpClient;
        _queueUrl = queueUrl;
        _localMirror = localMirror;
    }

    public async ValueTask EnqueueAsync(ReservationQueueMessage message, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(message);
        var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Action"] = "SendMessage",
            ["MessageBody"] = payload
        });

        try
        {
            var response = await _httpClient.PostAsync(_queueUrl, form, ct);
            response.EnsureSuccessStatusCode();
        }
        catch when (_localMirror is not null)
        {
            await _localMirror.EnqueueAsync(message, ct);
        }
    }
}

public sealed class LocalQueueWorkerService : BackgroundService
{
    private readonly ChannelReservationQueue _queue;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<LocalQueueWorkerService> _logger;

    public LocalQueueWorkerService(
        ChannelReservationQueue queue,
        IServiceScopeFactory scopeFactory,
        ILogger<LocalQueueWorkerService> logger)
    {
        _queue = queue;
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var message in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var handler = scope.ServiceProvider.GetRequiredService<ReservationProcessorFunction>();
                var record = new SqsRecord(
                    MessageId: Guid.NewGuid().ToString("N"),
                    Body: JsonSerializer.Serialize(message));
                await handler.FunctionHandlerAsync(
                    new SqsEventEnvelope([record]),
                    new LocalLambdaContext(Guid.NewGuid().ToString("N")),
                    stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _logger.LogError(ex, "Error in local queue worker for reservation {ReservationId}", message.ReservationId);
            }
        }
    }
}
