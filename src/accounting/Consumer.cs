// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

using Confluent.Kafka;
using Microsoft.Extensions.Logging;
using Oteldemo;
using Microsoft.EntityFrameworkCore;
using System.Diagnostics;
using System.Text;
using Npgsql;

namespace Accounting;

internal class DBContext : DbContext
{
    public DbSet<OrderEntity> Orders { get; set; }
    public DbSet<OrderItemEntity> CartItems { get; set; }
    public DbSet<ShippingEntity> Shipping { get; set; }

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        var connectionString = Environment.GetEnvironmentVariable("DB_CONNECTION_STRING");

        optionsBuilder.UseNpgsql(connectionString).UseSnakeCaseNamingConvention();
    }
}


internal class Consumer : IDisposable
{
    private const string TopicName = "orders";
    private const string ConsumerGroup = "accounting";

    private ILogger _logger;
    private IConsumer<string, byte[]> _consumer;
    private bool _isListening;
    private readonly bool _dbEnabled;
    private static readonly ActivitySource MyActivitySource = new("Accounting.Consumer");

    public Consumer(ILogger<Consumer> logger)
    {
        _logger = logger;

        var servers = Environment.GetEnvironmentVariable("KAFKA_ADDR")
            ?? throw new InvalidOperationException("The KAFKA_ADDR environment variable is not set.");

        _consumer = BuildConsumer(servers);
        _consumer.Subscribe(TopicName);

       if (_logger.IsEnabled(LogLevel.Information))
       {
           _logger.LogInformation("Connecting to Kafka: {servers}", servers);
       }

        _dbEnabled = Environment.GetEnvironmentVariable("DB_CONNECTION_STRING") != null;
    }

    public void StartListening()
    {
        _isListening = true;

        try
        {
            while (_isListening)
            {
                ConsumeResult<string, byte[]> consumeResult;
                try
                {
                    // No span around Consume(): it blocks until a message arrives,
                    // and that wait is not work done for the order.
                    consumeResult = _consumer.Consume();
                }
                catch (ConsumeException e)
                {
                    if (_logger.IsEnabled(LogLevel.Error))
                    {
                        _logger.LogError(e, "Consume error: {reason}", e.Error.Reason);
                    }
                    continue;
                }
                ProcessMessage(consumeResult);
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Closing consumer");

            _consumer.Close();
        }
    }

    // The process span continues the producer's trace: checkout injects W3C
    // traceparent into the Kafka record headers. The Kafka auto-instrumentation
    // is off (Dockerfile), because its receive span would start a separate trace.
    private static ActivityContext ExtractParent(Headers? headers)
    {
        if (headers == null || !headers.TryGetLastBytes("traceparent", out var traceparent))
        {
            return default;
        }
        string? tracestate = headers.TryGetLastBytes("tracestate", out var ts) ? Encoding.UTF8.GetString(ts) : null;
        return ActivityContext.TryParse(Encoding.UTF8.GetString(traceparent), tracestate, isRemote: true, out var context)
            ? context
            : default;
    }

    private void ProcessMessage(ConsumeResult<string, byte[]> consumeResult)
    {
        var message = consumeResult.Message;
        var tags = new ActivityTagsCollection
        {
            { "messaging.system", "kafka" },
            { "messaging.operation.type", "process" },
            { "messaging.operation.name", "process" },
            { "messaging.destination.name", TopicName },
            { "messaging.consumer.group.name", ConsumerGroup },
            { "messaging.destination.partition.id", consumeResult.Partition.Value.ToString() },
            { "messaging.kafka.offset", consumeResult.Offset.Value },
        };
        using var activity = MyActivitySource.StartActivity(
            $"{TopicName} process", ActivityKind.Consumer, ExtractParent(message.Headers), tags);

        try
        {
            var order = OrderResult.Parser.ParseFrom(message.Value);
            activity?.SetTag("app.order.id", order.OrderId);
            Log.OrderReceivedMessage(_logger, order);

            if (!_dbEnabled)
            {
                return;
            }

            // A context per message: a long-lived one keeps every failed or
            // duplicate entity tracked, and each later order then fails too.
            using var db = new DBContext();

            // Kafka delivers at least once, and the kafkaQueueProblems flag
            // resends every order many times: the consumer must be idempotent.
            if (db.Orders.AsNoTracking().Any(o => o.Id == order.OrderId))
            {
                MarkDuplicate(activity, order.OrderId);
                return;
            }

            db.Add(new OrderEntity
            {
                Id = order.OrderId
            });
            foreach (var item in order.Items)
            {
                db.Add(new OrderItemEntity
                {
                    ItemCostCurrencyCode = item.Cost.CurrencyCode,
                    ItemCostUnits = item.Cost.Units,
                    ItemCostNanos = item.Cost.Nanos,
                    ProductId = item.Item.ProductId,
                    Quantity = item.Item.Quantity,
                    OrderId = order.OrderId
                });
            }

            db.Add(new ShippingEntity
            {
                ShippingTrackingId = order.ShippingTrackingId,
                ShippingCostCurrencyCode = order.ShippingCost.CurrencyCode,
                ShippingCostUnits = order.ShippingCost.Units,
                ShippingCostNanos = order.ShippingCost.Nanos,
                StreetAddress = order.ShippingAddress.StreetAddress,
                City = order.ShippingAddress.City,
                State = order.ShippingAddress.State,
                Country = order.ShippingAddress.Country,
                ZipCode = order.ShippingAddress.ZipCode,
                OrderId = order.OrderId
            });

            try
            {
                db.SaveChanges();
            }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                // Another consumer stored the same order between the check and the insert.
                MarkDuplicate(activity, order.OrderId);
            }
        }
        catch (Exception ex)
        {
            activity?.AddException(ex);
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            _logger.LogError(ex, "Order processing failed");
        }
    }

    private void MarkDuplicate(Activity? activity, string orderId)
    {
        activity?.SetTag("app.order.duplicate", true);
        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug("Order {orderId} already stored, skipping duplicate message", orderId);
        }
    }

    private static IConsumer<string, byte[]> BuildConsumer(string servers)
    {
        var conf = new ConsumerConfig
        {
            GroupId = ConsumerGroup,
            BootstrapServers = servers,
            // https://github.com/confluentinc/confluent-kafka-dotnet/tree/07de95ed647af80a0db39ce6a8891a630423b952#basic-consumer-example
            AutoOffsetReset = AutoOffsetReset.Earliest,
            EnableAutoCommit = true
        };

        return new ConsumerBuilder<string, byte[]>(conf)
            .Build();
    }

    public void Dispose()
    {
        _isListening = false;
        _consumer?.Dispose();
    }
}
