namespace Princz.Outbox.Outbox.Interface
{
    /// <summary>
    /// Opt-in business correlation for an <see cref="IOutboxEvent"/>. Every writer stores <see cref="CorrelationId"/> with the
    /// row (column <c>correlation_id</c>), and the RabbitMQ publisher sends it as the AMQP <c>correlation-id</c>. Events that do
    /// not implement this store NULL and publish none. Prefer the stored traceparent for tracing; use this for a business key
    /// that must survive trace sampling.
    /// </summary>
    public interface IOutboxCorrelated
    {
        Guid? CorrelationId { get; }
    }
}
