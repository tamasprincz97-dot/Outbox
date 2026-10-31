using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Utils;
using Xunit;

namespace Princz.Outbox.Test.TestCases
{
    public class UtilitiesTests
    {

        [Fact]
        public void MessageTypeService_ShouldWork()
        {
            var messageType = MessageTypeHelper.GetNameFromType<ProductAddedEvent>();
            var type = MessageTypeHelper.GetTypeFromName(messageType);

            Assert.Equal(typeof(ProductAddedEvent), type);
        }
    }
}
