using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using PaymentsService.Models;
using PaymentsService.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowAll", policy =>
    {
        policy.AllowAnyOrigin()
              .AllowAnyMethod()
              .AllowAnyHeader();
    });
});

builder.Services.AddSingleton<DatabaseService>();
builder.Services.AddSingleton<AccountService>();
builder.Services.AddSingleton<PaymentProcessingService>();
builder.Services.AddSingleton<RabbitMQService>();
builder.Services.AddHostedService<PaymentMessageConsumer>();
builder.Services.AddHostedService<OutboxPublisherWorker>();

var app = builder.Build();

app.UseCors("AllowAll");
app.UseRouting();

// ===== PAYMENTS SERVICE API =====

// Create Account
app.MapPost("/payments/accounts", (CreateAccountRequest req, AccountService accountService) =>
{
    try
    {
        var account = accountService.CreateAccount(req.UserId);
        return Results.Ok(new { account.Id, account.UserId, account.Balance });
    }
    catch (InvalidOperationException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

// Top Up Account
app.MapPost("/payments/accounts/{userId}/topup", (string userId, TopUpRequest req, AccountService accountService) =>
{
    try
    {
        var account = accountService.TopUpAccount(userId, req.Amount);
        return Results.Ok(new { account.Id, newBalance = account.Balance });
    }
    catch (InvalidOperationException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

// Get Balance
app.MapGet("/payments/accounts/{userId}/balance", (string userId, AccountService accountService) =>
{
    try
    {
        var balance = accountService.GetBalance(userId);
        return Results.Ok(new { userId, balance });
    }
    catch (InvalidOperationException ex)
    {
        return Results.NotFound(new { error = ex.Message });
    }
});

app.Run("http://0.0.0.0:5001");

// ===== REQUEST/RESPONSE MODELS =====

public class CreateAccountRequest
{
    public string UserId { get; set; }
}

public class TopUpRequest
{
    public decimal Amount { get; set; }
}

//public class PaymentRequest
//{
//    public string MessageId { get; set; }
//    public string OrderId { get; set; }
//    public string UserId { get; set; }
//    public decimal Amount { get; set; }
//}

// ===== RABBITMQ SERVICE =====

public class RabbitMQService
{
    private IConnection _connection;
    private IModel _channel;
    private readonly string _hostName;
    private readonly ILogger<RabbitMQService> _logger;

    public RabbitMQService(ILogger<RabbitMQService> logger)
    {
        _logger = logger;
        _hostName = Environment.GetEnvironmentVariable("RABBITMQ_HOST") ?? "rabbitmq";
        Connect();
    }

    private void Connect()
    {
        try
        {
            var factory = new ConnectionFactory()
            {
                HostName = _hostName,
                AutomaticRecoveryEnabled = true,
                NetworkRecoveryInterval = TimeSpan.FromSeconds(10),
                RequestedConnectionTimeout = TimeSpan.FromSeconds(30)
            };

            _logger.LogInformation($"Connecting to RabbitMQ at {_hostName}...");
            _connection = factory.CreateConnection();
            _channel = _connection.CreateModel();

            // Declare exchanges
            _channel.ExchangeDeclare("orders", ExchangeType.Direct, durable: true);
            _channel.ExchangeDeclare("payments", ExchangeType.Direct, durable: true);

            // Declare queues
            _channel.QueueDeclare("orders-payment-topic", durable: true, exclusive: false, autoDelete: false);
            _channel.QueueDeclare("payment-result-topic", durable: true, exclusive: false, autoDelete: false);

            // Bind queues to exchanges
            _channel.QueueBind("orders-payment-topic", "orders", "payment-request");
            _channel.QueueBind("payment-result-topic", "payments", "result");

            _logger.LogInformation("✓ Connected to RabbitMQ successfully");
        }
        catch (Exception ex)
        {
            _logger.LogError($"❌ RabbitMQ connection error: {ex.Message}. Retrying in 5 seconds...");
            System.Threading.Tasks.Task.Delay(5000).Wait();
            Connect();
        }
    }

    public void PublishMessage(string exchange, string routingKey, string message)
    {
        try
        {
            if (_channel == null || !_channel.IsOpen)
            {
                _logger.LogWarning("Channel is closed, reconnecting...");
                Connect();
            }

            var body = Encoding.UTF8.GetBytes(message);
            var properties = _channel.CreateBasicProperties();
            properties.Persistent = true;
            properties.DeliveryMode = 2;

            _channel.BasicPublish(exchange, routingKey, properties, body);
            _logger.LogInformation($"✓ Published message to {exchange}/{routingKey}");
        }
        catch (Exception ex)
        {
            _logger.LogError($"❌ Error publishing message: {ex.Message}");
        }
    }

    public IModel GetChannel() => _channel;

    public bool IsConnected => _connection?.IsOpen ?? false;
}

// ===== PAYMENT MESSAGE CONSUMER (LISTENS TO RABBITMQ) =====

public class PaymentMessageConsumer : BackgroundService
{
    private readonly RabbitMQService _rabbitMQ;
    private readonly PaymentProcessingService _paymentService;
    private readonly ILogger<PaymentMessageConsumer> _logger;
    private IModel _channel;

    public PaymentMessageConsumer(
        RabbitMQService rabbitMQ,
        PaymentProcessingService paymentService,
        ILogger<PaymentMessageConsumer> logger)
    {
        _rabbitMQ = rabbitMQ;
        _paymentService = paymentService;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(3000, stoppingToken);

        _logger.LogInformation("PaymentMessageConsumer started");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!_rabbitMQ.IsConnected)
                {
                    _logger.LogWarning("RabbitMQ not connected, waiting...");
                    await Task.Delay(5000, stoppingToken);
                    continue;
                }

                _channel = _rabbitMQ.GetChannel();
                _channel.BasicQos(0, 1, false);

                var consumer = new EventingBasicConsumer(_channel);

                consumer.Received += (model, ea) =>
                {
                    try
                    {
                        var message = Encoding.UTF8.GetString(ea.Body.ToArray());
                        _logger.LogInformation($"Received message: {message}");

                        var paymentRequest = JsonSerializer.Deserialize<PaymentRequest>(message);

                        if (paymentRequest == null)
                        {
                            _logger.LogError("Failed to parse payment request");
                            _channel.BasicNack(ea.DeliveryTag, false, false);
                            return;
                        }
                        _logger.LogInformation($"Received message ID: {paymentRequest.MessageId}");

                        int inboxId = _paymentService.SaveInboxMessage(
                            paymentRequest.MessageId,
                            paymentRequest.OrderId,
                            paymentRequest.UserId,
                            paymentRequest.Amount);

                        _logger.LogInformation($"Saved to inbox: {paymentRequest.MessageId}");

                        var (success, reason) = _paymentService.ProcessPayment(
                            paymentRequest.MessageId,
                            paymentRequest.OrderId,
                            paymentRequest.UserId,
                            paymentRequest.Amount);

                        _logger.LogInformation($"Payment processed: {paymentRequest.MessageId} - {(success ? "SUCCESS" : "FAILED")}");

                        _paymentService.MarkInboxAsProcessed(inboxId);

                        _channel.BasicAck(ea.DeliveryTag, false);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError($"Error processing message: {ex.Message}");
                        _channel.BasicNack(ea.DeliveryTag, false, true);
                    }
                };

                _channel.BasicConsume(queue: "orders-payment-topic", autoAck: false, consumer: consumer);
                _logger.LogInformation("✓ Listening to orders-payment-topic...");

                await Task.Delay(1000, stoppingToken);
            }
            catch (Exception ex)
            {
                _logger.LogError($"Error in PaymentMessageConsumer: {ex.Message}");
                await Task.Delay(5000, stoppingToken);
            }
        }
    }
}

// ===== OUTBOX PUBLISHER WORKER =====

public class OutboxPublisherWorker : BackgroundService
{
    private readonly RabbitMQService _rabbitMQ;
    private readonly PaymentProcessingService _paymentService;
    private readonly ILogger<OutboxPublisherWorker> _logger;

    public OutboxPublisherWorker(
        RabbitMQService rabbitMQ,
        PaymentProcessingService paymentService,
        ILogger<OutboxPublisherWorker> logger)
    {
        _rabbitMQ = rabbitMQ;
        _paymentService = paymentService;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(3000, stoppingToken);
        _logger.LogInformation("OutboxPublisherWorker started");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!_rabbitMQ.IsConnected)
                {
                    _logger.LogWarning("RabbitMQ not connected, skipping publish...");
                    await Task.Delay(5000, stoppingToken);
                    continue;
                }

                var messages = _paymentService.GetUnsentOutboxMessages();

                foreach (var message in messages)
                {
                    var paymentResult = new
                    {
                        messageId = message.MessageId,
                        orderId = message.OrderId,
                        userId = message.UserId,
                        status = message.Status,
                        failureReason = message.FailureReason
                    };

                    var json = JsonSerializer.Serialize(paymentResult);
                    _rabbitMQ.PublishMessage("payments", "result", json);

                    _paymentService.MarkOutboxAsSent(message.Id);
                    _logger.LogInformation($"Published payment result: {message.MessageId} - {message.Status}");
                }

                await Task.Delay(1000, stoppingToken);
            }
            catch (Exception ex)
            {
                _logger.LogError($"Error in OutboxPublisherWorker: {ex.Message}");
                await Task.Delay(5000, stoppingToken);
            }
        }
    }
}
