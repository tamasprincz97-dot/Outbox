using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using MassTransit;
using Serilog;

namespace Princz.Outbox.Test.ExampleServices.SecondMicroservice.Consumers
{
    public class LogProductAddedEventConsumer : IConsumer<ProductAddedEvent>
    {
        public Task Consume(ConsumeContext<ProductAddedEvent> context)
        {
            Log.Information("Consumed event: {@Event}", context.Message);
            return Task.CompletedTask;
        }
    }
}
