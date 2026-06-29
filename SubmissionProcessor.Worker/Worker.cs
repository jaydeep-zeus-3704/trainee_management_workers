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
    private readonly ILogger _logger;
    private readonly IConfiguration _configuration;
    private IConnection? _connection;
    private IChannel? _channel;



    private readonly IServiceProvider _serviceProvider;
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
            ConnectionFactory factory = new ConnectionFactory
            {
                HostName = _configuration["RabbitMQ:Host"]!,
                UserName = Environment.GetEnvironmentVariable("RabbitMQUsername")!,
                Password = Environment.GetEnvironmentVariable("RabbitMQPassword")!,
            };
            _connection = await factory.CreateConnectionAsync();
            _channel = await _connection.CreateChannelAsync();
            
            string queueName = _configuration["RabbitMQ:QueueName"]!;
            string deadLetterQueue=_configuration["RabbitMQ:DeadLetterQueue"]!;
            string deadLetterExchange=_configuration["RabbitMQ:DeadLetterExchange"]!;

            Dictionary<string,object?> queueArguments = new Dictionary<string, object?>
           {
            { "x-dead-letter-exchange", deadLetterExchange},
            { "x-dead-letter-routing-key", queueName }
           };


            await _channel.QueueDeclareAsync(
                queue: queueName,
                durable: true,
                exclusive: false,
                autoDelete: false,
                arguments: queueArguments
            );
            await _channel.ExchangeDeclareAsync(
               deadLetterExchange,
               ExchangeType.Direct,
               durable: true);

            await _channel.QueueDeclareAsync(deadLetterQueue,
               durable: true,
               exclusive: false,
               autoDelete: false);

            await _channel.QueueBindAsync(deadLetterQueue, 
                            deadLetterExchange, 
                            routingKey: queueName);

            _logger.LogInformation($"Connected to RabbmitMQ queue {queueName}");
        }
        catch (Exception)
        {
            _logger.LogError("Failed to connect to queue");
        }
        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_channel == null) return;
        AsyncEventingBasicConsumer consumer = new AsyncEventingBasicConsumer(_channel!);
        consumer.ReceivedAsync += async (model, ea) =>
        {
            try
            {
                byte[] body = ea.Body.ToArray();
                string message = Encoding.UTF8.GetString(body);
                SubmissionProcessingRequested MessageJSON = JsonSerializer.Deserialize<SubmissionProcessingRequested>(message)!;
                using (IServiceScope scope = _serviceProvider.CreateScope())
                {
                    AppDBContext context = scope.ServiceProvider.GetRequiredService<AppDBContext>();
                    Console.WriteLine(message);
                    ProcessingJob job = await context.ProcessingJob
                     .FirstOrDefaultAsync((job) => job.CorrelationId == MessageJSON.CorrelationId)
                     ?? throw new NotFoundException("job not found");
                    int fileId = MessageJSON.FileId;
                    Metadata data = await context.Metadata.FindAsync(fileId) ?? throw new NotFoundException("Metadata not found ");
                    string filePath = Path.Combine(Environment.GetEnvironmentVariable("LocalStorage")!, data.GeneratedStorageName);
                    if (ChecksumHelper.CalculateSha256(filePath).Equals(data.CheckSum)){
                         _logger.LogInformation("Check Sum matched !");
                    }
                    else {
                         _logger.LogError("Check Sum match failed !");
                          await _channel.BasicNackAsync(deliveryTag: ea.DeliveryTag, multiple: false, requeue: false);
                          job.Status = Enums.JobStatus.FAILED;
                          return;
                    }
                    job.Status = Enums.JobStatus.PROCESSING;
                    try
                    { 
                        job.StartedAt = DateTime.UtcNow;
                        _logger.LogInformation($" [x] Received: {message}");
                        await _channel.BasicAckAsync(deliveryTag: ea.DeliveryTag, multiple: false);
                        job.Status = Enums.JobStatus.COMPLETED;
                    }
                    catch
                    {
                        if (job.Attempts > 3)
                        {
                            await _channel.BasicNackAsync(deliveryTag: ea.DeliveryTag, multiple: false, requeue: false);
                            _logger.LogError($"Failed to process job within 3 attempts");
                            job.Status = Enums.JobStatus.FAILED;
                            return;
                        }
                        _logger.LogWarning("Exeception Ocurred while processing job retrying");
                        await _channel.BasicNackAsync(deliveryTag: ea.DeliveryTag, multiple: false, requeue: true);
                        job.Attempts += 1;
                        job.Status = Enums.JobStatus.QUEUED;
                    }
                    finally
                    {
                        job.CompletedAt = DateTime.UtcNow;
                        await context.SaveChangesAsync();
                    }
                }
            }
            catch (Exception ex)
            {
                if (ex is NotFoundException customEx)
                {
                    _logger.LogError(customEx.Message);
                }
            }
        };
        await _channel.BasicConsumeAsync(
            queue: _configuration["RabbitMQ:QueueName"]!,
            autoAck: false,
            consumer: consumer
        );
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_channel != null)
            await _channel.DisposeAsync();
        if (_connection != null)
            await _connection.DisposeAsync();
        await base.StopAsync(cancellationToken);
    }
}
