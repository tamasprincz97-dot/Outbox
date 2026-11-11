#if COMMAND_POOL_CANDIDATE
using System.Buffers;
using System.Text.Json;
using DotNext.Buffers;
using Npgsql;
using NpgsqlTypes;
using NpgsqlCommandPool;

namespace Outbox.Comparisons;

/// <summary>Optional source-pinned CommandPool integration candidate; its retained connection is intentional and reported separately.</summary>
internal sealed class CommandPoolAdapter(NpgsqlDataSource db):Adapter(db)
{
    private PreparedCommandPool<InsertSlot> _pool=null!;
    public override string Name=>"CommandPool";
    protected override string Table=>"outbox.outbox_messages";
    protected override string PayloadSelect=>$"select content from {Table} limit 1";
    public override async Task Initialize()
    {
        var setup=new PrinczAdapter(Db);await setup.Initialize();await setup.DisposeAsync();
        _pool=new PreparedCommandPool<InsertSlot>(Db,static()=>new InsertSlot(),new PreparedCommandPoolOptions{MaxRetained=1,MinRetained=1,MaxBrokenConnectionRetries=0,ClearReferenceValuesOnReturn=true,RetentionBudget=new RetentionBudget(1)});
        await _pool.RefillAsync(CancellationToken.None);
    }
    public override async Task Write(ComparisonMessage[] messages,bool commit)
    {
        await _pool.ExecuteAsync((messages,commit),static async(slot,state,ct)=>
        {
            using var buffer=new PoolingArrayBufferWriter<byte>(ArrayPool<byte>.Shared);
            slot.Bind(state.messages,buffer);
            await using var tx=await slot.Command.Connection!.BeginTransactionAsync(ct);slot.Command.Transaction=tx;
            try{var rows=await slot.Command.ExecuteNonQueryAsync(ct);if(state.commit)await tx.CommitAsync(ct);return rows;}
            finally{slot.Command.Transaction=null;slot.Clear();}
        },CancellationToken.None);
    }
    public override ValueTask DisposeAsync(){_pool?.Dispose();return ValueTask.CompletedTask;}
    private sealed class InsertSlot:PreparedCommandSlot
    {
        private readonly List<Guid> _ids=[];private readonly List<DateTimeOffset> _timestamps=[];private readonly List<int> _types=[];private readonly List<ReadOnlyMemory<byte>> _payloads=[];private readonly List<(int Offset,int Length)> _offsets=[];
        private readonly NpgsqlParameter<List<Guid>> _idParameter;private readonly NpgsqlParameter<List<DateTimeOffset>> _timeParameter;private readonly NpgsqlParameter<List<int>> _typeParameter;private readonly NpgsqlParameter<List<ReadOnlyMemory<byte>>> _payloadParameter;
        public InsertSlot():base("insert into outbox.outbox_messages(id,type_id,content,content_format,content_encoding) select u.id,u.t,u.c,1,0 from unnest($1::uuid[],$2::timestamptz[],$3::integer[],$4::bytea[]) as u(id,ts,t,c)")
        {_idParameter=Add<List<Guid>>(NpgsqlDbType.Array|NpgsqlDbType.Uuid);_timeParameter=Add<List<DateTimeOffset>>(NpgsqlDbType.Array|NpgsqlDbType.TimestampTz);_typeParameter=Add<List<int>>(NpgsqlDbType.Array|NpgsqlDbType.Integer);_payloadParameter=Add<List<ReadOnlyMemory<byte>>>(NpgsqlDbType.Array|NpgsqlDbType.Bytea);}
        internal void Bind(ComparisonMessage[] messages,PoolingArrayBufferWriter<byte> buffer)
        {
            _idParameter.TypedValue=_ids;_timeParameter.TypedValue=_timestamps;_typeParameter.TypedValue=_types;_payloadParameter.TypedValue=_payloads;
            foreach(var m in messages)
            {
                _ids.Add(Princz.Outbox.Utils.OutboxMessageIds.New());_timestamps.Add(DateTimeOffset.UtcNow);_types.Add(1);var offset=buffer.WrittenCount;
                using(var writer=new Utf8JsonWriter(buffer))JsonSerializer.Serialize(writer,m,Program.Json);
                _offsets.Add((offset,buffer.WrittenCount-offset));
            }
            foreach(var (offset,length) in _offsets)_payloads.Add(buffer.WrittenMemory.Slice(offset,length));
        }
        internal void Clear(){_ids.Clear();_timestamps.Clear();_types.Clear();_payloads.Clear();_offsets.Clear();}
    }
}
#endif
