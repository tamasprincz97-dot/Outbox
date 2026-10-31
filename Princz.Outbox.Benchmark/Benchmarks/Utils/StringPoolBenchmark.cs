using BenchmarkDotNet.Attributes;
using System.Text;

namespace Princz.Outbox.Benchmark.Benchmarks.Utils
{
    [MemoryDiagnoser]
    [GcServer(true)]
    [HideColumns("Job", "StdDev", "RatioSD")]
    public class StringPoolBenchmark
    {
        private List<char[]> _words;

        private List<byte[]> _wordBytes;

        private string[] _return;

        [Params(100, 1000)]
        public int N { get; set; }

        [GlobalSetup]
        public void GlobalSetup()
        {
            _return = new string[9 * N];
            _words = new(9 * N);
            _wordBytes = new(9 * N);

            CommunityToolkit.HighPerformance.Buffers.StringPool.Shared.Reset();

            for (var i = 0; i < N; i++)
            {
                Add("The");
                Add("quick");
                Add("brown");
                Add("fox");
                Add("jumped");
                Add("over");
                Add("the");
                Add("lazy");
                Add("dog");
            }
            void Add(ReadOnlySpan<char> bytes)
            {
                _words.Add(bytes.ToArray());
                _wordBytes.Add(Encoding.UTF8.GetBytes(new string(bytes)));
            }
        }

        [Benchmark]
        public void CommunityToolkit_Shared_Utf16()
        {
            for (var i = 0; i < N; i++)
            {
                CommunityToolkit.HighPerformance.Buffers.StringPool.Shared.GetOrAdd(_words[i]);
            }
        }

        [Benchmark]
        public void CommunityToolkit_Shared_Utf8()
        {
            for (var i = 0; i < N; i++)
            {
                CommunityToolkit.HighPerformance.Buffers.StringPool.Shared.GetOrAdd(_wordBytes[i].AsSpan(), Encoding.UTF8);
            }
        }


        [Benchmark]
        public void CommunityToolkit_Local_Utf16()
        {
            var localPool = new CommunityToolkit.HighPerformance.Buffers.StringPool(32);

            for (var i = 0; i < N; i++)
            {
                localPool.GetOrAdd(_words[i]);
            }
        }

        [Benchmark]
        public void CommunityToolkit_Local_Utf8()
        {
            var localPool = new CommunityToolkit.HighPerformance.Buffers.StringPool(32);

            for (var i = 0; i < N; i++)
            {
                localPool.GetOrAdd(_wordBytes[i].AsSpan(), Encoding.UTF8);
            }
        }
    }
}
