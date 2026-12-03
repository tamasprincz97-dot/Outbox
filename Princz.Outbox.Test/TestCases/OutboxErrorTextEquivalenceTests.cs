using Xunit;

namespace Princz.Outbox.Test.TestCases;

public class OutboxErrorTextEquivalenceTests
{
    private static readonly char[] Alphabet =
    [
        '\0', '\0', '\0', '\uD800', '\uDBFF', '\uDC00', '\uDFFF', '\uD83D', '\uDE00', '\uFFFD', '\uD7FF', '\uE000', '\uFFFF',
        '\uFF01', '\u0436', '\u4E2D', 'a', 'b', ' ', 'x', 'Z', '1',
    ];

    // The text is stored on outbox rows: the rewrite must store what 0.1.0 stored, and reuse the input where it did.
    [Fact]
    public void ForStorage_MatchesTheOldImplementation_OnRandomText()
    {
        var random = new Random(20261203);
        int[][] ranges = [[0, 16], [2030, 2070], [2048, 4200], [0, 6000]];
        for (var i = 0; i < 40_000; i++)
        {
            var range = ranges[i % ranges.Length];
            var length = random.Next(range[0], range[1] + 1);
            var density = random.Next(4) switch { 0 => 0.001, 1 => 0.02, 2 => 0.3, _ => 1.0 };
            var chars = new char[length];
            for (var j = 0; j < length; j++)
                chars[j] = random.NextDouble() < density ? Alphabet[random.Next(Alphabet.Length)] : (char)random.Next('a', 'z' + 1);
            // Some pairs placed across the cut.
            if (length > 2050 && i % 4 == 0)
            {
                var at = random.Next(2040, 2049);
                chars[at] = '\uD83D';
                chars[at + 1] = '\uDE00';
            }
            AssertSame(new string(chars));
        }
    }

    [Fact]
    public void ForStorage_MatchesTheOldImplementation_OnEveryShortText()
    {
        char[] alphabet = ['\0', '\uD83D', '\uDE00', 'a', '\uE000'];
        for (var length = 0; length <= 6; length++)
        {
            var total = (int)Math.Pow(alphabet.Length, length);
            for (var n = 0; n < total; n++)
            {
                var chars = new char[length];
                for (int j = 0, k = n; j < length; j++, k /= alphabet.Length) chars[j] = alphabet[k % alphabet.Length];
                var text = new string(chars);
                AssertSame(text);
                AssertSame(new string('x', 2043) + text);
                AssertSame(new string('x', 2046) + text);
            }
        }
    }

    [Fact]
    public void Describe_MatchesTheOldImplementation_AndAddsAPrefixWithinTheCap()
    {
        foreach (var length in new[] { 0, 1, 2, 10, 2000, 2030, 2048, 3000 })
        {
            var error = new InvalidOperationException(new string('m', length));
            Assert.Equal(OldOutboxErrorText.Describe(error), OutboxErrorText.Describe(error));
            var prefixed = OutboxErrorText.Describe("The exchange 'x' does not exist. ", error);
            var whole = "The exchange 'x' does not exist. " + OldOutboxErrorText.Describe(error);
            Assert.Equal(whole.Length > OutboxErrorText.MaxLength ? whole[..OutboxErrorText.MaxLength] : whole, prefixed);
        }
        Assert.Equal("System.InvalidOperationException", OutboxErrorText.NameOf(new InvalidOperationException("x")));
    }

    [Fact]
    public void Describe_OfAnExceptionWithoutMessage_DoesNotThrow() =>
        Assert.Equal(typeof(NoMessage).FullName + ": ", OutboxErrorText.Describe(new NoMessage()));

    private sealed class NoMessage : Exception
    {
        public override string Message => null!;
    }

    private static void AssertSame(string input)
    {
        var expected = OldOutboxErrorText.ForStorage(input);
        var actual = OutboxErrorText.ForStorage(input);
        Assert.Equal(expected, actual);
        Assert.Equal(ReferenceEquals(expected, input), ReferenceEquals(actual, input));
    }
}
