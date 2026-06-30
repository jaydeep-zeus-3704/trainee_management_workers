namespace SubmissionProcessor.Worker;

using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using trainee_management.Database;
using trainee_management.Models.DTOs;
using trainee_management.Models.Entities;

public class Worker : BackgroundService
{
    private readonly ILogger<Worker> _logger;
    private readonly IConfiguration _configuration;
    private readonly IServiceProvider _serviceProvider;
    private IConnection? _connection;
    private IChannel? _channel;

    public Worker(ILogger<Worker> logger, IConfiguration configuration, IServiceProvider serviceProvider)
    {
        _logger = logger;
        _configuration = configuration;
        _serviceProvider = serviceProvider;
    }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Connecting to RabbitMQ queue");
        try
        {
            await InitializeRabbitMQAsync();
            _logger.LogInformation($"Connected to RabbitMQ queue {_configuration["RabbitMQ:QueueName"]}");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to connect to queue infrastructure.");
        }
        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_channel == null) return;

        AsyncEventingBasicConsumer consumer = new AsyncEventingBasicConsumer(_channel);
        consumer.ReceivedAsync += OnMessageReceivedAsync;

        await _channel.BasicConsumeAsync(
            queue: _configuration["RabbitMQ:QueueName"]!,
            autoAck: false,
            consumer: consumer,
            cancellationToken: stoppingToken
        );
    }

    private async Task InitializeRabbitMQAsync()
    {
        ConnectionFactory factory = new ConnectionFactory
        {
            HostName = _configuration["RabbitMQ:Host"]!,
            UserName = Environment.GetEnvironmentVariable("RabbitMQUsername")!,
            Password = Environment.GetEnvironmentVariable("RabbitMQPassword")!,
        };

        _connection = await factory.CreateConnectionAsync();
        _channel = await _connection.CreateChannelAsync();

        string queueName = _configuration["RabbitMQ:QueueName"]!;
        string deadLetterQueue = _configuration["RabbitMQ:DeadLetterQueue"]!;
        string deadLetterExchange = _configuration["RabbitMQ:DeadLetterExchange"]!;

        Dictionary<string, object?> queueArguments = new Dictionary<string, object?>
        {
            { "x-dead-letter-exchange", deadLetterExchange },
            { "x-dead-letter-routing-key", queueName }
        };

        await _channel.QueueDeclareAsync(queueName, durable: true, exclusive: false, autoDelete: false, arguments: queueArguments);
        await _channel.ExchangeDeclareAsync(deadLetterExchange, ExchangeType.Direct, durable: true);
        await _channel.QueueDeclareAsync(deadLetterQueue, durable: true, exclusive: false, autoDelete: false);
        await _channel.QueueBindAsync(deadLetterQueue, deadLetterExchange, routingKey: queueName);
    }

    private async Task OnMessageReceivedAsync(object model, BasicDeliverEventArgs ea)
    {
        try
        {
            string messageBody = Encoding.UTF8.GetString(ea.Body.ToArray());
            SubmissionProcessingRequested? messageData = JsonSerializer.Deserialize<SubmissionProcessingRequested>(messageBody);
            
            if (messageData == null)
            {
                _logger.LogError("Received a null or malformed message payload.");
                await RejectMessageToDeadLetterAsync(ea.DeliveryTag);
                return;
            }

            using IServiceScope scope = _serviceProvider.CreateScope();
            AppDBContext context = scope.ServiceProvider.GetRequiredService<AppDBContext>();

            await ProcessMessageLifecycleAsync(context, messageData, ea, messageBody);
        }
        catch (NotFoundException ex)
        {
            _logger.LogError($"Data integrity issue: {ex.Message}");
            await RejectMessageToDeadLetterAsync(ea.DeliveryTag);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled critical error during message consumption loop.");
            await RejectMessageToDeadLetterAsync(ea.DeliveryTag);
        }
    }

    private async Task ProcessMessageLifecycleAsync(AppDBContext context, SubmissionProcessingRequested messageData, BasicDeliverEventArgs ea, string rawMessage)
    {
        ProcessingJob job = await context.ProcessingJob.FirstOrDefaultAsync(j => j.CorrelationId == messageData.CorrelationId) 
                  ?? throw new NotFoundException($"Job with Correlation ID {messageData.CorrelationId} not found.");

        try
        {
            bool isChecksumValid = await VerifyFileChecksumAsync(context, messageData.FileId);
            if (!isChecksumValid)
            {
                _logger.LogError($"Checksum match failed for File ID: {messageData.FileId}");
                job.Status = Enums.JobStatus.FAILED;
                await RejectMessageToDeadLetterAsync(ea.DeliveryTag);
                return;
            }

            // Begin processing execution
            job.Status = Enums.JobStatus.PROCESSING;
            job.StartedAt = DateTime.UtcNow;
            await context.SaveChangesAsync();

            _logger.LogInformation($"[x] Processing payload: {rawMessage}");

            // Acknowledge successful processing
            await _channel!.BasicAckAsync(deliveryTag: ea.DeliveryTag, multiple: false);
            job.Status = Enums.JobStatus.COMPLETED;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Exception occurred while executing job execution logic.");
            await HandleProcessingFailureAsync(job, ea);
        }
        finally
        {
            job.CompletedAt = DateTime.UtcNow;
            await context.SaveChangesAsync();
        }
    }

    private async Task<bool> VerifyFileChecksumAsync(AppDBContext context, int fileId)
    {
        Metadata metadata = await context.Metadata.FindAsync(fileId) 
                       ?? throw new NotFoundException($"Metadata record for File ID {fileId} not found.");

        string storageDir = Environment.GetEnvironmentVariable("LocalStorage") ?? string.Empty;
        string filePath = Path.Combine(storageDir, metadata.GeneratedStorageName);

        if (!File.Exists(filePath))
        {
            _logger.LogError($"Physical file not found at path: {filePath}");
            return false;
        }

        string calculatedHash = ChecksumHelper.CalculateSha256(filePath);
        return calculatedHash.Equals(metadata.CheckSum, StringComparison.OrdinalIgnoreCase);
    }
    private async Task HandleProcessingFailureAsync(ProcessingJob job, BasicDeliverEventArgs ea)
    {
        if (job.Attempts >= 3)
        {
            _logger.LogError($"Job ID {job.CorrelationId} exceeded 3 processing attempts. Sending to DLQ.");
            job.Status = Enums.JobStatus.FAILED;
            await RejectMessageToDeadLetterAsync(ea.DeliveryTag);
        }
        else
        {
            _logger.LogWarning($"Retrying Job ID {job.CorrelationId}. Attempt count: {job.Attempts}");
            job.Attempts += 1;
            job.Status = Enums.JobStatus.QUEUED;
            await _channel!.BasicNackAsync(deliveryTag: ea.DeliveryTag, multiple: false, requeue: true);
        }
    }

    private async Task RejectMessageToDeadLetterAsync(ulong deliveryTag)
    {
        if (_channel == null) return;
        await _channel.BasicNackAsync(deliveryTag: deliveryTag, multiple: false, requeue: false);
    }


    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_channel != null) await _channel.DisposeAsync();
        if (_connection != null) await _connection.DisposeAsync();
        await base.StopAsync(cancellationToken);
    }
}
