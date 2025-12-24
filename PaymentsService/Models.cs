using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace PaymentsService.Models
{
    public class Account
    {
        public int Id { get; set; }
        public string UserId { get; set; }
        public decimal Balance { get; set; }
        public DateTime CreatedAt { get; set; }
    }

    public class InboxMessage
    {
        public int Id { get; set; }
        public string MessageId { get; set; }
        public string OrderId { get; set; }
        public string UserId { get; set; }
        public decimal Amount { get; set; }
        public int Processed { get; set; }
        public DateTime CreatedAt { get; set; }
    }

    public class ProcessedPayment
    {
        public int Id { get; set; }
        public string MessageId { get; set; }
        public string OrderId { get; set; }
        public DateTime ProcessedAt { get; set; }
    }

    public class OutboxMessage
    {
        public int Id { get; set; }
        public string MessageId { get; set; }
        public string OrderId { get; set; }
        public string UserId { get; set; }
        public string Status { get; set; }
        public string FailureReason { get; set; }
        public int Sent { get; set; }
        public DateTime CreatedAt { get; set; }
    }


    public class PaymentRequest
    {
        [JsonPropertyName("messageId")]
        public string MessageId { get; set; }

        [JsonPropertyName("orderId")]
        public string OrderId { get; set; }

        [JsonPropertyName("userId")]
        public string UserId { get; set; }

        [JsonPropertyName("amount")]
        public decimal Amount { get; set; }
    }
}
