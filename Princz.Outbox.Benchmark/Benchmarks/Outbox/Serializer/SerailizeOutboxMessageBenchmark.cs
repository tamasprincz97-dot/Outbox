using BenchmarkDotNet.Attributes;
using Bogus;
using CommunityToolkit.HighPerformance.Buffers;
using DotNext.Buffers;
using Princz.Outbox.Outbox.OutboxMessage.GenerateOutboxMessageId;
using Princz.Outbox.Test.ExampleServices.IntegrationEvents;
using Princz.Outbox.Utils;
using MemoryPack;
using System.Buffers;

namespace Princz.Outbox.Benchmark.Benchmarks.Outbox.Serializer
{
    [MemoryDiagnoser]
    [GcServer]
    public class SerailizeOutboxMessageBenchmark
    {
        [Params(1000)]
        public int TotalItems { get; set; }

        public List<ProductAddedEvent> EventsList { get; set; }

        public byte[] _manualBuffer = new byte[1024];

        public static readonly ByteAetherUlidMessageIdGenerator _byteAetherGenerator = new ByteAetherUlidMessageIdGenerator();

        public static int Index;

        private static readonly Faker<ProductAddedEvent> _eventFaker = new Faker<ProductAddedEvent>()
            .RuleFor(x => x.Id, f => ++Index)
            .RuleFor(x => x.OutboxMessageId, f => _byteAetherGenerator.GenerateNewMessageId())
            .RuleFor(x => x.Name, f => f.Random.String2(256))
            .RuleFor(x => x.CreationDate, f => DateTime.UtcNow);

        private static PoolingArrayBufferWriter<byte> _poolingArrayBufferWriter;
        private static ArrayPoolBufferWriter<byte> _arrayPoolBufferWriter;
        private static PoolingBufferWriter<byte> _poolingBufferWriter;
        private ProductAddedEvent[] _result;

        [GlobalSetup]
        public void Setup()
        {
            _result = new ProductAddedEvent[TotalItems];
            _poolingArrayBufferWriter = new PoolingArrayBufferWriter<byte>(ArrayPool<byte>.Shared);
            _arrayPoolBufferWriter = new ArrayPoolBufferWriter<byte>();
            _poolingBufferWriter = new PoolingBufferWriter<byte>(UnmanagedMemoryPool<byte>.Shared.ToAllocator());


            MessageTypeHelper.ClearCache();
            MessageTypeHelper.Add(1, typeof(ProductAddedEvent));

            EventsList = new List<ProductAddedEvent>(TotalItems);

            for (int i = 0; i < TotalItems; i++)
            {
                EventsList.Add(_eventFaker.Generate());
            }
        }


        [Benchmark]
        public ProductAddedEvent[] MessagePack_Sync_ByteArray()
        {
            for (int i = 0; i < TotalItems; i++)
            {
                var result = MemoryPackSerializer.Serialize(EventsList[i]);

                _result[i] = MemoryPackSerializer.Deserialize<ProductAddedEvent>(result);
            }

            return _result;
        }

        [Benchmark]
        public ProductAddedEvent[] MessagePack_Sync_ArrayPoolBufferWriter()
        {
            for (int i = 0; i < TotalItems; i++)
            {
                MemoryPackSerializer.Serialize(_arrayPoolBufferWriter, EventsList[i]);

                var result = _arrayPoolBufferWriter.DangerousGetArray();

                _result[i] = MemoryPackSerializer.Deserialize<ProductAddedEvent>(result);

                _arrayPoolBufferWriter.Clear();
            }

            return _result;
        }

        [Benchmark]
        public ProductAddedEvent[] MessagePack_Sync_PoolingArrayBufferWriter()
        {
            for (int i = 0; i < TotalItems; i++)
            {
                MemoryPackSerializer.Serialize(_poolingArrayBufferWriter, EventsList[i]);

                var result = _poolingArrayBufferWriter.WrittenArray;

                _result[i] = MemoryPackSerializer.Deserialize<ProductAddedEvent>(result);

                _poolingArrayBufferWriter.Clear(reuseBuffer: true);
            }

            return _result;
        }

        [Benchmark]
        public ProductAddedEvent[] MessagePack_Sync_ArrayBufferWriter()
        {
            var writer = new ArrayBufferWriter<byte>(1024);

            for (int i = 0; i < TotalItems; i++)
            {
                MemoryPackSerializer.Serialize(writer, EventsList[i]);

                _result[i] = MemoryPackSerializer.Deserialize<ProductAddedEvent>(writer.WrittenSpan);

                writer.ResetWrittenCount();
            }

            return _result;
        }

        [Benchmark]
        public ProductAddedEvent[] MessagePack_Sync_BufferWriter()
        {
            for (int i = 0; i < TotalItems; i++)
            {
                MemoryPackSerializer.Serialize(_poolingArrayBufferWriter, EventsList[i]);

                _result[i] = MemoryPackSerializer.Deserialize<ProductAddedEvent>(_poolingArrayBufferWriter.WrittenArray);

                _poolingArrayBufferWriter.DetachBuffer();
            }

            return _result;
        }

        [Benchmark]
        public ProductAddedEvent[] MessagePack_Sync_PoolingBufferWriter()
        {
            for (int i = 0; i < TotalItems; i++)
            {
                MemoryPackSerializer.Serialize(_poolingArrayBufferWriter, EventsList[i]);

                _result[i] = MemoryPackSerializer.Deserialize<ProductAddedEvent>(_poolingArrayBufferWriter.WrittenArray);

                _poolingArrayBufferWriter.DetachBuffer();
            }

            return _result;
        }
    }
}
