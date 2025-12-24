using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Data.Sqlite;
using Dapper;
using PaymentsService.Models;

namespace PaymentsService.Services
{
    public class DatabaseService
    {
        private readonly string _connectionString;

        public DatabaseService(string dbPath = "app.db")
        {
            _connectionString = $"Data Source={dbPath};Cache=Shared";
            InitializeDatabase();
        }

        private void InitializeDatabase()
        {
            using var connection = new SqliteConnection(_connectionString);
            connection.Open();

            var accountsCommand = connection.CreateCommand();
            accountsCommand.CommandText = @"
                CREATE TABLE IF NOT EXISTS Accounts (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    UserId TEXT NOT NULL UNIQUE,
                    Balance DECIMAL(18,2) NOT NULL,
                    CreatedAt DATETIME DEFAULT CURRENT_TIMESTAMP
                );";
            accountsCommand.ExecuteNonQuery();

            var inboxCommand = connection.CreateCommand();
            inboxCommand.CommandText = @"
                CREATE TABLE IF NOT EXISTS InboxMessages (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    MessageId TEXT NOT NULL UNIQUE,
                    OrderId TEXT NOT NULL,
                    UserId TEXT NOT NULL,
                    Amount DECIMAL(18,2) NOT NULL,
                    Processed INTEGER DEFAULT 0,
                    CreatedAt DATETIME DEFAULT CURRENT_TIMESTAMP
                );";
            inboxCommand.ExecuteNonQuery();

            var processedCommand = connection.CreateCommand();
            processedCommand.CommandText = @"
                CREATE TABLE IF NOT EXISTS ProcessedPayments (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    MessageId TEXT NOT NULL UNIQUE,
                    OrderId TEXT NOT NULL,
                    ProcessedAt DATETIME DEFAULT CURRENT_TIMESTAMP
                );";
            processedCommand.ExecuteNonQuery();

            var outboxCommand = connection.CreateCommand();
            outboxCommand.CommandText = @"
                CREATE TABLE IF NOT EXISTS OutboxMessages (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    MessageId TEXT NOT NULL UNIQUE,
                    OrderId TEXT NOT NULL,
                    UserId TEXT NOT NULL,
                    Status TEXT NOT NULL,
                    FailureReason TEXT,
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

        public string GetConnectionString() => _connectionString;
    }

    public class AccountService
    {
        private readonly DatabaseService _db;

        public AccountService(DatabaseService db)
        {
            _db = db;
        }

        public Account CreateAccount(string userId)
        {
            using var connection = _db.GetConnection();

            var existingAccount = connection.QueryFirstOrDefault<Account>(
                "SELECT * FROM Accounts WHERE UserId = @UserId",
                new { UserId = userId });

            if (existingAccount != null)
                throw new InvalidOperationException($"Account already exists for user {userId}");

            var account = new Account
            {
                UserId = userId,
                Balance = 0,
                CreatedAt = DateTime.UtcNow
            };

            connection.Execute(
                "INSERT INTO Accounts (UserId, Balance, CreatedAt) VALUES (@UserId, @Balance, @CreatedAt)",
                account);

            var created = connection.QueryFirst<Account>(
                "SELECT * FROM Accounts WHERE UserId = @UserId",
                new { UserId = userId });

            return created;
        }

        public Account GetAccount(string userId)
        {
            using var connection = _db.GetConnection();
            var account = connection.QueryFirstOrDefault<Account>(
                "SELECT * FROM Accounts WHERE UserId = @UserId",
                new { UserId = userId });

            if (account == null)
                throw new InvalidOperationException($"Account not found for user {userId}");

            return account;
        }

        public Account TopUpAccount(string userId, decimal amount)
        {
            if (amount <= 0)
                throw new InvalidOperationException("Amount must be positive");

            using var connection = _db.GetConnection();
            using var transaction = connection.BeginTransaction();

            try
            {
                var account = connection.QueryFirst<Account>(
                    "SELECT * FROM Accounts WHERE UserId = @UserId",
                    new { UserId = userId }, transaction);

                if (account == null)
                    throw new InvalidOperationException($"Account not found for user {userId}");

                decimal newBalance = account.Balance + amount;

                connection.Execute(
                    "UPDATE Accounts SET Balance = @Balance WHERE UserId = @UserId",
                    new { Balance = newBalance, UserId = userId }, transaction);

                transaction.Commit();

                account.Balance = newBalance;
                return account;
            }
            catch
            {
                transaction.Rollback();
                throw;
            }
        }

        public decimal GetBalance(string userId)
        {
            using var connection = _db.GetConnection();
            var balance = connection.QueryFirstOrDefault<decimal>(
                "SELECT Balance FROM Accounts WHERE UserId = @UserId",
                new { UserId = userId });

            return balance;
        }
    }

    public class PaymentProcessingService
    {
        private readonly DatabaseService _db;

        public PaymentProcessingService(DatabaseService db)
        {
            _db = db;
        }

        // Returns the ID of saved inbox message
        public int SaveInboxMessage(string messageId, string orderId, string userId, decimal amount)
        {
            if (string.IsNullOrWhiteSpace(messageId))
                throw new InvalidOperationException("MessageId cannot be empty");
            if (string.IsNullOrWhiteSpace(orderId))
                throw new InvalidOperationException("OrderId cannot be empty");
            if (string.IsNullOrWhiteSpace(userId))
                throw new InvalidOperationException("UserId cannot be empty");
            if (amount <= 0)
                throw new InvalidOperationException("Amount must be positive");

            using var connection = _db.GetConnection();

            var existing = connection.QueryFirstOrDefault<InboxMessage>(
                "SELECT * FROM InboxMessages WHERE MessageId = @MessageId",
                new { MessageId = messageId });

            if (existing != null)
                return existing.Id;  // Already processed, return existing ID

            try
            {
                var message = new InboxMessage
                {
                    MessageId = messageId,
                    OrderId = orderId,
                    UserId = userId,
                    Amount = amount,
                    Processed = 0,
                    CreatedAt = DateTime.UtcNow
                };

                connection.Execute(
                    @"INSERT INTO InboxMessages (MessageId, OrderId, UserId, Amount, Processed, CreatedAt) 
                      VALUES (@MessageId, @OrderId, @UserId, @Amount, @Processed, @CreatedAt)",
                    message);

                var saved = connection.QueryFirst<InboxMessage>(
                    "SELECT * FROM InboxMessages WHERE MessageId = @MessageId",
                    new { MessageId = messageId });

                return saved.Id;
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
            {
                // UNIQUE constraint violation - message already exists
                var existing2 = connection.QueryFirstOrDefault<InboxMessage>(
                    "SELECT * FROM InboxMessages WHERE MessageId = @MessageId",
                    new { MessageId = messageId });

                if (existing2 != null)
                    return existing2.Id;

                throw;
            }
        }

        public (bool Success, string Reason) ProcessPayment(string messageId, string orderId, string userId, decimal amount)
        {
            using var connection = _db.GetConnection();
            using var transaction = connection.BeginTransaction();

            try
            {
                var processed = connection.QueryFirstOrDefault<ProcessedPayment>(
                    "SELECT * FROM ProcessedPayments WHERE MessageId = @MessageId",
                    new { MessageId = messageId }, transaction);

                if (processed != null)
                {
                    // Already processed - return stored result
                    var outbox = connection.QueryFirstOrDefault<OutboxMessage>(
                        "SELECT * FROM OutboxMessages WHERE MessageId = @MessageId",
                        new { MessageId = messageId }, transaction);

                    return (outbox?.Status == "SUCCESS", outbox?.FailureReason ?? "");
                }

                // Get account
                var account = connection.QueryFirstOrDefault<Account>(
                    "SELECT * FROM Accounts WHERE UserId = @UserId",
                    new { UserId = userId }, transaction);

                if (account == null)
                {
                    CreateOutboxMessage(connection, messageId, orderId, userId, "FAILED", "Account not found", transaction);
                    CreateProcessedPayment(connection, messageId, orderId, transaction);
                    transaction.Commit();
                    return (false, "Account not found");
                }

                // Check balance
                if (account.Balance < amount)
                {
                    CreateOutboxMessage(connection, messageId, orderId, userId, "FAILED", "Insufficient funds", transaction);
                    CreateProcessedPayment(connection, messageId, orderId, transaction);
                    transaction.Commit();
                    return (false, "Insufficient funds");
                }

                // Deduct amount
                decimal newBalance = account.Balance - amount;
                connection.Execute(
                    "UPDATE Accounts SET Balance = @Balance WHERE UserId = @UserId",
                    new { Balance = newBalance, UserId = userId }, transaction);

                CreateOutboxMessage(connection, messageId, orderId, userId, "SUCCESS", null, transaction);
                CreateProcessedPayment(connection, messageId, orderId, transaction);

                transaction.Commit();
                return (true, "");
            }
            catch (Exception ex)
            {
                try { transaction.Rollback(); } catch { }
                return (false, ex.Message);
            }
        }

        private void CreateOutboxMessage(SqliteConnection connection, string messageId, string orderId,
            string userId, string status, string failureReason, SqliteTransaction transaction)
        {
            var existing = connection.QueryFirstOrDefault<OutboxMessage>(
                "SELECT * FROM OutboxMessages WHERE MessageId = @MessageId",
                new { MessageId = messageId }, transaction);

            if (existing != null)
                return;  // Already exists

            var outbox = new OutboxMessage
            {
                MessageId = messageId,
                OrderId = orderId,
                UserId = userId,
                Status = status,
                FailureReason = failureReason,
                Sent = 0,
                CreatedAt = DateTime.UtcNow
            };

            try
            {
                connection.Execute(
                    @"INSERT INTO OutboxMessages (MessageId, OrderId, UserId, Status, FailureReason, Sent, CreatedAt)
                      VALUES (@MessageId, @OrderId, @UserId, @Status, @FailureReason, @Sent, @CreatedAt)",
                    outbox, transaction);
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
            {
                // UNIQUE constraint - already exists, ignore
            }
        }

        private void CreateProcessedPayment(SqliteConnection connection, string messageId, string orderId, SqliteTransaction transaction)
        {
            var existing = connection.QueryFirstOrDefault<ProcessedPayment>(
                "SELECT * FROM ProcessedPayments WHERE MessageId = @MessageId",
                new { MessageId = messageId }, transaction);

            if (existing != null)
                return;  // Already exists

            var processed = new ProcessedPayment
            {
                MessageId = messageId,
                OrderId = orderId,
                ProcessedAt = DateTime.UtcNow
            };

            try
            {
                connection.Execute(
                    "INSERT INTO ProcessedPayments (MessageId, OrderId, ProcessedAt) VALUES (@MessageId, @OrderId, @ProcessedAt)",
                    processed, transaction);
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
            {
                // UNIQUE constraint - already exists, ignore
            }
        }

        public List<InboxMessage> GetUnprocessedInboxMessages()
        {
            using var connection = _db.GetConnection();
            return connection.Query<InboxMessage>(
                "SELECT * FROM InboxMessages WHERE Processed = 0 ORDER BY CreatedAt ASC")
                .ToList();
        }

        public List<OutboxMessage> GetUnsentOutboxMessages()
        {
            using var connection = _db.GetConnection();
            return connection.Query<OutboxMessage>(
                "SELECT * FROM OutboxMessages WHERE Sent = 0 ORDER BY CreatedAt ASC")
                .ToList();
        }

        public void MarkInboxAsProcessed(int inboxId)
        {
            using var connection = _db.GetConnection();
            connection.Execute(
                "UPDATE InboxMessages SET Processed = 1 WHERE Id = @Id",
                new { Id = inboxId });
        }

        public void MarkOutboxAsSent(int outboxId)
        {
            using var connection = _db.GetConnection();
            connection.Execute(
                "UPDATE OutboxMessages SET Sent = 1 WHERE Id = @Id",
                new { Id = outboxId });
        }
    }
}
