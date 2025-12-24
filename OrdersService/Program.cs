using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Data.Sqlite;
using Dapper;
using RabbitMQ.Client;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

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

builder.Services.AddSingleton<OrdersDatabaseService>();
builder.Services.AddSingleton<OrderService>();
builder.Services.AddSingleton<OrdersRabbitMQService>();
builder.Services.AddHostedService<OutboxPublisherWorker>();
builder.Services.AddHostedService<PaymentResultConsumerWorker>();

var app = builder.Build();

app.UseCors("AllowAll");
app.UseRouting();

// ===== ORDERS SERVICE API =====

// Создание заказа (асинхронная оплата)
app.MapPost("/orders/create", (CreateOrderRequest req, OrderService orderService) =>
{
    try
    {
        var order = orderService.CreateOrder(req.UserId, req.Amount, req.Description);
        return Results.Ok(new { order.Id, order.UserId, order.Amount, order.Description, order.Status });
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

// Список заказов пользователя
app.MapGet("/orders/list/{userId}", (string userId, OrderService orderService) =>
{
    try
    {
        var orders = orderService.GetUserOrders(userId);
        return Results.Ok(orders.Select(o => new { o.Id, o.UserId, o.Amount, o.Description, o.Status }));
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

// Статус заказа
app.MapGet("/orders/{orderId}/status", (string orderId, OrderService orderService) =>
{
    try
    {
        var order = orderService.GetOrder(orderId);
        return Results.Ok(new { order.Id, order.UserId, order.Status });
    }
    catch (InvalidOperationException ex)
    {
        return Results.NotFound(new { error = ex.Message });
    }
});

app.Run("http://0.0.0.0:5002");

// ===== MODELS =====

public class Order
{
    public string Id { get; set; }
    public string UserId { get; set; }
    public decimal Amount { get; set; }
    public string Description { get; set; }
    public string Status { get; set; } // NEW, FINISHED, CANCELLED
    public DateTime CreatedAt { get; set; }
}

public class OutboxMessage
{
    public int Id { get; set; }
    public string MessageId { get; set; }
    public string OrderId { get; set; }
    public string Payload { get; set; }
    public bool Sent { get; set; }
    public DateTime CreatedAt { get; set; }
}

// ===== REQUEST MODELS =====

public class CreateOrderRequest
{
    public string UserId { get; set; }
    public decimal Amount { get; set; }
    public string Description { get; set; }
}

// ===== DATABASE SERVICE =====

public class OrdersDatabaseService
{
    private readonly string _connectionString;

    public OrdersDatabaseService(string dbPath = "orders.db")
    {
        _connectionString = $"Data Source={dbPath};Cache=Shared";
        InitializeDatabase();
    }

    private void InitializeDatabase()
    {
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();

        // Создание таблицы Orders
        var ordersCommand = connection.CreateCommand();
        ordersCommand.CommandText = @"
            CREATE TABLE IF NOT EXISTS Orders (
                Id TEXT PRIMARY KEY,
                UserId TEXT NOT NULL,
                Amount DECIMAL(18,2) NOT NULL,
                Description TEXT,
                Status TEXT NOT NULL,
                CreatedAt DATETIME DEFAULT CURRENT_TIMESTAMP
            );";
        ordersCommand.ExecuteNonQuery();

        // Создание таблицы OutboxMessages (Transactional Outbox)
        var outboxCommand = connection.CreateCommand();
        outboxCommand.CommandText = @"
            CREATE TABLE IF NOT EXISTS OutboxMessages (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                MessageId TEXT NOT NULL UNIQUE,
                OrderId TEXT NOT NULL,
                Payload TEXT NOT NULL,
                Sent INTEGER DEFAULT 0,
                CreatedAt DATETIME DEFAULT CURRENT_TIMESTAMP
            );";
        outboxCommand.ExecuteNonQuery();

        connection.Close();
    }

    public SqliteConnection GetConnection()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }
}

// ===== ORDER SERVICE =====

public class OrderService
{
    private readonly OrdersDatabaseService _db;

    public OrderService(OrdersDatabaseService db)
    {
        _db = db;
    }

    // Transactional Outbox: создание заказа и задачи на оплату в одной транзакции
    public Order CreateOrder(string userId, decimal amount, string description)
    {
        var orderId = "ord-" + Guid.NewGuid().ToString().Substring(0, 8);
        var messageId = "msg-" + Guid.NewGuid().ToString();

        using var connection = _db.GetConnection();
        using var transaction = connection.BeginTransaction();

        try
        {
            // Часть 1: Создание заказа
            var order = new Order
            {
                Id = orderId,
                UserId = userId,
                Amount = amount,
                Description = description,
                Status = "NEW",
                CreatedAt = DateTime.UtcNow
            };

            connection.Execute(
                @"INSERT INTO Orders (Id, UserId, Amount, Description, Status, CreatedAt)
                  VALUES (@Id, @UserId, @Amount, @Description, @Status, @CreatedAt)",
                order, transaction);

            // Часть 2: Создание сообщения в Outbox для асинхронной отправки
            var paymentRequest = new
            {
                messageId,
                orderId,
                userId,
                amount
            };

            var outbox = new OutboxMessage
            {
                MessageId = messageId,
                OrderId = orderId,
                Payload = JsonSerializer.Serialize(paymentRequest),
                Sent = false,
                CreatedAt = DateTime.UtcNow
            };

            connection.Execute(
                @"INSERT INTO OutboxMessages (MessageId, OrderId, Payload, Sent, CreatedAt)
                  VALUES (@MessageId, @OrderId, @Payload, @Sent, @CreatedAt)",
                outbox, transaction);

            transaction.Commit();
            return order;
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    public Order GetOrder(string orderId)
    {
        using var connection = _db.GetConnection();
        var order = connection.QueryFirstOrDefault<Order>(
            "SELECT * FROM Orders WHERE Id = @Id",
            new { Id = orderId });

        if (order == null)
            throw new InvalidOperationException($"Order {orderId} not found");

        return order;
    }

    public List<Order> GetUserOrders(string userId)
    {
        using var connection = _db.GetConnection();
        return connection.Query<Order>(
            "SELECT * FROM Orders WHERE UserId = @UserId ORDER BY CreatedAt DESC",
            new { UserId = userId }).ToList();
    }

    public void UpdateOrderStatus(string orderId, string status)
    {
        using var connection = _db.GetConnection();
        connection.Execute(
            "UPDATE Orders SET Status = @Status WHERE Id = @Id",
            new { Status = status, Id = orderId });
    }

    public List<OutboxMessage> GetUnsentMessages()
    {
        using var connection = _db.GetConnection();
        return connection.Query<OutboxMessage>(
            "SELECT * FROM OutboxMessages WHERE Sent = 0 ORDER BY CreatedAt ASC")
            .ToList();
    }

    public void MarkMessageAsSent(int messageId)
    {
        using var connection = _db.GetConnection();
        connection.Execute(
            "UPDATE OutboxMessages SET Sent = 1 WHERE Id = @Id",
            new { Id = messageId });
    }
}

// ===== RABBITMQ SERVICE =====

public class OrdersRabbitMQService
{
    private IConnection _connection;
    private IModel _channel;
    private readonly string _hostName;

    public OrdersRabbitMQService()
    {
        _hostName = Environment.GetEnvironmentVariable("RABBITMQ_HOST") ?? "localhost";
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
                NetworkRecoveryInterval = TimeSpan.FromSeconds(10)
            };

            _connection = factory.CreateConnection();
            _channel = _connection.CreateModel();

            // Объявление очередей
            _channel.ExchangeDeclare("payments", ExchangeType.Direct, durable: true);
            _channel.ExchangeDeclare("orders", ExchangeType.Direct, durable: true);

            _channel.QueueDeclare("orders-payment-topic", durable: true, exclusive: false, autoDelete: false);
            _channel.QueueDeclare("payment-result-topic", durable: true, exclusive: false, autoDelete: false);

            _channel.QueueBind("orders-payment-topic", "payments", "orders-payment");
            _channel.QueueBind("payment-result-topic", "orders", "payment-result");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"RabbitMQ connection error: {ex.Message}. Retrying...");
            Task.Delay(5000).Wait();
            Connect();
        }
    }

    public void PublishMessage(string exchange, string routingKey, string message)
    {
        try
        {
            var body = Encoding.UTF8.GetBytes(message);
            var properties = _channel.CreateBasicProperties();
            properties.Persistent = true;
            _channel.BasicPublish(exchange, routingKey, properties, body);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error publishing message: {ex.Message}");
        }
    }

    public (bool Success, string Message) ConsumeMessage(string queueName)
    {
        try
        {
            var result = _channel.BasicGet(queueName, false);
            if (result == null)
                return (false, "");

            var message = Encoding.UTF8.GetString(result.Body.ToArray());
            _channel.BasicAck(result.DeliveryTag, false);
            return (true, message);
        }
        catch
        {
            return (false, "");
        }
    }

    public IModel GetChannel() => _channel;
}

// ===== OUTBOX PUBLISHER WORKER =====

public class OutboxPublisherWorker : BackgroundService
{
    private readonly OrdersRabbitMQService _rabbitMQ;
    private readonly OrderService _orderService;
    private readonly ILogger<OutboxPublisherWorker> _logger;

    public OutboxPublisherWorker(
        OrdersRabbitMQService rabbitMQ,
        OrderService orderService,
        ILogger<OutboxPublisherWorker> logger)
    {
        _rabbitMQ = rabbitMQ;
        _orderService = orderService;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(3000);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var messages = _orderService.GetUnsentMessages();

                foreach (var message in messages)
                {
                    _rabbitMQ.PublishMessage("payments", "orders-payment", message.Payload);
                    _orderService.MarkMessageAsSent(message.Id);
                    _logger.LogInformation($"Published payment request: {message.MessageId}");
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

// ===== PAYMENT RESULT CONSUMER WORKER =====

public class PaymentResultConsumerWorker : BackgroundService
{
    private readonly OrdersRabbitMQService _rabbitMQ;
    private readonly OrderService _orderService;
    private readonly ILogger<PaymentResultConsumerWorker> _logger;

    public PaymentResultConsumerWorker(
        OrdersRabbitMQService rabbitMQ,
        OrderService orderService,
        ILogger<PaymentResultConsumerWorker> logger)
    {
        _rabbitMQ = rabbitMQ;
        _orderService = orderService;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(3000);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var (success, messageJson) = _rabbitMQ.ConsumeMessage("payment-result-topic");

                if (success && !string.IsNullOrEmpty(messageJson))
                {
                    var result = JsonSerializer.Deserialize<JsonElement>(messageJson);
                    var orderId = result.GetProperty("orderId").GetString();
                    var status = result.GetProperty("status").GetString();

                    var newStatus = status == "SUCCESS" ? "FINISHED" : "CANCELLED";
                    _orderService.UpdateOrderStatus(orderId, newStatus);

                    _logger.LogInformation($"Updated order {orderId} to status {newStatus}");
                }

                await Task.Delay(500, stoppingToken);
            }
            catch (Exception ex)
            {
                _logger.LogError($"Error in PaymentResultConsumerWorker: {ex.Message}");
                await Task.Delay(5000, stoppingToken);
            }
        }
    }
}
